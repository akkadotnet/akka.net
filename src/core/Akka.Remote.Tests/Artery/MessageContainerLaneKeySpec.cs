// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Remote.Artery;
using Akka.Remote.Serialization;
using Akka.Remote.Tests.Serialization;
using Akka.TestKit;
using Google.Protobuf;
using MessagePack;
using SerializerFoundation;
using Xunit;
using Proto = Akka.Remote.Serialization.Proto.Msg;

namespace Akka.Remote.Tests.Artery;

public sealed class MessageContainerLaneKeySpec : AkkaSpec
{
    public MessageContainerLaneKeySpec(ITestOutputHelper output)
        : base(output, MessageContainerMessagePackSerializerSpec.PortConfig)
    {
    }

    [Fact(DisplayName = "Should_ChooseTheSameSelectionLaneKey_When_EitherWireFormatIsSegmented")]
    public void Should_ChooseTheSameSelectionLaneKey_When_EitherWireFormatIsSegmented()
    {
        var legacy = new MessageContainerSerializer((ExtendedActorSystem)Sys);
        var modern = new MessageContainerMessagePackSerializer((ExtendedActorSystem)Sys);
        foreach (var sample in MessageContainerMessagePackSerializerSpec.Corpus)
        {
            var selection = Assert.IsType<ActorSelectionMessage>(sample.Message);
            var expected = selection.Elements.Length == 0 ? null : string.Concat(selection.Elements.Select(element =>
                "/" + (element is SelectParent ? "" : element.ToString())));
            var legacyBytes = legacy.ToBinary(selection);
            var modernBytes = modern.ToBinary(selection);
            Assert.Equal(expected, ArteryInboundProcessingStage.BuildSelectionLaneKey(new ReadOnlySequence<byte>(legacyBytes), 6));
            Assert.Equal(expected, ArteryInboundProcessingStage.BuildSelectionLaneKey(SplitEveryByte(legacyBytes), 6));
            Assert.Equal(expected, ArteryInboundProcessingStage.BuildSelectionLaneKey(new ReadOnlySequence<byte>(modernBytes), 46));
            Assert.Equal(expected, ArteryInboundProcessingStage.BuildSelectionLaneKey(SplitEveryByte(modernBytes), 46));
        }
    }

