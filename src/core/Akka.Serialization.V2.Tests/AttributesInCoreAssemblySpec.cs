//-----------------------------------------------------------------------
// <copyright file="AttributesInCoreAssemblySpec.cs" company="Akka.NET Project">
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
/// <c>[AkkaSerializable]</c> and <c>[AkkaField]</c> are defined in the core <c>Akka</c> assembly (and
/// forwarded from <c>Akka.Serialization.V2</c>). A message-contract assembly that uses only those two
/// references <c>Akka</c> and never <c>Akka.Serialization.V2</c>, so the generator's referenced-assembly
/// pre-filter has to admit it too.
/// </summary>
public sealed class AttributesInCoreAssemblySpec
{
    // Uses only the two core attributes: its compiled metadata has an AssemblyRef to Akka, none to
    // Akka.Serialization.V2.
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

    [Fact(DisplayName = "Should_ResolveBothMessageAttributesToTheCoreAkkaAssembly_When_TheyAreReferenced")]
    public void Should_ResolveBothMessageAttributesToTheCoreAkkaAssembly_When_TheyAreReferenced()
    {
        typeof(AkkaSerializableAttribute).Assembly.GetName().Name.Should().Be("Akka");
        typeof(AkkaFieldAttribute).Assembly.GetName().Name.Should().Be("Akka");

        // The serializer-level attributes stay in the generator package's runtime assembly.
        typeof(AkkaSerializerAttribute<>).Assembly.GetName().Name.Should().Be("Akka.Serialization.V2");
        typeof(AkkaSerializerIncludesAttribute<>).Assembly.GetName().Name.Should().Be("Akka.Serialization.V2");
    }

    [Fact(DisplayName = "Should_ListAnAkkaOnlyAssembly_When_ComputingReferencedAssembliesUsingTheAttributes")]
    public void Should_ListAnAkkaOnlyAssembly_When_ComputingReferencedAssembliesUsingTheAttributes()
    {
        var contracts = GeneratorTestHarness.CompileToReference(ContractsSource, "CoreAttrsContractsFacts");

        var references = AssemblyReferenceNames(contracts);
        references.Should().Contain("Akka");
        references.Should().NotContain("Akka.Serialization.V2", "the premise of this spec is an assembly that never names the generator package");

        var compilation = GeneratorTestHarness.Run(MainBefore, contracts).OutputCompilation;
        var facts = AkkaSerializerGenerator.ComputeCompilationFacts(
            compilation,
            System.Collections.Immutable.ImmutableArray<AkkaSerializerGenerator.SerializerInfo?>.Empty,
            System.Collections.Immutable.ImmutableArray<AkkaSerializerGenerator.MessageInfo?>.Empty,
            System.Threading.CancellationToken.None);

        facts.ReferencedAssembliesUsingV2.Should().Contain("CoreAttrsContractsFacts");
    }

    [Fact(DisplayName = "Should_DiscoverImplementorsAndUnionMembers_When_TheReferencedAssemblyReferencesOnlyAkka")]
    public void Should_DiscoverImplementorsAndUnionMembers_When_TheReferencedAssemblyReferencesOnlyAkka()
    {
        var contracts = GeneratorTestHarness.CompileToReference(ContractsSource, "CoreAttrsContracts");
        AssemblyReferenceNames(contracts).Should().NotContain("Akka.Serialization.V2");

        var result = GeneratorTestHarness.Run(ConsumerSource, contracts);

        result.CompileDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        result.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        // Protocol implementor declared only in the Akka-only assembly gets a dispatch arm.
        var orders = result.GeneratedSources["CoreAttrs.Consumer.OrdersSerializer.AkkaSerialization.g.cs"];
        orders.Should().Contain("OrderPlaced");
        orders.Should().Contain("OrderCancelled");

        // Interface union member declared only in the Akka-only assembly is discovered.
        var envelope = result.GeneratedSources["CoreAttrs.Consumer.EnvelopeSerializer.AkkaSerialization.g.cs"];
        envelope.Should().Contain("CommsDestination");
        envelope.Should().Contain("TechDestination");
    }

    [Fact(DisplayName = "Should_WalkAnAkkaOnlyReferenceOnce_When_OnlyTheUsersSourceChanges")]
    public void Should_WalkAnAkkaOnlyReferenceOnce_When_OnlyTheUsersSourceChanges()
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
