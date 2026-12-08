//-----------------------------------------------------------------------
// <copyright file="CrossAssemblyGoldenOutputSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Akka.Serialization.V2.Tests.Harness;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Akka.Serialization.V2.Tests;

/// <summary>
/// Golden-output gate for Decision 16 (schemas from referenced-assembly metadata,
/// openspec/changes/messagepack-sourcegen-validation/design.md): a nested field type, a union
/// member type, and a generic definition closed locally, each declared in a referenced assembly
/// instead of the serializer's own compilation. <see cref="CrossAssemblyBaselineSpec"/> already
/// proves these cases compile clean and emit the expected helper names; this spec proves the FULL
/// generated text is what Decision 16 promises: byte-identical to what the same declarations would
/// produce locally, except for the namespace, and pinned against a checked-in baseline so any future
/// drift in emission is caught here too.
/// </summary>
public sealed class CrossAssemblyGoldenOutputSpec
{
    private const string RegenEnvVar = "AKKA_GOLDEN_REGEN";
    private const string HintName = "CrossAssemblyGoldenSerializer.AkkaSerialization.g.cs";

    // Assembly A: a nested field type (Money), an interface whose two [AkkaSerializable]
    // implementors (Cancelled, Placed) make up a union, and a generic definition (Wrapper<T>) --
    // Decision 16's three referenced-assembly uses. The generator never runs over this compilation; A only supplies types (see
    // GeneratorTestHarness.CompileToReference).
    private const string AssemblySourceTemplate = """
        #nullable enable
        using Akka.Serialization.V2;

        namespace CrossAssemblyGolden.{0};

        [AkkaSerializable]
        public sealed record Money([property: AkkaField(1)] long Cents);

        public interface IOrderEvent
        {{
        }}

        // Declared in metadata-name order on purpose: a discovered union lists local members in
        // declaration order and referenced-assembly members sorted by metadata name, so this keeps
        // the local and cross-assembly runs comparable byte for byte.
        [AkkaSerializable(Manifest = "cancelled-v1")]
        public sealed record Cancelled([property: AkkaField(1)] string OrderId) : IOrderEvent;

        [AkkaSerializable(Manifest = "placed-v1")]
        public sealed record Placed([property: AkkaField(1)] string OrderId) : IOrderEvent;

        [AkkaSerializable]
        public sealed record Wrapper<T>([property: AkkaField(1)] string Id, [property: AkkaField(2)] T Payload);
        """;

    // Assembly B: one serializer that adopts all three referenced-assembly shapes -- Pay nests
    // Money, OrderNotice carries a union field over IOrderEvent, and Wrapper<int> is registered as
    // a closed generic construction (Decision 13's own existing mechanism, unaffected by Decision
    // 16, included here so the golden file also pins that this case keeps working alongside the two
    // new ones). {0} is the namespace the referenced types live in -- CrossAssemblyGolden.AssemblyA
    // for the real cross-assembly run, CrossAssemblyGolden.Local for the same-compilation comparison
    // run -- so the two runs are identical source text apart from that one token.
    private const string SerializerSourceTemplate = """
        #nullable enable
        using Akka.Actor;
        using Akka.Serialization.V2;
        using CrossAssemblyGolden.{0};

        namespace CrossAssemblyGolden.AssemblyB;

        public interface IComms
        {{
        }}

        [AkkaSerializable(Manifest = "pay-v1")]
        public sealed record Pay([property: AkkaField(1)] Money Amount) : IComms;

        [AkkaSerializable(Manifest = "order-notice-v1")]
        public sealed record OrderNotice([property: AkkaField(1)] IOrderEvent Event) : IComms;

        [AkkaSerializable(Manifest = "holder-v1")]
        public sealed record Holder([property: AkkaField(1)] Wrapper<int> Count) : IComms;

        [AkkaSerializer<IComms>("cross-assembly-golden", 190001)]
        [AkkaSerializerIncludes<Wrapper<int>>(Manifest = "wrapper-int-v1")]
        public sealed partial class CrossAssemblyGoldenSerializer : AkkaSerializer
        {{
            public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
        }}
        """;

    [Fact(DisplayName = "Cross-assembly golden: a nested field, a union member, and a closed generic from a referenced assembly emit output byte-identical to a checked-in baseline")]
    public void Should_EmitByteIdenticalOutput_When_TypesComeFromReferencedAssembly()
    {
        var assemblyA = GeneratorTestHarness.CompileToReference(
            string.Format(AssemblySourceTemplate, "AssemblyA"), "CrossAssemblyGoldenAssemblyA");
        var sourceB = string.Format(SerializerSourceTemplate, "AssemblyA");

        var result = GeneratorTestHarness.Run(sourceB, assemblyA);
        result.CompileDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty(
            "the cross-assembly golden corpus is designed to compile cleanly");
        result.GeneratorDiagnostics.Should().BeEmpty("the cross-assembly golden corpus is designed to be diagnostics-clean");

        result.GeneratedSources.ContainsKey(HintName).Should().BeTrue($"the generator should have emitted [{HintName}]");
        var actual = result.GeneratedSources[HintName];

        var goldenDirectory = GetGoldenDirectory();
        var verifiedPath = Path.Combine(goldenDirectory, HintName + ".verified.txt");

        if (Environment.GetEnvironmentVariable(RegenEnvVar) == "1")
        {
            Directory.CreateDirectory(goldenDirectory);
            File.WriteAllText(verifiedPath, actual);
            return;
        }

        if (!File.Exists(verifiedPath))
        {
            throw new InvalidOperationException($"Missing baseline [{verifiedPath}]. Run once with {RegenEnvVar}=1 to capture it, then review and check it in.");
        }

        var expected = File.ReadAllText(verifiedPath);
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
        {
            var receivedPath = Path.Combine(goldenDirectory, HintName + ".received.txt");
            File.WriteAllText(receivedPath, actual);
            Assert.Fail($"Generated output for [{HintName}] differs from baseline. Actual output written to [{receivedPath}] for diffing against [{verifiedPath}].");
        }
    }

