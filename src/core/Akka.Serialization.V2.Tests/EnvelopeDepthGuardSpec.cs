//-----------------------------------------------------------------------
// <copyright file="EnvelopeDepthGuardSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Linq;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Configuration;
using Akka.TestKit;
using FluentAssertions;
using MessagePack;
using Xunit;

namespace Akka.Serialization.V2.Tests;

/// <summary>
/// Guards the object-typed envelope field's nesting-depth limit. Envelope payloads legitimately
/// nest a level or two, but a message type that declares itself (directly or transitively) as its own
/// envelope payload recurses without bound. Before the guard that recursion overflowed the thread stack
/// and killed the process (an uncatchable .NET failure); the guard turns it into an ordinary catchable
/// <see cref="SerializationException"/> on the write, size, and read paths alike. Reuses the
/// <see cref="AttributeInnerEnvelope"/> test type from the sibling generated-serializer spec, whose
/// <c>object Payload</c> field can hold another envelope.
/// </summary>
public sealed class EnvelopeDepthGuardSpec : AkkaSpec
{
    // Comfortably past the internal limit (100) so the test never straddles the exact boundary.
    private const int OverLimitDepth = 250;
    private const int GeneratedTestSerializerId = 120101;
    private const string InnerEnvelopeManifest = "attribute-inner-envelope-v1";

