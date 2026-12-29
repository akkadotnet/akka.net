//-----------------------------------------------------------------------
// <copyright file="ArteryBatchEncodeStage.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using Akka.Streams;
using Akka.Streams.Stage;

namespace Akka.Remote.Artery
{
    /// <summary>
    /// INTERNAL API.
    ///
    /// Encode stage of the ORDINARY outbound stream that can hand several frames downstream as one
    /// element. While downstream is busy it keeps pulling upstream and holds up to
    /// <c>maxFrames</c> envelopes, still unencoded. On the next downstream pull it encodes held
    /// envelopes in FIFO order into one pooled buffer, stopping once <c>maxBytes</c> is
    /// reached, and pushes that. When downstream is already waiting, the single envelope that
    /// arrives is encoded and pushed at once, exactly as <see cref="ArteryEncodeStage"/> does, so
    /// batches only form while downstream backpressures and no latency is added.
    ///
    /// <para>
    /// Every envelope still passes, one at a time, through every stage upstream of this one (the
    /// queue reader, the test stage and <see cref="OutboundHandshakeStage"/>); this stage never reads
    /// the lane channel itself. It sits upstream of the inner connection restart, so envelopes it
    /// holds while a connection is re-established are pushed, in order, once the new connection
    /// pulls. If the stage stops, fails or is cancelled while holding envelopes, PostStop hands them,
    /// in order, to <c>onStopHolding</c>; the transport reports them as dropped, like the rest of
    /// what the stopped run queued (design.md group 9 rule 3).
    /// </para>
    /// </summary>
    internal sealed class ArteryBatchEncodeStage : GraphStage<FlowShape<IOutboundEnvelope, ReadOnlySequence<byte>>>
    {
        private readonly Func<Akka.Serialization.Serialization> _serializationProvider;
        private readonly long _originUid;
        private readonly int _maxFrames;
        private readonly long _maxBytes;
        private readonly ArrayPool<byte>? _pool;
        private readonly Action<Queue<IOutboundEnvelope>> _onStopHolding;
        private readonly Akka.Actor.Address _localAddress;
        private readonly int _maxFrameLength;
        private readonly RemoteMetricsOn? _remoteMetrics;

        /// <param name="serialization">The sending actor system's serialization extension.</param>
        /// <param name="originUid">The sending system's UID, stamped into every encoded envelope's fixed header.</param>
        /// <param name="maxFrames">Most envelopes held, and so most frames in one pushed element.</param>
        /// <param name="maxBytes">No further frame is added to a pushed element once it holds this many bytes.</param>
        /// <param name="pool">Encode buffer pool; <see langword="null"/> means <see cref="ArrayPool{T}.Shared"/>.</param>
        /// <param name="onStopHolding">Invoked once from PostStop with the envelopes still held, oldest first, if any.</param>
        /// <param name="localAddress">The address a sender given as a path is formatted with.</param>
        /// <param name="maxFrameLength">
        /// The longest frame body this stream may send (the receiver's <c>maximum-frame-size</c> for it). A longer
        /// frame is cut out of the batch like any other message that cannot be encoded.
        /// </param>
        public ArteryBatchEncodeStage(
            Akka.Serialization.Serialization serialization,
            long originUid,
            int maxFrames,
            long maxBytes,
            ArrayPool<byte>? pool,
            Action<Queue<IOutboundEnvelope>> onStopHolding,
            Akka.Actor.Address localAddress,
            int maxFrameLength)
            : this(
                serialization is null
                    ? throw new ArgumentNullException(nameof(serialization))
                    : () => serialization,
                originUid,
                maxFrames,
                maxBytes,
                pool,
                onStopHolding,
                localAddress,
                maxFrameLength)
        {
        }

        /// <summary>
        /// Creates the stage with a <see cref="Akka.Serialization.Serialization"/> provider, read on
        /// every encode, so an already-open stream picks up the instance that
        /// <c>Settings.InjectTopLevelFallback</c> rebuilds.
        /// </summary>
        public ArteryBatchEncodeStage(
            Func<Akka.Serialization.Serialization> serializationProvider,
            long originUid,
            int maxFrames,
            long maxBytes,
            ArrayPool<byte>? pool,
            Action<Queue<IOutboundEnvelope>> onStopHolding,
            Akka.Actor.Address localAddress,
            int maxFrameLength,
            RemoteMetricsOn? remoteMetrics = null)
        {
            _serializationProvider = serializationProvider ?? throw new ArgumentNullException(nameof(serializationProvider));
            _originUid = originUid;
            _maxFrames = maxFrames;
            _maxBytes = maxBytes;
            _pool = pool;
            _onStopHolding = onStopHolding;
            _maxFrameLength = maxFrameLength;
            _remoteMetrics = remoteMetrics;
            _localAddress = localAddress ?? throw new ArgumentNullException(nameof(localAddress));
            Shape = new FlowShape<IOutboundEnvelope, ReadOnlySequence<byte>>(In, Out);
        }

