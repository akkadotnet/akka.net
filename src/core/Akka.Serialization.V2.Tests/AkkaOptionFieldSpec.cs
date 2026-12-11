//-----------------------------------------------------------------------
// <copyright file="AkkaOptionFieldSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Serialization;
using Akka.Serialization.V2.Tests.Harness;
using Akka.Util;
using FluentAssertions;
using MessagePack;
using SerializerFoundation;
using Microsoft.CodeAnalysis;
using Xunit;
using static Akka.Serialization.V2.Tests.Harness.DiagnosticSource;

namespace Akka.Serialization.V2.Tests;

/// <summary>
/// <c>Akka.Util.Option&lt;T&gt;</c> fields are written exactly as an optional <c>T</c>: None is nil and
/// Some(v) is whatever a non-nullable <c>T</c> field writes. These specs pin that equivalence byte for
/// byte against a <c>T?</c> twin, plus round trips, size hints and constructor reconstruction.
/// </summary>
public sealed class AkkaOptionFieldSpec : IAsyncLifetime
{
    private ActorSystem _system = null!;
    private OptionFieldSerializer _serializer = null!;

    public ValueTask InitializeAsync()
    {
        _system = ActorSystem.Create("akka-option-field-spec");
        _serializer = new OptionFieldSerializer((ExtendedActorSystem)_system);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _system.Terminate();
    }

    private static OptionAll Populated() => new(
        new OptNested("inner", 7),
        "text",
        42,
        new OptForeign("foreign"),
        OptKind.Second,
        new List<int> { 1, 2, 3 });

    private static OptionAll Empty() => new(
        Option<OptNested>.None,
        Option<string>.None,
        Option<int>.None,
        Option<OptForeign>.None,
        Option<OptKind>.None,
        Option<List<int>>.None);

    [Fact(DisplayName = "Should_RoundTripEveryInnerKind_When_OptionsAreSome")]
    public void Should_RoundTripEveryInnerKind_When_OptionsAreSome()
    {
        var recovered = RoundTrip(Populated());

        recovered.Nested.Should().Be(Option<OptNested>.Create(new OptNested("inner", 7)));
        recovered.Text.Should().Be(Option<string>.Create("text"));
        recovered.Number.Should().Be(Option<int>.Create(42));
        recovered.Foreign.Should().Be(Option<OptForeign>.Create(new OptForeign("foreign")));
        recovered.Kind.Should().Be(Option<OptKind>.Create(OptKind.Second));
        recovered.Numbers.HasValue.Should().BeTrue();
        recovered.Numbers.Value.Should().Equal(1, 2, 3);
    }

    [Fact(DisplayName = "Should_RoundTripEveryInnerKind_When_OptionsAreNone")]
    public void Should_RoundTripEveryInnerKind_When_OptionsAreNone()
    {
        var recovered = RoundTrip(Empty());

        recovered.Nested.HasValue.Should().BeFalse();
        recovered.Text.HasValue.Should().BeFalse();
        recovered.Number.HasValue.Should().BeFalse();
        recovered.Foreign.HasValue.Should().BeFalse();
        recovered.Kind.HasValue.Should().BeFalse();
        recovered.Numbers.HasValue.Should().BeFalse();
    }

    [Fact(DisplayName = "Should_ReadMissingOptionFieldsAsNone_When_TheWireOmitsThem")]
    public void Should_ReadMissingOptionFieldsAsNone_When_TheWireOmitsThem()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new MessagePackWriter();
        writer.WriteMapHeader(0);
        writer.WriteTo(buffer);

        var recovered = _serializer.Deserialize(new ReadOnlySequence<byte>(buffer.WrittenMemory), OptionAll.ManifestName)
            .Should().BeOfType<OptionAll>().Subject;

