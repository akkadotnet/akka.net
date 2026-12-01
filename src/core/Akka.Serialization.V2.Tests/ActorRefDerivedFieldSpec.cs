//-----------------------------------------------------------------------
// <copyright file="ActorRefDerivedFieldSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Serialization.V2.Tests.Harness;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Xunit;
using static Akka.Serialization.V2.Tests.Harness.DiagnosticSource;

namespace Akka.Serialization.V2.Tests;

/// <summary>
/// A field declared as an interface or abstract class assignable to <c>IActorRef</c> (here
/// <c>IInternalActorRef</c>) is written exactly like an <c>IActorRef</c> field and, on read, converted
/// to the declared type. A concrete class such as <c>LocalActorRef</c> is rejected, because the
/// receiving system may resolve the path to a different class.
/// </summary>
public sealed class ActorRefDerivedFieldSpec : IAsyncLifetime
{
    private ActorSystem _system = null!;

    public ValueTask InitializeAsync()
    {
        var setup = ActorSystemSetup.Create(SerializationSetup.Create(system =>
            ImmutableHashSet.Create(ActorRefDerivedTestSerializer.CreateSerializerDetails(system))));
        _system = ActorSystem.Create("actor-ref-derived-field-spec", setup);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _system.Terminate();
    }

    private T RoundTrip<T>(T message) where T : class
    {
        var serializer = _system.Serialization.FindSerializerFor(message);
        var bytes = _system.Serialization.Serialize(message);
        var manifest = Serialization.ManifestFor(serializer, message);
        return _system.Serialization.Deserialize(bytes, serializer.Identifier, manifest).Should().BeOfType<T>().Subject;
    }

    private IInternalActorRef SpawnTarget(string name) => (IInternalActorRef)_system.ActorOf(Props.Empty, name);

    [Fact(DisplayName = "Should_RoundTripLiveRef_When_FieldIsDeclaredAsIInternalActorRef")]
    public void Should_RoundTripLiveRef_When_FieldIsDeclaredAsIInternalActorRef()
    {
        var target = SpawnTarget("internal-target");

        var result = RoundTrip(new InternalRefMessage(target, null, new List<IInternalActorRef> { target }, new Dictionary<string, IInternalActorRef> { ["a"] = target }));

        result.Target.Should().Be(target);
        result.Optional.Should().BeNull();
        result.Targets.Should().Equal(target);
        result.ByName["a"].Should().Be(target);
    }

    [Fact(DisplayName = "Should_RoundTripNullableRef_When_NullableDerivedFieldHasAValue")]
    public void Should_RoundTripNullableRef_When_NullableDerivedFieldHasAValue()
    {
        var target = SpawnTarget("nullable-target");

        var result = RoundTrip(new InternalRefMessage(target, target, new List<IInternalActorRef>(), new Dictionary<string, IInternalActorRef>()));

        result.Optional.Should().Be(target);
    }

    [Fact(DisplayName = "Should_WriteSameBytesAsIActorRefField_When_FieldIsDeclaredAsIInternalActorRef")]
    public void Should_WriteSameBytesAsIActorRefField_When_FieldIsDeclaredAsIInternalActorRef()
    {
        var target = SpawnTarget("twin-target");

        var derivedBytes = _system.Serialization.Serialize(new DerivedRefOnly(target));
        var plainBytes = _system.Serialization.Serialize(new PlainRefOnly(target));

        derivedBytes.Should().Equal(plainBytes);
    }

    [Fact(DisplayName = "Should_ReportSameSizeHintAsIActorRefField_When_FieldIsDeclaredAsIInternalActorRef")]
    public void Should_ReportSameSizeHintAsIActorRefField_When_FieldIsDeclaredAsIInternalActorRef()
    {
        var target = SpawnTarget("size-target");

        var derived = _system.Serialization.FindSerializerFor(new DerivedRefOnly(target)).Should().BeAssignableTo<SerializerV2>().Subject;
        var plain = _system.Serialization.FindSerializerFor(new PlainRefOnly(target)).Should().BeAssignableTo<SerializerV2>().Subject;

        derived.SizeHint(new DerivedRefOnly(target)).Should().Be(plain.SizeHint(new PlainRefOnly(target)));
    }

    [Fact(DisplayName = "Should_ReadNull_When_NoSenderWasWrittenToANullableDerivedField")]
    public void Should_ReadNull_When_NoSenderWasWrittenToANullableDerivedField()
    {
        var result = RoundTrip(new NullableDerivedRefOnly(null));

        result.Target.Should().BeNull();
    }

