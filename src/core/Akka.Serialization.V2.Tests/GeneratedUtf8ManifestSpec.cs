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

    [Theory(DisplayName = "Known ASCII and Unicode borrowed manifests should use generated dispatch without changing payload bytes")]
    [InlineData("ascii-v1")]
    [InlineData("更新-✓")]
    public void Known_manifests_should_round_trip_with_identical_wire_bytes(string manifest)
    {
        object input = manifest == "ascii-v1" ? new Utf8Ascii(42) : new Utf8Unicode(42);
        var bytes = _serializer.ToBinary(input);
        Convert.ToHexString(bytes).Should().Be("81012A");
        var payload = new ReadOnlySequence<byte>(bytes);
        var borrowed = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(manifest));
        _serializer.Deserialize(payload, borrowed).Should().Be(input);
        _serializer.Deserialize(payload, manifest).Should().Be(input);
        typeof(Utf8ProbeSerializer).GetMethod("Deserialize", new[] { typeof(ReadOnlySequence<byte>), typeof(ReadOnlySequence<byte>) })!
            .DeclaringType.Should().Be(typeof(Utf8ProbeSerializer));
    }

    [Theory(DisplayName = "Segmented manifests should retain the base UTF8 decoding path including split code points")]
    [InlineData(false)]
    [InlineData(true)]
    public void Segmented_manifests_should_preserve_decoding(bool emptyFirst)
    {
        var bytes = _serializer.ToBinary(new Utf8Unicode(42));
        var manifest = Encoding.UTF8.GetBytes("更新-✓");
        var split = emptyFirst ? 0 : 1;
        var first = new Segment(manifest.AsMemory(0, split));
        var last = first.Append(manifest.AsMemory(split));
        var sequence = new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
        _serializer.Deserialize(new ReadOnlySequence<byte>(bytes), sequence).Should().Be(new Utf8Unicode(42));
    }

    [Fact(DisplayName = "Malformed UTF8 should retain replacement fallback and unsafe UTF16 manifests must not alias another dispatch")]
    public void Malformed_and_unsafe_manifests_should_preserve_string_behavior()
    {
        var payload = new ReadOnlySequence<byte>(_serializer.ToBinary(new Utf8Unsafe(42)));
        _serializer.Deserialize(payload, "unsafe-\uD800").Should().Be(new Utf8Unsafe(42));
        var replacement = Encoding.UTF8.GetBytes("unsafe-").Concat(new byte[] { 0xff }).ToArray();
        _serializer.Deserialize(payload, new ReadOnlySequence<byte>(replacement)).Should().Be(new Utf8Replacement(42));
        var encodedUnsafe = Encoding.UTF8.GetBytes("unsafe-\uD800");
        _serializer.Deserialize(payload, new ReadOnlySequence<byte>(encodedUnsafe)).Should()
            .Be(_serializer.Deserialize(payload, Encoding.UTF8.GetString(encodedUnsafe)));
    }

    [Theory(DisplayName = "Unknown borrowed manifests should preserve the existing exception and decoded manifest text")]
    [InlineData(false)]
    [InlineData(true)]
    public void Unknown_manifests_should_preserve_errors(bool malformed)
    {
        var manifest = malformed ? new byte[] { 0xff } : Encoding.UTF8.GetBytes("unknown");
        var payload = new ReadOnlySequence<byte>(_serializer.ToBinary(new Utf8Ascii(42)));
        var expected = Assert.Throws<SerializationException>(() => _serializer.Deserialize(payload, Encoding.UTF8.GetString(manifest)));
        var actual = Assert.Throws<SerializationException>(() => _serializer.Deserialize(payload, new ReadOnlySequence<byte>(manifest)));
        actual.Message.Should().Be(expected.Message);
    }

    [Fact(DisplayName = "User declared and inherited borrowed manifest overloads should remain authoritative")]
    public void Handwritten_overrides_should_remain_authoritative()
    {
        var payload = new ReadOnlySequence<byte>(_serializer.ToBinary(new Utf8Ascii(42)));
        var manifest = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes("custom"));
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
[AkkaSerializable(Manifest = "ascii-v1")]
public sealed record Utf8Ascii([property: AkkaField(1)] int Value) : IUtf8Probe;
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
