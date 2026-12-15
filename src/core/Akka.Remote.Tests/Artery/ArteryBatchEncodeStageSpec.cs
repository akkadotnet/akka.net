//-----------------------------------------------------------------------
// <copyright file="ArteryBatchEncodeStageSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Event;
using Akka.IO;
using Akka.Remote.Artery;
using Akka.Serialization;
using Akka.Streams;
using Akka.Streams.Dsl;
using Akka.Streams.TestKit;
using Akka.TestKit;
using FluentAssertions;
using FluentAssertions.Extensions;
using Xunit;

namespace Akka.Remote.Tests.Artery
{
    /// <summary>
    /// Stage-level tests for <see cref="ArteryBatchEncodeStage"/>: flushing, the byte cap, and what
    /// it hands over when it stops or fails while holding envelopes.
    /// </summary>
    public class ArteryBatchEncodeStageSpec : AkkaSpec
    {
        private const long OriginUid = 4242;
        private const int MaxFrameLength = 512;
        private static readonly Address LocalAddress = new("akka", "s", "h", 1);

        public ArteryBatchEncodeStageSpec(ITestOutputHelper output) : base(ConfigurationFactory.ParseString($$"""
            akka.actor.serializers.poison = "{{typeof(PoisonSerializer).AssemblyQualifiedName}}"
            akka.actor.serializers.faulty = "{{typeof(FaultySerializer).AssemblyQualifiedName}}"
            akka.actor.serialization-bindings
            {
              "{{typeof(Poison).AssemblyQualifiedName}}" = poison
              "{{typeof(Faulty).AssemblyQualifiedName}}" = faulty
            }
            """), output)
        {
        }

        [Fact(DisplayName = "The single-frame encoder rejects a null local address at construction")]
        public void Should_RejectNullLocalAddress_When_ConstructingSingleFrameEncoder()
        {
            Assert.Throws<ArgumentNullException>("localAddress", () => new ArteryEncodeStage(Ser, OriginUid, null!, ArteryEnvelopeCodecSpec.DefaultMaxFrameLength));
        }

        [Fact(DisplayName = "The batch encoder rejects a null local address at construction")]
        public void Should_RejectNullLocalAddress_When_ConstructingBatchEncoder()
        {
            Assert.Throws<ArgumentNullException>("localAddress",
                () => new ArteryBatchEncodeStage(Ser, OriginUid, 32, 16 * 1024, null, CarryInto(new()), null!, ArteryEnvelopeCodecSpec.DefaultMaxFrameLength));
        }

        /// <summary>A message whose serializer throws a fatal exception, which fails the stream.</summary>
        public sealed record Poison(int Seq);

        public sealed class PoisonSerializer : Serializer
        {
            public PoisonSerializer(ExtendedActorSystem system) : base(system) { }
            public override int Identifier => 918275;
            public override bool IncludeManifest => false;
            public override byte[] ToBinary(object obj) => throw new OutOfMemoryException($"poison {((Poison)obj).Seq}");
            public override object FromBinary(byte[] bytes, Type? type) => throw new NotSupportedException();
        }

        /// <summary>
        /// A message whose <see cref="Mode"/> picks how its serializer fails: '.' succeeds, 'T' throws before writing,
        /// 'P' writes bytes and throws, 'G' asks for a span, never advances and throws, 'H' throws from SizeHint,
        /// 'L' writes a payload that takes the frame past <see cref="MaxFrameLength"/>, and 'E' and 'O' write a payload of
        /// <paramref name="Size"/> bytes, which the test sizes so the frame is exactly at the limit ('E') or one byte over ('O').
        /// </summary>
        public sealed record Faulty(int Seq, char Mode, int Size = 0);

        public sealed class FaultySerializer : SerializerV2
        {
            public FaultySerializer(ExtendedActorSystem system) : base(system) { }
            public override int Identifier => 918279;
            public override string Manifest(object obj) => "f";

            public override int SizeHint(object obj) =>
                ((Faulty)obj).Mode == 'H' ? throw new InvalidOperationException("size hint") : 4;

            public override int Serialize(object obj, IBufferWriter<byte> writer)
            {
                var f = (Faulty)obj;
                switch (f.Mode)
                {
                    case 'T':
                        throw new InvalidOperationException("T");
                    case 'P':
                        writer.GetSpan(4).Slice(0, 3).Fill(0xEE);
                        writer.Advance(3);
                        throw new InvalidOperationException("P");
                    case 'E':
                    case 'O':
                        writer.GetSpan(f.Size).Slice(0, f.Size).Fill(0xAB);
                        writer.Advance(f.Size);
                        return f.Size;
                    case 'L':
                        // A payload of the whole frame limit overshoots it, because the header and literals come on top.
                        writer.GetSpan(MaxFrameLength);
                        writer.Advance(MaxFrameLength);
                        return MaxFrameLength;
                    case 'G':
                        writer.GetSpan(4096);
                        throw new InvalidOperationException("G");
                }

                BinaryPrimitives.WriteInt32LittleEndian(writer.GetSpan(4), f.Seq);
                writer.Advance(4);
                return 4;
            }