        recovered.Nested.HasValue.Should().BeFalse();
        recovered.Number.HasValue.Should().BeFalse();
    }

    [Fact(DisplayName = "Should_WriteTheSameBytesAsANullableTwin_When_OptionsAreSomeOrNone")]
    public void Should_WriteTheSameBytesAsANullableTwin_When_OptionsAreSomeOrNone()
    {
        var twin = new OptionTwin(new OptNested("inner", 7), "text", 42, new OptForeign("foreign"), OptKind.Second, new List<int> { 1, 2, 3 });
        _serializer.ToBinary(Populated()).Should().Equal(_serializer.ToBinary(twin), "Some(v) writes what a non-nullable T writes");

        var emptyTwin = new OptionTwin(null, null, null, null, null, null);
        _serializer.ToBinary(Empty()).Should().Equal(_serializer.ToBinary(emptyTwin), "None writes nil");
    }

    [Fact(DisplayName = "Should_WriteNilForNoneAndTheBareValueForSome_When_AnOptionIsSerialized")]
    public void Should_WriteNilForNoneAndTheBareValueForSome_When_AnOptionIsSerialized()
    {
        var some = _serializer.ToBinary(new OptionSingle(5));
        var none = _serializer.ToBinary(new OptionSingle(Option<int>.None));

        some.Should().Equal(0x81, 0x01, 0x05); // map(1), key 1, positive fixint 5
        none.Should().Equal(0x81, 0x01, 0xc0); // map(1), key 1, nil
    }

    [Fact(DisplayName = "Should_ReportExactSizeHints_When_OptionsAreSomeOrNone")]
    public void Should_ReportExactSizeHints_When_OptionsAreSomeOrNone()
    {
        _serializer.SizeHint(Populated()).Should().Be(_serializer.ToBinary(Populated()).Length);
        _serializer.SizeHint(Empty()).Should().Be(_serializer.ToBinary(Empty()).Length);
    }

    private T RoundTrip<T>(T message)
        where T : class, IOptionProtocol
    {
        var bytes = _serializer.ToBinary(message);
        return _serializer.FromBinary(bytes, _serializer.Manifest(message)).Should().BeOfType<T>().Subject;
    }

    // ------------------------------------------------------------------------------------------
    // Diagnostics
    // ------------------------------------------------------------------------------------------

    [Theory(DisplayName = "Should_ReportAKKASG003_When_TheOptionShapeCannotBeAnOptionalValue")]
    [InlineData("Akka.Util.Option<Akka.Util.Option<int>>")]
    [InlineData("Akka.Util.Option<string?>")]
    [InlineData("Akka.Util.Option<int?>")]
    [InlineData("Akka.Util.Option<object>")]
    [InlineData("List<Akka.Util.Option<int>>")]
    [InlineData("Dictionary<string, Akka.Util.Option<int>>")]
    [InlineData("Akka.Util.Option<ImmutableArray<int>>")]
    [InlineData("Akka.Util.Option<int>?")]
    public void Should_ReportAKKASG003_When_TheOptionShapeCannotBeAnOptionalValue(string fieldType)
    {
        var run = Run(string.Empty, $"[property: AkkaField(1)] {fieldType} Value");

        run.Errors.Should().ContainSingle(d => d.Id == "AKKASG003");
    }

    [Fact(DisplayName = "Should_PreserveSomeOfDefaultValues_When_OptionsHoldZeroEmptyStringFalseEmptyGuidOrEmptyBytes")]
    public void Should_PreserveSomeOfDefaultValues_When_OptionsHoldZeroEmptyStringFalseEmptyGuidOrEmptyBytes()
    {
        var recovered = RoundTrip(new OptionDefaults(0, string.Empty, false, Guid.Empty, Array.Empty<byte>()));
        recovered.EmptyGuid.Should().Be(Option<Guid>.Create(Guid.Empty));
        recovered.EmptyBytes.HasValue.Should().BeTrue();
        recovered.EmptyBytes.Value.Should().BeEmpty();

        recovered.Zero.HasValue.Should().BeTrue();
        recovered.Zero.Value.Should().Be(0);
        recovered.Empty.HasValue.Should().BeTrue();
        recovered.Empty.Value.Should().Be(string.Empty);
        recovered.False.HasValue.Should().BeTrue();
        recovered.False.Value.Should().BeFalse();
    }

    [Fact(DisplayName = "Should_RoundTripSomeAndNone_When_OptionHoldsAnInferredInterfaceUnion")]
    public void Should_RoundTripSomeAndNone_When_OptionHoldsAnInferredInterfaceUnion()
    {
        RoundTrip(new OptionShape(new OptCircle(1.5), Option<List<IOptShape>>.None)).Shape.Should().Be(Option<IOptShape>.Create(new OptCircle(1.5)));
        RoundTrip(new OptionShape(new OptSquare(2), Option<List<IOptShape>>.None)).Shape.Should().Be(Option<IOptShape>.Create(new OptSquare(2)));

        var none = new OptionShape(Option<IOptShape>.None, Option<List<IOptShape>>.None);
        var recoveredNone = RoundTrip(none);
        recoveredNone.Shape.HasValue.Should().BeFalse();
        recoveredNone.Shapes.HasValue.Should().BeFalse();
        _serializer.SizeHint(none).Should().Be(_serializer.ToBinary(none).Length);
    }

    [Fact(DisplayName = "Should_RoundTripAndSizeExactly_When_OptionHoldsACollectionOfInferredUnions")]
    public void Should_RoundTripAndSizeExactly_When_OptionHoldsACollectionOfInferredUnions()
    {
        var some = new OptionShape(
            Option<IOptShape>.None,
            Option<List<IOptShape>>.Create(new List<IOptShape> { new OptCircle(1.5), new OptSquare(2), new OptCircle(3) }));

        var recovered = RoundTrip(some);

        recovered.Shapes.HasValue.Should().BeTrue();
        recovered.Shapes.Value.Should().Equal(new OptCircle(1.5), new OptSquare(2), new OptCircle(3));
        _serializer.SizeHint(some).Should().Be(_serializer.ToBinary(some).Length);

        var empty = new OptionShape(Option<IOptShape>.None, Option<List<IOptShape>>.Create(new List<IOptShape>()));
        var recoveredEmpty = RoundTrip(empty);
        recoveredEmpty.Shapes.HasValue.Should().BeTrue();
        recoveredEmpty.Shapes.Value.Should().BeEmpty();
        _serializer.SizeHint(empty).Should().Be(_serializer.ToBinary(empty).Length);
    }

    [Fact(DisplayName = "Should_RoundTripLiveActorRef_When_OptionIsSomeOrNone")]
    public void Should_RoundTripLiveActorRef_When_OptionIsSomeOrNone()
    {
        var actorRef = _system.ActorOf(Props.Empty, "option-live-ref-target");

        RoundTrip(new OptionActorRef(Option<IActorRef>.Create(actorRef))).ReplyTo.Should().Be(Option<IActorRef>.Create(actorRef));
        RoundTrip(new OptionActorRef(Option<IActorRef>.None)).ReplyTo.HasValue.Should().BeFalse();
    }

    [Fact(DisplayName = "Should_RoundTripOptionField_When_ClosedGenericMessageIsRegistered")]
    public void Should_RoundTripOptionField_When_ClosedGenericMessageIsRegistered()
    {
        var some = new OptWrapper<int>(7);
        var none = new OptWrapper<int>(Option<int>.None);

        var recoveredSome = _serializer.FromBinary(_serializer.ToBinary(some), _serializer.Manifest(some))
            .Should().BeOfType<OptWrapper<int>>().Subject;
        var recoveredNone = _serializer.FromBinary(_serializer.ToBinary(none), _serializer.Manifest(none))
            .Should().BeOfType<OptWrapper<int>>().Subject;

        recoveredSome.Value.Should().Be(Option<int>.Create(7));
        recoveredNone.Value.HasValue.Should().BeFalse();
    }

    private static RunOutcomeOf RunSources(params string[] sources)
    {
        var files = sources.Select((text, i) => new SourceFile($"Source{i}.cs", text)).ToList();
        var result = GeneratorTestHarness.Run(files, GeneratorTestHarness.PreviewParseOptions);
        return new RunOutcomeOf(result.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray());
    }

    private readonly record struct RunOutcomeOf(Diagnostic[] Errors);

    private const string UserOptionLibrary = """
        #nullable enable
        namespace MyLib
        {
            public readonly struct Option<T>
            {
                public Option(T value) { Value = value; HasValue = true; }
                public T Value { get; }
                public bool HasValue { get; }
            }
        }
        """;

    private const string CSharpUnionPolyfills = """
        namespace System.Runtime.CompilerServices
        {
            [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false)]
            internal sealed class UnionAttribute : Attribute { }

            internal interface IUnion { object? Value { get; } }

            [AttributeUsage(AttributeTargets.Class)]
            internal sealed class IsClosedTypeAttribute : Attribute { }
        }
        """;

    private static string OuterSource(string extraDeclarations, string fieldType) => """
        #nullable enable
        using System;
        using Akka.Serialization.V2;

        namespace OptionSample;

        public interface IProtocol { }

        """ + extraDeclarations + $$"""

        [AkkaSerializer<IProtocol>("sample", 199002)]
        public sealed partial class SampleSerializer : AkkaSerializer
        {
            public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
        }

        [AkkaSerializable(Manifest = "outer-v1")]
        public sealed record Outer([property: AkkaField(1)] {{fieldType}} Value) : IProtocol;
        """;

    [Fact(DisplayName = "Should_ReportAKKASG003_When_OptionOverACSharpUnionIsAField")]
    public void Should_ReportAKKASG003_When_OptionOverACSharpUnionIsAField()
    {
        const string declarations = """
            [AkkaSerializable(Manifest = "case-a")]
            public sealed record CaseA([property: AkkaField(1)] int X);

            [AkkaSerializable(Manifest = "case-b")]
            public sealed record CaseB([property: AkkaField(1)] int Y);

            public union Either(CaseA, CaseB);

            """;

        var run = RunSources(OuterSource(declarations, "Akka.Util.Option<Either>"), CSharpUnionPolyfills);

        run.Errors.Should().ContainSingle(d => d.Id == "AKKASG003");
    }

    [Fact(DisplayName = "Should_ReportAKKASG003_When_AUserDefinedOptionTypeIsAField")]
    public void Should_ReportAKKASG003_When_AUserDefinedOptionTypeIsAField()
    {
        var run = RunSources(OuterSource(string.Empty, "MyLib.Option<int>"), UserOptionLibrary);

        run.Errors.Should().ContainSingle(d => d.Id == "AKKASG003");
    }
}

