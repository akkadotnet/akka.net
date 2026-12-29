//-----------------------------------------------------------------------
// <copyright file="EnvelopeManifestSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Runtime.Serialization;
using System.Text;
using Akka.Actor;
using Akka.Serialization;
using Akka.TestKit;
using MessagePack;
using Xunit;

namespace Akka.Serialization.V2.Tests;

public sealed class EnvelopeManifestSpec : AkkaSpec
{
    private readonly GeneratedTestSerializer _outer;
    private readonly ManifestPayloadSerializer _payload;
    private readonly Utf8ManifestPayloadSerializer _utf8Payload;
    private readonly LegacyManifestPayloadSerializer _legacyPayload;

    public EnvelopeManifestSpec(ITestOutputHelper output) : base(output)
    {
        _outer = new GeneratedTestSerializer((ExtendedActorSystem)Sys);
        _payload = new ManifestPayloadSerializer((ExtendedActorSystem)Sys);
        Sys.Serialization.AddSerializer("manifest-payload", _payload);
        Sys.Serialization.AddSerializationMap(typeof(ManifestPayload), _payload);
        _utf8Payload = new Utf8ManifestPayloadSerializer((ExtendedActorSystem)Sys);
        Sys.Serialization.AddSerializer("utf8-manifest-payload", _utf8Payload);
        Sys.Serialization.AddSerializationMap(typeof(Utf8ManifestPayload), _utf8Payload);
        _legacyPayload = new LegacyManifestPayloadSerializer((ExtendedActorSystem)Sys);
        Sys.Serialization.AddSerializer("legacy-manifest-payload", _legacyPayload);
        Sys.Serialization.AddSerializationMap(typeof(LegacyManifestPayload), _legacyPayload);
    }

    [Theory(DisplayName = "Should_PassTheExactManifest_When_ReadingARegisteredEnvelopePayload")]
    [InlineData("")]
    [InlineData("é")]
    [InlineData(null)]
    [InlineData(null, false)]
    public void Should_PassTheExactManifest_When_ReadingARegisteredEnvelopePayload(string? manifest, bool hasManifest = true)
    {
        // Arrange
        var token = new ArrayBufferWriter<byte>();
        using var writer = new MessagePackWriter();
        if (hasManifest)
            writer.WriteString(manifest);
        writer.WriteTo(token);
        var bytes = EncodeEnvelope(token.WrittenSpan, out _);

        // Act
        var recovered = Decode(new ReadOnlySequence<byte>(bytes));

        // Assert
        Assert.Equal(manifest ?? string.Empty, recovered.Manifest);
        Assert.Equal(new byte[] { 7, 8, 9 }, recovered.Bytes);
        Assert.Equal(1, _payload.ReadCount);
    }

    [Fact(DisplayName = "Should_OmitTheManifestAndSizeTheEnvelopeExactly_When_ThePayloadHasAnEmptyManifest")]
    public void Should_OmitTheManifestAndSizeTheEnvelopeExactly_When_ThePayloadHasAnEmptyManifest()
    {
        var payload = new byte[] { 7, 8, 9 };
        var envelope = new AttributeInnerEnvelope("outer", payload);
        var serializerId = Sys.Serialization.FindSerializerFor(payload).Identifier;
        var expected = EncodeEnvelope(default, out _, manifestLast: false, serializerId: serializerId);

        var bytes = _outer.ToBinary(envelope);
        Assert.Equal(expected, bytes);
        Assert.Equal(bytes.Length, _outer.SizeHint(envelope));
        var recovered = Assert.IsType<AttributeInnerEnvelope>(_outer.FromBinary(bytes, _outer.Manifest(envelope)));
        Assert.Equal(payload, Assert.IsType<byte[]>(recovered.Payload));
    }

    [Theory(DisplayName = "Should_PreserveStringDecoding_When_AnEnvelopeUsesANoncanonicalOrInvalidUtf8Manifest")]
    [InlineData(new byte[] { 0xd9, 1, 0x63 }, "c")]
    [InlineData(new byte[] { 0xd9, 1, 0x63 }, "c", 1)] // Split between the str8 code and length.
    [InlineData(new byte[] { 0xa1, 0x80 }, "\ufffd")]
    public void Should_PreserveStringDecoding_When_AnEnvelopeUsesANoncanonicalOrInvalidUtf8Manifest(
        byte[] token, string expected, int splitOffset = 0)
    {
        // Arrange
        var bytes = EncodeEnvelope(token, out var manifestOffset);
        var sequence = splitOffset == 0
            ? new ReadOnlySequence<byte>(bytes)
            : SplitSequence(bytes, manifestOffset + splitOffset);

        // Act
        var recovered = Decode(sequence);

        // Assert
        Assert.Equal(expected, recovered.Manifest);
        Assert.Equal(new byte[] { 7, 8, 9 }, recovered.Bytes);
        Assert.Equal(1, _payload.ReadCount);
    }

