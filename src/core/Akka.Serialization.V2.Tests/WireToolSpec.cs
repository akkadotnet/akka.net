//-----------------------------------------------------------------------
// <copyright file="WireToolSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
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

    private int Run(string command, string? selector = null, bool enabled = true, bool noWarn = false, string? against = null)
    {
        var options = GeneratorTestHarness.ParseOptions;
        var compilation = CSharpCompilation.Create("TestProject",
            [CSharpSyntaxTree.ParseText(Source, options, "Source.cs")], GeneratorTestHarness.BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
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
        return WireTool.Apply(project, _root.FullName, command, selector, false, TestContext.Current.CancellationToken, against);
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
        Run("check").Should().Be(0);
        Assert.Throws<InvalidOperationException>(() => Run("check", "130002")).Message.Should().Contain("untracked");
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
        Run("check", against: released).Should().Be(0);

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
        Assert.Throws<IOException>(() => BaselineChange.Apply([change], [shipped, pending], false, CancellationToken.None));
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
        Assert.Throws<IOException>(() => BaselineChange.Apply([change, conflict], [original], false, CancellationToken.None));
        File.ReadAllText(original.Path).Should().Be(original.Content);
        _root.GetFiles().Should().ContainSingle();
    }

    [Fact(DisplayName = "Should require a declared framework when a project targets multiple frameworks")]
    public void Should_RejectImplicitOrUnknownFramework_When_MultiTargeting()
    {
        WireProject.SelectFramework("net10.0", "", null).Should().Be("net10.0");
        WireProject.SelectFramework("", "net10.0;", null).Should().Be("net10.0");
        WireProject.SelectFramework("", "net8.0;net10.0", "NET8.0").Should().Be("net8.0");
        Assert.Throws<ArgumentException>(() => WireProject.SelectFramework("", "net8.0;net10.0", null))
            .Message.Should().Contain("--framework").And.Contain("net8.0, net10.0");
        Assert.Throws<ArgumentException>(() => WireProject.SelectFramework("net10.0", "", "net8.0"));
    }

    [Theory(DisplayName = "Should reject invalid arguments before starting MSBuild")]
    [InlineData("check --dry-run")]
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
