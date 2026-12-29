//-----------------------------------------------------------------------
// <copyright file="ArteryEnvelopeCodecSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Linq;
using System.Text;
using Akka.Actor;
using Akka.IO;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using Akka.Remote.Artery;
using Akka.Serialization;
using Akka.TestKit;
using Xunit;

namespace Akka.Remote.Tests.Artery
{
    /// <summary>
    /// Correctness tests for <see cref="ArteryEnvelopeCodec"/> against the wire layout described in
    /// <c>openspec/changes/artery-tcp-remoting/design.md</c> ("Envelope wire layout" / Decision 4).
    /// Covers the explicit-parts encode/decode round trip (including multi-segment decode), and
    /// every documented rejection. The V2 single-pass overload is covered separately in
    /// <see cref="ArteryEnvelopeCodecV2Spec"/> because it needs a live <c>ActorSystem</c>.
    /// </summary>
    public class ArteryEnvelopeCodecSpec : AkkaSpec
    {
        /// <summary>The default <c>maximum-frame-size</c>: the limit tests pass when they are not about the limit itself.</summary>
        internal static readonly int DefaultMaxFrameLength = new ArterySettings(
            Akka.Remote.Configuration.RemoteConfigFactory.Default().GetConfig("akka.remote.artery")).MaximumFrameSize;

        public ArteryEnvelopeCodecSpec(ITestOutputHelper output) : base(output)
        {
        }

        private const int FrameLengthFieldLength = 4;
        private const int HeaderLength = ArteryEnvelopeHeader.HeaderLength;