        private Inlet<IOutboundEnvelope> In { get; } = new("ArteryBatchEncode.in");
        private Outlet<ReadOnlySequence<byte>> Out { get; } = new("ArteryBatchEncode.out");

        public override FlowShape<IOutboundEnvelope, ReadOnlySequence<byte>> Shape { get; }

        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this);

        private sealed class Logic : GraphStageLogic, IInHandler, IOutHandler
        {
            private readonly ArteryBatchEncodeStage _stage;
            private readonly Queue<IOutboundEnvelope> _held;

            public Logic(ArteryBatchEncodeStage stage) : base(stage.Shape)
            {
                _stage = stage;
                _held = new Queue<IOutboundEnvelope>(stage._maxFrames);
                SetHandler(stage.In, this);
                SetHandler(stage.Out, this);
            }

            public override void PreStart() => Pull(_stage.In);

            public void OnPush()
            {
                _held.Enqueue(Grab(_stage.In));
                if (IsAvailable(_stage.Out))
                    PushBatch();
                else
                    PullIfRoom();
            }

            public void OnPull()
            {
                if (_held.Count > 0)
                    PushBatch();
            }

            public void OnUpstreamFinish()
            {
                // Held envelopes are flushed by the following pulls; PushBatch completes the stage.
                if (_held.Count == 0)
                    CompleteStage();
            }

            public void OnUpstreamFailure(Exception e) => FailStage(e);

            public void OnDownstreamFinish(Exception cause) => InternalOnDownstreamFinish(cause);

            public override void PostStop()
            {
                if (_held.Count > 0)
                    _stage._onStopHolding(_held);
            }

            private void PushBatch()
            {
                // Every frame of the batch is encoded into one pooled buffer, so a batch allocates one
                // segment rather than one per frame. A message that cannot be encoded is logged and
                // dropped: the codec has cut the writer back to the frames before it, so the frames
                // before and after it still go out, in order.
                var encoded = 0;
                while (_held.Count > 0)
                {
                    var envelope = _held.Dequeue();
                    try
                    {
                        Encode(envelope, append: encoded > 0);
                        encoded++;
                    }
                    catch (Exception e) when (ArteryEncodeFailures.IsDroppable(envelope, e))
                    {
                        ArteryEncodeFailures.Report(Log, _stage._serializationProvider().System, envelope, e);
                        continue;
                    }
                    catch
                    {
                        // A fatal exception (in practice OutOfMemoryException). The frames already encoded go
                        // downstream ahead of the failure, and PostStop reports the envelopes after the
                        // failing one as dropped. The trade-off: the stage now fails in this same turn, where it
                        // used to fail on the next one, so an element upstream had already pushed into this
                        // stage's input slot is cancelled with it and is not reported. Only a process
                        // that is out of memory gets here, and the failing envelope is lost either way.
                        if (encoded > 0)
                            Push(_stage.Out, _writer!.DetachSequence());
                        throw;
                    }

                    if (_writer!.WrittenCount >= _stage._maxBytes)
                        break;
                }

                // Ownership of the encoded buffer moves downstream with the pushed sequence. When every
                // envelope failed there is nothing to push; the stage pulls again below, and still completes
                // if upstream has finished.
                if (encoded > 0)
                    Push(_stage.Out, _writer!.DetachSequence());

                if (!IsClosed(_stage.In))
                    PullIfRoom();
                else if (_held.Count == 0)
                    CompleteStage();
            }

            private void PullIfRoom()
            {
                if (_held.Count < _stage._maxFrames && !HasBeenPulled(_stage.In))
                    Pull(_stage.In);
            }

            // One writer for the life of the stage: a batch's first encode re-arms it, the rest append to it,
            // and the batch detaches its buffer into one segment that owns it.
            private Akka.Serialization.PooledPayloadWriter? _writer;

            private void Encode(IOutboundEnvelope envelope, bool append)
            {
                _writer = ArteryEnvelopeCodec.Encode(
                    _stage._serializationProvider(), _stage._originUid, envelope.SenderPath, envelope.RecipientPath,
                    envelope.Message, _stage._maxFrameLength, _stage._pool, envelope.SenderId, envelope.RecipientId, envelope.RecipientPathUtf8,
                    _writer, envelope.SenderActorPath, _stage._localAddress, append, _stage._remoteMetrics);
            }
        }
    }
}
