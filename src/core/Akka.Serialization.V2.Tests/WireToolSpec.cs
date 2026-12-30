//-----------------------------------------------------------------------
// <copyright file="WireToolSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Serialization.Tools;
using Akka.Serialization.V2.Generators;
using Akka.Serialization.V2.Tests.Harness;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;
using WireTool = Akka.Serialization.Tools.Program;

namespace Akka.Serialization.V2.Tests;

public sealed class WireToolSpec : IDisposable
{
    private const string Source = """
        using Akka.Serialization.V2;
        namespace Metrics;

        public interface IMeasurement { }
        [AkkaSerializable(Manifest = "value")]
        public sealed record Measurement([property: AkkaField(1)] long Value) : IMeasurement;
        [AkkaSerializer<IMeasurement>("measurement", 130001)]
        public sealed partial class MeasurementSerializer : AkkaSerializer;

        public interface IReading { }
        [AkkaSerializable(Manifest = "reading")]
        public sealed record Reading([property: AkkaField(1)] string Name) : IReading;
        [AkkaSerializer<IReading>("readings", 130002)]
        public sealed partial class ReadingSerializer : AkkaSerializer;
        """;

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("akka wire ");
    private string Contracts => Path.Combine(_root.FullName, "WireContracts");
    private string Measurement => Path.Combine(Contracts, "Metrics.MeasurementSerializer.WireFormat.");
    private string Reading => Path.Combine(Contracts, "Metrics.ReadingSerializer.WireFormat.");

    private void Run(string command, string? selector = null, bool enabled = true, bool noWarn = false, string? against = null,
        string source = Source, bool warningsAsErrors = false, bool requireAll = false)
    {
        var options = GeneratorTestHarness.ParseOptions;
        var compilation = CSharpCompilation.Create("TestProject",
            [CSharpSyntaxTree.ParseText(source, options, "Source.cs")], GeneratorTestHarness.BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable,
                generalDiagnosticOption: warningsAsErrors ? ReportDiagnostic.Error : ReportDiagnostic.Default));
        if (noWarn)
        {
            var suppressions = new[] { "AKKASG060", "AKKASG061", "AKKASG062", "AKKASG063", "AKKASG064" }
                .ToDictionary(id => id, _ => ReportDiagnostic.Suppress);
            compilation = compilation.WithOptions(compilation.Options.WithSpecificDiagnosticOptions(suppressions));
        }

