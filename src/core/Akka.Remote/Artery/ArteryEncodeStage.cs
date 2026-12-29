//-----------------------------------------------------------------------
// <copyright file="ArteryEncodeStage.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Buffers;
using Akka.IO;
using Akka.Streams;
using Akka.Streams.Stage;

namespace Akka.Remote.Artery
{
    /// <summary>
    /// INTERNAL API.
    ///
    /// Encodes every outbound <see cref="IOutboundEnvelope"/> to its wire frame -- replacing
    /// <c>ArteryRemoting.EncodeOutboundElement</c>'s <c>.Select(...)</c> step, which did
    /// <c>writer.WrittenSpan.ToArray()</c> (an O(frame) alloc + memcpy on EVERY single message)
    /// before disposing the encode writer. This stage instead calls
    /// <see cref="Akka.Serialization.PooledPayloadWriter.Detach"/>: the encoded, POOLED buffer's
    /// ownership moves directly into an <see cref="OwnedSequenceSegment"/> and rides -- zero-copy --
    /// inside the <see cref="ReadOnlySequence{T}"/> this stage pushes.
    ///
    /// <para>
    /// <b>Ownership model (modernize-akka-io-tcp design.md, Decision 8).</b> This stage never
    /// disposes anything itself, on any path -- push, upstream finish, upstream failure, or
    /// downstream finish. It hands the owner off synchronously on every <c>OnPush</c> and is
    /// done with it. Disposal happens exactly once, downstream, by whichever party ends up
    /// responsible for the segment: write-coalescing (<c>Akka.Streams.Implementation.IO.TcpStages.TcpStreamLogic</c>)
    /// buffers it until flushed and disposes it in its own <c>PostStop</c> if the buffer is ever
    /// torn down unflushed, and <c>TcpConnection</c> disposes it once the bytes are proven copied
    /// into the OS write pipe. There is no generation lag and no inference here -- the owner's
    /// lifetime is fully determined by the single segment it rides in.
    /// </para>
    ///
    /// <para>
    /// <b>Why this stage itself needs no backstop.</b> At <c>outbound-lanes = 1</c>, the outbound
    /// stream from this stage's <c>Out</c> down to <c>OutgoingConnection</c>/coalescing is one fused
    /// island (encode -&gt; preamble-concat -&gt; killswitch -&gt; coalescing, no <c>.Async()</c> boundary
    /// in between), so <c>OnPush</c> hands the owner into coalescing's write buffer synchronously, on the
    /// same call -- this stage never holds an owner across handler calls, so there is nothing left for
    /// a teardown path to dispose. At <c>outbound-lanes &gt; 1</c>, this stage's encode output crosses an
    /// asynchronous boundary: the <c>MergeHub</c>'s internal queue sits between each lane's encode and
    /// the shared coalescing sink. Ownership still transfers to exactly one downstream consumer on the
    /// happy path (no double-dispose), but on an abrupt assembly teardown, any elements stranded inside
    /// the hub's queue are NOT returned to their buffer pools and are simply reclaimed by the GC. This
    /// is an accepted, safe trade-off: the bounded memory cost is the hub's per-producer buffer capacity
    /// times the lane count, and no use-after-free is possible since the stranded elements never escape
    /// the queue nor are they read after disposal.
    /// </para>
    /// </summary>
    internal sealed class ArteryEncodeStage : GraphStage<FlowShape<IOutboundEnvelope, ReadOnlySequence<byte>>>
    {
        private readonly Func<Akka.Serialization.Serialization> _serializationProvider;
        private readonly RemoteMetricsOn? _remoteMetrics;

