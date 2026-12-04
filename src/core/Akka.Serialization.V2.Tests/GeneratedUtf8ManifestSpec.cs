//-----------------------------------------------------------------------
// <copyright file="GeneratedUtf8ManifestSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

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

    [Fact(DisplayName = "A first segment that equals a declared manifest should not dispatch when more follows")]
    public void Declared_manifest_in_the_first_segment_should_not_dispatch()
    {
        var first = new Segment(Encoding.UTF8.GetBytes("更新-✓"));
        var last = first.Append(Encoding.UTF8.GetBytes("2"));
        var manifest = new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
        var payload = new ReadOnlySequence<byte>(_serializer.ToBinary(new Utf8Unicode(42)));

        Action deserialize = () => _serializer.Deserialize(payload, manifest);
        deserialize.Should().Throw<SerializationException>()
            .WithMessage("*Unknown generated serializer manifest [更新-✓2]*");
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
        result.Before.GeneratedSources.Values.Single().Should().Contain("ReadOnlySequence<byte> manifest)")
            .And.Contain("DeserializeMessagePack").And.Contain("WritesInlinePayload");
        result.After.GeneratedSources.Values.Single().Should().NotContain("ReadOnlySequence<byte> manifest)")
            .And.NotContain("DeserializeMessagePack").And.NotContain("WritesInlinePayload");
    }

    [Fact(DisplayName = "Nonsealed declarations should retain virtual fallback and generated code should retain CSharp11 compatibility")]
    public void Declaration_and_language_compatibility_should_be_preserved()
    {
        var result = GeneratorTestHarness.Run(new[] { new SourceFile("Source.cs", Source) },
            CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.CSharp11));
        result.AllDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var unsealed = GeneratorTestHarness.Run(Source.Replace("public sealed partial class", "public partial class"));
        unsealed.AllDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        unsealed.GeneratedSources.Values.Single().Should().NotContain("ReadOnlySequence<byte> manifest)")
            .And.NotContain("DeserializeMessagePack").And.NotContain("WritesInlinePayload");
    }

    [Fact(DisplayName = "A malformed UTF16 manifest without a valid twin should dispatch like the string overload")]
    public void Malformed_utf16_manifest_without_a_twin_should_keep_string_dispatch()
    {
        var serializer = Load(Source + """
            [AkkaSerializable(Manifest = "lone-\uD800")]
            public sealed record Lone([property: AkkaField(1)] int Value) : IProtocol;
            """);
        var payload = Payload(serializer, "Lone");

        // The string overload knows the literal, but no UTF-8 bytes decode to it: its own replacement encoding
        // decodes to a manifest that nobody declared.
        serializer.Deserialize(payload, "lone-\uD800").GetType().Name.Should().Be("Lone");
        var replaced = Encoding.UTF8.GetBytes("lone-\uD800");
        Outcome(serializer, payload, replaced).Should().Contain("Unknown generated serializer manifest [lone-\uFFFD]");
        ShouldMatchStringOverload(serializer, payload, replaced);
        ShouldMatchStringOverload(serializer, payload, Encoding.UTF8.GetBytes("lone-").Concat(new byte[] { 0xed, 0xa0, 0x80 }).ToArray());
        ShouldMatchStringOverload(serializer, payload, Encoding.UTF8.GetBytes("lone-").Concat(new byte[] { 0xff }).ToArray());
    }

    [Fact(DisplayName = "Crowded length groups should dispatch like the string overload")]
    public void Crowded_length_groups_should_dispatch_like_the_string_overload()
    {
        // No single byte position separates m000 to m039, and the two-byte character puts bytes above 127 in the switch.
        var manifests = Enumerable.Range(0, 40).Select(i => $"m{i:000}").Append("mé0").ToArray();
        var serializer = Load(Source + string.Concat(manifests.Select((manifest, i) =>
            $"\n[AkkaSerializable(Manifest = \"{manifest}\")] public sealed record M{i}([property: AkkaField(1)] int Value) : IProtocol;")));
        var payload = Payload(serializer, "M0");

        for (var i = 0; i < manifests.Length; i++)
            Outcome(serializer, payload, Encoding.UTF8.GetBytes(manifests[i])).Should().StartWith($"M{i} ");

        // Every one-byte change to a declared manifest: other declared manifests, unknown ones and malformed UTF-8.
        foreach (var manifest in new[] { "m017", "mé0" })
        {
            var original = Encoding.UTF8.GetBytes(manifest);
            for (var position = 0; position < original.Length; position++)
            {
                for (var value = 0; value <= byte.MaxValue; value++)
                {
                    var changed = (byte[])original.Clone();
                    changed[position] = (byte)value;
                    ShouldMatchStringOverload(serializer, payload, changed);
                }
            }
        }
    }

    [Fact(DisplayName = "Overlong manifests should keep string dispatch")]
    public void Overlong_manifests_should_keep_string_dispatch()
    {
        var source = Source.Replace("[AkkaSerializable(Manifest = \"sample\")]", "[AkkaSerializable(Manifest = \"" + new string('a', 129) + "\")]");
        var result = GeneratorTestHarness.Run(source);
        result.AllDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        result.GeneratedSources.Values.Single().Should().NotContain("ReadOnlySequence<byte> manifest)");
    }

    [Theory(DisplayName = "Closed sets too large for one method should keep string dispatch")]
    [InlineData(128, true)]
    [InlineData(129, false)]
    public void Large_closed_sets_should_keep_string_dispatch(int messages, bool expected)
    {
        // Source already declares one message.
        var result = GeneratorTestHarness.Run(Source + string.Concat(Enumerable.Range(1, messages - 1).Select(i =>
            $"\n[AkkaSerializable(Manifest = \"m{i}\")] public sealed record M{i}([property: AkkaField(1)] int Value) : IProtocol;")));
        result.AllDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        result.GeneratedSources.Values.Single().Contains("ReadOnlySequence<byte> manifest)", StringComparison.Ordinal).Should().Be(expected);
        // Inline envelope writing is on only together with the read hook.
        result.GeneratedSources.Values.Single().Contains("WritesInlinePayload", StringComparison.Ordinal).Should().Be(expected);
        result.GeneratedSources.Values.Single().Contains("DeserializeMessagePack", StringComparison.Ordinal).Should().Be(expected);
    }

    /// <summary>Generates, compiles and instantiates the sample serializer, failing if it has no byte overload of its own.</summary>
    private SerializerV2 Load(string source)
    {
        var result = GeneratorTestHarness.Run(source);
        result.AllDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        result.GeneratedSources.Values.Single().Should().Contain("ReadOnlySequence<byte> manifest)");
        var type = GeneratorTestHarness.EmitAndLoad(result).GetType("Sample.SampleSerializer", throwOnError: true)!;
        return (SerializerV2)Activator.CreateInstance(type, _system)!;
    }

    private static ReadOnlySequence<byte> Payload(SerializerV2 serializer, string message)
    {
        var type = serializer.GetType().Assembly.GetType("Sample." + message, throwOnError: true)!;
        return new ReadOnlySequence<byte>(serializer.ToBinary(Activator.CreateInstance(type, 42)!));
    }

    private static void ShouldMatchStringOverload(SerializerV2 serializer, ReadOnlySequence<byte> payload, byte[] manifest)
    {
        Outcome(serializer, payload, manifest).Should().Be(Outcome(() => serializer.Deserialize(payload, Encoding.UTF8.GetString(manifest))));
    }

    private static string Outcome(SerializerV2 serializer, ReadOnlySequence<byte> payload, byte[] manifest)
    {
        return Outcome(() => serializer.Deserialize(payload, new ReadOnlySequence<byte>(manifest)));
    }

    private static string Outcome(Func<object> deserialize)
    {
        try
        {
            return deserialize().ToString()!;
        }
        catch (SerializationException e)
        {
            return e.Message;
        }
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
