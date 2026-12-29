//-----------------------------------------------------------------------
// <copyright file="SerializationV2AbstractionsSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Serialization.V2.Generators;
using Akka.Serialization.V2.Tests.Harness;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Akka.Serialization.V2.Tests;

/// <summary>
/// Contract libraries can declare messages without referencing Akka or the serializer runtime.
/// The consumer's generator must discover their protocols and union members from metadata.
/// </summary>
public sealed class SerializationV2AbstractionsSpec
{
    private const string Abstractions = "Akka.Serialization.V2.Abstractions";

    private const string ContractsSource = """
        #nullable enable
        using Akka.Serialization.V2;

        namespace CoreAttrs.Contracts;

        public interface IOrders
        {
        }

        public interface IDestination
        {
        }

        [AkkaSerializable(Manifest = "placed-v1")]
        public sealed record OrderPlaced([property: AkkaField(1)] string OrderId) : IOrders;

        [AkkaSerializable(Manifest = "dest-comms-v1")]
        public sealed record CommsDestination([property: AkkaField(1)] string Host) : IDestination;
        """;

    private const string ConsumerSource = """
        #nullable enable
        using Akka.Actor;
        using Akka.Serialization.V2;
        using CoreAttrs.Contracts;

        namespace CoreAttrs.Consumer;

        [AkkaSerializable(Manifest = "cancelled-v1")]
        public sealed record OrderCancelled([property: AkkaField(1)] string OrderId) : IOrders;

        [AkkaSerializable(Manifest = "dest-tech-v1")]
        public sealed record TechDestination([property: AkkaField(1)] string Cluster) : IDestination;

        [AkkaSerializable(Manifest = "envelope-v1")]
        public sealed record Envelope([property: AkkaField(1)] IDestination Destination) : IEnvelopeProtocol;

        public interface IEnvelopeProtocol
        {
        }

        [AkkaSerializer<IOrders>("core-attrs-orders", 190201)]
        public sealed partial class OrdersSerializer : AkkaSerializer
        {
            public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
        }

        [AkkaSerializer<IEnvelopeProtocol>("core-attrs-envelope", 190202)]
        public sealed partial class EnvelopeSerializer : AkkaSerializer
        {
            public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
        }
        """;

    private const string MainBefore = """
        namespace CoreAttrs.Main;

        public static class Placeholder
        {
            public static int Value => 1;
        }
        """;

    private const string MainAfter = """
        namespace CoreAttrs.Main;

        public static class Placeholder
        {
            public static int Value => 1;
            public static int Other => 2;
        }
        """;

    [Fact]
    public void Message_attributes_should_only_depend_on_the_framework()
    {
        typeof(AkkaSerializableAttribute).Assembly.GetReferencedAssemblies()
            .Select(reference => reference.Name).Should().OnlyContain(name => name!.StartsWith("System.", StringComparison.Ordinal));
    }

    [Fact]
    public void Should_resolve_message_attributes_from_both_previous_assemblies()
    {
        foreach (var attribute in new[] { typeof(AkkaSerializableAttribute), typeof(AkkaFieldAttribute) })
        {
            attribute.Assembly.GetName().Name.Should().Be(Abstractions);
            Type.GetType($"{attribute.FullName}, Akka", throwOnError: true).Should().Be(attribute);
            Type.GetType($"{attribute.FullName}, Akka.Serialization.V2", throwOnError: true).Should().Be(attribute);
        }

        // The serializer-level attributes stay in the generator package's runtime assembly.
        typeof(AkkaSerializerAttribute<>).Assembly.GetName().Name.Should().Be("Akka.Serialization.V2");
        typeof(AkkaSerializerIncludesAttribute<>).Assembly.GetName().Name.Should().Be("Akka.Serialization.V2");
    }

    [Fact]
    public void Should_list_a_contract_library_referencing_only_abstractions()
    {
        var contracts = GeneratorTestHarness.CompileToReference(ContractsSource, "CoreAttrsContractsFacts");

        var references = AssemblyReferenceNames(contracts);
        references.Should().Contain(Abstractions);
        references.Should().NotContain("Akka").And.NotContain("Akka.Serialization.V2");

        var compilation = GeneratorTestHarness.Run(MainBefore, contracts).OutputCompilation;
        var facts = AkkaSerializerGenerator.ComputeCompilationFacts(
            compilation,
            System.Collections.Immutable.ImmutableArray<AkkaSerializerGenerator.SerializerInfo?>.Empty,
            System.Collections.Immutable.ImmutableArray<AkkaSerializerGenerator.MessageInfo?>.Empty,
            System.Threading.CancellationToken.None);

        facts.ReferencedAssembliesUsingV2.Should().Contain("CoreAttrsContractsFacts");
    }

