//-----------------------------------------------------------------------
// <copyright file="GeneratedMemberNamingSpec.cs" company="Akka.NET Project">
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

public sealed class GeneratedMemberNamingSpec
{
    [Theory(DisplayName = "Should compile serializers when distinct message identities have the same simple name")]
    [InlineData("namespaces")]
    [InlineData("containing-types")]
    [InlineData("generic-arguments")]
    [InlineData("nested-fields")]
    public void Should_compile_when_distinct_types_share_simple_names(string scenario)
    {
        var source = """
            #nullable enable
            using Akka.Serialization.V2;
            namespace Sample
            {
                public interface IProtocol { }
                [AkkaSerializer<IProtocol>("naming", 120901)]
            """ + (scenario == "generic-arguments" ? """
                [AkkaSerializerIncludes<Wrapper<First.Payload>>(Manifest = "first-wrapper")]
                [AkkaSerializerIncludes<Wrapper<Second.Payload>>(Manifest = "second-wrapper")]
            """ : string.Empty) + """
                public sealed partial class SampleSerializer : AkkaSerializer
                {
                    public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
                }
            }
            """ + (scenario switch
            {
                "namespaces" => """
                    namespace First
                    {
                        [AkkaSerializable(Manifest = "first")]
                        public sealed record LeaveChat([property: AkkaField(0)] int Value) : Sample.IProtocol;
                    }
                    namespace Second
                    {
                        [AkkaSerializable(Manifest = "second")]
                        public sealed record LeaveChat([property: AkkaField(0)] int Value) : Sample.IProtocol;
                    }
                    """,
                "containing-types" => """
                    namespace Sample
                    {
                        public static class Commands
                        {
                            [AkkaSerializable(Manifest = "command")]
                            public sealed record LeaveChat([property: AkkaField(0)] int Value) : IProtocol;
                        }
                        public static class Events
                        {
                            [AkkaSerializable(Manifest = "event")]
                            public sealed record LeaveChat([property: AkkaField(0)] int Value) : IProtocol;
                        }
                    }
                    """,
                "generic-arguments" => """
                    namespace Sample
                    {
                        [AkkaSerializable]
                        public sealed record Wrapper<T>([property: AkkaField(0)] T Value) : IProtocol;
                    }
                    namespace First
                    {
                        [AkkaSerializable]
                        public sealed record Payload([property: AkkaField(0)] int Value);
                    }
                    namespace Second
                    {
                        [AkkaSerializable]
                        public sealed record Payload([property: AkkaField(0)] string Value);
                    }
                    """,
                _ => """
                    namespace Sample
                    {
                        [AkkaSerializable(Manifest = "carrier")]
                        public sealed record Carrier(
                            [property: AkkaField(0)] First.Payload First,
                            [property: AkkaField(1)] Second.Payload Second) : IProtocol;
                    }
                    namespace First
                    {
                        [AkkaSerializable]
                        public sealed record Payload([property: AkkaField(0)] int Value);
                    }
                    namespace Second
                    {
                        [AkkaSerializable]
                        public sealed record Payload([property: AkkaField(0)] string Value);
                    }
                    """
            });

        var result = GeneratorTestHarness.Run(source);

        result.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        result.CompileDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        result.GeneratedSources.Keys.Should().Contain("Sample.SampleSerializer.AkkaSerialization.g.cs");
        GeneratorTestHarness.Run(source + "\npublic sealed class Unrelated { }")
            .GeneratedSources["Sample.SampleSerializer.AkkaSerialization.g.cs"]
            .Should().Be(result.GeneratedSources["Sample.SampleSerializer.AkkaSerialization.g.cs"]);

        if (scenario == "namespaces")
        {
            var duplicateManifest = GeneratorTestHarness.Run(source.Replace("Manifest = \"second\"", "Manifest = \"first\""));
            duplicateManifest.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG012");
            duplicateManifest.GeneratorDiagnostics.Should().NotContain(d => d.Id == "AKKASG024");
        }
    }

    [Fact(DisplayName = "Should generate both serializers when two namespaces declare the same serializer class name")]
    public void Should_GenerateBoth_When_SerializerClassNamesRepeatAcrossNamespaces()
    {
        var result = GeneratorTestHarness.Run(TwoSerializersNamedSer(firstId: 1701, secondId: 1702));

        result.AllDiagnostics.Should().NotContain(d => d.Severity == DiagnosticSeverity.Error);
        result.GeneratedSources.Keys.Should().BeEquivalentTo("First.Ser.AkkaSerialization.g.cs", "Second.Ser.AkkaSerialization.g.cs");
    }

    [Fact(DisplayName = "Should report conflicts between serializers that share a class name by their full names")]
    public void Should_ReportFullNames_When_ConflictingSerializersShareAClassName()
    {
        // Shared belongs to all four serializers, First.Ser and Second.Ser use one id, and Common.Ser binds First's
        // protocol. Common is declared last but sorts first among the serializers named Ser.
        var result = GeneratorTestHarness.Run(TwoSerializersNamedSer(firstId: 1701, secondId: 1701) + """

            namespace Common
            {
                [AkkaSerializable(Manifest = "shared")]
                public sealed record Shared([property: AkkaField(1)] int Value) : First.IProtocol, Second.IProtocol, IProtocol;
                public interface IProtocol { }
                [AkkaSerializer<IProtocol>("common", 1703)]
                public sealed partial class Other : AkkaSerializer { }
                [AkkaSerializer<First.IProtocol>("common-first", 1704)]
                public sealed partial class Ser : AkkaSerializer { }
            }
            """);

        result.GeneratorDiagnostics.Should().NotContain(d => d.Id == "CS8785");
        result.GeneratorDiagnostics.Where(d => d.Id == "AKKASG041" && d.GetMessage(null).Contains("Common.Shared")).Should().HaveCount(4)
            .And.OnlyContain(d => d.GetMessage(null).Contains("Common.Other, Common.Ser, First.Ser, Second.Ser"));
        result.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG013")
            .Which.GetMessage().Should().Contain("First.Ser, Second.Ser");
        result.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG031")
            .Which.GetMessage().Should().Contain("First.Ser, Common.Ser");
    }

    private static string TwoSerializersNamedSer(int firstId, int secondId) => $$"""
        using Akka.Serialization.V2;
        namespace First
        {
            public interface IProtocol { }
            [AkkaSerializable(Manifest = "a")]
            public sealed record Message([property: AkkaField(1)] int Value) : IProtocol;
            [AkkaSerializer<IProtocol>("first", {{firstId}})]
            public sealed partial class Ser : AkkaSerializer { }
        }
        namespace Second
        {
            public interface IProtocol { }
            [AkkaSerializable(Manifest = "a")]
            public sealed record Message([property: AkkaField(1)] int Value) : IProtocol;
            [AkkaSerializer<IProtocol>("second", {{secondId}})]
            public sealed partial class Ser : AkkaSerializer { }
        }
        """;
}
