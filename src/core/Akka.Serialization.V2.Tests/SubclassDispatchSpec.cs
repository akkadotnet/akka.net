//-----------------------------------------------------------------------
// <copyright file="SubclassDispatchSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Configuration;
using Akka.Serialization.V2.Tests.Harness;
using Akka.TestKit;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Akka.Serialization.V2.Tests;

/// <summary>
/// A message class that isn't sealed can have subclasses. A marked subclass keeps its own top-level
/// dispatch, and a subclass the generator never saw (one declared in an assembly that references the
/// serializer's) fails with a <see cref="SerializationException"/> instead of being written as its base.
/// </summary>
public sealed class SubclassDispatchSpec : AkkaSpec
{
    public SubclassDispatchSpec(ITestOutputHelper output) : base(ConfigurationFactory.Empty, output)
    {
    }

    private const string Serializer = """
        [AkkaSerializer<IProto>("subclass-dispatch", 139901)]
        public sealed partial class Serializer : AkkaSerializer
        {
            public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
        }
        """;

    private static string Source(string ns, string body) => $$"""
        #nullable enable
        using Akka.Serialization.V2;
        namespace {{ns}};

        {{body}}
        """;

    [Fact(DisplayName = "Should_DispatchEachMarkedTypeAsItself_When_UnsealedMessagesFormAHierarchy")]
    public void Should_DispatchEachMarkedTypeAsItself_When_UnsealedMessagesFormAHierarchy()
    {
        // Arrange: two unsealed marked classes, each with a marked subclass. Declared most-derived first:
        // a base declared ahead of its subclass does not compile yet (upstream #9103).
        var result = GeneratorTestHarness.Run(Source("LocalHierarchy", """
            public interface IProto { }

            [AkkaSerializable(Manifest = "puppy-v1")]
            public sealed class Puppy : Dog { [AkkaField(3)] public int AgeInWeeks { get; set; } }

            [AkkaSerializable(Manifest = "dog-v1")]
            public class Dog : Animal { [AkkaField(2)] public int Bones { get; set; } }

            [AkkaSerializable(Manifest = "animal-v1")]
            public class Animal : IProto { [AkkaField(1)] public string Name { get; set; } = ""; }
            """ + Serializer));
        result.CompileDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var assembly = GeneratorTestHarness.EmitAndLoad(result);
        var serializer = CreateSerializer(assembly, "LocalHierarchy.Serializer");

        // Act and assert: each type gets its own manifest, exact size and type back
        foreach (var (typeName, manifest) in new[] { ("Animal", "animal-v1"), ("Dog", "dog-v1"), ("Puppy", "puppy-v1") })
        {
            var value = Activator.CreateInstance(assembly.GetType("LocalHierarchy." + typeName)!)!;
            serializer.Manifest(value).Should().Be(manifest);
            var bytes = serializer.ToBinary(value);
            serializer.SizeHint(value).Should().Be(bytes.Length);
            serializer.FromBinary(bytes, manifest).GetType().Should().Be(value.GetType());
        }
    }

    [Fact(DisplayName = "Should_ReportThatSendingThrows_When_AnUnmarkedSubclassOfAMessageIsInTheSameCompilation")]
    public void Should_ReportThatSendingThrows_When_AnUnmarkedSubclassOfAMessageIsInTheSameCompilation()
    {
        var result = GeneratorTestHarness.Run(Source("LocalUnmarked", """
            public interface IProto { }

            public sealed class LocalSub : BaseMsg { public int Extra { get; set; } }

            [AkkaSerializable(Manifest = "base-v1")]
            public class BaseMsg : IProto { [AkkaField(1)] public string Name { get; set; } = ""; }
            """ + Serializer));

        var error = result.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG029").Which;
        error.GetMessage().Should().Contain("'LocalUnmarked.LocalSub'")
            .And.Contain("sending it throws at runtime, even when it derives from an [AkkaSerializable] message")
            .And.NotContain("fails only at runtime");
    }