    [Fact(DisplayName = "Forwarding the message attributes does not change protocol discovery in Akka itself")]
    public void Should_ExcludeAkkaOwnedMessages_When_UserSerializerTargetsAkkaInterface()
    {
        const string source = """
            using Akka.Routing;
            using Akka.Serialization.V2;

            [AkkaSerializable(Manifest = "local")]
            public sealed record LocalMessage([property: AkkaField(1)] int Value) : IConsistentHashable
            {
                object IConsistentHashable.ConsistentHashKey => Value;
            }

            [AkkaSerializer<IConsistentHashable>("hashable-probe", 190203)]
            public sealed partial class LocalSerializer : AkkaSerializer;
            """;

        var result = GeneratorTestHarness.Run(source);

        result.GeneratorDiagnostics.Should().NotContain(diagnostic => diagnostic.Id == "AKKASG029");
        result.CompileDiagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        result.GeneratedSources.Values.Should().ContainSingle().Which.Should().Contain("LocalMessage");
    }

    [Fact]
    public void Should_discover_implementors_and_union_members_in_an_abstractions_only_library()
    {
        var contracts = GeneratorTestHarness.CompileToReference(ContractsSource, "CoreAttrsContracts");

        var result = GeneratorTestHarness.Run(ConsumerSource, contracts);

        result.CompileDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        result.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        // Both the contract library and the consumer contribute dispatch arms.
        var orders = result.GeneratedSources["OrdersSerializer.AkkaSerialization.g.cs"];
        orders.Should().Contain("OrderPlaced");
        orders.Should().Contain("OrderCancelled");

        // The same applies to interface union members.
        var envelope = result.GeneratedSources["EnvelopeSerializer.AkkaSerialization.g.cs"];
        envelope.Should().Contain("CommsDestination");
        envelope.Should().Contain("TechDestination");
    }

    [Fact]
    public void Should_walk_the_contract_library_once_when_only_the_consumer_changes()
    {
        const string assemblyName = "CoreAttrsContractsCaching";
        var contracts = GeneratorTestHarness.CompileToReference(ContractsSource, assemblyName);
        var before = AkkaSerializerGenerator.ReferencedAssemblyWalksByAssemblyName.GetValueOrDefault(assemblyName);

        var result = GeneratorTestHarness.RunIncremental(
            new[] { new SourceFile("Main.cs", MainBefore), new SourceFile("Consumer.cs", ConsumerSource) },
            new[] { new SourceFile("Main.cs", MainAfter), new SourceFile("Consumer.cs", ConsumerSource) },
            new[] { contracts },
            null);

        var walks = AkkaSerializerGenerator.ReferencedAssemblyWalksByAssemblyName.GetValueOrDefault(assemblyName) - before;
        walks.Should().Be(1, "the same MetadataReference is reused across both runs, so the type walk must be cached");

        // An edit unrelated to any message re-emits nothing.
        result.After.RunResult.Results[0].TrackedSteps[AkkaSerializerGenerator.TrackingNames.ResolvedSerializers]
            .SelectMany(step => step.Outputs)
            .Select(output => output.Reason)
            .Should().OnlyContain(reason => reason == IncrementalStepRunReason.Cached || reason == IncrementalStepRunReason.Unchanged);
        result.After.GeneratedSources.Should().BeEquivalentTo(result.Before.GeneratedSources);

        GC.KeepAlive(contracts);
        GC.KeepAlive(result);
    }

    private static IReadOnlyList<string> AssemblyReferenceNames(MetadataReference reference)
    {
        var compilation = CSharpCompilation.Create(
            "CoreAttrsProbe",
            references: GeneratorTestHarness.BaseReferences.Add(reference),
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var assembly = (IAssemblySymbol)compilation.GetAssemblyOrModuleSymbol(reference)!;
        return assembly.Modules.SelectMany(m => m.ReferencedAssemblies).Select(identity => identity.Name).ToList();
    }
}