    [Fact(DisplayName = "Should_DecodeTheInlinePayload_When_BothEnvelopesAreSegmented")]
    public async Task Should_DecodeTheInlinePayload_When_BothEnvelopesAreSegmented()
    {
        var config = ConfigurationFactory.ParseString("akka.actor.serialization-v2 = on")
            .WithFallback(MessageContainerMessagePackSerializerSpec.PortConfig);
        var v2 = ActorSystem.Create("selection-fragment-writer", config);
        try
        {
            var inner = new ActorSelectionMessage("inner", [new SelectChildPattern("leaf-*")], wildCardFanOut: true);
            var outer = new ActorSelectionMessage(inner, [new SelectChildName("user"), new SelectChildName("target")]);
            var buffer = new ArrayBufferWriter<byte>();
            var metadata = v2.Serialization.Serialize(outer, buffer);
            Assert.Equal(46, metadata.SerializerId);
            Assert.Equal("a", metadata.Manifest);

            var bytes = SplitEveryByte(buffer.WrittenSpan.ToArray());
            AssertInlinePayload(bytes);
            Assert.Equal("/user/target", ArteryInboundProcessingStage.BuildSelectionLaneKey(bytes, metadata.SerializerId));
            var result = Assert.IsType<ActorSelectionMessage>(
                Sys.Serialization.Deserialize(bytes, metadata.SerializerId, new ReadOnlySequence<byte>("a"u8.ToArray())));
            Assert.Equal(outer.Elements, result.Elements);
            Assert.False(result.WildCardFanOut);
            var wrapped = Assert.IsType<ActorSelectionMessage>(result.Message);
            Assert.Equal(inner.Elements, wrapped.Elements);
            Assert.Equal("inner", wrapped.Message);
            Assert.True(wrapped.WildCardFanOut);
        }
        finally
        {
            await v2.Terminate().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private static void AssertInlinePayload(in ReadOnlySequence<byte> bytes)
    {
        var reader = new MessagePackReader(bytes);
        try
        {
            Assert.Equal(3, reader.ReadMapHeader());
            Assert.Equal(1, reader.ReadInt32()); // Selection payload.
            Assert.Equal(3, reader.ReadMapHeader());
            Assert.Equal(1, reader.ReadInt32()); // Payload serializer id.
            Assert.Equal(46, reader.ReadInt32());
            Assert.Equal(2, reader.ReadInt32()); // Payload manifest.
            Assert.Equal("a", reader.ReadString());
            Assert.Equal(4, reader.ReadInt32()); // Shared inline envelope value.
            Assert.Equal(MessagePackType.Map, reader.NextMessagePackType);
        }
        finally
        {
            reader.Dispose();
        }
    }

    [Fact(DisplayName = "Should_SkipAnUndecodablePayload_When_ArteryReadsOnlySelectionMetadata")]
    public void Should_SkipAnUndecodablePayload_When_ArteryReadsOnlySelectionMetadata()
    {
        var legacy = new Proto.SelectionEnvelope
        {
            Payload = new Proto.Payload { SerializerId = 999999, MessageManifest = ByteString.CopyFromUtf8("opaque"), Message = ByteString.CopyFrom(new byte[] { 0xc1 }) },
            Pattern =
            {
                new Proto.Selection { Type = Proto.Selection.Types.PatternType.ChildName, Matcher = "user" },
                new Proto.Selection { Type = Proto.Selection.Types.PatternType.ChildName, Matcher = "target" }
            }
        }.ToByteArray();
        var modern = OpaqueSelection(0, "target");
        Assert.Equal("/user/target", ArteryInboundProcessingStage.BuildSelectionLaneKey(SplitEveryByte(legacy), 6));
        Assert.Equal("/user/target", ArteryInboundProcessingStage.BuildSelectionLaneKey(SplitEveryByte(modern), 46));

        // These bytes cannot deserialize their application payload. Successful path extraction
        // therefore proves the routing parser never invokes that payload's serializer.
        Assert.Throws<SerializationException>(() => new MessageContainerSerializer((ExtendedActorSystem)Sys).FromBinary(legacy, typeof(ActorSelectionMessage)));
        var error = Assert.Throws<SerializationException>(() =>
            new MessageContainerMessagePackSerializer((ExtendedActorSystem)Sys).FromBinary(modern, "a"));
        Assert.Contains("/user/target", error.Message);
        Assert.NotNull(error.InnerException);
    }

    [Fact(DisplayName = "Should_EscapePeerPathText_When_PayloadReadFails")]
    public void Should_EscapePeerPathText_When_PayloadReadFails()
    {
        var bytes = OpaqueSelection(0, "target\nline");
        var error = Assert.Throws<SerializationException>(() => Sys.Serialization.Deserialize(bytes, 46, "a"));
        Assert.Contains("/user/target\\u000Aline", error.Message);
        Assert.DoesNotContain("\n", error.Message);
    }

    [Theory(DisplayName = "Should_FallBackToTheAnchor_When_SelectionMetadataIsInvalid")]
    [InlineData(-1, "target")]
    [InlineData(99, "target")]
    [InlineData(0, null)]
    [InlineData(1, null)]
    public void Should_FallBackToTheAnchor_When_SelectionMetadataIsInvalid(int kind, string? matcher)
    {
        var bytes = OpaqueSelection(kind, matcher);
        Assert.Null(ArteryInboundProcessingStage.BuildSelectionLaneKey(SplitEveryByte(bytes), 46));
    }

    [Fact(DisplayName = "Should_FallBackToTheAnchor_When_TheOuterWrapperIsEmptyOrTruncated")]
    public void Should_FallBackToTheAnchor_When_TheOuterWrapperIsEmptyOrTruncated()
    {
        Assert.Null(ArteryInboundProcessingStage.BuildSelectionLaneKey(ReadOnlySequence<byte>.Empty, 6));
        Assert.Null(ArteryInboundProcessingStage.BuildSelectionLaneKey(ReadOnlySequence<byte>.Empty, 46));
        var bytes = OpaqueSelection(0, "target");
        for (var length = 0; length < bytes.Length; length++)
            Assert.Null(ArteryInboundProcessingStage.BuildSelectionLaneKey(new ReadOnlySequence<byte>(bytes.AsMemory(0, length)), 46));
    }

    private static byte[] OpaqueSelection(int kind, string? matcher)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new BufferWriterWriteBuffer(buffer);
        writer.WriteMapHeader(4);
        writer.WriteInt32(1);
        writer.WriteMapHeader(3);
        writer.WriteInt32(1);
        writer.WriteInt32(999999);
        writer.WriteInt32(2);
        writer.WriteString("opaque");
        writer.WriteInt32(3);
        writer.WriteBinary(new byte[] { 0xc1 });
        writer.WriteInt32(99);
        writer.WriteArrayHeader(1);
        writer.WriteString("future field");
        writer.WriteInt32(2);
        writer.WriteArrayHeader(2);
        WriteElement(ref writer, 0, "user");
        WriteElement(ref writer, kind, matcher);
        writer.WriteInt32(3);
        writer.WriteBoolean(false);
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteElement(ref BufferWriterWriteBuffer writer, int kind, string? matcher)
    {
        writer.WriteMapHeader(2);
        writer.WriteInt32(1);
        writer.WriteInt32(kind);
        writer.WriteInt32(2);
        if (matcher is null)
            writer.WriteNil();
        else
            writer.WriteString(matcher);
    }

    private static ReadOnlySequence<byte> SplitEveryByte(byte[] bytes)
    {
        if (bytes.Length == 0)
            return ReadOnlySequence<byte>.Empty;
        var first = new Segment(bytes.AsMemory(0, 1));
        var last = first;
        for (var index = 1; index < bytes.Length; index++)
            last = last.Append(bytes.AsMemory(index, 1));
        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory) => Memory = memory;

        public Segment Append(ReadOnlyMemory<byte> bytes)
        {
            var next = new Segment(bytes) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }
}