    [Fact(DisplayName = "Should_ThrowSerializationException_When_TopLevelMessageSubclassIsDeclaredDownstream")]
    public void Should_ThrowSerializationException_When_TopLevelMessageSubclassIsDeclaredDownstream()
    {
        // Arrange: the subclass lives in an assembly that references the serializer's, so no build sees both
        var (upstream, downstream) = LoadUpstreamAndDownstream(
            Source("Upstream", """
                public interface IProto { }

                [AkkaSerializable(Manifest = "base-v1")]
                public class BaseMsg : IProto { [AkkaField(1)] public string Name { get; set; } = ""; }
                """ + Serializer),
            "namespace Downstream; public sealed class DownstreamSub : Upstream.BaseMsg { public int Extra { get; set; } }");
        var serializer = CreateSerializer(upstream, "Upstream.Serializer");
        var sub = Activator.CreateInstance(downstream.GetType("Downstream.DownstreamSub")!)!;
        var baseMsg = Activator.CreateInstance(upstream.GetType("Upstream.BaseMsg")!)!;

        // Act and assert: the subclass is refused instead of being written as BaseMsg
        ((Action)(() => serializer.Manifest(sub))).Should().Throw<SerializationException>()
            .WithMessage("*Downstream.DownstreamSub*Upstream.BaseMsg*");
        ((Action)(() => serializer.ToBinary(sub))).Should().Throw<SerializationException>()
            .WithMessage("*Downstream.DownstreamSub*Upstream.BaseMsg*");
        serializer.SizeHint(sub).Should().Be(SerializerV2.UnknownSize);

        // The base itself still round-trips
        serializer.Manifest(baseMsg).Should().Be("base-v1");
        serializer.FromBinary(serializer.ToBinary(baseMsg), "base-v1").GetType().Should().Be(baseMsg.GetType());
    }

    [Fact(DisplayName = "Should_ThrowSerializationException_When_NestedValueSubclassIsDeclaredDownstream")]
    public void Should_ThrowSerializationException_When_NestedValueSubclassIsDeclaredDownstream()
    {
        // Arrange: AKKASG052 cannot see a subclass declared downstream of the nested value's serializer
        var (upstream, downstream) = LoadUpstreamAndDownstream(
            Source("UpstreamNested", """
                public interface IProto { }

                [AkkaSerializable]
                public class Address { [AkkaField(1)] public string Street { get; set; } = ""; }

                [AkkaSerializable(Manifest = "shipped-v1")]
                public sealed class Shipped : IProto { [AkkaField(1)] public Address Destination { get; set; } = new(); }
                """ + Serializer),
            "namespace DownstreamNested; public sealed class GeocodedAddress : UpstreamNested.Address { public double Latitude { get; set; } }");
        var serializer = CreateSerializer(upstream, "UpstreamNested.Serializer");
        var shipped = Activator.CreateInstance(upstream.GetType("UpstreamNested.Shipped")!)!;
        var destination = shipped.GetType().GetProperty("Destination")!;

        // Act and assert
        serializer.FromBinary(serializer.ToBinary(shipped), "shipped-v1").GetType().Should().Be(shipped.GetType());
        destination.SetValue(shipped, Activator.CreateInstance(downstream.GetType("DownstreamNested.GeocodedAddress")!));
        ((Action)(() => serializer.ToBinary(shipped))).Should().Throw<SerializationException>()
            .WithMessage("*DownstreamNested.GeocodedAddress*UpstreamNested.Address*");
    }

    private SerializerV2 CreateSerializer(Assembly assembly, string typeName)
        => (SerializerV2)Activator.CreateInstance(assembly.GetType(typeName)!, (ExtendedActorSystem)Sys)!;

    /// <summary>
    /// Builds the serializer's assembly with the generator, then a second assembly that references it
    /// (and that never runs the generator), and loads both into one context so the second binds to the first.
    /// </summary>
    private static (Assembly Upstream, Assembly Downstream) LoadUpstreamAndDownstream(string upstreamSource, string downstreamSource)
    {
        var upstreamResult = GeneratorTestHarness.Run(upstreamSource);
        upstreamResult.CompileDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var upstreamImage = Emit(upstreamResult.OutputCompilation);

        var downstreamCompilation = CSharpCompilation.Create(
            "SubclassDispatchDownstream",
            new[] { CSharpSyntaxTree.ParseText(downstreamSource, GeneratorTestHarness.ParseOptions) },
            GeneratorTestHarness.BaseReferences.Add(MetadataReference.CreateFromImage(upstreamImage)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var downstreamImage = Emit(downstreamCompilation);

        var context = new AssemblyLoadContext("SubclassDispatch-" + Guid.NewGuid().ToString("N"), isCollectible: true);
        var upstream = context.LoadFromStream(new MemoryStream(upstreamImage));
        var downstream = context.LoadFromStream(new MemoryStream(downstreamImage));
        return (upstream, downstream);
    }

    private static byte[] Emit(Compilation compilation)
    {
        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        result.Success.Should().BeTrue(string.Join("; ", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return stream.ToArray();
    }
}