            public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest) => throw new NotSupportedException();
        }

        /// <summary>Counts outstanding rentals.</summary>
        private sealed class CountingPool : ArrayPool<byte>
        {
            private int _outstanding;
            public int Outstanding => Volatile.Read(ref _outstanding);
            public override byte[] Rent(int minimumLength) { Interlocked.Increment(ref _outstanding); return new byte[Math.Max(16, minimumLength)]; }
            public override void Return(byte[] array, bool clearArray = false) => Interlocked.Decrement(ref _outstanding);
        }

        private Akka.Serialization.Serialization Ser => Sys.Serialization;

        private static IOutboundEnvelope Env(object message) =>
            new OutboundEnvelope(message, "akka://s@h:1/user/sender", "akka://r@h:2/user/recipient", 7, 9);

        private static byte[] Payload(int seq, int size)
        {
            var b = new byte[size];
            BinaryPrimitives.WriteInt32LittleEndian(b, seq);
            return b;
        }

        private byte[] Reference(IOutboundEnvelope e)
        {
            using var w = ArteryEnvelopeCodec.Encode(Ser, OriginUid, e.SenderPath, e.RecipientPath, e.Message, ArteryEnvelopeCodecSpec.DefaultMaxFrameLength, null,
                e.SenderId, e.RecipientId, e.RecipientPathUtf8);
            return w.WrittenSpan.ToArray();
        }

        /// <summary>Splits one element into frames; fails if it does not end on a frame boundary.</summary>
        private static List<byte[]> Frames(ReadOnlySequence<byte> element)
        {
            var bytes = element.ToArray();
            var frames = new List<byte[]>();
            var offset = 0;
            while (offset < bytes.Length)
            {
                (bytes.Length - offset).Should().BeGreaterOrEqualTo(4, "length prefix must not be split");
                var len = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
                (offset + 4 + len).Should().BeLessOrEqualTo(bytes.Length, "frame must not be split across elements");
                frames.Add(bytes.AsSpan(offset, 4 + len).ToArray());
                offset += 4 + len;
            }
            return frames;
        }

        /// <summary>Records what the stage hands over on stop: the envelopes it still held, in order.</summary>
        private static Action<Queue<IOutboundEnvelope>> CarryInto(List<IOutboundEnvelope> carried) =>
            held => { lock (carried) carried.AddRange(held); };

        private (TestPublisher.Probe<IOutboundEnvelope> Pub, TestSubscriber.Probe<ReadOnlySequence<byte>> Sub, List<IOutboundEnvelope> Carried)
            Run(ArrayPool<byte>? pool = null, int maxFrames = 32, long maxBytes = 16 * 1024, bool single = false,
                int? maxFrameLength = null)
        {
            var carried = new List<IOutboundEnvelope>();
            var frameLimit = maxFrameLength ?? ArteryEnvelopeCodecSpec.DefaultMaxFrameLength;
            IGraph<FlowShape<IOutboundEnvelope, ReadOnlySequence<byte>>, NotUsed> stage = single
                ? new ArteryEncodeStage(Ser, OriginUid, LocalAddress, frameLimit, pool)
                : new ArteryBatchEncodeStage(Ser, OriginUid, maxFrames, maxBytes, pool, CarryInto(carried), LocalAddress, frameLimit);
            var (pub, sub) = this.SourceProbe<IOutboundEnvelope>()
                .Via(stage)
                .ToMaterialized(this.SinkProbe<ReadOnlySequence<byte>>(), Keep.Both)
                .Run(Sys.Materializer(ActorMaterializerSettings.Create(Sys).WithInputBuffer(1, 1)));
            return (pub, sub, carried);
        }

        /// <summary>Sends <paramref name="envelopes"/> while downstream has no demand, so all are held.</summary>
        private static async Task HoldAsync(TestPublisher.Probe<IOutboundEnvelope> pub, IEnumerable<IOutboundEnvelope> envelopes)
        {
            foreach (var e in envelopes)
                await pub.SendNextAsync(e);
            await Task.Delay(300); // let the stage itself grab them
        }

        [Fact(DisplayName = "Held envelopes are flushed in order, exactly once, after upstream completes")]
        public async Task Flush_on_upstream_finish()
        {
            var (pub, sub, carried) = Run();
            var envs = Enumerable.Range(0, 5).Select(i => Env(Payload(i, 64))).ToList();
            await sub.EnsureSubscriptionAsync();
            await HoldAsync(pub, envs);
            await pub.SendCompleteAsync();
            await sub.RequestAsync(10);
            var element = await sub.ExpectNextAsync();
            Frames(element).Should().BeEquivalentTo(envs.Select(Reference), o => o.WithStrictOrdering());
            await sub.ExpectCompleteAsync();
            carried.Should().BeEmpty();
        }