        var files = Directory.Exists(Contracts)
            ? Directory.GetFiles(Contracts, "*.txt").Select(p => new WireProject.Input(p, File.ReadAllText(p))).ToArray()
            : [];
        var driver = CSharpGeneratorDriver.Create([new AkkaSerializerGenerator().AsSourceGenerator()], parseOptions: options);
        var project = new WireProject(compilation, driver, files, enabled);
        var token = TestContext.Current.CancellationToken;
        var changes = WireTool.PrepareChanges(project, _root.FullName, command, selector, token, against, requireAll);
        BaselineChange.Apply(changes, files, false, token);
    }

    [Theory(DisplayName = "Should validate the combined compilation without depending on generator order")]
    [InlineData(true)]
    [InlineData(false)]
    public void Should_InspectTheSameContract_When_GeneratorsAreReordered(bool akkaFirst)
    {
        const string source = Source + "\npublic static partial class Helper { public static partial int Read(); }";
        var options = GeneratorTestHarness.ParseOptions;
        var compilation = CSharpCompilation.Create("TestProject",
            [CSharpSyntaxTree.ParseText(source, options, "Source.cs")], GeneratorTestHarness.BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var akka = new AkkaSerializerGenerator().AsSourceGenerator();
        var other = new OtherGenerator().AsSourceGenerator();
        ISourceGenerator[] generators = akkaFirst ? [akka, other] : [other, akka];
        var project = new WireProject(compilation, CSharpGeneratorDriver.Create(generators, parseOptions: options), []);

        // The partial method needs the other generator to compile. Its ordinary source
        // output cannot introduce a new message into the Akka generator's input.
        var diagnostics = project.Run([new WireProject.Input("Akka.WireFormat.Inspect", "130001")],
            TestContext.Current.CancellationToken);
        diagnostics.Single(d => d.Id == "AKKASG064").Properties["schema"].Should()
            .Be("serializer-id = 130001\nmessage value = Metrics.Measurement: map\nfield value 1 = Value: Int64 required\n");
    }

    private sealed class OtherGenerator : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context) =>
            context.RegisterSourceOutput(context.CompilationProvider, static (output, _) =>
                output.AddSource("Helper.g.cs", """
                    using Akka.Serialization.V2;
                    namespace Metrics;
                    public static partial class Helper { public static partial int Read() => 42; }
                    [AkkaSerializable(Manifest = "peer")]
                    public sealed record Peer([property: AkkaField(1)] long Value) : IMeasurement;
                    """));
    }

    [Fact(DisplayName = "Should require one selected serializer when several serializers are present")]
    public void Should_RequireSelector_When_InitializingMultipleSerializers()
    {
        Assert.Throws<ArgumentException>(() => Run("init")).Message.Should().Contain("--serializer");
        Assert.Throws<InvalidOperationException>(() => Run("init", "130003")).Message.Should().Contain("130003");
        Directory.Exists(Contracts).Should().BeFalse();

        Run("init", "130001");
        Directory.GetFiles(Contracts).Should().HaveCount(2);
        Run("check");
        Assert.Throws<InvalidOperationException>(() => Run("check", "130002")).Message.Should().Contain("untracked");
    }

    [Fact(DisplayName = "Should require every generated serializer to be tracked when checking all contracts")]
    public void Should_RejectUntrackedSerializers_When_CheckingAllContracts()
    {
        Run("init", "130001");
        Run("check");
        Assert.Throws<InvalidOperationException>(() => Run("check", requireAll: true))
            .Message.Should().Contain("Metrics.ReadingSerializer").And.Contain("init --serializer 130002");
        Run("init", "130002");
        Run("check", requireAll: true);
    }

    [Fact(DisplayName = "Should review only selected pending changes when another serializer is also stale")]
    public void Should_KeepUnrelatedChangesPending_When_UsingASelector()
    {
        Run("init", "130001");
        Run("init", "130002");
        File.WriteAllText(Measurement + "Unshipped.txt", "# Keep this comment\r\n");
        File.AppendAllText(Reading + "Unshipped.txt", "message removed = Metrics.Removed: map\n");
        var original = File.ReadAllText(Reading + "Unshipped.txt");

        Assert.Throws<InvalidOperationException>(() => Run("promote", "130001")).Message.Should().Contain("AKKASG062");
        File.ReadAllText(Measurement + "Shipped.txt").Should().BeEmpty();
        Run("update", "130001");
        Run("check", "130001");
        Run("promote", "130001");

        File.ReadAllText(Measurement + "Shipped.txt").Should().Contain("field value 1 = Value: Int64 required");
        File.ReadAllText(Measurement + "Unshipped.txt").Should().Be("# Keep this comment\n");
        File.ReadAllText(Reading + "Unshipped.txt").Should().Be(original);
        File.ReadAllText(Reading + "Shipped.txt").Should().BeEmpty();
        Assert.Throws<InvalidOperationException>(() => Run("check")).Message.Should().Contain("AKKASG062");
    }

    [Fact(DisplayName = "Should guard shipped contracts even when the project suppresses diagnostic IDs")]
    public void Should_RejectSuppressedDrift_When_ProjectSetsNoWarn()
    {
        Run("init", "130001", noWarn: true);
        Run("promote", "130001", noWarn: true);
        var shipped = Measurement + "Shipped.txt";
        File.WriteAllText(shipped, File.ReadAllText(shipped).Replace("Int64 required", "Int32 required"));

        Assert.Throws<InvalidOperationException>(() => Run("check", noWarn: true)).Message.Should().Contain("AKKASG061");
        Assert.Throws<InvalidOperationException>(() => Run("update", noWarn: true)).Message.Should().Contain("AKKASG061");
        File.ReadAllText(Measurement + "Unshipped.txt").Should().BeEmpty();
    }

    [Fact(DisplayName = "Should compare releases by ID across CLR renames and reject required keys inserted directly into Shipped")]
    public void Should_ValidateRequiredFields_When_CheckingAgainstARelease()
    {
        Run("init", "130001");
        Run("promote");
        var released = _root.CreateSubdirectory("Released").FullName;
        var before = Path.Combine(released, "Old.Namespace.Serializer.WireFormat.Shipped.txt");
        File.Copy(Measurement + "Shipped.txt", before);
        Run("check", against: released);

        File.WriteAllText(before, "serializer-id = 130001\nmessage value = Metrics.Measurement: map\n");
        Assert.Throws<InvalidOperationException>(() => Run("check", against: released))
            .Message.Should().Contain("AKKASG061").And.Contain("added required");
    }

    [Fact(DisplayName = "Should reject an empty reference, an omitted serializer or a released contract moved back to Unshipped")]
    public void Should_RequireAllReleasedSerializers_When_CheckingAgainstARelease()
    {
        Run("init", "130001");
        var released = _root.CreateSubdirectory("Released").FullName;
        Assert.Throws<InvalidOperationException>(() => Run("check", against: released))
            .Message.Should().Contain("No released wire contracts");
        var before = Path.Combine(released, "Metrics.MeasurementSerializer.WireFormat.Shipped.txt");
        File.Copy(Measurement + "Unshipped.txt", before);
        Assert.Throws<InvalidOperationException>(() => Run("check", against: released))
            .Message.Should().Contain("no longer tracked as shipped");
        Run("promote");
        Assert.Throws<ArgumentException>(() => Run("check", against: Contracts))
            .Message.Should().Contain("separate copy");
        File.WriteAllText(before, "serializer-id = 130002\n");
        Assert.Throws<InvalidOperationException>(() => Run("check", against: released))
            .Message.Should().Contain("130002").And.Contain("no longer tracked as shipped");
    }

    [Fact(DisplayName = "Should reject a comparison against an alias of the working directory")]
    public void Should_RejectSelfComparison_When_ReleasePathIsAnAlias()
    {
        Run("init", "130001");
        Run("promote");
        var alias = Path.Combine(_root.FullName, "WIRECONTRACTS");
        if (!Directory.Exists(alias))
            Directory.CreateSymbolicLink(alias, Contracts);
        Assert.Throws<ArgumentException>(() => Run("check", against: alias))
            .Message.Should().Contain("separate copy");
    }

    [Fact(DisplayName = "Should share Roslyn line handling when promoting a commented contract")]
    public void Should_PreserveCommentsAndRows_When_BaselinesUseCarriageReturns()
    {
        Run("init", "130001");
        var pending = Measurement + "Unshipped.txt";
        var original = File.ReadAllText(pending);
        File.WriteAllText(pending, "# New contract\r" + original.Replace('\n', '\r'));
        Run("promote");
        File.ReadAllText(Measurement + "Shipped.txt").Should().Be(original);
        File.ReadAllText(pending).Should().Be("# New contract\n");
    }

    [Fact(DisplayName = "Should reject an init without MSBuild wiring and detect omitted baseline files")]
    public void Should_RejectMissingWiring_When_BaselinesWouldBeIgnored()
    {
        Run("describe", "130001", enabled: false);
        Assert.Throws<InvalidOperationException>(() => Run("init", "130001", enabled: false))
            .Message.Should().Contain("Akka.Serialization.V2.targets");
        Directory.Exists(Contracts).Should().BeFalse();
        Run("init", "130001");
        Assert.Throws<InvalidOperationException>(() => WireProject.CheckAdditionalFiles(_root.FullName, []))
            .Message.Should().Contain("AdditionalFiles");
    }

    [Fact(DisplayName = "Should preserve the old files when a conflict interrupts an update")]
    public void Should_RejectStaleInputs_When_ShippedChangedDuringInspection()
    {
        var shipped = new WireProject.Input(Path.Combine(_root.FullName, "Shipped.txt"), "original");
        var pending = new WireProject.Input(Path.Combine(_root.FullName, "Unshipped.txt"), "pending");
        File.WriteAllText(shipped.Path, "external change");
        File.WriteAllText(pending.Path, pending.Content);

        var change = new BaselineChange(pending, new WireProject.Input(pending.Path, "new"));
        Assert.Throws<IOException>(() => BaselineChange.Apply([change], [shipped, pending], false, TestContext.Current.CancellationToken));
        File.ReadAllText(shipped.Path).Should().Be("external change");
        File.ReadAllText(pending.Path).Should().Be(pending.Content);
        _root.GetFiles().Should().HaveCount(2);
    }

    [Fact(DisplayName = "Should restore the original file if a later rename conflicts")]
    public void Should_RollBack_When_ChangesCollide()
    {
        var original = new WireProject.Input(Path.Combine(_root.FullName, "Unshipped.txt"), "old");
        File.WriteAllText(original.Path, original.Content);
        var change = new BaselineChange(original, new WireProject.Input(original.Path, "first"));
        var conflict = new BaselineChange(original, new WireProject.Input(original.Path, "second"));
        Assert.Throws<IOException>(() => BaselineChange.Apply([change, conflict], [original], false, TestContext.Current.CancellationToken));
        File.ReadAllText(original.Path).Should().Be(original.Content);
        _root.GetFiles().Should().ContainSingle();
    }

    [Fact(DisplayName = "Should cover every declared framework unless one is requested")]
    public void Should_SelectFrameworks_When_MultiTargeting()
    {
        WireProject.SelectFrameworks("net10.0", "", null).Should().Equal("net10.0");
        WireProject.SelectFrameworks("", "net8.0; net10.0;", null).Should().Equal("net8.0", "net10.0");
        WireProject.SelectFrameworks("", "net8.0;net10.0", "NET8.0").Should().Equal("net8.0");
        Assert.Throws<ArgumentException>(() => WireProject.SelectFrameworks("", "net8.0;net10.0", "net9.0"))
            .Message.Should().Contain("net8.0, net10.0");
    }

    [Fact(DisplayName = "Should never accept a rename of a shipped entry on its own")]
    public void Should_RequireReview_When_ShippedEntriesAreRenamedOrSwapped()
    {
        const string source = """
            using Akka.Serialization.V2;
            namespace Metrics;
            public enum Unit { Meter, Mile }
            public interface IMeasurement { }
            [AkkaSerializable(Manifest = "value")]
            public sealed record Measurement([property: AkkaField(1)] long From, [property: AkkaField(2)] long To,
                [property: AkkaField(3)] (long Low, long High) Range, [property: AkkaField(4)] Unit Unit) : IMeasurement;
            [AkkaSerializer<IMeasurement>("measurement", 130001)]
            public sealed partial class MeasurementSerializer : AkkaSerializer;
            """;
        Run("init", source: source);
        Run("promote", source: source);
        Run("check", source: source);
        var shipped = Measurement + "Shipped.txt";
        var original = File.ReadAllText(shipped);
        original.Should().Contain("field value 3 = Range: Tuple<Int64,Int64>(Low,High) required").And.Contain("enum Metrics.Unit Mile = 1");
        var released = _root.CreateSubdirectory("Released").FullName;
        File.Copy(shipped, Path.Combine(released, Path.GetFileName(shipped)));

        var renamed = source.Replace("long From", "long Start").Replace("long Low", "long Least").Replace("Mile", "Yard");
        foreach (var command in new[] { "check", "update", "promote" })
        {
            Assert.Throws<InvalidOperationException>(() => Run(command, source: renamed)).Message.Should()
                .Contain("'field value 1 = Start: Int64 required'").And.Contain("(Least,High)").And.Contain("'enum Metrics.Unit Yard = 1'");
            File.ReadAllText(shipped).Should().Be(original);
        }

        // The developer confirms the rename in Shipped. The comparison with the release still reports it.
        File.WriteAllText(shipped, original.Replace("From:", "Start:").Replace("(Low", "(Least").Replace("Mile", "Yard"));
        Run("check", source: renamed);
        Assert.Throws<InvalidOperationException>(() => Run("check", source: renamed, against: released))
            .Message.Should().Contain("If you only renamed it").And.Contain("reviewer");

        // Editing Shipped to match a swap gets past the build, but not past the release.
        File.WriteAllText(shipped, original.Replace("From:", "X:").Replace("To:", "From:").Replace("X:", "To:"));
        var swapped = source.Replace("AkkaField(1)", "AkkaField(9)").Replace("AkkaField(2)", "AkkaField(1)").Replace("AkkaField(9)", "AkkaField(2)");
        Run("check", source: swapped);
        Assert.Throws<InvalidOperationException>(() => Run("check", source: swapped, against: released))
            .Message.Should().Contain("'From' is now 'field value 2', so existing data would be read into the wrong place");
    }

    [Theory(DisplayName = "Should fail against the release when a released row moves back to Unshipped, with or without a rename")]
    [InlineData(false)]
    [InlineData(true)]
    public void Should_FailAgainstRelease_When_ReleasedRowMovesToUnshipped(bool rename)
    {
        var source = rename ? WireSharedRecordSpec.Shop.Replace("Money", "Cash") : WireSharedRecordSpec.Shop;
        var shipped = rename ? WireSharedRecordSpec.Contract.Replace("Shop.Money", "Shop.Cash") : WireSharedRecordSpec.Contract;
        const string row = "field Shop.Address 3 = Floor: Int32 default(0)";
        var prefix = Path.Combine(Contracts, "Shop.OrderSerializer.WireFormat.");
        Directory.CreateDirectory(Contracts);
        File.WriteAllText(prefix + "Shipped.txt", shipped.Replace(row + "\n", ""));
        File.WriteAllText(prefix + "Unshipped.txt", row + "\n");
        var released = _root.CreateSubdirectory("Released").FullName;
        File.WriteAllText(Path.Combine(released, "Shop.OrderSerializer.WireFormat.Shipped.txt"), WireSharedRecordSpec.Contract);

        // The build cannot tell that the row was released, so only the release catches it.
        Run("check", source: source);
        Assert.Throws<InvalidOperationException>(() => Run("check", source: source, against: released))
            .Message.Should().Contain("missing from Shipped").And.Contain(row);
    }

    [Fact(DisplayName = "Should keep CI green for a renamed nested type, and refresh its name in Shipped on update")]
    public void Should_AcceptRenameAgainstRelease_When_NestedTypeIsRenamed()
    {
        var renamed = WireSharedRecordSpec.Shop.Replace("Money", "Cash");
        var refreshed = WireSharedRecordSpec.Contract.Replace("Shop.Money", "Shop.Cash");
        var prefix = Path.Combine(Contracts, "Shop.OrderSerializer.WireFormat.");
        Directory.CreateDirectory(Contracts);
        File.WriteAllText(prefix + "Shipped.txt", WireSharedRecordSpec.Contract);
        File.WriteAllText(prefix + "Unshipped.txt", "");
        var released = _root.CreateSubdirectory("Released").FullName;
        File.WriteAllText(Path.Combine(released, "Shop.OrderSerializer.WireFormat.Shipped.txt"), WireSharedRecordSpec.Contract);

        // Shipped still has the old name: the build and the release check both pass.
        Run("check", source: renamed, against: released);
        Run("update", source: renamed);
        File.ReadAllText(prefix + "Shipped.txt").Should().Be(refreshed);
        File.ReadAllText(prefix + "Unshipped.txt").Should().BeEmpty();
        Run("check", source: renamed, against: released);

        // Promote also writes the new name, even with nothing pending.
        File.WriteAllText(prefix + "Shipped.txt", WireSharedRecordSpec.Contract);
        Run("promote", source: renamed);
        File.ReadAllText(prefix + "Shipped.txt").Should().Contain("type Shop.Cash = Map").And.NotContain("Shop.Money");

        // A real change that comes with the rename still fails, even when Shipped has it.
        var changed = renamed.Replace("long Amount", "int Amount");
        File.WriteAllText(prefix + "Shipped.txt", refreshed.Replace("Amount: Int64", "Amount: Int32"));
        Run("check", source: changed);
        Assert.Throws<InvalidOperationException>(() => Run("check", source: changed, against: released))
            .Message.Should().Contain("AKKASG061").And.Contain("'field Shop.Cash 1'");
    }

    private const string RenameSource = """
        #nullable enable
        using System.Collections.Generic;
        using Akka.Serialization.V2;
        namespace Events;

        public interface IProtocol;
        [AkkaSerializable]
        public sealed record Item([property: AkkaField(2)] int Value);
        [AkkaSerializable(Manifest = "batch")]
        public sealed record Batch([property: AkkaField(1)] Item Items) : IProtocol;
        [AkkaSerializer<IProtocol>("events", 130007)]
        public sealed partial class EventSerializer : AkkaSerializer;
        """;

    private void AssertBreakingRename(string original, string changed)
    {
        Run("init", source: original);
        Run("promote", source: original);
        Assert.Throws<InvalidOperationException>(() => Run("update", source: changed))
            .Message.Should().Contain("AKKASG061").And.Contain("field batch 2");

        // Even if Shipped is replaced along with the code, the release copy must catch the change.
        var released = Path.Combine(_root.FullName, "Released");
        Directory.Move(Contracts, released);
        Run("init", source: changed);
        Run("promote", source: changed);
        Assert.Throws<InvalidOperationException>(() => Run("check", source: changed, against: released))
            .Message.Should().Contain("AKKASG061").And.Contain("field batch 2");
    }

    [Fact(DisplayName = "A string default may contain type and enum tokens even during a rename")]
    public void Should_PreserveDefault_When_DefaultLooksLikeAReference()
    {
        const string literal = "Type<example> Enum<Events.Item> <Events.Item>";
        var source = RenameSource.Replace(" Items)", $" Items, [property: AkkaField(2)] string Text = \"{literal}\")");
        Run("init", source: source);
        Run("promote", source: source);
        var renamed = source.Replace("record Item(", "record Product(").Replace("Item Items", "Product Items");
        Run("update", source: renamed);
        Run("check", source: renamed);
        File.ReadAllText(Directory.GetFiles(Contracts, "*.Shipped.txt").Single()).Should().Contain(literal);
    }

    [Fact(DisplayName = "A rename cannot change a shipped string default")]
    public void Should_RejectNewDefault_When_NestedTypeIsRenamed()
    {
        var original = RenameSource.Replace(" Items)", " Items, [property: AkkaField(2)] string Text = \"<Events.Item>\")");
        var changed = original.Replace("record Item(", "record Product(").Replace("Item Items", "Product Items")
            .Replace("Events.Item", "Events.Product");
        AssertBreakingRename(original, changed);
    }

    [Fact(DisplayName = "An enum rename cannot change the element type of another field")]
    public void Should_RejectNewElementType_When_EnumMatchesScalarName()
    {
        var original = RenameSource.Replace("namespace Events;", "public enum String { A }")
            .Replace("Item Items)", "String Items, [property: AkkaField(2)] List<string> Tags)");
        var changed = original.Replace("String", "Int32").Replace("List<string>", "List<int>");
        AssertBreakingRename(original, changed);
    }

    [Fact(DisplayName = "An enum reference is replaced once when its new name contains its old name")]
    public void Should_ReplaceOnce_When_OldEnumIsAGenericArgument()
    {
        var original = RenameSource.Replace("namespace Events;", """
            namespace Events;
            public enum Status { A }
            public static class Codes<T> { public enum Kind { A } }
            """).Replace("Item Items", "Status Items");
        Run("init", source: original);
        Run("promote", source: original);
        var changed = original.Replace("Status Items", "Codes<Status>.Kind Items");
        Run("update", source: changed);
        Run("check", source: changed);
        File.ReadAllText(Directory.GetFiles(Contracts, "*.Shipped.txt").Single()).Should()
            .Contain("Items: Enum<Events.Codes`1+Kind<Events.Status>> required");
    }

    [Fact(DisplayName = "A nested type rename must preserve the identity check on a closed formatter")]
    public void Should_RejectNewFormatter_When_GenericArgumentIsRenamed()
    {
        const string definitions = """
            using MessagePack;
            using SerializerFoundation;
            namespace Events;
            public sealed record Token(int Value);
            public sealed class Codec<T> : IAkkaMessagePackFormatter<Token>
            {
                public void Write(ref BufferWriterWriteBuffer writer, Token value) => writer.WriteInt32(value.Value);
                public Token Read(ref MessagePackReader reader) => new(reader.ReadInt32());
                public int SizeOf(Token value) => Akka.Serialization.SerializerV2.UnknownSize;
            }
            """;
        var original = RenameSource.Replace("namespace Events;", definitions)
            .Replace("Item Items)", "Item Items, [property: AkkaField(2)] Token Last)")
            .Replace("[AkkaSerializer<IProtocol>", "[AkkaSerializerFormatter<Token, Codec<Item>>] [AkkaSerializer<IProtocol>");
        var changed = original.Replace("record Item(", "record Product(").Replace("Item Items", "Product Items")
            .Replace("Codec<Item>", "Codec<Product>");
        AssertBreakingRename(original, changed);
    }

    [Fact(DisplayName = "Update reports a version mismatch when an older generator omits pending rows")]
    public void Should_RejectUpdate_When_GeneratorOnlyReportsSchema()
    {
        var compilation = CSharpCompilation.Create("Legacy", references: GeneratorTestHarness.BaseReferences,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var driver = CSharpGeneratorDriver.Create(new LegacySnapshotGenerator().AsSourceGenerator());
        var project = new WireProject(compilation, driver,
            [new WireProject.Input(Measurement + "Shipped.txt", ""), new WireProject.Input(Measurement + "Unshipped.txt", "")]);
        Assert.Throws<InvalidOperationException>(() => WireTool.PrepareChanges(project, _root.FullName,
            "update", null, TestContext.Current.CancellationToken)).Message.Should().Contain("matching versions");
    }

    private sealed class LegacySnapshotGenerator : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context) =>
            context.RegisterSourceOutput(context.CompilationProvider, static (output, _) =>
            {
                var descriptor = new DiagnosticDescriptor("AKKASG064", "Snapshot", "Snapshot",
                    "Akka.Serialization.V2", DiagnosticSeverity.Hidden, isEnabledByDefault: true);
                var properties = ImmutableDictionary<string, string?>.Empty.Add("serializer", "Metrics.MeasurementSerializer")
                    .Add("id", "130001").Add("schema", "serializer-id = 130001\n");
                output.ReportDiagnostic(Diagnostic.Create(descriptor, Location.None, properties));
            });
    }

    [Fact(DisplayName = "Should leave warnings to the build when a project treats them as errors")]
    public void Should_IgnoreEscalatedWarnings_When_InspectingAProject()
    {
        const string source = Source + """

            public static class Caller { [System.Obsolete] public static void Old() { } public static void New() => Old(); }
            """;
        Run("describe", source: source, warningsAsErrors: true);
        Assert.Throws<InvalidOperationException>(() => Run("describe", source: source + "class Broken : Missing { }"))
            .Message.Should().Contain("CS0246");
    }

    [Theory(DisplayName = "Should reject invalid arguments before starting MSBuild")]
    [InlineData("check --dry-run")]
    [InlineData("check --all --serializer 130001")]
    [InlineData("check --all --all")]
    [InlineData("update --all")]
    [InlineData("check --against")]
    [InlineData("check --against Released --serializer 130001")]
    [InlineData("update --against Released")]
    [InlineData("update --serializer 0")]
    [InlineData("update --serializer 10 --serializer 11")]
    [InlineData("init --framework")]
    [InlineData("promote --configuration Release;Other=x")]
    public async Task Should_RejectInvalidArguments_When_Parsing(string arguments)
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            WireTool.ExecuteAsync(arguments.Split(' '), TestContext.Current.CancellationToken));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
