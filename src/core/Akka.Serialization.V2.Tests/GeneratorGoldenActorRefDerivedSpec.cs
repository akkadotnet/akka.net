//-----------------------------------------------------------------------
// <copyright file="GeneratorGoldenActorRefDerivedSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System.Linq;
using Akka.Serialization.V2.Tests.Harness;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Akka.Serialization.V2.Tests;

/// <summary>
/// Golden-output gate for fields declared as an interface assignable to <c>IActorRef</c>
/// (<c>IInternalActorRef</c>): a required field, a nullable field, and a list element. Kept apart from
/// <c>GeneratorGoldenOutputSpec</c> so that spec's baselines do not move.
/// </summary>
public sealed class GeneratorGoldenActorRefDerivedSpec
{
    private const string HintName = "ActorRefDerivedGoldenSerializer.AkkaSerialization.g.cs";

    private const string Source = """
        #nullable enable
        using System.Collections.Generic;
        using Akka.Actor;
        using Akka.Serialization.V2;

        namespace ActorRefDerivedGolden;

        public interface IProtocol
        {
        }

        [AkkaSerializable(Manifest = "refs-v1")]
        public sealed record Refs(
            [property: AkkaField(1)] IInternalActorRef Target,
            [property: AkkaField(2)] IInternalActorRef? Optional,
            [property: AkkaField(3)] List<IInternalActorRef> Targets) : IProtocol;

        [AkkaSerializer<IProtocol>("actor-ref-derived-golden", 150203)]
        public sealed partial class ActorRefDerivedGoldenSerializer : AkkaSerializer
        {
            public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
        }
        """;

    [Fact(DisplayName = "Should_EmitByteIdenticalOutput_When_FieldsAreDeclaredAsIInternalActorRef")]
    public void Should_EmitByteIdenticalOutput_When_FieldsAreDeclaredAsIInternalActorRef()
    {
        var result = GeneratorTestHarness.Run(Source);

        result.GeneratorDiagnostics.Should().BeEmpty();
        result.GeneratedSources.Keys.Should().BeEquivalentTo(new[] { HintName });

        var failure = GoldenBaseline.Compare(HintName, result.GeneratedSources[HintName]);
        failure.Should().BeNull();
    }

    [Fact(DisplayName = "Should_CompileCleanly_When_GeneratedFromIInternalActorRefCorpus")]
    public void Should_CompileCleanly_When_GeneratedFromIInternalActorRefCorpus()
    {
        var result = GeneratorTestHarness.Run(Source);

        result.GeneratorDiagnostics.Should().BeEmpty();
        result.CompileDiagnostics
            .Where(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning && diagnostic.Id != "CS1701")
            .Select(diagnostic => diagnostic.ToString())
            .Should().BeEmpty("generated code must compile with no errors and no warnings under #nullable enable");
    }
}