    [Theory(DisplayName = "Should_PassTheWholeManifest_When_TheManifestIsSplitAcrossSegments")]
    [InlineData(false)]
    [InlineData(true)]
    public void Should_PassTheWholeManifest_When_TheManifestIsSplitAcrossSegments(bool utf8Payload)
    {
        // Arrange: split in the middle of the 2-byte "é", so neither segment holds the whole manifest.
        const string manifest = "aé-manifest";
        var token = new ArrayBufferWriter<byte>();
        using var tokenWriter = new MessagePackWriter();
        tokenWriter.WriteString(manifest);
        tokenWriter.WriteTo(token);
        var bytes = EncodeEnvelope(
            token.WrittenSpan,
            out var manifestOffset,
            manifestLast: false,
            serializerId: utf8Payload ? _utf8Payload.Identifier : _payload.Identifier);
        var split = manifestOffset + 1 + 2; // str header, 'a', first byte of 'é'
        var sequence = SplitSequence(bytes, split);

        // Act
        var outer = Assert.IsType<AttributeInnerEnvelope>(_outer.Deserialize(sequence, "attribute-inner-envelope-v1"));

        // Assert
        if (utf8Payload)
        {
            Assert.IsType<Utf8ManifestPayload>(outer.Payload);
            Assert.Equal(Encoding.UTF8.GetBytes(manifest), _utf8Payload.ReceivedManifest);
            Assert.Equal(1, _utf8Payload.SequenceReadCount);
        }
        else
        {
            var recovered = Assert.IsType<ManifestPayload>(outer.Payload);
            Assert.Equal(manifest, recovered.Manifest);
            Assert.Equal(new byte[] { 7, 8, 9 }, recovered.Bytes);
        }
    }

    [Theory(DisplayName = "Should_RejectTheManifestBeforeInvokingThePayloadReader_When_TheTokenIsMalformed")]
    [InlineData(new byte[] { 1 }, typeof(MessagePackSerializationException))]
    [InlineData(new byte[] { 0xa1 }, typeof(MessagePackSerializationException))]
    public void Should_RejectTheManifestBeforeInvokingThePayloadReader_When_TheTokenIsMalformed(byte[] token, Type exceptionType)
    {
        // Arrange
        var bytes = EncodeEnvelope(token, out _);

        // Act
        var error = Record.Exception(() => Decode(new ReadOnlySequence<byte>(bytes)));

        // Assert
        Assert.NotNull(error);
        Assert.Equal(exceptionType, error.GetType());
        Assert.Equal(0, _payload.ReadCount);
    }

    [Theory(DisplayName = "Should_PassTheExactUtf8ManifestBytes_When_ThePayloadSerializerOverridesTheSequenceOverload")]
    [InlineData("é-manifest")]
    public void Should_PassTheExactUtf8ManifestBytes_When_ThePayloadSerializerOverridesTheSequenceOverload(string manifest)
    {
        // Arrange
        var token = new ArrayBufferWriter<byte>();
        using var tokenWriter = new MessagePackWriter();
        tokenWriter.WriteString(manifest);
        tokenWriter.WriteTo(token);
        var bytes = EncodeEnvelope(token.WrittenSpan, out var manifestOffset, serializerId: _utf8Payload.Identifier);
        _utf8Payload.ExpectedManifest = bytes.AsMemory(manifestOffset + 1, Encoding.UTF8.GetByteCount(manifest));
        // The opaque payload precedes the serializer ID and manifest in this fixture.
        var payloadOffset = bytes.AsSpan().IndexOf(new byte[] { 0xc4, 3, 7, 8, 9 });
        Assert.True(payloadOffset >= 0);
        _utf8Payload.ExpectedPayload = bytes.AsMemory(payloadOffset + 2, 3);

        // Act
        var outer = Assert.IsType<AttributeInnerEnvelope>(_outer.Deserialize(new ReadOnlySequence<byte>(bytes), "attribute-inner-envelope-v1"));

        // Assert
        Assert.IsType<Utf8ManifestPayload>(outer.Payload);
        Assert.Equal(Encoding.UTF8.GetBytes(manifest), _utf8Payload.ReceivedManifest);
        Assert.Equal(1, _utf8Payload.SequenceReadCount);
        Assert.Equal(0, _utf8Payload.StringReadCount);
        Assert.True(_utf8Payload.BorrowedManifest);
        Assert.True(_utf8Payload.BorrowedPayload);
    }

    [Theory(DisplayName = "Should_PassTheExactManifestString_When_ThePayloadSerializerIsLegacy")]
    [InlineData("é-manifest")]
    public void Should_PassTheExactManifestString_When_ThePayloadSerializerIsLegacy(string manifest)
    {
        // Arrange
        var token = new ArrayBufferWriter<byte>();
        using var tokenWriter = new MessagePackWriter();
        tokenWriter.WriteString(manifest);
        tokenWriter.WriteTo(token);
        var bytes = EncodeEnvelope(token.WrittenSpan, out _, serializerId: _legacyPayload.Identifier);

        // Act
        var outer = Assert.IsType<AttributeInnerEnvelope>(_outer.Deserialize(new ReadOnlySequence<byte>(bytes), "attribute-inner-envelope-v1"));

        // Assert
        Assert.IsType<LegacyManifestPayload>(outer.Payload);
        Assert.Equal(manifest, _legacyPayload.ReceivedManifest);
        Assert.Equal(1, _legacyPayload.ReadCount);
    }