        [Theory(DisplayName = "Byte cap: every element holds only whole frames and the concatenation equals per-message encoding")]
        [InlineData(32, 10)]          // 32 small
        [InlineData(32, 1000)]        // crosses 16 KiB mid-batch
        [InlineData(4, 40000)]        // each frame alone exceeds the element target
        [InlineData(32, 16384 - 200)] // near the cap
        public async Task Byte_cap_never_splits_frames(int count, int payloadSize)
        {
            var (pub, sub, carried) = Run();
            var envs = Enumerable.Range(0, count).Select(i => Env(Payload(i, payloadSize))).ToList();
            await sub.EnsureSubscriptionAsync();
            await HoldAsync(pub, envs);
            await pub.SendCompleteAsync();
            var all = new List<byte[]>();
            while (true)
            {
                await sub.RequestAsync(1);
                var ev = await sub.ExpectEventAsync();
                if (ev is TestSubscriber.OnComplete) break;
                var element = ((TestSubscriber.OnNext<ReadOnlySequence<byte>>)ev).Element;
                var frames = Frames(element);
                if (frames.Count > 1)
                    frames.Take(frames.Count - 1).Sum(f => (long)f.Length).Should().BeLessThan(16 * 1024);
                all.AddRange(frames);
            }
            all.Should().BeEquivalentTo(envs.Select(Reference), o => o.WithStrictOrdering());
            carried.Should().BeEmpty();
        }

        public static IEnumerable<object[]> FailurePatterns()
        {
            // One character per message, see Faulty: failing first, middle, last, only, several in a row, all.
            // The last row batches a byte at a time, so a later batch starts with a failure.
            foreach (var pattern in new[] { "T....", "..T..", "....T", "T", "TTTT", ".TT.T.", "..P..", "G.G", "H...", ".H.", "L.L.", ".E.O." })
                yield return new object[] { false, pattern, true, 16 * 1024L };

            // Upstream completes only after the failures were handled.
            foreach (var pattern in new[] { "..T", "TTT" })
                yield return new object[] { false, pattern, false, 16 * 1024L };

            yield return new object[] { false, ".TT.T.", true, 1L };

            foreach (var pattern in new[] { "T....", ".TT.T.", "..P..", "G.G", ".H.", "L.L.", ".E.O." })
                yield return new object[] { true, pattern, true, 16 * 1024L };
        }

