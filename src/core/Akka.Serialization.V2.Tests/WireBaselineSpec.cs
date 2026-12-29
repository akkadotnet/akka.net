//-----------------------------------------------------------------------
// <copyright file="WireBaselineSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Threading;
using Akka.Serialization.Tools;
using Akka.Serialization.V2.Generators;
using Akka.Serialization.V2.Tests.Harness;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Akka.Serialization.V2.Tests;

public sealed class WireBaselineSpec
{
    private const string ShippedFile = "Telemetry.ReadingSerializer.WireFormat.Shipped.txt";
    private const string UnshippedFile = "Telemetry.ReadingSerializer.WireFormat.Unshipped.txt";
    private const string Shipped = """
        serializer-id = 130001
        message reading = Telemetry.Reading: map
        field reading 1 = Value: Int32 required
        """;

    private static string Source(string fields, int serializerId = 130001, string manifest = "reading",
        string extraMessages = "") => $$"""
        #nullable enable
        using Akka.Serialization.V2;

        namespace Telemetry;

        public interface IProtocol { }

        [AkkaSerializable(Manifest = "{{manifest}}")]
        public sealed record Reading({{fields}}) : IProtocol;

        {{extraMessages}}

        [AkkaSerializer<IProtocol>("readings", {{serializerId}})]
        public sealed partial class ReadingSerializer : AkkaSerializer;
        """;

    [Fact(DisplayName = "Should generate a draft serializer when it has no wire baseline files")]
    public void Should_GenerateDraft_When_BaselinesAreAbsent()
    {
        var result = GeneratorTestHarness.RunWithAdditionalTexts(
            Source("[property: AkkaField(4)] long Number"), new TextFile("Notes.txt", "ignored"));

        result.GeneratorDiagnostics.Should().BeEmpty();
        result.CompileDiagnostics.Should().NotContain(d => d.Severity == DiagnosticSeverity.Error);
        result.GeneratedSources.Keys.Should().Contain(name => name.EndsWith("ReadingSerializer.AkkaSerialization.g.cs"));
    }

    [Fact(DisplayName = "Should let a second serializer evolve independently while the first one is tracked")]
    public void Should_TrackOnlyEnrolledSerializer_When_DraftIsInSameCompilation()
    {
        var result = Run(Source("[property: AkkaField(1)] int Value", extraMessages: """
            public interface IDraft { }

            [AkkaSerializable(Manifest = "sample")]
            public sealed record Sample([property: AkkaField(1)] int[] Samples) : IDraft;

            [AkkaSerializer<IDraft>("draft", 130002)]
            public sealed partial class DraftSerializer : AkkaSerializer;
            """));

        result.GeneratorDiagnostics.Should().BeEmpty();
        result.CompileDiagnostics.Should().NotContain(d => d.Severity == DiagnosticSeverity.Error);
        result.GeneratedSources.Keys.Should().Contain(name => name.EndsWith("DraftSerializer.AkkaSerialization.g.cs"));
    }