        /// <summary>
        /// Initializes a new instance of the <see cref="ArteryEncodeStage"/> class.
        /// </summary>
        /// <param name="serialization">The sending actor system's <see cref="Akka.Serialization.Serialization"/> extension.</param>
        /// <param name="originUid">The sending system's UID, stamped into every encoded envelope's fixed header.</param>
        /// <param name="localAddress">The address a sender given as a path is formatted with.</param>
        /// <param name="pool">
        /// The <see cref="ArrayPool{T}"/> every encode call rents its buffer from (and downstream
        /// later returns it to). <see langword="null"/> (the default -- always the production value)
        /// means <see cref="ArrayPool{T}.Shared"/>. A non-null value here exists ONLY so a test can
        /// substitute a pool that scribbles over a returned array -- the "poison pool" regression
        /// suite -- turning a lifetime-safety bug into a loud, deterministic assertion failure.
        /// </param>
        /// <param name="maxFrameLength">
        /// The longest frame body this stream may send (the receiver's <c>maximum-frame-size</c> for it). A longer
        /// frame is dropped like any other message that cannot be encoded.
        /// </param>
        public ArteryEncodeStage(Akka.Serialization.Serialization serialization, long originUid,
            Akka.Actor.Address localAddress, int maxFrameLength, ArrayPool<byte>? pool = null)
            : this(
                serialization is null
                    ? throw new ArgumentNullException(nameof(serialization))
                    : () => serialization,
                originUid,
                localAddress,
                maxFrameLength,
                pool)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="ArteryEncodeStage"/> class using a
        /// dynamic <see cref="Akka.Serialization.Serialization"/> provider so config-injection
        /// reloads (<c>Settings.InjectTopLevelFallback</c>) are observed by already-open streams.
        /// </summary>
        public ArteryEncodeStage(
            Func<Akka.Serialization.Serialization> serializationProvider,
            long originUid,
            Akka.Actor.Address localAddress,
            int maxFrameLength,
            ArrayPool<byte>? pool = null,
            RemoteMetricsOn? remoteMetrics = null)
        {
            _serializationProvider = serializationProvider ?? throw new ArgumentNullException(nameof(serializationProvider));
            _remoteMetrics = remoteMetrics;
            OriginUid = originUid;
            Pool = pool;
            MaxFrameLength = maxFrameLength;
            LocalAddress = localAddress ?? throw new ArgumentNullException(nameof(localAddress));
            Shape = new FlowShape<IOutboundEnvelope, ReadOnlySequence<byte>>(In, Out);
        }

        public Akka.Serialization.Serialization Serialization => _serializationProvider();
        public long OriginUid { get; }
        public ArrayPool<byte>? Pool { get; }
        public int MaxFrameLength { get; }

        /// <summary>The address an envelope's <see cref="IOutboundEnvelope.SenderActorPath"/> is formatted with.</summary>
        public Akka.Actor.Address LocalAddress { get; }

        public Inlet<IOutboundEnvelope> In { get; } = new("ArteryEncode.in");
        public Outlet<ReadOnlySequence<byte>> Out { get; } = new("ArteryEncode.out");

        public override FlowShape<IOutboundEnvelope, ReadOnlySequence<byte>> Shape { get; }

        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this);

        private sealed class Logic : GraphStageLogic, IInHandler, IOutHandler
        {
            private readonly ArteryEncodeStage _stage;

            // One writer for the life of the stage: each encode detaches its buffer and the next re-arms it.
            private Akka.Serialization.PooledPayloadWriter? _writer;

            public Logic(ArteryEncodeStage stage) : base(stage.Shape)
            {
                _stage = stage;
                SetHandler(stage.In, this);
                SetHandler(stage.Out, this);
            }

            public void OnPush()
            {
                var elem = Grab(_stage.In);

                // A message that cannot be encoded costs only itself, as in Pekko's Encoder: it is logged and
                // dropped and the stream carries on. ArteryEnvelopeCodec.Encode has already returned its
                // buffer. A system message (or a fatal exception) still fails the stage: the restart is what
                // keeps system message delivery reliable.
                Akka.Serialization.PooledPayloadWriter writer;
                try
                {
                    writer = ArteryEnvelopeCodec.Encode(
                        _stage.Serialization, _stage.OriginUid, elem.SenderPath, elem.RecipientPath, elem.Message, _stage.MaxFrameLength, _stage.Pool,
                        elem.SenderId, elem.RecipientId, elem.RecipientPathUtf8, _writer, elem.SenderActorPath, _stage.LocalAddress,
                        remoteMetrics: _stage._remoteMetrics);
                }
                catch (Exception e) when (ArteryEncodeFailures.IsDroppable(elem, e))
                {
                    ArteryEncodeFailures.Report(Log, _stage.Serialization.System, elem, e);
                    Pull(_stage.In);
                    return;
                }

                _writer = writer;

                // DetachSequence moves the encoded, pooled buffer into one OwnedSequenceSegment that
                // owns the rented array itself -- no WrittenSpan.ToArray() copy and no separate owner
                // object -- and that segment rides, zero-copy, straight into coalescing's write buffer.
                // It spends the writer; the next encode re-arms it.
                Push(_stage.Out, writer.DetachSequence());
            }

            public void OnPull() => Pull(_stage.In);

            public void OnUpstreamFinish() => CompleteStage();

            public void OnUpstreamFailure(Exception e) => FailStage(e);

            public void OnDownstreamFinish(Exception cause) => InternalOnDownstreamFinish(cause);
        }
    }
}