        [Theory(DisplayName = "Artery should round trip frames through owned TCP chunks with split length header, envelope header and payload")]
        [InlineData(2)]
        [InlineData(14)]
        [InlineData(120)]
        public async Task Should_decode_frames_straddling_owned_tcp_chunks(int bytesBeforeBoundary)
        {
            var chunkSize = TcpConnection.PipeReadToActor.ReadCopyChunkSize;
            var payload = new byte[chunkSize + 123];
            new Random(42).NextBytes(payload);
            var leadingPayload = new byte[chunkSize - bytesBeforeBoundary - FrameLengthFieldLength - HeaderLength];
            var (leading, _) = EncodeToFrame(1, 17, null, null, "", leadingPayload);
            var (frame, _) = EncodeToFrame(99, 17, null, null, "", payload);
            var wire = leading.Concat(frame).ToArray();
            var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 0));
            var receiver = CreateTestProbe();
            await pipe.Writer.WriteAsync(wire);
            var reader = new TcpConnection.PipeReadToActor(pipe.Reader, CancellationToken.None, receiver.Ref);
            reader.Start();
            var completed = await receiver.ExpectMsgAsync<TcpConnection.PipeReadCompleted>();
            var data = completed.Data;
            Assert.False(data.IsSingleSegment);
            var parser = new ArteryFrameParser(4 * chunkSize);
            foreach (var segment in data)
                parser.Append(segment);
            Assert.True(parser.TryReadFrame(out var first));
            Assert.Equal(leadingPayload, ArteryEnvelopeCodec.Decode(first).Payload.ToArray());
            Assert.True(parser.TryReadFrame(out var body));
            Assert.False(body.IsSingleSegment);
            var decoded = ArteryEnvelopeCodec.Decode(body);
            Assert.Equal(99, decoded.Header.OriginUid);
            Assert.Equal(17, decoded.Header.SerializerId);
            Assert.False(decoded.Payload.IsSingleSegment);
            Assert.Equal(payload, decoded.Payload.ToArray());
            Assert.False(parser.TryReadFrame(out _));
            await pipe.Writer.CompleteAsync();
            await pipe.Reader.CompleteAsync();
        }

        // ===================== round trip: explicit parts =====================

        [Fact(DisplayName = "Should_round_trip_all_absent_tags_When_sender_recipient_and_manifest_are_all_empty")]
        public void Should_round_trip_all_absent_tags_When_sender_recipient_and_manifest_are_all_empty()
        {
            var payload = MakePayload(16, seed: 1);

            var (frame, totalLength) = EncodeToFrame(originUid: 0x1122_3344_5566_7788L, serializerId: 17,
                senderPath: null, recipientPath: null, manifest: "", payload);

            Assert.Equal(HeaderLength + payload.Length, ReadFrameLength(frame));
            Assert.Equal(FrameLengthFieldLength + HeaderLength + payload.Length, totalLength);

            var decoded = ArteryEnvelopeCodec.Decode(EnvelopeBody(frame));

            Assert.Equal(ArteryEnvelopeHeader.CurrentVersion, decoded.Header.Version);
            Assert.Equal(0x1122_3344_5566_7788L, decoded.Header.OriginUid);
            Assert.Equal(17, decoded.Header.SerializerId);
            Assert.Equal(HeaderLength, decoded.Header.PayloadOffset);

            Assert.Equal(ArteryTagKind.Absent, decoded.SenderKind);
            Assert.True(decoded.TryGetSenderPath(out var sender));
            Assert.Null(sender);

            Assert.Equal(ArteryTagKind.Absent, decoded.RecipientKind);
            Assert.True(decoded.TryGetRecipientPath(out var recipient));
            Assert.Null(recipient);

            Assert.Equal(ArteryTagKind.Absent, decoded.ManifestKind);
            Assert.True(decoded.TryGetManifest(out var manifest));
            Assert.Equal(string.Empty, manifest);

            Assert.Equal(payload, decoded.Payload.ToArray());
        }

        [Fact(DisplayName = "Should_round_trip_all_literal_tags_When_sender_recipient_and_manifest_use_non_ascii_utf8")]
        public void Should_round_trip_all_literal_tags_When_sender_recipient_and_manifest_use_non_ascii_utf8()
        {
            const string senderPath = "akka://Sys@host:1/user/sender-Ω-送信";
            const string recipientPath = "akka://Sys@host:1/user/recipient-Ä-名前";
            const string manifest = "My.Manifest, Assembly-Ω-テスト";
            var payload = MakePayload(64, seed: 2);

            var (frame, totalLength) = EncodeToFrame(originUid: 99L, serializerId: 3,
                senderPath, recipientPath, manifest, payload);

            var expectedPayloadOffset = HeaderLength
                + LiteralWireSize(senderPath) + LiteralWireSize(recipientPath) + LiteralWireSize(manifest);
            Assert.Equal(expectedPayloadOffset + payload.Length, ReadFrameLength(frame));
            Assert.Equal(FrameLengthFieldLength + expectedPayloadOffset + payload.Length, totalLength);
            Assert.Equal(totalLength,
                ArteryEnvelopeCodec.MaxEncodedSize(senderPath, recipientPath, manifest, payload.Length));

            var decoded = ArteryEnvelopeCodec.Decode(EnvelopeBody(frame));

            Assert.Equal(expectedPayloadOffset, decoded.Header.PayloadOffset);

            Assert.Equal(ArteryTagKind.Literal, decoded.SenderKind);
            Assert.True(decoded.TryGetSenderPath(out var decodedSender));
            Assert.Equal(senderPath, decodedSender);

            Assert.Equal(ArteryTagKind.Literal, decoded.RecipientKind);
            Assert.True(decoded.TryGetRecipientPath(out var decodedRecipient));
            Assert.Equal(recipientPath, decodedRecipient);

            Assert.Equal(ArteryTagKind.Literal, decoded.ManifestKind);
            Assert.True(decoded.TryGetManifest(out var decodedManifest));
            Assert.Equal(manifest, decodedManifest);

            Assert.Equal(payload, decoded.Payload.ToArray());
        }

        [Fact(DisplayName = "Should_round_trip_mixed_tags_When_only_recipient_is_a_literal")]
        public void Should_round_trip_mixed_tags_When_only_recipient_is_a_literal()
        {
            const string recipientPath = "akka://Sys@host:1/user/only-recipient";
            var payload = MakePayload(8, seed: 3);

            var (frame, _) = EncodeToFrame(originUid: 1L, serializerId: 5,
                senderPath: null, recipientPath, manifest: "", payload);

            var decoded = ArteryEnvelopeCodec.Decode(EnvelopeBody(frame));

            Assert.Equal(ArteryTagKind.Absent, decoded.SenderKind);
            Assert.True(decoded.TryGetSenderPath(out var sender));
            Assert.Null(sender);

            Assert.Equal(ArteryTagKind.Literal, decoded.RecipientKind);
            Assert.True(decoded.TryGetRecipientPath(out var recipient));
            Assert.Equal(recipientPath, recipient);

            Assert.Equal(ArteryTagKind.Absent, decoded.ManifestKind);
            Assert.True(decoded.TryGetManifest(out var manifest));
            Assert.Equal(string.Empty, manifest);

            Assert.Equal(payload, decoded.Payload.ToArray());
        }

        [Fact(DisplayName = "Should_round_trip_an_empty_payload_When_all_tags_are_literal")]
        public void Should_round_trip_an_empty_payload_When_all_tags_are_literal()
        {
            const string senderPath = "akka://Sys@host:1/user/sender";
            const string recipientPath = "akka://Sys@host:1/user/recipient";
            const string manifest = "some.manifest";

            var (frame, totalLength) = EncodeToFrame(originUid: 7L, serializerId: 1,
                senderPath, recipientPath, manifest, ReadOnlySpan<byte>.Empty);

            var decoded = ArteryEnvelopeCodec.Decode(EnvelopeBody(frame));

            Assert.Equal(0, decoded.Payload.Length);
            Assert.Equal(totalLength, FrameLengthFieldLength + decoded.Header.PayloadOffset);
        }

        [Fact(DisplayName = "Should_round_trip_a_multi_kilobyte_payload_When_encoding_and_decoding")]
        public void Should_round_trip_a_multi_kilobyte_payload_When_encoding_and_decoding()
        {
            var payload = MakePayload(6_000, seed: 4);

            var (frame, totalLength) = EncodeToFrame(originUid: 555L, serializerId: 9,
                senderPath: "/user/a", recipientPath: "/user/b", manifest: "m", payload);

            Assert.Equal(totalLength - FrameLengthFieldLength, ReadFrameLength(frame));

            var decoded = ArteryEnvelopeCodec.Decode(EnvelopeBody(frame));
            Assert.Equal(payload, decoded.Payload.ToArray());
        }

        // ===================== decode from a multi-segment ReadOnlySequence<byte> =====================

        [Fact(DisplayName = "Should_decode_correctly_When_the_fixed_header_is_split_across_segments")]
        public void Should_decode_correctly_When_the_fixed_header_is_split_across_segments()
        {
            const string senderPath = "/user/sender";
            const string manifest = "manifest-x";
            var payload = MakePayload(32, seed: 5);

            var (frame, _) = EncodeToFrame(originUid: 42L, serializerId: 2,
                senderPath, recipientPath: null, manifest, payload);
            var body = EnvelopeBody(frame).ToArray();

            // Split at byte 10 -- squarely inside the 32-byte fixed header.
            var segmented = TwoSegment(body, splitAt: 10);

            var decoded = ArteryEnvelopeCodec.Decode(segmented);

            Assert.Equal(42L, decoded.Header.OriginUid);
            Assert.Equal(2, decoded.Header.SerializerId);
            Assert.True(decoded.TryGetSenderPath(out var decodedSender));
            Assert.Equal(senderPath, decodedSender);
            Assert.True(decoded.TryGetManifest(out var decodedManifest));
            Assert.Equal(manifest, decodedManifest);
            Assert.Equal(payload, decoded.Payload.ToArray());
        }

        [Fact(DisplayName = "Should_decode_correctly_When_a_literal_is_split_across_segments")]
        public void Should_decode_correctly_When_a_literal_is_split_across_segments()
        {
            const string senderPath = "akka://Sys@host:1/user/a-fairly-long-sender-path-for-splitting";
            var payload = MakePayload(8, seed: 6);

            var (frame, _) = EncodeToFrame(originUid: 1L, serializerId: 1,
                senderPath, recipientPath: null, manifest: "", payload);
            var body = EnvelopeBody(frame).ToArray();

            // The sender literal starts right after the 32-byte header (offset 32) with a 2-byte
            // length prefix, so offset 40 is a few bytes into the literal's UTF-8 data.
            var segmented = TwoSegment(body, splitAt: HeaderLength + 8);

            var decoded = ArteryEnvelopeCodec.Decode(segmented);

            Assert.True(decoded.TryGetSenderPath(out var decodedSender));
            Assert.Equal(senderPath, decodedSender);
            Assert.Equal(payload, decoded.Payload.ToArray());
        }

        [Theory(DisplayName = "Should_preserve_UTF8_replacement_When_literal_bytes_are_invalid")]
        [InlineData(false)]
        [InlineData(true)]
        public void Should_preserve_UTF8_replacement_When_literal_bytes_are_invalid(bool segmented)
        {
            var invalidLiterals = new[]
            {
                new byte[] { 0xC3, 0x28 },
                new byte[] { 0xE2, 0x82 },
                new byte[] { 0xFF, 0x61, 0x80 }
            };
            foreach (var literal in invalidLiterals)
            {
                var body = BodyWithSharedLiteral(literal);
                var frame = segmented ? TwoSegment(body, splitAt: HeaderLength + 3) : new ReadOnlySequence<byte>(body);
                var decoded = ArteryEnvelopeCodec.Decode(frame);
                var expected = Encoding.UTF8.GetString(literal);
                Assert.Contains("\uFFFD", expected);
                Assert.True(decoded.TryGetSenderPath(out var sender));
                Assert.True(decoded.TryGetRecipientPath(out var recipient));
                Assert.True(decoded.TryGetManifest(out var manifest));
                Assert.Equal(expected, sender);
                Assert.Equal(expected, recipient);
                Assert.Equal(expected, manifest);
            }
        }

        [Theory(DisplayName = "Should_decode_UTF8_literals_When_frame_segments_split_header_prefix_or_codepoint")]
        [InlineData(10)] // segmented frame, contiguous literal
        [InlineData(ArteryEnvelopeHeader.HeaderLength + 1)] // split length prefix, contiguous literal
        [InlineData(ArteryEnvelopeHeader.HeaderLength + 3)] // split the first three-byte UTF8 code point
        [InlineData(ArteryEnvelopeHeader.HeaderLength + 4)]
        public void Should_decode_UTF8_literals_When_frame_segments_split_header_prefix_or_codepoint(int splitAt)
        {
            const string expected = "型-Ω-😀";
            var body = BodyWithSharedLiteral(Encoding.UTF8.GetBytes(expected));
            var decoded = ArteryEnvelopeCodec.Decode(TwoSegment(body, splitAt));
            Assert.True(decoded.TryGetSenderPath(out var sender));
            Assert.True(decoded.TryGetRecipientPath(out var recipient));
            Assert.True(decoded.TryGetManifest(out var manifest));
            Assert.Equal(expected, sender);
            Assert.Equal(expected, recipient);
            Assert.Equal(expected, manifest);
        }

        [Theory(DisplayName = "Should_return_empty_When_an_explicit_literal_has_zero_length")]
        [InlineData(false)]
        [InlineData(true)]
        public void Should_return_empty_When_an_explicit_literal_has_zero_length(bool segmented)
        {
            var body = BodyWithSharedLiteral(Array.Empty<byte>());
            var frame = segmented ? TwoSegment(body, splitAt: HeaderLength + 1) : new ReadOnlySequence<byte>(body);
            var decoded = ArteryEnvelopeCodec.Decode(frame);
            Assert.Equal(ArteryTagKind.Literal, decoded.SenderKind);
            Assert.Equal(ArteryTagKind.Literal, decoded.RecipientKind);
            Assert.Equal(ArteryTagKind.Literal, decoded.ManifestKind);
            Assert.True(decoded.TryGetSenderPath(out var sender));
            Assert.True(decoded.TryGetRecipientPath(out var recipient));
            Assert.True(decoded.TryGetManifest(out var manifest));
            Assert.Same(string.Empty, sender);
            Assert.Same(string.Empty, recipient);
            Assert.Same(string.Empty, manifest);
        }

        // ===================== rejections =====================

        [Fact(DisplayName = "Should_borrow_manifest_bytes_When_literals_span_segments")]
        public void Manifest_bytes_preserve_wire_slices_and_tag_semantics()
        {
            var utf8 = Encoding.UTF8.GetBytes("System.String, System.Private.CoreLib");
            var body = BodyWithSharedLiteral(utf8);
            for (var split = 1; split < body.Length; split++)
            {
                var decoded = ArteryEnvelopeCodec.Decode(TwoSegment(body, split));
                Assert.True(decoded.TryGetManifestBytes(out var raw));
                Assert.Equal(utf8, raw.ToArray());
                var serializer = new Akka.Remote.Serialization.PrimitiveSerializers(null!,
                    Akka.Configuration.ConfigurationFactory.ParseString("use-legacy-behavior = on"));
                Assert.Equal("hello", serializer.Deserialize(new ReadOnlySequence<byte>("hello"u8.ToArray()), raw));
                var envelope = new InboundEnvelope("hello", null, null, 0, 17, string.Empty) { Frame = decoded };
                Assert.Equal(Encoding.UTF8.GetString(utf8), envelope.Manifest);
            }

            foreach (var tag in new[] { 0u, ArteryEnvelopeHeader.CompressedTagMask | 7u, 10u, (uint)HeaderLength })
            {
                var header = BuildRawHeader(version: ArteryEnvelopeHeader.CurrentVersion, flags: 0, originUid: 0,
                    serializerId: 17, senderTag: 0, recipientTag: 0, manifestTag: tag, payloadOffset: HeaderLength);
                var decoded = ArteryEnvelopeCodec.Decode(new ReadOnlySequence<byte>(header));
                if (tag == 0)
                {
                    Assert.True(decoded.TryGetManifestBytes(out var raw));
                    Assert.True(raw.IsEmpty);
                }
                else if ((tag & ArteryEnvelopeHeader.CompressedTagMask) != 0)
                {
                    Assert.False(decoded.TryGetManifestBytes(out _));
                    Assert.Equal(7, decoded.ManifestCompressedIndex);
                }
                else
                {
                    Assert.Throws<ArteryEnvelopeException>(() => decoded.TryGetManifest(out _));
                    Assert.Throws<ArteryEnvelopeException>(() => decoded.TryGetManifestBytes(out _));
                }
            }
        }

        [Fact(DisplayName = "Should_throw_ArteryEnvelopeException_When_the_version_is_not_1")]
        public void Should_throw_ArteryEnvelopeException_When_the_version_is_not_1()
        {
            var header = BuildRawHeader(version: 1, flags: 0, originUid: 0, serializerId: 0,
                senderTag: 0, recipientTag: 0, manifestTag: 0, payloadOffset: HeaderLength);

            Assert.Throws<ArteryEnvelopeException>(() => ArteryEnvelopeCodec.Decode(new ReadOnlySequence<byte>(header)));
        }

        [Fact(DisplayName = "Should_throw_ArteryEnvelopeException_When_a_reserved_flag_bit_is_set")]
        public void Should_throw_ArteryEnvelopeException_When_a_reserved_flag_bit_is_set()
        {
            var header = BuildRawHeader(version: ArteryEnvelopeHeader.CurrentVersion, flags: 0b0000_0010, originUid: 0, serializerId: 0,
                senderTag: 0, recipientTag: 0, manifestTag: 0, payloadOffset: HeaderLength);

            Assert.Throws<ArteryEnvelopeException>(() => ArteryEnvelopeCodec.Decode(new ReadOnlySequence<byte>(header)));
        }

        [Fact(DisplayName = "Should_throw_ArteryEnvelopeException_When_a_literal_tag_offset_is_less_than_32")]
        public void Should_throw_ArteryEnvelopeException_When_a_literal_tag_offset_is_less_than_32()
        {
            var header = BuildRawHeader(version: ArteryEnvelopeHeader.CurrentVersion, flags: 0, originUid: 0, serializerId: 0,
                senderTag: 10, recipientTag: 0, manifestTag: 0, payloadOffset: HeaderLength);

            var decoded = ArteryEnvelopeCodec.Decode(new ReadOnlySequence<byte>(header));
            Assert.Throws<ArteryEnvelopeException>(() => decoded.TryGetSenderPath(out _));
        }

        [Fact(DisplayName = "Should_throw_ArteryEnvelopeException_When_a_literal_tag_offset_points_past_the_payload_offset")]
        public void Should_throw_ArteryEnvelopeException_When_a_literal_tag_offset_points_past_the_payload_offset()
        {
            // payloadOffset = 32 (no room for any literal), but the sender tag claims a literal at
            // offset 32 -- exactly at, not before, the payload offset.
            var header = BuildRawHeader(version: ArteryEnvelopeHeader.CurrentVersion, flags: 0, originUid: 0, serializerId: 0,
                senderTag: HeaderLength, recipientTag: 0, manifestTag: 0, payloadOffset: HeaderLength);

            var decoded = ArteryEnvelopeCodec.Decode(new ReadOnlySequence<byte>(header));
            Assert.Throws<ArteryEnvelopeException>(() => decoded.TryGetSenderPath(out _));
        }

        [Fact(DisplayName = "Should_throw_ArteryEnvelopeException_When_a_literal_length_is_truncated")]
        public void Should_throw_ArteryEnvelopeException_When_a_literal_length_is_truncated()
        {
            // payloadOffset = 34: room for the sender literal's 2-byte length prefix (at [32,34))
            // but zero bytes for its declared 5-byte body before the payload starts.
            var header = BuildRawHeader(version: ArteryEnvelopeHeader.CurrentVersion, flags: 0, originUid: 0, serializerId: 0,
                senderTag: HeaderLength, recipientTag: 0, manifestTag: 0, payloadOffset: HeaderLength + 2);
            var frame = new byte[HeaderLength + 2];
            header.CopyTo(frame, 0);
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(HeaderLength, 2), 5); // declares 5 bytes; none are available

            var decoded = ArteryEnvelopeCodec.Decode(new ReadOnlySequence<byte>(frame));
            Assert.Throws<ArteryEnvelopeException>(() => decoded.TryGetSenderPath(out _));
        }

        [Fact(DisplayName = "Should_throw_ArteryEnvelopeException_When_the_declared_payload_offset_is_beyond_the_frame_end")]
        public void Should_throw_ArteryEnvelopeException_When_the_declared_payload_offset_is_beyond_the_frame_end()
        {
            var header = BuildRawHeader(version: ArteryEnvelopeHeader.CurrentVersion, flags: 0, originUid: 0, serializerId: 0,
                senderTag: 0, recipientTag: 0, manifestTag: 0, payloadOffset: 1000);

            Assert.Throws<ArteryEnvelopeException>(() => ArteryEnvelopeCodec.Decode(new ReadOnlySequence<byte>(header)));
        }

        [Fact(DisplayName = "Should_throw_ArteryEnvelopeException_When_the_declared_payload_offset_is_less_than_32")]
        public void Should_throw_ArteryEnvelopeException_When_the_declared_payload_offset_is_less_than_32()
        {
            var header = BuildRawHeader(version: ArteryEnvelopeHeader.CurrentVersion, flags: 0, originUid: 0, serializerId: 0,
                senderTag: 0, recipientTag: 0, manifestTag: 0, payloadOffset: 10);

            Assert.Throws<ArteryEnvelopeException>(() => ArteryEnvelopeCodec.Decode(new ReadOnlySequence<byte>(header)));
        }

        [Fact(DisplayName = "Should_throw_ArteryEnvelopeException_When_encoding_a_literal_over_64KB")]
        public void Should_throw_ArteryEnvelopeException_When_encoding_a_literal_over_64KB()
        {
            var oversizedSenderPath = new string('a', 70_000);
            var destination = new byte[200_000];

            Assert.Throws<ArteryEnvelopeException>(() => ArteryEnvelopeCodec.Encode(
                destination, originUid: 1L, serializerId: 1,
                senderPath: oversizedSenderPath, recipientPath: null, manifest: "", ReadOnlySpan<byte>.Empty));
        }

        // ===================== COMPRESSED tag decode =====================

        [Fact(DisplayName = "Should_surface_the_compressed_index_and_report_TryGet_false_When_a_tag_is_compressed")]
        public void Should_surface_the_compressed_index_and_report_TryGet_false_When_a_tag_is_compressed()
        {
            const uint compressedSenderTag = 0xFF00_0000u | 7u;
            var header = BuildRawHeader(version: ArteryEnvelopeHeader.CurrentVersion, flags: 0, originUid: 0, serializerId: 0,
                senderTag: compressedSenderTag, recipientTag: 0, manifestTag: 0, payloadOffset: HeaderLength);

            var decoded = ArteryEnvelopeCodec.Decode(new ReadOnlySequence<byte>(header));

            Assert.Equal(ArteryTagKind.Compressed, decoded.SenderKind);
            Assert.Equal(7, decoded.SenderCompressedIndex);
            Assert.False(decoded.TryGetSenderPath(out var path));
            Assert.Null(path);
        }

        // ===================== helpers =====================

        private static byte[] BodyWithSharedLiteral(byte[] literal)
        {
            var body = new byte[HeaderLength + sizeof(ushort) + literal.Length];
            var header = BuildRawHeader(ArteryEnvelopeHeader.CurrentVersion, flags: 0, originUid: 1, serializerId: 1,
                senderTag: HeaderLength, recipientTag: HeaderLength, manifestTag: HeaderLength, payloadOffset: (uint)body.Length);
            header.CopyTo(body, 0);
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(HeaderLength, sizeof(ushort)), checked((ushort)literal.Length));
            literal.CopyTo(body, HeaderLength + sizeof(ushort));
            return body;
        }

        private static byte[] MakePayload(int length, int seed)
        {
            var payload = new byte[length];
            new Random(seed).NextBytes(payload);
            return payload;
        }

        private static (byte[] frame, int totalLength) EncodeToFrame(
            long originUid, int serializerId, string? senderPath, string? recipientPath, string manifest, ReadOnlySpan<byte> payload)
        {
            var destination = new byte[ArteryEnvelopeCodec.MaxEncodedSize(senderPath, recipientPath, manifest, payload.Length)];
            var totalLength = ArteryEnvelopeCodec.Encode(destination, originUid, serializerId, senderPath, recipientPath, manifest, payload);
            Assert.Equal(destination.Length, totalLength);
            return (destination, totalLength);
        }

        private static int ReadFrameLength(byte[] frame) => (int)BinaryPrimitives.ReadUInt32LittleEndian(frame);

        private static ReadOnlySequence<byte> EnvelopeBody(byte[] frame) =>
            new(frame, FrameLengthFieldLength, frame.Length - FrameLengthFieldLength);

        private static int LiteralWireSize(string? value) =>
            string.IsNullOrEmpty(value) ? 0 : 2 + Encoding.UTF8.GetByteCount(value);

        private static byte[] BuildRawHeader(
            byte version, byte flags, long originUid, int serializerId,
            uint senderTag, uint recipientTag, uint manifestTag, uint payloadOffset)
        {
            var header = new byte[HeaderLength];
            header[0] = version;
            header[1] = flags;
            header[2] = 0;
            header[3] = 0;
            BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(4), originUid);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), serializerId);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), senderTag);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20), recipientTag);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24), manifestTag);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28), payloadOffset);
            return header;
        }

        /// <summary>Splits <paramref name="bytes"/> into two chained segments at <paramref name="splitAt"/>, for multi-segment decode tests.</summary>
        private static ReadOnlySequence<byte> TwoSegment(byte[] bytes, int splitAt)
        {
            if (splitAt <= 0 || splitAt >= bytes.Length)
                throw new ArgumentOutOfRangeException(nameof(splitAt));

            var first = new Segment(bytes.AsMemory(0, splitAt));
            var second = first.Append(bytes.AsMemory(splitAt));
            return new ReadOnlySequence<byte>(first, 0, second, second.Memory.Length);
        }

        private sealed class Segment : ReadOnlySequenceSegment<byte>
        {
            public Segment(ReadOnlyMemory<byte> memory) => Memory = memory;

            public Segment Append(ReadOnlyMemory<byte> memory)
            {
                var segment = new Segment(memory) { RunningIndex = RunningIndex + Memory.Length };
                Next = segment;
                return segment;
            }
        }
    }

    /// <summary>
    /// Covers <see cref="ArteryEnvelopeCodec"/>'s V2 single-pass encode overload, which needs a live
    /// <c>ActorSystem</c>'s <see cref="Akka.Serialization.Serialization"/> extension to resolve a
    /// serializer + manifest for a real message object.
    /// </summary>
    public class ArteryEnvelopeCodecV2Spec : AkkaSpec
    {
        public ArteryEnvelopeCodecV2Spec(ITestOutputHelper output) : base(output)
        {
        }

        [Fact(DisplayName = "Should_round_trip_a_serialized_message_When_using_the_V2_single_pass_encode_overload")]
        public void Should_round_trip_a_serialized_message_When_using_the_V2_single_pass_encode_overload()
        {
            const string senderPath = "akka://Sys@host:1/user/sender";
            const string recipientPath = "akka://Sys@host:1/user/recipient";
            const long originUid = 0x0102_0304_0506_0708L;
            const string message = "hello artery, this is a real message payload";

            using var writer = ArteryEnvelopeCodec.Encode(Sys.Serialization, originUid, senderPath, recipientPath, message, ArteryEnvelopeCodecSpec.DefaultMaxFrameLength);

            var frameLength = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(writer.WrittenSpan);
            Assert.Equal(writer.WrittenCount - 4, frameLength);

            var body = new ReadOnlySequence<byte>(writer.WrittenMemory.Slice(4));
            var decoded = ArteryEnvelopeCodec.Decode(body);

            Assert.Equal(originUid, decoded.Header.OriginUid);

            Assert.True(decoded.TryGetSenderPath(out var decodedSender));
            Assert.Equal(senderPath, decodedSender);

            Assert.True(decoded.TryGetRecipientPath(out var decodedRecipient));
            Assert.Equal(recipientPath, decodedRecipient);

            Assert.True(decoded.TryGetManifest(out var decodedManifest));

            var deserialized = Sys.Serialization.Deserialize(decoded.Payload, decoded.Header.SerializerId, decodedManifest);
            Assert.Equal(message, deserialized);
        }

        public static TheoryData<string> SenderPaths() => new()
        {
            "root",
            "local-with-uid",
            "local-without-uid",
            "remote-address",
            "non-ascii",
            "long",
        };

        [Theory(DisplayName = "Should_write_the_sender_literal_the_string_form_writes_When_the_sender_is_given_as_a_path")]
        [MemberData(nameof(SenderPaths))]
        public void Should_write_the_sender_literal_the_string_form_writes_When_the_sender_is_given_as_a_path(string kind)
        {
            var localAddress = new Address("akka", "Sys", "host", 1);
            var root = new RootActorPath(new Address("akka", "Sys"));
            ActorPath path = kind switch
            {
                "root" => root,
                "local-with-uid" => (root / "user" / "sender").WithUid(42),
                "local-without-uid" => root / "user" / "sender",
                "remote-address" => (new RootActorPath(new Address("akka", "Other", "elsewhere", 2)) / "user" / "a").WithUid(7),
                "non-ascii" => (root / "user" / "s\u00e9nder-\u4e2d").WithUid(3),
                _ => (root / "user" / new string('x', 600) / "child").WithUid(5),
            };
            const string recipientPath = "akka://Sys@host:1/user/récepteur";
            const string message = "payload";

            using var fromString = ArteryEnvelopeCodec.Encode(Sys.Serialization, 1L,
                path.ToSerializationFormatWithAddress(localAddress), recipientPath, message, ArteryEnvelopeCodecSpec.DefaultMaxFrameLength);
            using var fromPath = ArteryEnvelopeCodec.Encode(Sys.Serialization, 1L, null, null, message, ArteryEnvelopeCodecSpec.DefaultMaxFrameLength,
                recipientPathUtf8: Encoding.UTF8.GetBytes(recipientPath), senderActorPath: path, senderAddress: localAddress);

            Assert.Equal(fromString.WrittenSpan.ToArray(), fromPath.WrittenSpan.ToArray());
            var decoded = ArteryEnvelopeCodec.Decode(new ReadOnlySequence<byte>(fromPath.WrittenMemory.Slice(4)));
            Assert.True(decoded.TryGetSenderPath(out var sender));
            Assert.Equal(path.ToSerializationFormatWithAddress(localAddress), sender);
        }

        [Fact(DisplayName = "Should_encode_absent_sender_and_recipient_tags_When_none_are_supplied_to_the_V2_overload")]
        public void Should_encode_absent_sender_and_recipient_tags_When_none_are_supplied_to_the_V2_overload()
        {
            const string message = "no sender, no recipient";

            using var writer = ArteryEnvelopeCodec.Encode(Sys.Serialization, originUid: 1L, senderPath: null, recipientPath: null, message, ArteryEnvelopeCodecSpec.DefaultMaxFrameLength);

            var body = new ReadOnlySequence<byte>(writer.WrittenMemory.Slice(4));
            var decoded = ArteryEnvelopeCodec.Decode(body);

            Assert.Equal(ArteryTagKind.Absent, decoded.SenderKind);
            Assert.True(decoded.TryGetSenderPath(out var sender));
            Assert.Null(sender);

            Assert.Equal(ArteryTagKind.Absent, decoded.RecipientKind);
            Assert.True(decoded.TryGetRecipientPath(out var recipient));
            Assert.Null(recipient);

            var deserialized = Sys.Serialization.Deserialize(decoded.Payload, decoded.Header.SerializerId, decoded.TryGetManifest(out var m) ? m : string.Empty);
            Assert.Equal(message, deserialized);
        }

        [Theory(DisplayName = "Should_restore_transport_context_and_release_buffer_When_encoding_succeeds_or_fails")]
        [InlineData(0, false)]
        [InlineData(0, true)]
        [InlineData(1, false)]
        [InlineData(1, true)]
        [InlineData(2, false)]
        [InlineData(2, true)]
        public void Should_restore_transport_context_and_release_buffer_When_encoding_succeeds_or_fails(int context, bool fail)
        {
            var system = (ExtendedActorSystem)Sys;
            var serializer = new ContextCheckingSerializer(system, fail);
            Sys.Serialization.AddSerializer("context-checking", serializer);
            Sys.Serialization.AddSerializationMap(typeof(ContextMessage), serializer);
            var pool = new TrackingArrayPool();
            var saved = Akka.Serialization.Serialization.CurrentTransportInformation;
            var previous = context switch
            {
                0 => null,
                1 => system.Provider.SerializationInformation,
                _ => new Information(new Address("akka", "outer", "localhost", 1234), Sys)
            };

            try
            {
                Akka.Serialization.Serialization.CurrentTransportInformation = previous;
                if (fail)
                {
                    var exception = Assert.Throws<InvalidOperationException>(() =>
                        ArteryEnvelopeCodec.Encode(Sys.Serialization, 42L, "sender", "recipient", new ContextMessage(), ArteryEnvelopeCodecSpec.DefaultMaxFrameLength, pool));
                    Assert.Same(serializer.Failure, exception);
                }
                else
                {
                    using var writer = ArteryEnvelopeCodec.Encode(
                        Sys.Serialization, 42L, "sender", "recipient", new ContextMessage(), ArteryEnvelopeCodecSpec.DefaultMaxFrameLength, pool);
                    var expected = new byte[ArteryEnvelopeCodec.MaxEncodedSize("sender", "recipient", "ctx", 1)];
                    var length = ArteryEnvelopeCodec.Encode(expected, 42L, serializer.Identifier,
                        "sender", "recipient", "ctx", new byte[] { 0x42 });
                    Assert.Equal(expected.AsSpan(0, length).ToArray(), writer.WrittenMemory.ToArray());
                }

                Assert.Same(previous, Akka.Serialization.Serialization.CurrentTransportInformation);
                Assert.Equal(1, pool.Rents);
                Assert.Equal(pool.Rents, pool.Returns);
            }
            finally
            {
                Akka.Serialization.Serialization.CurrentTransportInformation = saved;
            }
        }

        [Theory(DisplayName = "Should_preserve_UTF8_wire_bytes_When_metadata_contains_unicode_or_unpaired_surrogates")]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public void Should_preserve_UTF8_wire_bytes_When_metadata_contains_unicode_or_unpaired_surrogates(int kind)
        {
            var literal = kind switch
            {
                0 => "Ω送😀",
                1 => "\ud800",
                _ => "\udc00"
            };
            var expectedBytes = kind == 0
                ? new byte[] { 0xCE, 0xA9, 0xE9, 0x80, 0x81, 0xF0, 0x9F, 0x98, 0x80 }
                : new byte[] { 0xEF, 0xBF, 0xBD };
            var serializer = new ContextCheckingSerializer((ExtendedActorSystem)Sys, false, literal);
            Sys.Serialization.AddSerializer("unicode-metadata", serializer);
            Sys.Serialization.AddSerializationMap(typeof(ContextMessage), serializer);

            using var writer = ArteryEnvelopeCodec.Encode(Sys.Serialization, 42L, literal, literal, new ContextMessage(), ArteryEnvelopeCodecSpec.DefaultMaxFrameLength);
            var explicitFrame = new byte[ArteryEnvelopeCodec.MaxEncodedSize(literal, literal, literal, 1)];
            var length = ArteryEnvelopeCodec.Encode(explicitFrame, 42L, serializer.Identifier,
                literal, literal, literal, new byte[] { 0x42 });
            Assert.Equal(explicitFrame.AsSpan(0, length).ToArray(), writer.WrittenSpan.ToArray());

            // Independent expected UTF-8 bytes pin replacement fallback and supplementary characters.
            // Every literal is [u16 LE byte count][bytes], immediately following the fixed header.
            var cursor = ArteryEnvelopeHeader.FrameLengthFieldLength + ArteryEnvelopeHeader.HeaderLength;
            for (var i = 0; i < 3; i++)
            {
                Assert.Equal(expectedBytes.Length, BinaryPrimitives.ReadUInt16LittleEndian(writer.WrittenSpan.Slice(cursor, 2)));
                cursor += 2;
                Assert.Equal(expectedBytes, writer.WrittenSpan.Slice(cursor, expectedBytes.Length).ToArray());
                cursor += expectedBytes.Length;
            }
            Assert.Equal(cursor + 1, writer.WrittenCount);
            Assert.Equal(0x42, writer.WrittenSpan[cursor]);
        }

        [Theory(DisplayName = "Should_enforce_literal_byte_limit_When_metadata_uses_multibyte_UTF8")]
        [InlineData(false)]
        [InlineData(true)]
        public void Should_enforce_literal_byte_limit_When_metadata_uses_multibyte_UTF8(bool oversized)
        {
            var literal = new string('Ω', 32767) + (oversized ? "Ω" : "a");
            if (oversized)
            {
                Assert.Throws<ArteryEnvelopeException>(() => ArteryEnvelopeCodec.Encode(
                    new byte[70000], 42L, 4, literal, null, string.Empty, ReadOnlySpan<byte>.Empty));
                Assert.Throws<ArteryEnvelopeException>(() => ArteryEnvelopeCodec.Encode(
                    Sys.Serialization, 42L, literal, null, Array.Empty<byte>(), ArteryEnvelopeCodecSpec.DefaultMaxFrameLength));
                return;
            }

            using var writer = ArteryEnvelopeCodec.Encode(Sys.Serialization, 42L, literal, null, Array.Empty<byte>(), ArteryEnvelopeCodecSpec.DefaultMaxFrameLength);
            var explicitFrame = new byte[ArteryEnvelopeCodec.MaxEncodedSize(literal, null, string.Empty, 0)];
            ArteryEnvelopeCodec.Encode(explicitFrame, 42L, 4, literal, null, string.Empty, ReadOnlySpan<byte>.Empty);
            Assert.Equal(explicitFrame, writer.WrittenSpan.ToArray());
            Assert.Equal(ushort.MaxValue, BinaryPrimitives.ReadUInt16LittleEndian(writer.WrittenSpan.Slice(ArteryEnvelopeHeader.FrameLengthFieldLength + ArteryEnvelopeHeader.HeaderLength, 2)));
            var decoded = ArteryEnvelopeCodec.Decode(new ReadOnlySequence<byte>(writer.WrittenMemory.Slice(4)));
            Assert.True(decoded.TryGetSenderPath(out var sender));
            Assert.Equal(literal, sender);
        }

        /// <summary>
        /// A literal that does not fit in what is left of the writer's buffer is written in two steps, growing the
        /// buffer as needed. The initial rent normally covers every literal, so these cases shrink it to the writer's
        /// 64-byte minimum with an out-of-contract negative size hint and a pool that rents exactly what is asked.
        /// The reserved prefix takes 52 of those bytes, leaving 12 for the literals.
        /// </summary>
        [Theory(DisplayName = "Should_write_the_same_wire_bytes_When_a_literal_outgrows_the_rented_buffer")]
        // Nothing precedes the literal: its length prefix fits, and its text is one byte too long.
        [InlineData("sender", 0, 11)]
        [InlineData("recipient", 0, 11)]
        [InlineData("recipient-utf8", 0, 11)]
        [InlineData("manifest", 0, 11)]
        // A preceding 9-byte or 10-byte sender leaves 1 or 0 bytes: not even the length prefix fits.
        [InlineData("recipient", 9, 11)]
        [InlineData("recipient-utf8", 9, 11)]
        [InlineData("manifest", 9, 11)]
        [InlineData("recipient", 10, 11)]
        [InlineData("recipient-utf8", 10, 11)]
        [InlineData("manifest", 10, 11)]
        // The buffer grows for the length prefix and again for the text.
        [InlineData("recipient", 10, 600)]
        [InlineData("recipient-utf8", 10, 600)]
        [InlineData("manifest", 10, 600)]
        public void Should_write_the_same_wire_bytes_When_a_literal_outgrows_the_rented_buffer(
            string kind, int precedingByteCount, int literalByteCount)
        {
            // Two-byte characters, plus an ASCII one for odd sizes, so the char and byte counts differ.
            var literal = new string('Ω', literalByteCount / 2) + (literalByteCount % 2 == 0 ? string.Empty : "a");
            Assert.Equal(literalByteCount, Encoding.UTF8.GetByteCount(literal));

            var preceding = precedingByteCount == 0 ? null : new string('s', precedingByteCount);
            var sender = kind == "sender" ? literal : preceding;
            var recipient = kind is "recipient" or "recipient-utf8" ? literal : null;
            var recipientUtf8 = kind == "recipient-utf8" ? Encoding.UTF8.GetBytes(literal) : null;
            var manifest = kind == "manifest" ? literal : "m";

            // With an accurate hint the initial rent holds the whole frame.
            var (fitting, fittingPool) = EncodeWith(sizeHint: 1);
            Assert.Equal(1, fittingPool.Rents);

            // With the negative hint it holds everything before the literal, but not the literal.
            var (outgrown, outgrownPool) = EncodeWith(sizeHint: -1024);
            var literalStart = ArteryEnvelopeHeader.FrameLengthFieldLength + ArteryEnvelopeHeader.HeaderLength
                + (preceding is null ? 0 : ArteryEnvelopeHeader.LiteralLengthPrefixSize + precedingByteCount);
            var literalEnd = literalStart + ArteryEnvelopeHeader.LiteralLengthPrefixSize + literalByteCount;
            Assert.InRange(outgrownPool.FirstRentLength, literalStart, literalEnd - 1);

            Assert.Equal(fitting, outgrown);

            var decoded = ArteryEnvelopeCodec.Decode(
                new ReadOnlySequence<byte>(outgrown).Slice(ArteryEnvelopeHeader.FrameLengthFieldLength));
            Assert.True(decoded.TryGetSenderPath(out var decodedSender));
            Assert.Equal(sender, decodedSender);
            Assert.True(decoded.TryGetRecipientPath(out var decodedRecipient));
            Assert.Equal(recipient, decodedRecipient);
            Assert.True(decoded.TryGetManifest(out var decodedManifest));
            Assert.Equal(manifest, decodedManifest);
            Assert.Equal(new byte[] { 0x42 }, decoded.Payload.ToArray());

            (byte[] Frame, TrackingArrayPool Pool) EncodeWith(int sizeHint)
            {
                var pool = new TrackingArrayPool();
                var serializer = new ContextCheckingSerializer((ExtendedActorSystem)Sys, false, manifest, sizeHint);
                Sys.Serialization.AddSerializer("outgrown-literal", serializer);
                Sys.Serialization.AddSerializationMap(typeof(ContextMessage), serializer);

                byte[] frame;
                using (var writer = ArteryEnvelopeCodec.Encode(Sys.Serialization, 42L, sender, recipient,
                    new ContextMessage(), ArteryEnvelopeCodecSpec.DefaultMaxFrameLength, pool, recipientPathUtf8: recipientUtf8))
                {
                    frame = writer.WrittenSpan.ToArray();
                }

                Assert.Equal(pool.Rents, pool.Returns);
                return (frame, pool);
            }
        }

        private sealed class ContextMessage
        {
        }

        private sealed class ContextCheckingSerializer(
            ExtendedActorSystem system, bool fail, string manifest = "ctx", int sizeHint = 1) : SerializerV2(system)
        {
            public override int Identifier => 987654;
            public InvalidOperationException Failure { get; } = new("serializer failed after writing");

            public override string Manifest(object obj)
            {
                Assert.Same(system.Provider.SerializationInformation, Akka.Serialization.Serialization.GetCurrentTransportInformation());
                return manifest;
            }

            public override int SizeHint(object obj)
            {
                Assert.Same(system.Provider.SerializationInformation, Akka.Serialization.Serialization.GetCurrentTransportInformation());
                return sizeHint;
            }

            public override int Serialize(object obj, IBufferWriter<byte> writer)
            {
                Assert.Same(system.Provider.SerializationInformation, Akka.Serialization.Serialization.GetCurrentTransportInformation());
                writer.GetSpan(1)[0] = 0x42;
                writer.Advance(1);
                if (fail)
                    throw Failure;
                return 1;
            }

            public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest) => new ContextMessage();
        }

        private sealed class TrackingArrayPool : ArrayPool<byte>
        {
            public int Rents { get; private set; }
            public int Returns { get; private set; }
            public int FirstRentLength { get; private set; }

            public override byte[] Rent(int minimumLength)
            {
                if (Rents++ == 0)
                    FirstRentLength = minimumLength;
                return new byte[minimumLength];
            }

            public override void Return(byte[] array, bool clearArray = false) => Returns++;
        }
    }
}