    private ManifestPayload Decode(ReadOnlySequence<byte> bytes)
    {
        var outer = Assert.IsType<AttributeInnerEnvelope>(_outer.Deserialize(bytes, "attribute-inner-envelope-v1"));
        Assert.Equal("outer", outer.EnvelopeId);
        return Assert.IsType<ManifestPayload>(outer.Payload);
    }

    private static ReadOnlySequence<byte> SplitSequence(byte[] bytes, int split)
    {
        var first = new Segment(bytes.AsMemory(0, split));
        var last = new Segment(bytes.AsMemory(split), split);
        first.Append(last);
        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    private byte[] EncodeEnvelope(
        ReadOnlySpan<byte> manifestToken,
        out int manifestOffset,
        bool manifestLast = true,
        int? serializerId = null)
    {
        using var writer = new MessagePackWriter();
        writer.WriteMapHeader(2);
        writer.WriteInt32(1);
        writer.WriteString("outer");
        writer.WriteInt32(2);
        writer.WriteMapHeader(manifestToken.IsEmpty ? 2 : 3);
        if (manifestLast)
        {
            writer.WriteInt32(3);
            writer.WriteBinary(new byte[] { 7, 8, 9 });
        }

        writer.WriteInt32(1);
        writer.WriteInt32(serializerId ?? _payload.Identifier);

        manifestOffset = 0;
        if (!manifestToken.IsEmpty)
        {
            writer.WriteInt32(2);
            manifestOffset = checked((int)writer.BytesWritten);
            // Truncated fixtures keep the token last; the segmented fixture also checks later fields.
            writer.WriteRaw(manifestToken);
        }
        if (!manifestLast)
        {
            writer.WriteInt32(3);
            writer.WriteBinary(new byte[] { 7, 8, 9 });
        }

        return writer.ToArray();
    }

    private sealed record ManifestPayload(string Manifest, byte[] Bytes);

    private sealed class ManifestPayloadSerializer(ExtendedActorSystem system) : SerializerV2(system)
    {
        public int ReadCount { get; private set; }
        public override int Identifier => 198702;
        public override string Manifest(object obj) => ((ManifestPayload)obj).Manifest;
        public override int Serialize(object obj, IBufferWriter<byte> writer)
        {
            var bytes = ((ManifestPayload)obj).Bytes;
            System.Buffers.BuffersExtensions.Write(writer, bytes);
            return bytes.Length;
        }

        public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest)
        {
            ReadCount++;
            return new ManifestPayload(manifest, bytes.ToArray());
        }
    }

    private sealed record Utf8ManifestPayload(string Manifest);

    private sealed class Utf8ManifestPayloadSerializer(ExtendedActorSystem system) : SerializerV2(system)
    {
        public byte[]? ReceivedManifest { get; private set; }
        public ReadOnlyMemory<byte> ExpectedManifest { get; set; }
        public ReadOnlyMemory<byte> ExpectedPayload { get; set; }
        public bool BorrowedManifest { get; private set; }
        public bool BorrowedPayload { get; private set; }
        public int SequenceReadCount { get; private set; }
        public int StringReadCount { get; private set; }
        public override int Identifier => 198703;
        public override string Manifest(object obj) => ((Utf8ManifestPayload)obj).Manifest;
        public override int Serialize(object obj, IBufferWriter<byte> writer) => 0;

        public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest)
        {
            StringReadCount++;
            return new Utf8ManifestPayload(manifest);
        }

        public override object Deserialize(ReadOnlySequence<byte> bytes, ReadOnlySequence<byte> manifest)
        {
            SequenceReadCount++;
            BorrowedManifest = manifest.IsSingleSegment && manifest.First.Equals(ExpectedManifest);
            BorrowedPayload = bytes.IsSingleSegment && bytes.First.Equals(ExpectedPayload);
            ReceivedManifest = manifest.ToArray();
            return new Utf8ManifestPayload(Encoding.UTF8.GetString(ReceivedManifest));
        }
    }

    private sealed record LegacyManifestPayload(string Manifest);

    private sealed class LegacyManifestPayloadSerializer(ExtendedActorSystem system) : SerializerWithStringManifest(system)
    {
        public string? ReceivedManifest { get; private set; }
        public int ReadCount { get; private set; }
        public override int Identifier => 198704;
        public override string Manifest(object o) => ((LegacyManifestPayload)o).Manifest;
        public override byte[] ToBinary(object obj) => [];

        public override object FromBinary(byte[] bytes, string manifest)
        {
            ReadCount++;
            ReceivedManifest = manifest;
            return new LegacyManifestPayload(manifest);
        }
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory, long runningIndex = 0)
        {
            Memory = memory;
            RunningIndex = runningIndex;
        }

        public void Append(Segment next) => Next = next;
    }
}
