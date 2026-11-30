#nullable enable
using System;
using System.Buffers;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Serialization.V2.Tests.Harness;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Akka.Serialization.V2.Tests;

public sealed class GeneratedUtf8ManifestSpec : IAsyncLifetime
{
    private ActorSystem _system = null!;
    private Utf8ProbeSerializer _serializer = null!;
    public ValueTask InitializeAsync()
    {
        _system = ActorSystem.Create("generated-utf8-manifest-spec");
        _serializer = new Utf8ProbeSerializer((ExtendedActorSystem)_system);
        return ValueTask.CompletedTask;
    }
    public async ValueTask DisposeAsync() => await _system.Terminate();

    [Theory(DisplayName = "Unicode manifests should dispatch when contiguous or split across segments")]
    [InlineData(null)]
    [InlineData(0)] // empty first segment
    [InlineData(1)] // split inside the first code point
    public void Unicode_manifests_should_dispatch(int? splitAt)
    {
        var input = new Utf8Unicode(42);
        var payload = new ReadOnlySequence<byte>(_serializer.ToBinary(input));
        var manifest = Encoding.UTF8.GetBytes("更新-✓");
        var sequence = new ReadOnlySequence<byte>(manifest);
        if (splitAt is { } split)
        {
            var first = new Segment(manifest.AsMemory(0, split));
            var last = first.Append(manifest.AsMemory(split));
            sequence = new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
        }

        _serializer.Deserialize(payload, sequence).Should().Be(input);
    }

    [Fact(DisplayName = "Malformed UTF8 should retain replacement fallback and unsafe UTF16 manifests must not alias another dispatch")]
    public void Malformed_and_unsafe_manifests_should_preserve_string_behavior()
    {
        var payload = new ReadOnlySequence<byte>(_serializer.ToBinary(new Utf8Unsafe(42)));
        _serializer.Deserialize(payload, "unsafe-\uD800").Should().Be(new Utf8Unsafe(42));
        var replacement = Encoding.UTF8.GetBytes("unsafe-").Concat(new byte[] { 0xff }).ToArray();
        _serializer.Deserialize(payload, new ReadOnlySequence<byte>(replacement)).Should().Be(new Utf8Replacement(42));
    }

    [Fact(DisplayName = "Unknown malformed manifests should report the replacement character")]
    public void Unknown_malformed_manifests_should_report_the_replacement_character()
    {
        var manifest = new ReadOnlySequence<byte>(new byte[] { 0xff });
        var payload = new ReadOnlySequence<byte>(_serializer.ToBinary(new Utf8Unicode(42)));
        Action deserialize = () => _serializer.Deserialize(payload, manifest);
        deserialize.Should().Throw<SerializationException>()
            .WithMessage("*Unknown generated serializer manifest [\uFFFD]*");
    }

    [Fact(DisplayName = "User declared and inherited borrowed manifest overloads should remain authoritative")]
    public void Handwritten_overrides_should_remain_authoritative()
    {
        var payload = ReadOnlySequence<byte>.Empty;
        var manifest = new ReadOnlySequence<byte>("custom"u8.ToArray());
        new Utf8CustomSerializer((ExtendedActorSystem)_system).Deserialize(payload, manifest).Should().Be(new Utf8Custom(7));
        new Utf8InheritedSerializer((ExtendedActorSystem)_system).Deserialize(payload, manifest).Should().Be(new Utf8Inherited(8));
    }

    private const string Source = """
        using Akka.Serialization.V2;
        namespace Sample;
        public interface IProtocol { }
        [AkkaSerializable(Manifest = "sample")]
        public sealed record Message([property: AkkaField(1)] int Value) : IProtocol;
        [AkkaSerializer<IProtocol>("sample", 987321)]
        public sealed partial class SampleSerializer : AkkaSerializer
        {
            public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            // CUSTOM
        }
        """;

    [Fact(DisplayName = "Replacement-encoding aliases should both retain base fallback")]
    public void Replacement_encoding_aliases_should_not_enter_byte_dispatch()
    {
        var source = Source + """
            [AkkaSerializable(Manifest = "unsafe-\uD800")]
            public sealed record Unsafe([property: AkkaField(1)] int Value) : IProtocol;
            [AkkaSerializable(Manifest = "unsafe-\uFFFD")]
            public sealed record Replaced([property: AkkaField(1)] int Value) : IProtocol;
            """;
        var result = GeneratorTestHarness.Run(source);
        result.AllDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var generated = result.GeneratedSources.Values.Single();
        var start = generated.IndexOf("public override object Deserialize(ReadOnlySequence<byte> bytes, ReadOnlySequence<byte> manifest)", StringComparison.Ordinal);
        start.Should().BeGreaterThan(0);
        var end = generated.IndexOf("public override int SizeHint", start, StringComparison.Ordinal);
        var utf8 = generated.Substring(start, end - start);
        utf8.Should().Contain("ReadMessage").And.NotContain("ReadUnsafe").And.NotContain("ReadReplaced");
    }