    [Fact(DisplayName = "Should allow changes to a new serializer while all of its entries are unshipped")]
    public void Should_AllowDraftEdits_When_OnlyUnshippedEntriesExist()
    {
        var result = Run(Source("[property: AkkaField(4)] long Number", serializerId: 130002, manifest: "sample"),
            shipped: "# No released version yet",
            unshipped: """
                serializer-id = 130002
                message sample = Telemetry.Reading: map
                field sample 4 = Number: Int64 required
                """);

        result.GeneratorDiagnostics.Should().BeEmpty();
        result.CompileDiagnostics.Should().NotContain(d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact(DisplayName = "Should allow optional additions when the shipped field contract is preserved")]
    public void Should_AllowExtensions_When_ShippedEntriesArePreserved()
    {
        var result = Run(Source("""
            [property: AkkaField(1)] int Value,
            [property: AkkaField(2)] string? Note,
            [property: AkkaField(3)] int Scale = 1
            """, extraMessages: """
            [AkkaSerializable(Manifest = "reset")]
            public sealed record Reset([property: AkkaField(1)] int Reason) : IProtocol;
            """), unshipped: """
            field reading 2 = Note: String nullable optional
            field reading 3 = Scale: Int32 default(1)
            message reset = Telemetry.Reset: map
            field reset 1 = Reason: Int32 required
            """);

        result.GeneratorDiagnostics.Should().BeEmpty();
        result.CompileDiagnostics.Should().NotContain(d => d.Severity == DiagnosticSeverity.Error);
    }

    [Theory(DisplayName = "Should fail when a shipped wire entry changes or disappears")]
    [InlineData("[property: AkkaField(1)] long Value", 130001, "reading", "changed shipped entry 'field reading 1'", "Source.cs")]
    [InlineData("[property: AkkaField(1)] int? Value", 130001, "reading", "changed shipped entry 'field reading 1'", "Source.cs")]
    [InlineData("[property: AkkaField(1)] int Value = 1", 130001, "reading", "changed shipped entry 'field reading 1'", "Source.cs")]
    [InlineData("[property: AkkaField(2)] int Value", 130001, "reading", "removed shipped entry 'field reading 1'", ShippedFile)]
    [InlineData("[property: AkkaField(1)] int Value", 130002, "reading", "changed shipped entry 'serializer-id'", "Source.cs")]
    [InlineData("[property: AkkaField(1)] int Value", 130001, "changed", "removed shipped entry 'message reading'", ShippedFile)]
    public void Should_ReportError_When_ShippedEntryChanges(string fields, int serializerId, string manifest,
        string message, string path)
    {
        var result = Run(Source(fields, serializerId, manifest));

        var diagnostic = result.GeneratorDiagnostics.Should().ContainSingle(d =>
            d.Id == "AKKASG061" && d.GetMessage(null).Contains(message)).Subject;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.Location.GetLineSpan().Path.Should().Be(path);
    }

    [Fact(DisplayName = "Should accept a rename once its shipped rows carry the new names")]
    public void Should_AcceptRename_When_ShippedNamesAreEdited()
    {
        var source = Source("[property: AkkaField(1)] int Total").Replace("record Reading(", "record Observation(");

        var errors = Run(source).GeneratorDiagnostics;
        errors.Should().HaveCount(2).And.OnlyContain(d => d.Id == "AKKASG061");
        errors.Should().ContainSingle(d => d.GetMessage(null).Contains(
            $"If you only renamed it, write 'message reading = Telemetry.Observation: map' in its place in {ShippedFile}"));
        errors.Should().ContainSingle(d => d.GetMessage(null).Contains(
            $"If you only renamed it, write 'field reading 1 = Total: Int32 required' in its place in {ShippedFile}"));

        Run(source, shipped: """
            serializer-id = 130001
            message reading = Telemetry.Observation: map
            field reading 1 = Total: Int32 required
            """).GeneratorDiagnostics.Should().BeEmpty();
    }

    [Fact(DisplayName = "Should reject swapped field numbers even when both fields have the same type")]
    public void Should_RejectSwap_When_FieldsHaveTheSameShape()
    {
        var result = Run(Source("[property: AkkaField(2)] long From, [property: AkkaField(1)] long To"), shipped: """
            serializer-id = 130001
            message reading = Telemetry.Reading: map
            field reading 1 = From: Int64 required
            field reading 2 = To: Int64 required
            """);

        result.GeneratorDiagnostics.Should().HaveCount(2).And.OnlyContain(d => d.Id == "AKKASG061");
        result.GeneratorDiagnostics.Should().ContainSingle(d => d.GetMessage(null).Contains("'From' is now 'field reading 2'"));
        result.GeneratorDiagnostics.Should().ContainSingle(d => d.GetMessage(null).Contains("'To' is now 'field reading 1'"));
    }

    [Fact(DisplayName = "Should reject swapped manifests even when both messages have the same shape")]
    public void Should_RejectSwap_When_MessagesHaveTheSameShape()
    {
        var result = Run(Source("[property: AkkaField(1)] int Value", manifest: "reset", extraMessages: """
            [AkkaSerializable(Manifest = "reading")]
            public sealed record Reset([property: AkkaField(1)] int Value) : IProtocol;
            """), shipped: Shipped + """

            message reset = Telemetry.Reset: map
            field reset 1 = Value: Int32 required
            """);

        result.GeneratorDiagnostics.Should().HaveCount(2).And.OnlyContain(d => d.Id == "AKKASG061");
        result.GeneratorDiagnostics.Should().ContainSingle(d => d.GetMessage(null).Contains("'Telemetry.Reading' is now 'message reset'"));
        result.GeneratorDiagnostics.Should().ContainSingle(d => d.GetMessage(null).Contains("'Telemetry.Reset' is now 'message reading'"));
    }

    [Fact(DisplayName = "Should return the same text in numeric field order for either declaration order")]
    public void Should_DescribeWithoutInstances_When_ToolInspectsSerializer()
    {
        const string first = "[property: AkkaField(2)] long Count";
        const string second = "[property: AkkaField(10)] string? Note";
        foreach (var fields in new[] { $"{first}, {second}", $"{second}, {first}" })
        {
            var result = GeneratorTestHarness.RunWithAdditionalTexts(Source(fields),
                new TextFile("Akka.WireFormat.Inspect", "130001"));
            var diagnostic = result.GeneratorDiagnostics.Should().ContainSingle().Which;
            diagnostic.Id.Should().Be("AKKASG064");
            diagnostic.Properties["serializer"].Should().Be("Telemetry.ReadingSerializer");
            diagnostic.Properties["schema"].Should().Be("serializer-id = 130001\nmessage reading = Telemetry.Reading: map\n" +
                "field reading 2 = Count: Int64 required\nfield reading 10 = Note: String nullable optional\n");
        }
    }

    [Fact(DisplayName = "Should still reject a breaking change during tool inspection")]
    public void Should_KeepShippedGuard_When_ToolInspectsSerializer()
    {
        var result = GeneratorTestHarness.RunWithAdditionalTexts(Source("[property: AkkaField(1)] long Value"),
            new TextFile(ShippedFile, Shipped), new TextFile(UnshippedFile, ""),
            new TextFile("Akka.WireFormat.Inspect", "tracked"));
        result.GeneratorDiagnostics.Should().Contain(d => d.Id == "AKKASG061");
        result.GeneratorDiagnostics.Should().Contain(d => d.Id == "AKKASG064");
    }

    [Fact(DisplayName = "Should preserve the missing-key default after an extension ships")]
    public void Should_RejectNewDefault_When_PreviousDefaultHasShipped()
    {
        var result = Run(Source("[property: AkkaField(1)] int Value, [property: AkkaField(2)] int Scale = 2"),
            shipped: Shipped + "\nfield reading 2 = Scale: Int32 default(1)");

        var diagnostic = result.GeneratorDiagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("AKKASG061");
        diagnostic.GetMessage().Should().Contain("from 'Scale: Int32 default(1)' to 'Scale: Int32 default(2)'");
    }

    [Fact(DisplayName = "Should reject a required addition even when it is recorded as unshipped")]
    public void Should_RejectRequiredAddition_When_MessageHasShipped()
    {
        var result = Run(Source("[property: AkkaField(1)] int Value, [property: AkkaField(2)] long Offset"),
            unshipped: "field reading 2 = Offset: Int64 required");

        result.GeneratorDiagnostics.Should().ContainSingle(d =>
            d.Id == "AKKASG061" && d.GetMessage(null).Contains("added required 'field reading 2'"));
    }

    [Fact(DisplayName = "Should report the expected and stale unshipped entries when a draft field changes")]
    public void Should_ReportUnshippedDrift_When_DraftFieldChanges()
    {
        var result = Run(Source("[property: AkkaField(1)] int Value, [property: AkkaField(3)] long? Offset"),
            unshipped: "field reading 2 = Offset: Int64 nullable optional");

        result.GeneratorDiagnostics.Should().ContainSingle(d =>
            d.Id == "AKKASG062" && d.GetMessage(null).EndsWith(
                $"Run 'dotnet akka-wire update', or put this line in {UnshippedFile}: field reading 3 = Offset: Int64 nullable optional"));
        result.GeneratorDiagnostics.Should().ContainSingle(d =>
            d.Id == "AKKASG062" && d.GetMessage(null).Contains("no longer has 'field reading 2'"));

        var retyped = Run(Source("[property: AkkaField(1)] int Value, [property: AkkaField(2)] int? Offset"),
            unshipped: "field reading 2 = Offset: Int64 nullable optional").GeneratorDiagnostics.Should().ContainSingle().Which;
        retyped.GetMessage(null).Should().EndWith("replace this line with: field reading 2 = Offset: Int32 nullable optional");
        retyped.Location.GetLineSpan().Path.Should().Be(UnshippedFile);
    }

    [Fact(DisplayName = "Should refresh diagnostics when only the unshipped file changes")]
    public void Should_AcceptExtension_When_OnlyUnshippedFileIsUpdated()
    {
        var draft = new TextFile(UnshippedFile, "");
        var before = GeneratorTestHarness.RunWithAdditionalTexts(
            Source("[property: AkkaField(1)] int Value, [property: AkkaField(2)] int? Scale"),
            new TextFile(ShippedFile, Shipped), draft);
        before.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG062");

        var after = before.Driver
            .ReplaceAdditionalText(draft, new TextFile(UnshippedFile, "field reading 2 = Scale: Int32 nullable optional"))
            .RunGenerators(before.InputCompilation)
            .GetRunResult();

        after.Diagnostics.Should().BeEmpty();
        after.GeneratedTrees[0].ToString().Should().Be(before.RunResult.GeneratedTrees[0].ToString());
    }

    [Fact(DisplayName = "Should detect new required keys inherited from a base record")]
    public void Should_RejectRequiredAddition_When_FieldIsInherited()
    {
        const string source = """
            using Akka.Serialization.V2;
            namespace Telemetry;
            public interface IProtocol { }
            public abstract record ReadingBase
            {
                [AkkaField(2)] public int Offset { get; init; }
            }
            [AkkaSerializable(Manifest = "reading")]
            public sealed record Reading([property: AkkaField(1)] int Value) : ReadingBase, IProtocol;
            [AkkaSerializer<IProtocol>("readings", 130001)]
            public sealed partial class ReadingSerializer : AkkaSerializer;
            """;

        var result = Run(source);
        result.GeneratorDiagnostics.Should().ContainSingle(d =>
            d.Id == "AKKASG061" && d.GetMessage(null).Contains("added required 'field reading 2'"));
    }

    [Fact(DisplayName = "Should fail when both baselines outlive their serializer")]
    public void Should_RejectOrphanedPair_When_SerializerWasRemoved()
    {
        var result = Run("namespace Telemetry; public class NoSerializers { }");
        var error = result.GeneratorDiagnostics.Should().ContainSingle().Which;
        error.Id.Should().Be("AKKASG060");
        error.GetMessage().Should().Contain("Telemetry.ReadingSerializer");
    }

    [Fact(DisplayName = "Should prevent moving a released serializer ID to Unshipped")]
    public void Should_RejectIncompleteRelease_When_ShippedSerializerIdMissing()
    {
        var result = Run(Source("[property: AkkaField(1)] int Value"),
            "message reading = Telemetry.Reading: map\nfield reading 1 = Value: Int32 required", "serializer-id = 130001");
        result.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG060");
    }

    [Fact(DisplayName = "Should encode manifest separators and whitespace without ambiguous baseline keys")]
    public void Should_EscapeManifest_When_DescribingContract()
    {
        var result = GeneratorTestHarness.RunWithAdditionalTexts(
            Source("[property: AkkaField(1)] int Value", manifest: "a = b/%"),
            new TextFile("Akka.WireFormat.Inspect", "*"));
        var snapshot = result.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG064").Which;
        snapshot.Properties["schema"].Should().Contain("field a%20%3D%20b%2F%25 1 = Value: Int32 required");
    }

    [Fact(DisplayName = "Should fail when one wire baseline is missing")]
    public void Should_ReportConfigurationError_When_BaselinePairIsIncomplete()
    {
        var result = GeneratorTestHarness.RunWithAdditionalTexts(Source("[property: AkkaField(1)] int Value"),
            new TextFile(ShippedFile, Shipped));

        result.GeneratorDiagnostics.Should().ContainSingle(d =>
            d.Id == "AKKASG060" && d.GetMessage(null).Contains($"exactly one '{ShippedFile}' and one '{UnshippedFile}'"));
    }

    [Theory(DisplayName = "Should point at the offending baseline line when an entry is malformed or duplicated")]
    [InlineData("missing separator")]
    [InlineData("message reading = Telemetry.Reading: map")]
    public void Should_ReportInvalidLine_When_BaselineIsMalformed(string invalidEntry)
    {
        var result = Run(Source("[property: AkkaField(1)] int Value"), shipped: Shipped + "\n" + invalidEntry);

        var diagnostic = result.GeneratorDiagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("AKKASG060");
        diagnostic.Location.GetLineSpan().Path.Should().Be(ShippedFile);
        diagnostic.Location.GetLineSpan().StartLinePosition.Line.Should().Be(3);
    }

    [Fact(DisplayName = "Should reject a shipped key duplicated in the unshipped file")]
    public void Should_ReportConfigurationError_When_EntriesOverlap()
    {
        var result = Run(Source("[property: AkkaField(1)] int Value"), unshipped: "field reading 1 = Value: Int32 required");

        result.GeneratorDiagnostics.Should().ContainSingle(d =>
            d.Id == "AKKASG060" && d.Location.GetLineSpan().Path == UnshippedFile);
    }

    [Fact(DisplayName = "Should update only pending fields and refuse to approve shipped changes")]
    public void Should_ProtectShipped_When_ToolUpdatesPendingFields()
    {
        var root = Directory.CreateTempSubdirectory("akka-wire-");
        var folder = Path.Combine(root.FullName, "WireContracts");
        var shipped = Path.Combine(folder, ShippedFile);
        var pending = Path.Combine(folder, UnshippedFile);
        const string original = "[property: AkkaField(1)] int Value";
        const string extension = original + ", [property: AkkaField(2)] string? TraceId";

        void Execute(string command, string fields, bool preview = false)
        {
            var compilation = (CSharpCompilation)GeneratorTestHarness.Run(Source(fields)).InputCompilation;
            var options = (CSharpParseOptions)compilation.SyntaxTrees.First().Options;
            var files = new[] { shipped, pending }.Where(File.Exists)
                .Select(path => new WireProject.Input(path, File.ReadAllText(path))).ToArray();
            var driver = CSharpGeneratorDriver.Create([new AkkaSerializerGenerator().AsSourceGenerator()], parseOptions: options);
            var project = new WireProject(compilation, driver, files);
            var token = TestContext.Current.CancellationToken;
            var changes = Akka.Serialization.Tools.Program.PrepareChanges(project, root.FullName, command, null, token);
            BaselineChange.Apply(changes, files, preview, token);
        }

        try
        {
            Execute("init", original, preview: true);
            Directory.Exists(folder).Should().BeFalse();
            Execute("init", original);
            File.ReadAllText(shipped).Should().BeEmpty();
            Execute("promote", original);
            var released = File.ReadAllBytes(shipped);
            released.Should().NotBeEmpty();
            File.ReadAllText(pending).Should().BeEmpty();

            var stale = Assert.Throws<InvalidOperationException>(() => Execute("check", extension));
            stale.Message.Should().Contain("AKKASG062");
            Execute("update", extension, preview: true);
            File.ReadAllText(pending).Should().BeEmpty();
            Execute("update", extension);
            Execute("check", extension);
            var expected = "field reading 2 = TraceId: String nullable optional\n"u8.ToArray();
            File.ReadAllBytes(pending).Should().Equal(expected);
            var failure = Assert.Throws<InvalidOperationException>(() =>
                Execute("update", "[property: AkkaField(1)] long Value"));
            failure.Message.Should().Contain("AKKASG061");
            File.ReadAllBytes(pending).Should().Equal(expected);
            File.ReadAllBytes(shipped).Should().Equal(released);

            Execute("update", original);
            File.ReadAllText(pending).Should().BeEmpty();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static Harness.GeneratorRunResult Run(string source, string shipped = Shipped, string unshipped = "") =>
        GeneratorTestHarness.RunWithAdditionalTexts(source, new TextFile(ShippedFile, shipped), new TextFile(UnshippedFile, unshipped));

    private sealed class TextFile(string path, string text) : AdditionalText
    {
        public override string Path => path;
        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(text);
    }
}