public interface IOptionProtocol
{
}

public enum OptKind
{
    First = 1,
    Second = 2
}

[AkkaSerializable]
public sealed record OptNested(
    [property: AkkaField(1)] string Name,
    [property: AkkaField(2)] int Count);

/// <summary>An unannotated type served by <see cref="OptForeignFormatter"/>.</summary>
public sealed record OptForeign(string Value);

public sealed class OptForeignFormatter : IAkkaMessagePackFormatter<OptForeign>
{
    private const string Prefix = "foreign:";

    public void Write(ref BufferWriterWriteBuffer writer, OptForeign value) => writer.WriteString(Prefix + value.Value);

    public OptForeign Read(ref MessagePackReader reader) => new((reader.ReadString() ?? string.Empty).Substring(Prefix.Length));

    public int SizeOf(OptForeign value) => MessagePackSizes.SizeOfString(Prefix + value.Value);
}

[AkkaSerializable(Manifest = ManifestName)]
public sealed record OptionAll(
    [property: AkkaField(1)] Option<OptNested> Nested,
    [property: AkkaField(2)] Option<string> Text,
    [property: AkkaField(3)] Option<int> Number,
    [property: AkkaField(4)] Option<OptForeign> Foreign,
    [property: AkkaField(5)] Option<OptKind> Kind,
    [property: AkkaField(6)] Option<List<int>> Numbers) : IOptionProtocol
{
    public const string ManifestName = "opt-all-v1";
}

