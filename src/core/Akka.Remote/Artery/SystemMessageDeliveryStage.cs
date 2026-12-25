//-----------------------------------------------------------------------
// <copyright file="SystemMessageDeliveryStage.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Akka.Dispatch.SysMsg;
using Akka.Event;
using Akka.Streams;
using Akka.Streams.Stage;

namespace Akka.Remote.Artery
{
    /// <summary>
    /// INTERNAL API.
    ///
    /// The association's state for the outbound half of reliable system-message delivery. The
    /// unacknowledged buffer belongs to the current control run, and every stop drains it (design.md
    /// group 9 rule 3). The next sequence number outlives the run: the peer's acker expects the next
    /// number from the same incarnation, so a new run to the same uid goes on from it (rule 5).
    ///
    /// <para>
    /// <b>Concurrency.</b> No locking: the materialize-once gate lets one control run at a time
    /// exist, and the next run starts only after the previous run's stages have stopped, so this
    /// state passes from one single-threaded owner to the next.
    /// </para>
    /// </summary>
    internal sealed class SystemMessageDeliveryState
    {
        /// <summary>Unacknowledged envelopes, in ascending seq order (Ack/Nack pop a prefix).</summary>
        public Queue<(long Seq, IOutboundEnvelope Envelope, DateTime SentAt)> Buffer { get; } = new();

        /// <summary>
        /// The next sequence number to assign within <see cref="CurrentIncarnation"/>. Starts at 1.
        /// </summary>
        public long NextSeq { get; set; } = 1;

        /// <summary>
        /// The <see cref="Artery.AssociationState.Incarnation"/> this state was last reset against.
        /// 0 means never initialized; real incarnations start at 1.
        /// </summary>
        public int CurrentIncarnation { get; set; }

        private int _clearedQuarantineIncarnation;
        private int _queuedForControl;

        /// <summary>System messages in the control queue that no delivery stage has taken yet. Any thread.</summary>
        public int QueuedForControl => Volatile.Read(ref _queuedForControl);

        /// <summary>A system message went into the control queue.</summary>
        public void SystemMessageQueued() => Interlocked.Increment(ref _queuedForControl);

        /// <summary>A system message left the control queue: the stream's source or a drain read it.</summary>
        public void SystemMessageTaken() => Interlocked.Decrement(ref _queuedForControl);

        /// <summary>Numbers <paramref name="message"/> and adds it to <see cref="Buffer"/>. Only its current owner calls this.</summary>
        public OutboundSystemMessageEnvelope Add(ISystemMessage message, string? recipientPath, UniqueAddress localAddress)
        {
            var seq = NextSeq++;
            var envelope = new SystemMessageEnvelope(message, seq, localAddress, recipientPath ?? string.Empty);
            var wrapped = new OutboundSystemMessageEnvelope(envelope, CurrentIncarnation);
            Buffer.Enqueue((seq, wrapped, DateTime.UtcNow));
            return wrapped;
        }

        /// <summary>Hands every buffered envelope to <paramref name="dropped"/>. Only its current owner calls this.</summary>
        public void DropBuffer(Action<IOutboundEnvelope> dropped)
        {
            WaitingForFirstUid = false;
            while (Buffer.Count > 0)
                dropped(Buffer.Dequeue().Envelope);
        }

        /// <summary>
        /// Set while the buffer holds system messages that waited for an address that had never
        /// answered (design.md group 9 rule 12). Their wait does not count toward
        /// give-up-system-message-after: see <see cref="StartGiveUpClockOnFirstUid"/>. Only its current
        /// owner reads or writes this.
        /// </summary>
        public bool WaitingForFirstUid { get; set; }

        /// <summary>
        /// Once the first uid is known, dates the waiting entries from now, so give-up counts only
        /// the time since the address first answered. Returns whether no uid is known yet and entries
        /// still wait, in which case the caller must not give up on them.
        /// </summary>
        public bool StartGiveUpClockOnFirstUid(AssociationState association)
        {
            if (!WaitingForFirstUid)
                return false;
            if (association.UniqueRemoteAddress is null)
                return true;

            WaitingForFirstUid = false;
            var now = DateTime.UtcNow;
            for (var i = Buffer.Count; i > 0; i--)
            {
                var (seq, envelope, _) = Buffer.Dequeue();
                Buffer.Enqueue((seq, envelope, now));
            }
            return false;
        }