    // Register the source-generated serializer the way a real application would: via the classic HOCON
    // akka.actor.serializers / serialization-bindings blocks (mirrors ClassicRemotingSpec in this project
    // and Akka.Tests' CustomSerializerSpec), binding the IGeneratedTestProtocol marker interface -- which
    // AttributeInnerEnvelope and RequiredMessage both implement -- to the GeneratedTestSerializer. The
    // generated serializer exposes a fixed Identifier (120101) and an (ExtendedActorSystem) constructor,
    // so HOCON reflection-based registration resolves it exactly like the setup-based registration did.
    private static readonly Config SerializerConfig = ConfigurationFactory.ParseString(@"
        akka.actor {
            serializers {
                generated-test = ""Akka.Serialization.V2.Tests.GeneratedTestSerializer, Akka.Serialization.V2.Tests""
                hand-written = ""Akka.Serialization.V2.Tests.HandWrittenAkkaSerializer, Akka.Serialization.V2.Tests""
            }
            serialization-bindings {
                ""Akka.Serialization.V2.Tests.IGeneratedTestProtocol, Akka.Serialization.V2.Tests"" = generated-test
                ""Akka.Serialization.V2.Tests.HandWrittenPayload, Akka.Serialization.V2.Tests"" = hand-written
            }
        }");

    public EnvelopeDepthGuardSpec(ITestOutputHelper output)
        : base(SerializerConfig, output)
    {
    }

    private static AttributeInnerEnvelope BuildChain(int depth)
    {
        // Terminal is a plain leaf (no envelope field); each wrapper nests the previous via its payload.
        object payload = new RequiredMessage("leaf", 1);
        for (var i = 0; i < depth; i++)
            payload = new AttributeInnerEnvelope($"lvl-{i}", payload);
        return (AttributeInnerEnvelope)payload;
    }

    [Fact(DisplayName = "A shallow envelope chain still round-trips (the guard does not disturb normal nesting)")]
    public void Shallow_envelope_chain_round_trips()
    {
        var shallow = BuildChain(5);

        var bytes = Sys.Serialization.Serialize(shallow);
        var recovered = Sys.Serialization.Deserialize(bytes, GeneratedTestSerializerId, InnerEnvelopeManifest);

        recovered.Should().Be(shallow);
    }

    [Fact(DisplayName = "Serializing a self-nesting envelope past the depth limit throws instead of overflowing the stack")]
    public void Deep_envelope_chain_throws_on_write()
    {
        var deep = BuildChain(OverLimitDepth);

        // The point of the guard: this returns (throws) rather than crashing the process with an
        // uncatchable StackOverflowException. A test that merely completes proves the process survived.
        Action serialize = () => Sys.Serialization.Serialize(deep);

        serialize.Should().Throw<SerializationException>().WithMessage("*maximum depth*");
    }

    [Fact(DisplayName = "SizeHint on a self-nesting envelope past the depth limit throws instead of overflowing the stack")]
    public void Deep_envelope_chain_throws_on_size()
    {
        var deep = BuildChain(OverLimitDepth);
        var serializer = Sys.Serialization.FindSerializerFor(deep)
            .Should().BeAssignableTo<SerializerV2>().Subject;

        Action size = () => serializer.SizeHint(deep);

        size.Should().Throw<SerializationException>().WithMessage("*maximum depth*");
    }

    [Fact(DisplayName = "Deserializing a self-nesting envelope past the depth limit throws instead of overflowing the stack")]
    public void Deep_envelope_chain_throws_on_read()
    {
        // A depth-100 chain is writable (exactly at the limit); serialize it to obtain valid inner bytes,
        // then hand-wrap one more envelope level so decoding trips the limit on the way down.
        var atLimit = BuildChain(100);
        var innerBytes = Sys.Serialization.Serialize(atLimit);

        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new MessagePackWriter();
        writer.WriteMapHeader(2);            // AttributeInnerEnvelope body: { 1: EnvelopeId, 2: Payload }
        writer.WriteInt32(1);
        writer.WriteString("over-limit-top");
        writer.WriteInt32(2);
        writer.WriteMapHeader(3);            // envelope payload: { 1: serializerId, 2: manifest, 3: bytes }
        writer.WriteInt32(1);
        writer.WriteInt32(GeneratedTestSerializerId);
        writer.WriteInt32(2);
        writer.WriteString(InnerEnvelopeManifest);
        writer.WriteInt32(3);
        writer.WriteBinary(innerBytes);
        writer.WriteTo(buffer);
        var overLimitBytes = buffer.WrittenMemory.ToArray();

        Action deserialize = () =>
            Sys.Serialization.Deserialize(overLimitBytes, GeneratedTestSerializerId, InnerEnvelopeManifest);

        deserialize.Should().Throw<SerializationException>().WithMessage("*maximum depth*");
    }

    [Fact(DisplayName = "Generated payloads are written inline under key 4, round-trip through a 3+ level chain, and SizeHint is exact at every level")]
    public void Generated_payload_chain_is_inline_and_sized_exactly()
    {
        var serializer = Sys.Serialization.FindSerializerFor(BuildChain(1))
            .Should().BeAssignableTo<SerializerV2>().Subject;

        for (var depth = 1; depth <= 6; depth++)
        {
            var chain = BuildChain(depth);
            var bytes = Sys.Serialization.Serialize(chain);

            serializer.SizeHint(chain).Should().Be(bytes.Length, $"depth {depth}");
            Sys.Serialization.Deserialize(bytes, GeneratedTestSerializerId, InnerEnvelopeManifest)
                .Should().Be(chain, $"depth {depth}");

            // Every level's payload map carries key 4 holding a map (no bin header) and never key 3.
            using var reader = new MessagePackReader((ReadOnlyMemory<byte>)bytes);
            for (var level = 0; level < depth; level++)
            {
                reader.ReadMapHeader();
                reader.ReadInt32();
                reader.ReadString();             // EnvelopeId
                reader.ReadInt32();              // key 2: Payload
                reader.ReadMapHeader().Should().Be(3);
                var keys = new System.Collections.Generic.List<int>();
                for (var entry = 0; entry < 3; entry++)
                {
                    var key = reader.ReadInt32();
                    keys.Add(key);
                    if (key == 4)
                    {
                        reader.NextMessagePackType.Should().Be(MessagePackType.Map);
                        break; // the inline value is the next level's body; descend into it
                    }

                    reader.Skip();
                }

                keys.Should().Equal(1, 2, 4);
            }
        }
    }

    [Fact(DisplayName = "A generated envelope holding a non-generated payload keeps the bin form under key 3")]
    public void Non_generated_payload_stays_in_bin_form()
    {
        var mixed = new AttributeInnerEnvelope("outer", new AttributeInnerEnvelope("mid", "plain text"));
        var bytes = Sys.Serialization.Serialize(mixed);
        var serializer = Sys.Serialization.FindSerializerFor(mixed).Should().BeAssignableTo<SerializerV2>().Subject;

        serializer.SizeHint(mixed).Should().Be(SerializerV2.UnknownSize); // a legacy payload has no exact size
        Sys.Serialization.Deserialize(bytes, GeneratedTestSerializerId, InnerEnvelopeManifest).Should().Be(mixed);

        // outer -> (key 4, inline) mid -> (key 3, bin) text
        using var reader = new MessagePackReader((ReadOnlyMemory<byte>)bytes);
        reader.ReadMapHeader(); reader.ReadInt32(); reader.ReadString(); reader.ReadInt32();
        reader.ReadMapHeader(); reader.ReadInt32(); reader.ReadInt32(); reader.ReadInt32(); reader.ReadString();
        reader.ReadInt32().Should().Be(4);
        reader.ReadMapHeader(); reader.ReadInt32(); reader.ReadString(); reader.ReadInt32();
        reader.ReadMapHeader().Should().Be(2);
        reader.ReadInt32().Should().Be(1);
        reader.ReadInt32(); // serializer id
        reader.ReadInt32().Should().Be(3);
        reader.NextMessagePackType.Should().Be(MessagePackType.Binary);
    }

    [Fact(DisplayName = "An inline payload that precedes its serializer id and manifest still reads (skip fallback)")]
    public void Inline_payload_written_before_its_keys_reads_via_skip_fallback()
    {
        var leaf = new RequiredMessage("leaf", 1);
        var leafBytes = Sys.Serialization.Serialize(leaf);

        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new MessagePackWriter();
        writer.WriteMapHeader(2);
        writer.WriteInt32(1);
        writer.WriteString("outer");
        writer.WriteInt32(2);
        writer.WriteMapHeader(3);
        writer.WriteInt32(4);
        writer.WriteRaw(leafBytes);
        writer.WriteInt32(1);
        writer.WriteInt32(GeneratedTestSerializerId);
        writer.WriteInt32(2);
        writer.WriteString(Sys.Serialization.FindSerializerFor(leaf) is SerializerV2 v2 ? v2.Manifest(leaf) : "");
        writer.WriteTo(buffer);

        Sys.Serialization.Deserialize(buffer.WrittenMemory.ToArray(), GeneratedTestSerializerId, InnerEnvelopeManifest)
            .Should().Be(new AttributeInnerEnvelope("outer", leaf));
    }

    [Fact(DisplayName = "A hand-written AkkaSerializer payload stays in the bin form under key 3 and round-trips")]
    public void Hand_written_AkkaSerializer_payload_stays_in_bin_form()
    {
        // Its Serialize output is three MessagePack values, which would desync an outer reader if inlined.
        var envelope = new AttributeInnerEnvelope("outer", new HandWrittenPayload("3"));
        var bytes = Sys.Serialization.Serialize(envelope);

        Sys.Serialization.Deserialize(bytes, GeneratedTestSerializerId, InnerEnvelopeManifest).Should().Be(envelope);

        using var reader = new MessagePackReader((ReadOnlyMemory<byte>)bytes);
        reader.ReadMapHeader(); reader.ReadInt32(); reader.ReadString(); reader.ReadInt32();
        reader.ReadMapHeader(); reader.ReadInt32(); reader.ReadInt32(); reader.ReadInt32(); reader.ReadString();
        reader.ReadInt32().Should().Be(3);
        reader.NextMessagePackType.Should().Be(MessagePackType.Binary);
    }

    [Fact(DisplayName = "A fieldless generated message round-trips as an inline payload")]
    public void Fieldless_generated_payload_round_trips_inline()
    {
        var envelope = new AttributeInnerEnvelope("outer", FieldlessTestMessage.Instance);
        var bytes = Sys.Serialization.Serialize(envelope);
        var serializer = Sys.Serialization.FindSerializerFor(envelope).Should().BeAssignableTo<SerializerV2>().Subject;

        serializer.SizeHint(envelope).Should().Be(bytes.Length);
        var recovered = (AttributeInnerEnvelope)Sys.Serialization.Deserialize(bytes, GeneratedTestSerializerId, InnerEnvelopeManifest);
        recovered.Payload.Should().BeSameAs(FieldlessTestMessage.Instance); // read back as the shared instance
        bytes[^2].Should().Be(0x04); // key 4 ...
        bytes[^1].Should().Be(0x80); // ... then the empty map itself; the bin form would end 03 c4 01 80
    }

    [Fact(DisplayName = "An inline payload for a serializer with no read hook is read through the base skip-and-slice fallback")]
    public void Inline_payload_for_serializer_without_read_hook_reads_via_base_fallback()
    {
        // The hand-written serializer has no DeserializeMessagePack override, so the base hook must find the
        // extent of the single inline value (one byte here) and hand exactly that slice to Deserialize.
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new MessagePackWriter();
        writer.WriteMapHeader(2);
        writer.WriteInt32(1);
        writer.WriteString("outer");
        writer.WriteInt32(2);
        writer.WriteMapHeader(3);
        writer.WriteInt32(1);
        writer.WriteInt32(198902);
        writer.WriteInt32(2);
        writer.WriteString("hand-written-v1");
        writer.WriteInt32(4);
        writer.WriteInt32(122); // one-byte MessagePack value
        writer.WriteTo(buffer);

        Sys.Serialization.Deserialize(buffer.WrittenMemory.ToArray(), GeneratedTestSerializerId, InnerEnvelopeManifest)
            .Should().Be(new AttributeInnerEnvelope("outer", new HandWrittenPayload("1")));
    }

    [Fact(DisplayName = "An inline payload with an unknown manifest throws the clear unknown-manifest exception")]
    public void Inline_payload_with_unknown_manifest_throws()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new MessagePackWriter();
        writer.WriteMapHeader(2);
        writer.WriteInt32(1);
        writer.WriteString("outer");
        writer.WriteInt32(2);
        writer.WriteMapHeader(3);
        writer.WriteInt32(1);
        writer.WriteInt32(GeneratedTestSerializerId);
        writer.WriteInt32(2);
        writer.WriteString("no-such-manifest");
        writer.WriteInt32(4);
        writer.WriteMapHeader(0);
        writer.WriteTo(buffer);

        Action read = () => Sys.Serialization.Deserialize(
            buffer.WrittenMemory.ToArray(), GeneratedTestSerializerId, InnerEnvelopeManifest);

        read.Should().Throw<SerializationException>().WithMessage("*Unknown generated serializer manifest*");
    }

