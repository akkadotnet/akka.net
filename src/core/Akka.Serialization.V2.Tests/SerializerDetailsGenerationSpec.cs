//-----------------------------------------------------------------------
// <copyright file="SerializerDetailsGenerationSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.Loader;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Serialization.V2.Tests.Harness;
using FluentAssertions;
using Xunit;
using DiagnosticSeverity = Microsoft.CodeAnalysis.DiagnosticSeverity;

namespace Akka.Serialization.V2.Tests;

public sealed class SerializerDetailsGenerationSpec
{
    private const string ProtocolSource = """
        using Akka.Serialization.V2;

        public interface IProtocol { }

        [AkkaSerializable(Manifest = "reading")]
        public sealed record Reading([property: AkkaField(0)] int Value) : IProtocol;

        [AkkaSerializer<IProtocol>("readings", 130001)]
        public sealed partial class ReadingSerializer : AkkaSerializer
        """;

    [Theory(DisplayName = "Should register a working serializer with and without an explicit factory declaration")]
    [InlineData("{ }")]
    [InlineData(";")]
    public async Task Should_RegisterWorkingSerializer_When_FactoryDeclarationIsRemoved(string classBody)
    {
        const string definition = """
            using Details = Akka.Serialization.SerializerDetails;
            using SystemType = Akka.Actor.ExtendedActorSystem;

            public sealed partial class ReadingSerializer
            {
                public static partial Details CreateSerializerDetails(SystemType system);
            }
            """;
        var result = GeneratorTestHarness.RunIncremental(
            [new("Protocol.cs", ProtocolSource + " { }"), new("Factory.cs", definition)],
            [new("Protocol.cs", ProtocolSource + " " + classBody), new("Factory.cs", string.Empty)]);

        await AssertSerializerRoundTrips(result.Before);
        await AssertSerializerRoundTrips(result.After);
    }

    [Theory(DisplayName = "Should report the required factory signature at an invalid declaration")]
    [InlineData("internal static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);")]
    [InlineData("public static partial SerializerDetails CreateSerializerDetails(ActorSystem system);")]
    [InlineData("public static partial object CreateSerializerDetails(ExtendedActorSystem system);")]
    public void Should_ReportSerializerShapeError_When_FactoryDeclarationIsInvalid(string declaration)
    {
        var result = GeneratorTestHarness.Run($$"""
            using Akka.Actor;
            using Akka.Serialization;
            {{ProtocolSource}}
            {
                {{declaration}}
            }
            """);

        var diagnostic = result.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG032").Subject;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.Location.GetLineSpan().Path.Should().Be("Source.cs");
        diagnostic.GetMessage().Should().Contain("public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);");
        result.InputCompilation.SyntaxTrees.Single().GetText()
            .ToString(diagnostic.Location.SourceSpan).Should().Be("CreateSerializerDetails");
        result.GeneratedSources.Should().BeEmpty();
    }

    private static async Task AssertSerializerRoundTrips(GeneratorRunResult result)
    {
        result.GeneratorDiagnostics.Should().NotContain(d => d.Severity >= DiagnosticSeverity.Warning);
        result.CompileDiagnostics.Should().NotContain(d => d.Severity == DiagnosticSeverity.Error);
        var assembly = GeneratorTestHarness.EmitAndLoad(result);
        try
        {
            var serializerType = assembly.GetType("ReadingSerializer", throwOnError: true)!;
            var factory = serializerType.GetMethod("CreateSerializerDetails")!
                .CreateDelegate<Func<ExtendedActorSystem, SerializerDetails>>();
            var setup = ActorSystemSetup.Create(SerializationSetup.Create(system => ImmutableHashSet.Create(factory(system))));
            var system = ActorSystem.Create("readings", setup);
            try
            {
                var message = Activator.CreateInstance(assembly.GetType("Reading", throwOnError: true)!, 42)!;
                var serializer = (AkkaSerializer)system.Serialization.FindSerializerFor(message);
                serializer.GetType().Should().Be(serializerType);
                serializer.Identifier.Should().Be(130001);
                serializer.Manifest(message).Should().Be("reading");
                serializer.FromBinary(serializer.ToBinary(message), "reading").Should().Be(message);
            }
            finally
            {
                await system.Terminate();
            }
        }
        finally
        {
            AssemblyLoadContext.GetLoadContext(assembly)!.Unload();
        }
    }
}