        /// <summary>
        /// Whether the current uid is quarantined or closed and this incarnation has not been reset for
        /// that yet. Returns <see langword="true"/> once per incarnation.
        /// </summary>
        public bool ShouldClearForQuarantine(AssociationState association)
        {
            if (association.UniqueRemoteAddress is not { } peer ||
                !(association.IsQuarantined(peer.Uid) || association.IsClosed(peer.Uid)) ||
                association.Incarnation <= _clearedQuarantineIncarnation)
                return false;

            _clearedQuarantineIncarnation = association.Incarnation;
            return true;
        }
    }

    /// <summary>
    /// INTERNAL API.
    ///
    /// Outbound half of reliable system-message delivery (design.md gate G3, "Reliable
    /// system-message delivery"). A <c>GraphStage&lt;FlowShape&lt;IOutboundEnvelope, IOutboundEnvelope&gt;&gt;</c>
    /// materialized ONLY on the CONTROL stream (see <c>ArteryRemoting.RunOutbound</c>),
    /// positioned BETWEEN <see cref="ArteryHeartbeatStage"/> and <see cref="OutboundHandshakeStage"/>
    /// -- upstream of the handshake stage so a freshly-wrapped <see cref="SystemMessageEnvelope"/> is
    /// gated by handshake completion exactly like every other control-stream element (it is held
    /// behind <see cref="OutboundHandshakeStage"/>'s <c>pendingMessage</c> until the association
    /// completes, never dropped).
    ///
    /// <para>
    /// <b>What it does to each element:</b>
    /// <list type="bullet">
    /// <item><description>
    /// <see cref="ISystemMessage"/> payload: assigns the next per-incarnation monotonic sequence
    /// number (starting at 1), wraps it as <see cref="SystemMessageEnvelope"/>
    /// (<c>ackReplyTo</c> = this system's own <see cref="IOutboundContext.LocalAddress"/>), buffers
    /// it (bounded, <c>system-message-buffer-size</c>) for possible resend, and emits the wrapped
    /// envelope downstream.
    /// </description></item>
    /// <item><description>
    /// <see cref="ClearSystemMessageDelivery"/>: intercepted and CONSUMED -- never forwarded to
    /// <c>Out</c>/the encoder. See that type's doc comments for why this is local-only (documented
    /// simplification vs. Pekko).
    /// </description></item>
    /// <item><description>
    /// Anything else (heartbeat, handshake-injected-via-side-channel n/a here, <see cref="Ack"/>/
    /// <see cref="Nack"/> replies generated by this system's OWN <see cref="SystemMessageAckerStage"/>
    /// replying to the peer, quarantine notices): passed through unchanged.
    /// </description></item>
    /// </list>
    /// </para>
    ///
    /// <para>
    /// <b>Ack/Nack consumption (async, cross-thread).</b> <see cref="Ack"/>/<see cref="Nack"/>
    /// REPLIES from the peer arrive on the INBOUND pipeline (a different materialized stream, a
    /// different execution context) and are broadcast via <c>ArteryRemoting</c>'s generic
    /// <see cref="IControlMessageSubscriber"/> mechanism (the same one heartbeat/quarantine use).
    /// This stage's logic subscribes itself (<see cref="IOutboundContext.SubscribeControl"/>) and
    /// bridges into its own single-threaded execution via <c>GetAsyncCallback</c> -- the standard,
    /// safe re-entry mechanism for a <c>GraphStageLogic</c> to be notified from another thread.
    /// </para>
    ///
    /// <para>
    /// <b>INVARIANT 3 -- the #6414 stale-ack guard (MANDATORY).</b> An incoming Ack/Nack is
    /// processed ONLY when its originating uid (decoded from the wire envelope's own header, passed
    /// alongside the message by <c>IControlMessageSubscriber.ControlMessageReceived</c>) equals this
    /// association's CURRENT <see cref="Artery.AssociationState.UniqueRemoteAddress"/> uid. A
    /// mismatch is EITHER a broadcast notification for a totally different association (globally
    /// shared subscription list) OR a late reply from a PRIOR incarnation of THIS association --
    /// either way it must never mutate the unacknowledged buffer or trigger a quarantine. This is the
    /// direct analogue of classic Akka.NET's #6414 fix in <c>AckedSendBuffer&lt;T&gt;.Acknowledge</c>
    /// (there guarded by a <c>CumulativeAck &gt; MaxSeq</c> seq comparison; here guarded structurally
    /// by uid, which Artery's simpler protocol makes possible).
    /// </para>
    ///
    /// <para>
    /// <b>Give-up (buffer overflow OR resend-timeout) -&gt; quarantine, never a silent drop
    /// (invariant 4).</b> If the unacknowledged buffer is full when a new system message arrives, OR
    /// if the resend timer observes the OLDEST unacknowledged entry has been waiting longer than
    /// <c>give-up-system-message-after</c>, this stage reports the buffer as dropped, resets its
    /// delivery state (seqNo back to 1) AND calls <see cref="IOutboundContext.Quarantine"/>. Once quarantined,
    /// <c>ArteryRemoting.Send</c> stops routing FURTHER system messages for this uid at all (see that
    /// method's quarantine gate) -- so the immediate local reset is safe: nothing more will be sent
    /// under the just-given-up incarnation.
    /// </para>
    ///
    /// <para>
    /// <b>Stop (design.md group 9 rule 3).</b> When the run stops, the unacknowledged buffer is
    /// reported as dropped. If it held anything and the peer's uid is known, the peer is quarantined,
    /// as Pekko does: a lost system message (a Watch, a Terminate) leaves the two systems disagreeing.
    /// If it was empty, the next sequence number is kept for the next run to the same uid.
    /// </para>
    ///
    /// <para>
    /// <b>Resend-batch backpressure (documented simplification).</b> The resend timer only starts a
    /// NEW resend cycle when the previous one has fully drained downstream (<c>_outQueue</c> empty)
    /// -- this bounds queued-for-emission memory to at most one buffer's worth at a time, at the cost
    /// of occasionally skipping a tick under sustained backpressure (the NEXT tick will catch up).
    /// </para>
    /// </summary>
    internal sealed class SystemMessageDeliveryStage : GraphStage<FlowShape<IOutboundEnvelope, IOutboundEnvelope>>
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="SystemMessageDeliveryStage"/> class.
        /// </summary>
        /// <param name="context">The outbound association seam (local/remote address, association state, control send/subscribe, quarantine).</param>
        /// <param name="state">The association's delivery state -- see <see cref="SystemMessageDeliveryState"/>.</param>
        /// <param name="bufferCapacity">Maximum unacknowledged <see cref="SystemMessageEnvelope"/>s buffered for resend (<c>system-message-buffer-size</c>).</param>
        /// <param name="resendInterval">How often the whole unacknowledged window is resent (<c>system-message-resend-interval</c>).</param>
        /// <param name="giveUpAfter">How long the OLDEST unacknowledged entry may wait before giving up (<c>give-up-system-message-after</c>).</param>
        public SystemMessageDeliveryStage(IOutboundContext context, SystemMessageDeliveryState state, int bufferCapacity, TimeSpan resendInterval, TimeSpan giveUpAfter)
        {
            if (bufferCapacity <= 0)
                throw new ArgumentOutOfRangeException(nameof(bufferCapacity), bufferCapacity, "must be positive.");
            if (resendInterval <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(resendInterval), resendInterval, "must be positive.");
            if (giveUpAfter <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(giveUpAfter), giveUpAfter, "must be positive.");

            Context = context;
            State = state ?? throw new ArgumentNullException(nameof(state));
            BufferCapacity = bufferCapacity;
            ResendInterval = resendInterval;
            GiveUpAfter = giveUpAfter;
            Shape = new FlowShape<IOutboundEnvelope, IOutboundEnvelope>(In, Out);
        }

