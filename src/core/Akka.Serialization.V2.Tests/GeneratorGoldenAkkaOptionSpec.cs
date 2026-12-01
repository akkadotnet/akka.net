//-----------------------------------------------------------------------
// <copyright file="GeneratorGoldenAkkaOptionSpec.cs" company="Akka.NET Project">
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
/// Golden-output gate for <c>Akka.Util.Option&lt;T&gt;</c> fields. Kept apart from the older golden
/// specs on purpose: their baselines predate this feature and must not move.
/// </summary>
public sealed class GeneratorGoldenAkkaOptionSpec
{
    private const string HintName = "OptionGoldenSerializer.AkkaSerialization.g.cs";

    private const string Source = """
        #nullable enable
        using System.Collections.Generic;
        using Akka.Serialization.V2;
        using Akka.Util;

        namespace OptionGolden;

        public interface IProtocol
        {
        }

        [AkkaSerializable(Manifest = "child-v1")]
        public sealed record Child([property: AkkaField(1)] string Name) : IProtocol;

        [AkkaSerializable(Manifest = "parent-v1")]
        public sealed record Parent(
            [property: AkkaField(1)] Option<Child> Child,
            [property: AkkaField(2)] Option<string> Text,
            [property: AkkaField(3)] Option<int> Number,
            [property: AkkaField(4)] Option<List<int>> Numbers) : IProtocol;

        [AkkaSerializer<IProtocol>("option-golden", 150203)]
        public sealed partial class OptionGoldenSerializer : AkkaSerializer
        {
            public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
        }
        """;

    [Fact(DisplayName = "Should_EmitByteIdenticalOutput_When_AkkaOptionsAreFields")]
    public void Should_EmitByteIdenticalOutput_When_AkkaOptionsAreFields()
    {
        var result = GeneratorTestHarness.Run(Source);

        result.GeneratorDiagnostics.Should().BeEmpty("the option corpus is designed to be diagnostics-clean");
        result.GeneratedSources.Keys.Should().BeEquivalentTo(new[] { HintName });

        GoldenBaseline.Compare(HintName, result.GeneratedSources[HintName]).Should().BeNull();
    }

    [Fact(DisplayName = "Should_CompileCleanly_When_GeneratedFromAkkaOptionCorpus")]
    public void Should_CompileCleanly_When_GeneratedFromAkkaOptionCorpus()
    {
        var result = GeneratorTestHarness.Run(Source);

        result.CompileDiagnostics
            .Where(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning && diagnostic.Id != "CS1701")
            .Select(diagnostic => diagnostic.ToString())
            .Should().BeEmpty("generated code must compile with no errors and no warnings under #nullable enable");
    }
}