    [Fact(DisplayName = "The UTF8 capability should invalidate incrementally when a custom overload appears")]
    public void Custom_overload_should_invalidate_generated_dispatch_incrementally()
    {
        var custom = "public override object Deserialize(global::System.Buffers.ReadOnlySequence<byte> bytes, global::System.Buffers.ReadOnlySequence<byte> manifest) => new Message(9);";
        var result = GeneratorTestHarness.RunIncremental(Source, Source.Replace("// CUSTOM", custom));
        result.Before.AllDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        result.After.AllDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        result.Before.GeneratedSources.Values.Single().Should().Contain("ReadOnlySequence<byte> manifest)");
        result.After.GeneratedSources.Values.Single().Should().NotContain("ReadOnlySequence<byte> manifest)");
    }

    [Fact(DisplayName = "Nonsealed declarations should retain virtual fallback and generated code should retain CSharp11 compatibility")]
    public void Declaration_and_language_compatibility_should_be_preserved()
    {
        var result = GeneratorTestHarness.Run(new[] { new SourceFile("Source.cs", Source) },
            CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.CSharp11));
        result.AllDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var unsealed = GeneratorTestHarness.Run(Source.Replace("public sealed partial class", "public partial class"));
        unsealed.AllDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        unsealed.GeneratedSources.Values.Single().Should().NotContain("ReadOnlySequence<byte> manifest)");
    }

    [Fact(DisplayName = "Crowded length groups and overlong manifests should stay on bounded fallback")]
    public void Large_closed_sets_should_not_generate_linear_dispatch()
    {
        var source = Source.Replace("[AkkaSerializable(Manifest = \"sample\")]", "[AkkaSerializable(Manifest = \"" + new string('a', 129) + "\")]");
        source += string.Concat(Enumerable.Range(0, 40).Select(i =>
            $"\n[AkkaSerializable(Manifest = \"m{i:000}\")] public sealed record M{i}([property: AkkaField(1)] int Value) : IProtocol;"));
        var result = GeneratorTestHarness.Run(source);
        result.AllDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        result.GeneratedSources.Values.Single().Should().NotContain("ReadOnlySequence<byte> manifest)");
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory) => Memory = memory;
        public Segment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Segment(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }
}

public interface IUtf8Probe { }
[AkkaSerializable(Manifest = "更新-✓")]
public sealed record Utf8Unicode([property: AkkaField(1)] int Value) : IUtf8Probe;
[AkkaSerializable(Manifest = "unsafe-\uD800")]
public sealed record Utf8Unsafe([property: AkkaField(1)] int Value) : IUtf8Probe;
[AkkaSerializable(Manifest = "unsafe-\uFFFD")]
public sealed record Utf8Replacement([property: AkkaField(1)] int Value) : IUtf8Probe;
[AkkaSerializer<IUtf8Probe>("utf8-probe", 987322)]
public sealed partial class Utf8ProbeSerializer : AkkaSerializer
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}

public interface IUtf8Custom { }
[AkkaSerializable(Manifest = "custom")]
public sealed record Utf8Custom([property: AkkaField(1)] int Value) : IUtf8Custom;
[AkkaSerializer<IUtf8Custom>("utf8-custom", 987323)]
public sealed partial class Utf8CustomSerializer : AkkaSerializer
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
    public override object Deserialize(ReadOnlySequence<byte> bytes, ReadOnlySequence<byte> manifest) => new Utf8Custom(7);
}
public interface IUtf8Inherited { }
[AkkaSerializable(Manifest = "inherited")]
public sealed record Utf8Inherited([property: AkkaField(1)] int Value) : IUtf8Inherited;
public abstract class Utf8CustomBase : AkkaSerializer
{
    protected Utf8CustomBase(ExtendedActorSystem system) : base(system) { }
    public override object Deserialize(ReadOnlySequence<byte> bytes, ReadOnlySequence<byte> manifest) => new Utf8Inherited(8);
}
[AkkaSerializer<IUtf8Inherited>("utf8-inherited", 987324)]
public sealed partial class Utf8InheritedSerializer : Utf8CustomBase
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}