        [Theory(DisplayName = "A message that fails to encode costs only itself: survivors go out in order, the stream completes, nothing leaks")]
        [MemberData(nameof(FailurePatterns))]
        public async Task Should_DropOnlyFailingMessages_When_EncodeThrows(bool single, string pattern, bool completeFirst, long maxBytes)
        {
            var pool = new CountingPool();
            var dropped = CreateTestProbe();
            Sys.EventStream.Subscribe(dropped, typeof(Dropped));

            // The frame body is the header and literals plus the payload; measure the first from an ordinary message
            // (minus the 4-byte length field and its 4-byte payload) to size a payload that lands on the limit.
            var overhead = Reference(Env(new Faulty(0, '.'))).Length - 4 - 4;
            var exactPayload = MaxFrameLength - overhead;
            var envs = pattern.Select((mode, i) => Env(new Faulty(i, mode, mode == 'E' ? exactPayload : mode == 'O' ? exactPayload + 1 : 0))).ToList();
            var failures = pattern.Count(c => c != '.' && c != 'E');
            var oversized = pattern.Count(c => c == 'L' || c == 'O');
            var frames = new List<byte[]>();

            await EventFilter.Error(contains: nameof(Faulty)).ExpectAsync(failures, async () =>
            {
                var (pub, sub, carried) = Run(pool, maxBytes: maxBytes, single: single, maxFrameLength: MaxFrameLength);
                await sub.EnsureSubscriptionAsync();
                if (single)
                    await sub.RequestAsync(100);
                if (single)
                    foreach (var e in envs)
                        await pub.SendNextAsync(e);
                else
                    await HoldAsync(pub, envs);
                if (completeFirst)
                    await pub.SendCompleteAsync();
                if (!single)
                    await sub.RequestAsync(100);
                if (!completeFirst)
                    await pub.SendCompleteAsync();

                while (true)
                {
                    var ev = await sub.ExpectEventAsync();
                    if (ev is not TestSubscriber.OnNext<ReadOnlySequence<byte>> next)
                    {
                        ev.Should().BeOfType<TestSubscriber.OnComplete>();
                        break;
                    }

                    frames.AddRange(Frames(next.Element));
                    next.Element.DisposeOwnedSegments();
                }

                carried.Should().BeEmpty();
            });

            var survivors = envs.Where((_, i) => pattern[i] is '.' or 'E').ToList();
            frames.Should().BeEquivalentTo(survivors.Select(Reference), o => o.WithStrictOrdering());
            pool.Outstanding.Should().Be(0, "every rented buffer is returned exactly once, whether its frame failed or not");

            // Pekko publishes Dropped only for an oversized payload.
            (await dropped.ReceiveNAsync(oversized, 5.Seconds()).ToListAsync()).Should().HaveCount(oversized);
            await dropped.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));
        }

        [Fact(DisplayName = "A fatal exception in the middle of a batch fails the stream: earlier frames go out first, later envelopes are handed over, no buffer leaks")]
        public async Task Should_FailStreamAfterEarlierFrames_When_FatalExceptionHitsMidBatch()
        {
            var pool = new CountingPool();
            var (pub, sub, carried) = Run(pool);
            var envs = Enumerable.Range(0, 12).Select(i => i == 5 ? Env(new Poison(i)) : Env(Payload(i, 8))).ToList();
            await sub.EnsureSubscriptionAsync();
            await HoldAsync(pub, envs);
            await sub.RequestAsync(1);
            var element = await sub.ExpectNextAsync();
            await sub.ExpectErrorAsync();
            await AwaitAssertAsync(() => carried.Count.Should().Be(6));

            // Everything before the failing message goes downstream ahead of the failure, and everything
            // after it is kept for the next materialization. Only the failing one is lost.
            Frames(element).Should().BeEquivalentTo(envs.Take(5).Select(Reference), o => o.WithStrictOrdering());
            carried.Should().Equal(envs.Skip(6));
            pool.Outstanding.Should().Be(1, "only the one buffer holding the frames handed downstream is outstanding");
            element.DisposeOwnedSegments();
            pool.Outstanding.Should().Be(0, "buffers rented for envelopes 0..4 must be returned");
        }

        [Fact(DisplayName = "A system message that cannot be encoded still fails the stream, after the frames before it")]
        public async Task Should_FailStream_When_SystemMessageCannotBeEncoded()
        {
            var pool = new CountingPool();
            var (pub, sub, _) = Run(pool, single: true);
            var systemMessage = new SystemMessageEnvelope(new Faulty(1, 'T'), 1, new UniqueAddress(LocalAddress, 1), "akka://r@h:2/user/x");
            await sub.EnsureSubscriptionAsync();
            await sub.RequestAsync(10);
            await pub.SendNextAsync(Env(new Faulty(0, '.')));
            var element = await sub.ExpectNextAsync();
            await pub.SendNextAsync(Env(systemMessage));
            await sub.ExpectErrorAsync();
            element.DisposeOwnedSegments();
            pool.Outstanding.Should().Be(0);
        }

        [Fact(DisplayName = "Kill switch shutdown downstream of the stage while backpressured: held envelopes handed over ahead of the channel")]
        public async Task KillSwitch_trip_while_backpressured()
        {
            var channel = Channel.CreateUnbounded<IOutboundEnvelope>();
            var envs = Enumerable.Range(0, 100).Select(i => Env(Payload(i, 8))).ToList();
            foreach (var e in envs)
                channel.Writer.TryWrite(e);

            var carried = new List<IOutboundEnvelope>();
            var (ks, sub) = ChannelSource.FromReader(channel.Reader)
                .Via(new ArteryBatchEncodeStage(Ser, OriginUid, 32, 16 * 1024, null, CarryInto(carried), LocalAddress, ArteryEnvelopeCodecSpec.DefaultMaxFrameLength))
                .ViaMaterialized(KillSwitches.Single<ReadOnlySequence<byte>>(), Keep.Right)
                .ToMaterialized(this.SinkProbe<ReadOnlySequence<byte>>(), Keep.Both)
                .Run(Sys.Materializer());

            await sub.EnsureSubscriptionAsync();
            await AwaitAssertAsync(() => channel.Reader.Count.Should().BeLessThan(100));
            await Task.Delay(200);
            ks.Shutdown();
            await sub.ExpectCompleteAsync();
            await AwaitAssertAsync(() => carried.Should().NotBeEmpty());
            Output!.WriteLine($"remainingInChannel={channel.Reader.Count} carried={carried.Count}");

            // Dev's per-message stage takes nothing from the channel without demand; the batch stage
            // may take some, but hands them back in order, so carried-over then channel is all 100.
            var kept = new List<IOutboundEnvelope>(carried);
            while (channel.Reader.TryRead(out var e)) kept.Add(e);
            kept.Should().Equal(envs);
        }
    }
}