/// <summary>Same field indices as <see cref="OptionAll"/>, with <c>T?</c> where that has <c>Option&lt;T&gt;</c>.</summary>
[AkkaSerializable(Manifest = "opt-twin-v1")]
public sealed record OptionTwin(
    [property: AkkaField(1)] OptNested? Nested,
    [property: AkkaField(2)] string? Text,
    [property: AkkaField(3)] int? Number,
    [property: AkkaField(4)] OptForeign? Foreign,
    [property: AkkaField(5)] OptKind? Kind,
    [property: AkkaField(6)] List<int>? Numbers) : IOptionProtocol;

[AkkaSerializable(Manifest = "opt-single-v1")]
public sealed record OptionSingle(
    [property: AkkaField(1)] Option<int> Number) : IOptionProtocol;

[AkkaSerializable(Manifest = "opt-defaults-v1")]
public sealed record OptionDefaults(
    [property: AkkaField(1)] Option<int> Zero,
    [property: AkkaField(2)] Option<string> Empty,
    [property: AkkaField(3)] Option<bool> False,
    [property: AkkaField(4)] Option<Guid> EmptyGuid,
    [property: AkkaField(5)] Option<byte[]> EmptyBytes) : IOptionProtocol;

public interface IOptShape
{
}

[AkkaSerializable(Manifest = "opt-circle-v1")]
public sealed record OptCircle([property: AkkaField(1)] double Radius) : IOptShape;