    [Fact(DisplayName = "The depth counter unwinds to zero after an over-limit failure so later serializations on the same thread still succeed (no thread poisoning)")]
    public void Depth_counter_unwinds_after_failure_leaving_thread_usable()
    {
        // The guard tracks nesting in a [ThreadStatic] counter guarded by try/finally. A regression that
        // left the counter unbalanced after an exception (enter without a matching exit) would poison
        // every subsequent serialization on the same thread. This test runs synchronously, so both steps
        // below execute on the same thread -- exactly the surface such a leak would corrupt.

        // 1. Trip the guard on the write path and confirm it throws (not crashes).
        var deep = BuildChain(OverLimitDepth);
        Action overLimit = () => Sys.Serialization.Serialize(deep);
        overLimit.Should().Throw<SerializationException>().WithMessage("*maximum depth*");

        // 2. Immediately, on the same thread, a normal shallow message must still serialize AND round-trip.
        //    Success proves the counter unwound back to zero rather than staying elevated from the failure.
        var shallow = BuildChain(5);
        var bytes = Sys.Serialization.Serialize(shallow);
        var recovered = Sys.Serialization.Deserialize(bytes, GeneratedTestSerializerId, InnerEnvelopeManifest);

        recovered.Should().Be(shallow);
    }

    [Theory(DisplayName = "Should_ThrowSerializationException_When_AMessageContainsItselfTooDeeply")]
    [InlineData(100, false)]
    [InlineData(50, true)] // every node also goes through a branch, so it counts twice
    public void Should_ThrowSerializationException_When_AMessageContainsItselfTooDeeply(int maxNodes, bool viaBranch)
    {
        SelfNestingMessage Build(int nodes)
        {
            var message = new SelfNestingMessage(nodes, null, null);
            for (var i = 1; i < nodes; i++)
                message = viaBranch
                    ? new SelfNestingMessage(i, null, new SelfNestingBranch(new[] { message }))
                    : new SelfNestingMessage(i, message, null);
            return message;
        }

        var serializer = (SerializerV2)Sys.Serialization.FindSerializerFor(new SelfNestingMessage(1, null, null));
        var deepest = Build(maxNodes);
        var bytes = serializer.ToBinary(deepest);
        serializer.SizeHint(deepest).Should().Be(bytes.Length);

        Action write = () => serializer.ToBinary(Build(maxNodes + 1));
        Action size = () => serializer.SizeHint(Build(maxNodes + 1));
        // { 1: 0, 2: { 1: 0, 2: deepest } }
        var tooDeep = new byte[] { 0x82, 1, 0, 2, 0x82, 1, 0, 2 }.Concat(bytes).ToArray();
        Action read = () => serializer.FromBinary(tooDeep, SelfNestingMessage.ManifestName);
        write.Should().Throw<SerializationException>().WithMessage("*maximum depth*");
        size.Should().Throw<SerializationException>().WithMessage("*maximum depth*");
        read.Should().Throw<SerializationException>().WithMessage("*maximum depth*");

        // Reading the deepest allowed message last also proves the failures left the counter at zero.
        serializer.ToBinary(serializer.FromBinary(bytes, SelfNestingMessage.ManifestName)).Should().Equal(bytes);
    }
}

[AkkaSerializable(Manifest = ManifestName)]
public sealed record SelfNestingMessage(
    [property: AkkaField(1)] int Value,
    [property: AkkaField(2)] SelfNestingMessage? Next,
    [property: AkkaField(3)] SelfNestingBranch? Branch) : IGeneratedTestProtocol
{
    public const string ManifestName = "self-nesting-v1";
}

[AkkaSerializable]
public sealed record SelfNestingBranch([property: AkkaField(1)] SelfNestingMessage[] Children);

public sealed record HandWrittenPayload(string Text);

public sealed class HandWrittenAkkaSerializer : AkkaSerializer
{
    public HandWrittenAkkaSerializer(ExtendedActorSystem system) : base(system)
    {
    }

    public override int Identifier => 198902;

    public override string Manifest(object obj) => "hand-written-v1";

    // Three MessagePack fixints: not exactly one value.
    public override int Serialize(object obj, IBufferWriter<byte> writer)
    {
        var span = writer.GetSpan(3);
        span[0] = 1;
        span[1] = 2;
        span[2] = 3;
        writer.Advance(3);
        return 3;
    }

    public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest)
    {
        return new HandWrittenPayload(bytes.Length.ToString());
    }
}