        public IOutboundContext Context { get; }

        /// <summary>The association's delivery state -- see <see cref="SystemMessageDeliveryState"/>.</summary>
        public SystemMessageDeliveryState State { get; }

        /// <summary>
        /// Completes when this stage's logic has stopped and reported its buffer. The run's stop handler
        /// waits for it before a new run may use <see cref="State"/>.
        /// </summary>
        public Task Stopped => _stopped.Task;

        private readonly TaskCompletionSource<Done> _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int BufferCapacity { get; }
        public TimeSpan ResendInterval { get; }
        public TimeSpan GiveUpAfter { get; }

        public Inlet<IOutboundEnvelope> In { get; } = new("SystemMessageDelivery.in");
        public Outlet<IOutboundEnvelope> Out { get; } = new("SystemMessageDelivery.out");

        public override FlowShape<IOutboundEnvelope, IOutboundEnvelope> Shape { get; }

        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this);

        private sealed class Logic : TimerGraphStageLogic, IInHandler, IOutHandler, IControlMessageSubscriber
        {
            private const string ResendTimerKey = "SystemMessageDelivery-Resend";

            private readonly SystemMessageDeliveryStage _stage;

            private SystemMessageDeliveryState State => _stage.State;

            /// <summary>Elements queued for emission downstream (pass-through + freshly-wrapped + resend batches).</summary>
            private readonly Queue<IOutboundEnvelope> _outQueue = new();

            private Action<(long OriginUid, object Message)>? _controlCallback;

            /// <summary>Whether the peer had answered a HandshakeReq of ours when this logic last looked.</summary>
            private bool _answered;

            /// <summary>
            /// Set when the peer's answer was reset under a running stream, which happens when the control
            /// connection reconnects (design.md group 9 rule 10). System messages stay in the buffer and
            /// are not emitted until the peer answers again, so a new incarnation at the same address
            /// never acknowledges a number meant for the old one.
            /// </summary>
            private bool _waitingForAnswer;

            public Logic(SystemMessageDeliveryStage stage) : base(stage.Shape)
            {
                _stage = stage;
                SetHandler(stage.In, this);
                SetHandler(stage.Out, this);
            }

            public override void PreStart()
            {
                if (State.CurrentIncarnation == 0)
                    // The association's first control run: adopt the current incarnation.
                    State.CurrentIncarnation = _stage.Context.AssociationState.Incarnation;
                RefreshIncarnation();

                _controlCallback = GetAsyncCallback<(long OriginUid, object Message)>(HandleControlMessage);
                _stage.Context.SubscribeControl(this);
                _answered = _stage.Context.AssociationState.OutboundHandshakeCompleted;
                _stage.Context.SubscribeHandshakeStateChanged(this, GetAsyncCallback(OnHandshakeStateChanged));
                ScheduleRepeatedly(ResendTimerKey, _stage.ResendInterval);
            }

            public override void PostStop()
            {
                _stage.Context.UnsubscribeControl(this);
                _stage.Context.UnsubscribeHandshakeStateChanged(this);

                // A pass-through element (a remote deployment request, say) waiting here was taken from
                // the queue, so the run's drain cannot see it.
                while (_outQueue.Count > 0)
                {
                    var waiting = _outQueue.Dequeue();
                    if (waiting.Message is not SystemMessageEnvelope)
                        _stage.Context.Dropped(waiting);
                }

                // With no uid known, no peer has seen these numbers; the transport decides whether
                // they wait for the address to answer (design.md group 9 rule 12).
                var association = _stage.Context.AssociationState;
                if (association.UniqueRemoteAddress is not { } peer)
                {
                    _stage._stopped.TrySetResult(Done.Instance);
                    return;
                }

                var owed = State.Buffer.Count;
                DropBuffer();
                if (owed > 0 && !_stage.Context.IsTransportTerminating &&
                    !association.IsQuarantined(peer.Uid) && !association.IsClosed(peer.Uid))
                {
                    Log.Warning(
                        "Outbound control stream to [{0}] stopped with {1} system message(s) unacknowledged. " +
                        "Quarantining uid [{2}], because the two systems no longer agree on what was delivered.",
                        _stage.Context.RemoteAddress, owed, peer.Uid);
                    _stage.Context.Quarantine();
                }

                _stage._stopped.TrySetResult(Done.Instance);
            }

            private void OnHandshakeStateChanged()
            {
                RefreshIncarnation();
                RefreshAnswer();
                TryDeliver();
            }

            /// <summary>
            /// Starts waiting when the peer's answer was reset, and sends a HandshakeReq so it answers;
            /// stops waiting and resends the buffer once it has answered.
            /// </summary>
            private void RefreshAnswer()
            {
                var answered = _stage.Context.AssociationState.OutboundHandshakeCompleted;
                if (answered == _answered)
                    return;

                _answered = answered;
                if (!answered)
                {
                    _waitingForAnswer = true;
                    DiscardQueuedSystemMessages();
                    _outQueue.Enqueue(HandshakeReqEnvelope());
                    return;
                }

                if (!_waitingForAnswer)
                    return;

                _waitingForAnswer = false;
                DiscardQueuedSystemMessages();
                foreach (var entry in State.Buffer)
                    _outQueue.Enqueue(entry.Envelope);
            }

            private IOutboundEnvelope HandshakeReqEnvelope() =>
                new OutboundEnvelope(new HandshakeReq(_stage.Context.LocalAddress, _stage.Context.RemoteAddress), null, null);

            /// <summary>Takes the next element to emit. While waiting for an answer, system messages stay in the buffer.</summary>
            private bool TryDequeue(out IOutboundEnvelope element)
            {
                while (_outQueue.Count > 0)
                {
                    element = _outQueue.Dequeue();
                    if (element.Message is not SystemMessageEnvelope)
                        return true;

                    // A copy staged before the answer changed: the buffer holds it, and RefreshAnswer
                    // queues the buffer again once the peer has answered.
                    var wasWaiting = _waitingForAnswer;
                    RefreshAnswer();
                    if (!wasWaiting && !_waitingForAnswer)
                        return true;
                }

                element = null!;
                return false;
            }

            private void DropBuffer() => State.DropBuffer(_stage.Context.Dropped);

            /// <inheritdoc/>
            /// <remarks>
            /// Called from the INBOUND pipeline's execution context (a different thread) -- must not
            /// touch any of this logic's mutable state directly. Bridges via the async callback
            /// obtained in <see cref="PreStart"/>.
            /// </remarks>
            void IControlMessageSubscriber.ControlMessageReceived(long originUid, object message) =>
                _controlCallback?.Invoke((originUid, message));

            private void HandleControlMessage((long OriginUid, object Message) evt)
            {
                RefreshIncarnation();
                // INVARIANT 3 / #6414 stale-ack guard -- see the type-level remarks. A mismatch is
                // silently ignored: it is either irrelevant (a different association's traffic,
                // broadcast globally) or a stale reply from a superseded incarnation of THIS one.
                var currentUid = _stage.Context.AssociationState.UniqueRemoteAddress?.Uid;

                switch (evt.Message)
                {
                    case Ack ack when evt.OriginUid == currentUid:
                        if (AcknowledgesUnsent(ack.SeqNo))
                            break;
                        ProcessAck(ack.SeqNo);
                        break;

                    case Nack nack when evt.OriginUid == currentUid:
                        if (AcknowledgesUnsent(nack.SeqNo))
                            break;
                        ProcessNack(nack.SeqNo);
                        break;
                }

                TryDeliver();
            }

            /// <summary>An Ack/Nack for a seq not yet assigned acknowledges nothing and is ignored.</summary>
            private bool AcknowledgesUnsent(long seqNo)
            {
                if (seqNo < State.NextSeq)
                    return false;

                Log.Debug("Ignoring Ack/Nack [{0}] from [{1}]: next seq to assign is [{2}].", seqNo, _stage.Context.RemoteAddress, State.NextSeq);
                return true;
            }

            private void ProcessAck(long seqNo)
            {
                while (State.Buffer.Count > 0 && State.Buffer.Peek().Seq <= seqNo)
                {
                    State.Buffer.Dequeue();
                    _noProgressNackResent = false;
                }
            }

            /// <summary>True after an immediate resend for a Nack that acknowledged nothing; cleared by progress.</summary>
            private bool _noProgressNackResent;

            private void ProcessNack(long seqNo)
            {
                var progress = false;
                while (State.Buffer.Count > 0 && State.Buffer.Peek().Seq <= seqNo)
                {
                    State.Buffer.Dequeue();
                    progress = true;
                }

                if (progress)
                    _noProgressNackResent = false;

                // Immediate tail resend -- do not wait for the next resend-timer tick. Skipped if a
                // batch is already queued (bounds memory; see the type-level backpressure remarks).
                // A Nack that acknowledged nothing resends immediately only once; further ones wait for the resend timer.
                if (State.Buffer.Count > 0 && _outQueue.Count == 0 && (progress || !_noProgressNackResent))
                {
                    _noProgressNackResent = !progress;
                    foreach (var entry in State.Buffer)
                        _outQueue.Enqueue(entry.Envelope);
                }
            }

            public void OnPush()
            {
                var elem = Grab(_stage.In);
                RefreshIncarnation();

                switch (elem.Message)
                {
                    case ClearSystemMessageDelivery clear:
                        if (clear.Incarnation >= State.CurrentIncarnation)
                            ResetDeliveryState(clear.Incarnation);
                        // Local-only instruction -- never forwarded to Out/the encoder; see
                        // ClearSystemMessageDelivery's type-level remarks.
                        break;

                    case ISystemMessage systemMessage:
                        var association = _stage.Context.AssociationState;
                        if (association.UniqueRemoteAddress is not { } peer ||
                            !(association.IsQuarantined(peer.Uid) || association.IsClosed(peer.Uid)))
                            EnqueueSystemMessage(systemMessage, elem);
                        else
                            _stage.Context.Dropped(elem);
                        break;

                    default:
                        _outQueue.Enqueue(elem);
                        break;
                }

                DeliverOrPull();
            }

            private void EnqueueSystemMessage(ISystemMessage systemMessage, IOutboundEnvelope elem)
            {
                if (State.Buffer.Count >= _stage.BufferCapacity)
                {
                    GiveUp($"unacknowledged system-message buffer overflow (system-message-buffer-size = {_stage.BufferCapacity})");
                    Log.Warning(
                        "Dropping system message of type [{0}] to [{1}]: buffer overflow triggered give-up/quarantine.",
                        systemMessage.GetType(), _stage.Context.RemoteAddress);
                    return;
                }

                _outQueue.Enqueue(State.Add(systemMessage, elem.RecipientPath, _stage.Context.LocalAddress));
            }

            public void OnPull()
            {
                RefreshIncarnation();
                if (TryDequeue(out var element))
                {
                    Push(_stage.Out, element);
                    return;
                }

                if (!IsClosed(_stage.In) && !HasBeenPulled(_stage.In))
                    Pull(_stage.In);
            }

            public void OnUpstreamFinish() => CompleteStage();

            public void OnUpstreamFailure(Exception e) => FailStage(e);

            public void OnDownstreamFinish(Exception cause) => InternalOnDownstreamFinish(cause);

            protected override void OnTimer(object timerKey)
            {
                if (!ResendTimerKey.Equals(timerKey))
                    return;

                RefreshIncarnation();

                if (State.Buffer.Count == 0 || State.StartGiveUpClockOnFirstUid(_stage.Context.AssociationState))
                    return;

                var oldest = State.Buffer.Peek();
                if (DateTime.UtcNow - oldest.SentAt > _stage.GiveUpAfter)
                {
                    GiveUp($"give-up-system-message-after ({_stage.GiveUpAfter}) exceeded waiting for ack of seq [{oldest.Seq}]");
                    return;
                }

                // Only start a fresh resend cycle once the previous one has fully drained, and only
                // once the association is actually established (nothing useful to resend to a peer
                // whose uid isn't known yet -- OutboundHandshakeStage would hold it anyway, but no
                // sense growing _outQueue for it).
                if (_outQueue.Count == 0 && _stage.Context.AssociationState.UniqueRemoteAddress is not null)
                {
                    // While waiting for the peer's answer, ask again instead of resending.
                    if (_waitingForAnswer)
                        _outQueue.Enqueue(HandshakeReqEnvelope());
                    else
                        foreach (var entry in State.Buffer)
                            _outQueue.Enqueue(entry.Envelope);

                    DeliverOrPull();
                }
            }

            private void GiveUp(string reason)
            {
                Log.Warning(
                    "System-message delivery to [{0}] giving up: {1}. Quarantining the association.",
                    _stage.Context.RemoteAddress, reason);
                ResetDeliveryState(State.CurrentIncarnation);
                _stage.Context.Quarantine();
            }

            /// <summary>
            /// Reports the unacknowledged buffer as dropped and resets seqNo to 1. Called for a new
            /// incarnation (<see cref="RefreshIncarnation"/>), a quarantined or closed current uid,
            /// <see cref="ClearSystemMessageDelivery"/> and give-up. Removes staged resends from
            /// <see cref="_outQueue"/> and keeps pass-through control frames.
            /// </summary>
            private void ResetDeliveryState(int incarnation)
            {
                DropBuffer();
                State.NextSeq = 1;
                State.CurrentIncarnation = incarnation;
                _noProgressNackResent = false;
                DiscardQueuedSystemMessages();
            }

            private void DiscardQueuedSystemMessages()
            {
                // Preserve one-time notices and other pass-through frames, but never emit a
                // staged reliable replay belonging to delivery state that has just been reset.
                var count = _outQueue.Count;
                for (var i = 0; i < count; i++)
                {
                    var element = _outQueue.Dequeue();
                    if (element.Message is not SystemMessageEnvelope)
                        _outQueue.Enqueue(element);
                }
            }

            /// <summary>
            /// Detects a remote restart (a genuinely NEW incarnation, i.e. a NEW peer uid completed
            /// a NEW handshake) purely by observing <see cref="Artery.AssociationState.Incarnation"/>
            /// advance -- design.md invariant 2 ("new incarnation -&gt; expected restarts at 1").
            /// Explicit quarantine of the CURRENT (unchanged) uid does NOT advance <c>Incarnation</c>
            /// by itself -- the owner observes the quarantined current UID and resets once for that
            /// incarnation, before replay or emission. Explicit local clears remain supported.
            /// </summary>
            private void RefreshIncarnation()
            {
                var association = _stage.Context.AssociationState;
                if (association.Incarnation != State.CurrentIncarnation)
                    ResetDeliveryState(association.Incarnation);
                if (State.ShouldClearForQuarantine(association))
                    ResetDeliveryState(association.Incarnation);
            }

            private void DeliverOrPull()
            {
                if (_outQueue.Count > 0)
                {
                    if (IsAvailable(_stage.Out) && TryDequeue(out var element))
                        Push(_stage.Out, element);
                    else if (_outQueue.Count == 0 && !IsClosed(_stage.In) && !HasBeenPulled(_stage.In))
                        Pull(_stage.In);
                    return;
                }

                if (!IsClosed(_stage.In) && !HasBeenPulled(_stage.In))
                    Pull(_stage.In);
            }

            /// <summary>
            /// Pushes ONE queued element if <c>Out</c> currently has demand -- used from the async
            /// control-message callback, which runs OUTSIDE the normal push/pull reactive dance.
            /// </summary>
            private void TryDeliver()
            {
                if (IsAvailable(_stage.Out) && TryDequeue(out var element))
                    Push(_stage.Out, element);
            }
        }
    }
}