    [Fact(DisplayName = "Cross-assembly golden: metadata-derived and local declarations should generate identical helpers")]
    public void Should_MatchLocalDeclarationOutput()
    {
        var assemblyA = GeneratorTestHarness.CompileToReference(
            string.Format(AssemblySourceTemplate, "AssemblyA"), "CrossAssemblyGoldenAssemblyA2");
        var crossAssemblySource = string.Format(SerializerSourceTemplate, "AssemblyA");
        var crossAssemblyResult = GeneratorTestHarness.Run(crossAssemblySource, assemblyA);
        crossAssemblyResult.GeneratorDiagnostics.Should().BeEmpty();

        var localTypesSource = string.Format(AssemblySourceTemplate, "AssemblyA");
        var localSerializerSource = string.Format(SerializerSourceTemplate, "AssemblyA");
        var localResult = GeneratorTestHarness.Run(new[]
        {
            new SourceFile("Types.cs", localTypesSource),
            new SourceFile("Serializer.cs", localSerializerSource)
        });
        localResult.GeneratorDiagnostics.Should().BeEmpty();

        crossAssemblyResult.GeneratedSources.ContainsKey(HintName).Should().BeTrue($"the generator should have emitted [{HintName}]");
        localResult.GeneratedSources.ContainsKey(HintName).Should().BeTrue($"the generator should have emitted [{HintName}]");

        crossAssemblyResult.GeneratedSources[HintName].Should().Be(localResult.GeneratedSources[HintName],
            "a metadata-derived schema must generate byte-identical code to the same declaration made locally");
    }

    [Fact(DisplayName = "Should generate identical output when members are fields or properties")]
    public void Should_MatchPropertyOutput_When_MembersAreFields()
    {
        static string Declare(bool fields)
        {
            string Member(int index, string type, string name, bool settable)
                => fields ? $"[AkkaField({index})] {(settable ? "public" : "public readonly")} {type} {name};"
                    : $"[AkkaField({index})] public {type} {name} {(settable ? "{ get; set; }" : "{ get; }")}";

            return $$"""
                #nullable enable
                using Akka.Serialization.V2;
                namespace TwinShapes;
                public interface IProtocol { }
                [AkkaSerializable] public sealed class Inner { public Inner(string v) { V = v; } {{Member(1, "string", "V", false)}} }
                [AkkaSerializable] public readonly struct Pt { public Pt(int x) { X = x; } {{Member(1, "int", "X", false)}} }
                [AkkaSerializable] public sealed class Wrapper<T> { public Wrapper(T value) { Value = value; } {{Member(1, "T", "Value", false)}} }
                [AkkaSerializable(Manifest = "twin-v1")]
                public sealed class Twin : IProtocol
                {
                    public Twin(string name, int? count, Inner inner, Pt pt, object? state, Wrapper<int> wrapped, string? note)
                    { Name = name; Count = count; Inner = inner; Pt = pt; State = state; Wrapped = wrapped; Note = note; }
                    {{Member(1, "string", "Name", false)}}
                    {{Member(2, "int?", "Count", false)}}
                    {{Member(3, "Inner", "Inner", false)}}
                    {{Member(4, "Pt", "Pt", false)}}
                    {{Member(5, "object?", "State", false)}}
                    {{Member(6, "Wrapper<int>", "Wrapped", false)}}
                    {{Member(7, "string?", "Note", false)}}
                    {{Member(8, "long", "Mutable", true)}}
                    {{(fields ? "[AkkaField(9)] internal string Tag = \"\";" : "[AkkaField(9)] internal string Tag { get; set; } = \"\";")}}
                }
                [AkkaSerializer<IProtocol>("twin", 190002)]
                [AkkaSerializerIncludes<Wrapper<int>>(Manifest = "wrapper-int-v1")]
                public sealed partial class TwinSerializer : AkkaSerializer
                { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }
                """;
        }

        var fieldResult = GeneratorTestHarness.Run(Declare(fields: true));
        var propertyResult = GeneratorTestHarness.Run(Declare(fields: false));

        foreach (var result in new[] { fieldResult, propertyResult })
        {
            // Only the warning that another assembly could not read the internal Tag member.
            result.GeneratorDiagnostics.Select(d => d.Id).Should().Equal("AKKASG058");
            result.CompileDiagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning && d.Id != "CS1701")
                .Select(d => d.ToString()).Should().BeEmpty();
        }

        fieldResult.GeneratedSources["TwinSerializer.AkkaSerialization.g.cs"].Should().Be(
            propertyResult.GeneratedSources["TwinSerializer.AkkaSerialization.g.cs"]);
    }

    private static string GetGoldenDirectory([CallerFilePath] string sourceFilePath = "")
    {
        return Path.Combine(Path.GetDirectoryName(sourceFilePath)!, "GoldenOutput");
    }
}