[AkkaSerializable(Manifest = "opt-square-v1")]
public sealed record OptSquare([property: AkkaField(1)] int Side) : IOptShape;

[AkkaSerializable(Manifest = "opt-shape-v1")]
public sealed record OptionShape(
    [property: AkkaField(1)] Option<IOptShape> Shape,
    [property: AkkaField(2)] Option<List<IOptShape>> Shapes) : IOptionProtocol;

/// <summary>Never read back: it exists so the project build compiles every other supported inner kind.</summary>
[AkkaSerializable(Manifest = "opt-build-kinds-v1")]
public sealed record OptionBuildKinds(
    [property: AkkaField(1)] Option<Guid> Id,
    [property: AkkaField(2)] Option<byte[]> Payload,
    [property: AkkaField(3)] Option<List<string>> Names,
    [property: AkkaField(4)] Option<OptStructMessage> StructMessage,
    [property: AkkaField(5)] Option<ImmutableList<int>> Immutable,
    [property: AkkaField(6)] Option<IOptionProtocol> Protocol) : IOptionProtocol;

[AkkaSerializable(Manifest = "opt-struct-message-v1")]
public readonly record struct OptStructMessage([property: AkkaField(1)] int Value);

[AkkaSerializable(Manifest = "opt-actor-ref-v1")]
public sealed record OptionActorRef(
    [property: AkkaField(1)] Option<IActorRef> ReplyTo) : IOptionProtocol;

[AkkaSerializable]
public sealed record OptWrapper<T>(
    [property: AkkaField(1)] Option<T> Value);

[AkkaSerializer<IOptionProtocol>("option-fields", 120850)]
[AkkaSerializerFormatter<OptForeign, OptForeignFormatter>]
[AkkaSerializerIncludes<OptWrapper<int>>(Manifest = "opt-wrapper-int-v1")]
public sealed partial class OptionFieldSerializer : AkkaSerializer
{
    public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
}