    [Fact(DisplayName = "Should_ThrowSerializationException_When_ResolvedRefIsNotAssignableToDeclaredType")]
    public void Should_ThrowSerializationException_When_ResolvedRefIsNotAssignableToDeclaredType()
    {
        var target = SpawnTarget("wrong-type-target");

        // Same field layout as DerivedRefOnly, but the declared type is an IActorRef-derived interface
        // that no ref the provider creates implements.
        var bytes = _system.Serialization.Serialize(new PlainRefOnly(target));
        var serializer = _system.Serialization.FindSerializerFor(new PlainRefOnly(target));
        var manifest = Serialization.ManifestFor(serializer, new CustomRefOnly(null!));

        var act = () => _system.Serialization.Deserialize(bytes, serializer.Identifier, manifest);

        act.Should().Throw<SerializationException>();
    }

    [Fact(DisplayName = "Should_ReportNoErrors_When_FieldIsAnIActorRefDerivedInterface")]
    public void Should_ReportNoErrors_When_FieldIsAnIActorRefDerivedInterface()
    {
        var run = Run(string.Empty, "[property: AkkaField(1)] IInternalActorRef Ref, [property: AkkaField(2)] List<IInternalActorRef> Refs");

        run.Errors.Should().BeEmpty();
        run.Result.GeneratorDiagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning).Should().BeEmpty("an IActorRef-derived interface is a known shape, never an inferred union");
    }

    [Fact(DisplayName = "Should_ReportNoErrors_When_FieldIsAnAbstractClassAssignableToIActorRef")]
    public void Should_ReportNoErrors_When_FieldIsAnAbstractClassAssignableToIActorRef()
    {
        var run = Run(string.Empty, "[property: AkkaField(1)] ActorRefBase Ref");

        run.Errors.Should().BeEmpty();
    }

    [Theory(DisplayName = "Should_ReportAKKASG003_When_FieldIsAConcreteClassAssignableToIActorRef")]
    [InlineData("LocalActorRef")]
    [InlineData("LocalActorRef?")]
    [InlineData("RepointableActorRef")]
    [InlineData("DeadLetterActorRef")]
    public void Should_ReportAKKASG003_When_FieldIsAConcreteClassAssignableToIActorRef(string fieldType)
    {
        var run = Run(string.Empty, $"[property: AkkaField(1)] {fieldType} Ref");

        run.Errors.Should().ContainSingle(d => d.Id == "AKKASG003");
        run.Errors.Should().NotContain(d => d.Id == "AKKASG007");
    }

    [Fact(DisplayName = "Should_ReportAKKASG003_When_CollectionElementIsAConcreteClassAssignableToIActorRef")]
    public void Should_ReportAKKASG003_When_CollectionElementIsAConcreteClassAssignableToIActorRef()
    {
        var run = Run(string.Empty, "[property: AkkaField(1)] List<LocalActorRef> Refs");

        run.Errors.Should().ContainSingle(d => d.Id == "AKKASG003");
    }
}

public interface IActorRefDerivedTestProtocol
{
}

[AkkaSerializer<IActorRefDerivedTestProtocol>("actor-ref-derived-test", 987331)]
public sealed partial class ActorRefDerivedTestSerializer : AkkaSerializer
{
    public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
}

/// <summary>An IActorRef-derived interface that no ref class created by an actor system implements.</summary>
public interface IUnimplementedActorRef : IActorRef
{
}

[AkkaSerializable(Manifest = "internal-ref-v1")]
public sealed record InternalRefMessage(
    [property: AkkaField(1)] IInternalActorRef Target,
    [property: AkkaField(2)] IInternalActorRef? Optional,
    [property: AkkaField(3)] List<IInternalActorRef> Targets,
    [property: AkkaField(4)] Dictionary<string, IInternalActorRef> ByName) : IActorRefDerivedTestProtocol;

[AkkaSerializable(Manifest = "derived-ref-only-v1")]
public sealed record DerivedRefOnly([property: AkkaField(1)] IInternalActorRef Target) : IActorRefDerivedTestProtocol;

[AkkaSerializable(Manifest = "plain-ref-only-v1")]
public sealed record PlainRefOnly([property: AkkaField(1)] IActorRef Target) : IActorRefDerivedTestProtocol;

[AkkaSerializable(Manifest = "nullable-derived-ref-only-v1")]
public sealed record NullableDerivedRefOnly([property: AkkaField(1)] IInternalActorRef? Target) : IActorRefDerivedTestProtocol;

[AkkaSerializable(Manifest = "custom-ref-only-v1")]
public sealed record CustomRefOnly([property: AkkaField(1)] IUnimplementedActorRef Target) : IActorRefDerivedTestProtocol;
