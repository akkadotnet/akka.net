//-----------------------------------------------------------------------
// <copyright file="AssociationRegistry.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Dispatch.SysMsg;

namespace Akka.Remote.Artery
{
    /// <summary>
    /// INTERNAL API.
    ///
    /// CAS-gated "materialize exactly once" latch for one outbound stream of an
    /// <see cref="Association"/>. A producer enqueues, then starts the stream through this gate if it
    /// is not running; the stop handler of a run resets it once the run has drained (design.md
    /// group 9 rule 3).
    /// </summary>
    internal sealed class MaterializeOnceGate
    {
        private int _started;

        /// <summary>
        /// Whether <see cref="EnsureStarted"/> has started (or finished) materializing a run that has not
        /// stopped yet. One volatile read: the check every send makes.
        /// </summary>
        public bool IsStarted => Volatile.Read(ref _started) != 0;

        /// <summary>
        /// Runs <paramref name="materialize"/> exactly once until the next <see cref="Reset"/>, no matter
        /// how many threads call this concurrently. A throwing callback resets the gate before the
        /// exception propagates, so the next send can try again.
        /// </summary>
        public void EnsureStarted(Action materialize)
        {
            if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
                return;

            try
            {
                materialize();
            }
            catch
            {
                Volatile.Write(ref _started, 0);
                throw;
            }
        }

        /// <summary>
        /// Lets the next <see cref="EnsureStarted"/> call materialize again. Only the stop handler of the
        /// run this gate admitted calls it, after that run has drained.
        /// </summary>
        public void Reset() => Volatile.Write(ref _started, 0);
    }

    /// <summary>
    /// INTERNAL API.
    ///
    /// Owns the lock-free <see cref="AssociationState"/> snapshot for one remote
    /// <see cref="Actor.Address"/>, the CAS retry loops that transition it, AND (G2 transport chunk;
    /// extended at task group 6, "Control Stream") the association's TWO bounded outbound queues
    /// -- ordinary and control -- plus their once-only outbound-stream materialization lifecycles
    /// (design.md Decision 7/9: bounded <c>Channel</c>s owned by the association, not by a stream run;
    /// group 9: a run that stops drains them, and the next send starts a new run).
    ///
    /// <para>
    /// <b>Two independent channels, one per stream (task 6.1).</b> The control channel is
    /// deliberately separate infrastructure from the ordinary channel -- not a priority lane
    /// carved out of the same queue -- so that the ordinary queue filling up can NEVER block or
    /// starve control traffic (design.md "Control stream before lanes" / Decision 5, and the
    /// Invariants section's "quarantine gating at the send-routing layer" / "control stream stays
    /// alive and drainable while quarantined"). Its capacity is intentionally smaller than the
    /// ordinary queue's -- control traffic (handshake, heartbeat, quarantine notice, and reliable
    /// system-message envelopes) is low-volume relative to ordinary user traffic.
    /// <b>GROUP7 RESOLVED (design.md gate G3):</b> design.md Decision 7's control/system overflow
    /// -&gt; QUARANTINE policy is implemented in <c>ArteryRemoting.HandleControlOverflow</c> (called
    /// from both <c>EnqueueControl</c> and <c>EnqueueSystemMessage</c> on a full channel) -- this is
    /// a SEPARATE, much-smaller-capacity overflow point than <c>SystemMessageDeliveryStage</c>'s own
    /// internal unacknowledged-buffer overflow (<c>system-message-buffer-size</c>, default 20000):
    /// the channel here is producer-side backpressure (protects a producing actor thread from a slow
    /// socket), while the stage's buffer is the RELIABILITY window (how long a sent-but-unacked
    /// message may wait before giving up) -- both funnel into the same quarantine outcome.
    /// </para>
    /// </summary>
    internal sealed class Association
    {
        /// <summary>
        /// Default capacity for <see cref="OutboundReader"/>'s bounded channel (Decision 7/9). A
        /// sane constant rather than a new <c>ArterySettings</c>/<c>Remote.conf</c> key -- see the
        /// G2 transport-chunk task report for why.
        /// </summary>
        public const int DefaultOutboundQueueCapacity = 3072;

        /// <summary>
        /// Default capacity for <see cref="ControlReader"/>'s bounded channel -- matches Pekko's
        /// <c>outbound-control-queue-size</c> default. Control traffic (handshake, heartbeat,
        /// quarantine notice, reliable system-message envelopes and their Ack/Nack replies) is
        /// low-volume relative to ordinary user traffic in steady state (design.md task group 6,
        /// task 6.1), but a mass-termination burst (e.g. a large `Terminate()`/CoordinatedShutdown
        /// fanning out thousands of `Unwatch` system messages at once) can legitimately need a MUCH
        /// larger buffer than the old 256 -- that undersized default caused spurious quarantines
        /// against an otherwise healthy peer under exactly that burst. The full asymmetric overflow
        /// policy (control overflow -> quarantine, per Decision 7) is implemented -- see the
        /// type-level "GROUP7 RESOLVED" remarks. Overridable via
        /// <c>akka.remote.artery.advanced.outbound-control-queue-size</c> (<see cref="ArterySettings.OutboundControlQueueSize"/>).
        /// </summary>
        public const int DefaultControlQueueCapacity = 20_000;

        /// <summary>
        /// Default capacity for <see cref="LargeReader"/>'s bounded channel (task 10.2, "Large
        /// Message Stream") -- matches Pekko's <c>outbound-large-message-queue-size</c> default.
        /// This channel is allocated unconditionally, exactly like <see cref="_laneChannels"/>/
        /// <see cref="_controlChannel"/> (task group 6, task 6.1's "factor the shared shape"
        /// precedent) -- whether it is EVER materialized/enqueued to is entirely a transport-layer
        /// decision (<c>ArteryRemoting</c> only routes to it, and only ever calls
        /// <see cref="EnsureLargeOutboundMaterialized"/>, when <see cref="ArterySettings.LargeMessageChannelEnabled"/>
        /// is <see langword="true"/>) -- see design.md task 10.2's gate L remarks for why an
        /// always-allocated-but-never-used bounded channel is behavior-identical to today when the
        /// feature is off. Overridable via
        /// <c>akka.remote.artery.advanced.outbound-large-message-queue-size</c> (<see cref="ArterySettings.OutboundLargeMessageQueueSize"/>).
        /// </summary>
        public const int DefaultLargeQueueCapacity = 256;

        private volatile AssociationState _state;

        // Typed as the IOutboundEnvelope INTERFACE (not the concrete OutboundEnvelope record) so
        // ChannelSource.FromReader(OutboundReader) yields a Source<IOutboundEnvelope, _> that feeds
        // OutboundHandshakeStage's Inlet<IOutboundEnvelope> directly -- no upcast .Select needed
        // between the channel and the handshake stage (design.md Decision 9's ChannelSource.FromReader
        // mandate; see the G3 opening-refactor task report for why the interface, not the concrete
        // type, is the channel's type parameter).
        //
        // <b>Ordinary lanes (outbound-lanes).</b> What used to be a single `_outboundChannel` field
        // is now an ARRAY of independently-bounded channels, one per outbound lane -- Pekko-faithful
        // (Association.scala's `queues` array, `OrdinaryQueueIndex + i`). At the shipping default
        // `outbound-lanes = 1` this array has exactly one element and every existing accessor below
        // (<see cref="OutboundReader"/>, the zero-arg <see cref="TryEnqueueOutbound(IOutboundEnvelope)"/>
        // overload, <see cref="OutboundQueueCount"/>) resolves to lane 0 -- i.e. EXACTLY today's
        // single channel, just addressed through `_laneChannels[0]` instead of a solo field. This is
        // what makes lanes=1 gate B (zero behavioral change) hold at the Association level: nothing
        // observable differs, only the storage shape. <see cref="ArteryRemoting"/> is what decides
        // WHICH lane a given send's envelope lands in (<see cref="SelectLane"/>, cached per
        // <see cref="RemoteActorRef"/>) and which lane(s) a materialized stream reads from.
        private readonly Channel<IOutboundEnvelope>[] _laneChannels;

        private readonly Channel<IOutboundEnvelope> _controlChannel;

        /// <summary>
        /// Bounded channel for the LARGE-MESSAGE outbound stream (task 10.2). Allocated
        /// unconditionally -- see <see cref="DefaultLargeQueueCapacity"/>'s remarks for why an
        /// always-allocated-but-unused channel is harmless when the feature is disabled.
        /// </summary>
        private readonly Channel<IOutboundEnvelope> _largeChannel;

        private readonly MaterializeOnceGate _outboundGate = new();
        private readonly MaterializeOnceGate _controlGate = new();
        private readonly MaterializeOnceGate _largeGate = new();

        /// <summary>
        /// The current run of each outbound stream, or <see langword="null"/> while that stream is not
        /// running. Published before the run materializes, so a stop request racing the
        /// materialization still reaches it; cleared by the run's own stop handler.
        /// </summary>
        private volatile OutboundRun? _ordinaryRun;
        private volatile OutboundRun? _controlRun;
        private volatile OutboundRun? _largeRun;

        // 1 while a quarantined-association stop is scheduled; see TryArmQuarantinedStop.
        private int _quarantinedStopArmed;

        // Monotonic ticks of the last traffic that restarts the quarantined stop's idle clock.
        private long _quarantinedTrafficTicks;

        // 1 once a lost connection of the current outage has been logged at WARNING; see TryClaimOutageWarning.
        private int _outageWarned;

        // Set when the address was given up on before it ever answered; see CanKeepUnansweredSystemMessages.
        private volatile bool _givenUpBeforeUid;

        /// <summary>
        /// The "this materialization has finished writing" task of the CURRENT materialization of
        /// each outbound stream, or <see langword="null"/> if that stream has never been
        /// materialized. Published by <see cref="SetOutboundStreamCompletion"/> at the end of every
        /// materialization; read by <see cref="ArteryRemoting.Shutdown"/> to bound the shutdown
        /// flush (<c>akka.remote.artery.advanced.flush-wait-on-shutdown</c>).
        ///
        /// <para>
        /// The task stored here is the stream's WRITE-side termination watch -- the same task the
        /// reconnect machinery already treats as "this materialization has settled". It resolves
        /// only after the association-owned channel has reported completion (which a
        /// <see cref="System.Threading.Channels.ChannelReader{T}"/> does once its writer is closed
        /// AND its buffer is empty) and every element read out of it has been encoded and pushed
        /// into the TCP connection stage, which hands each write straight to its connection actor.
        /// So awaiting it is exactly "everything this association had accepted is on its way to the
        /// socket". It resolves immediately for an association with nothing left to write, and
        /// never resolves while a backlog is stuck against a dead peer -- which is why the caller
        /// bounds the wait.
        /// </para>
        ///
        /// <para>
        /// A stale task from a torn-down materialization is already completed, so it costs the
        /// flush nothing. <c>volatile</c> for cross-thread visibility: written on the materializing
        /// thread, read on the thread running <see cref="ArteryRemoting.Shutdown"/>.
        /// </para>
        /// </summary>
        private volatile Task? _outboundStreamCompletion;
        private volatile Task? _controlStreamCompletion;
        private volatile Task? _largeStreamCompletion;

        /// <summary>
        /// Consecutive reconnect attempts of each outbound stream (one counter per stream):
        /// incremented via <see cref="RegisterOutboundRestartFault"/> each time a run opens a new
        /// connection after losing one, and reset by <see cref="ResetOutboundRestartFaults"/> when a
        /// connection is ESTABLISHED. Drives <c>ArteryRemoting</c>'s per-outage reconnect-log
        /// cadence (first fault and every Nth attempt at WARNING, the rest at DEBUG, recovery at
        /// INFO). The paired <c>*OutageStartTicks</c> fields capture <see cref="DateTime.UtcNow"/>
        /// at each outage's 0-&gt;1 transition -- DIAGNOSTIC log display only, never asserted-on
        /// timing. <see cref="Interlocked"/> throughout: incremented on termination continuations,
        /// reset on connection-established continuations, different threads.
        /// </summary>
        private int _outboundRestartFaults;
        private int _controlRestartFaults;
        private int _largeRestartFaults;
        private long _outboundOutageStartTicks;
        private long _controlOutageStartTicks;
        private long _largeOutageStartTicks;

        /// <summary>
        /// Set (independently per stream) by <see cref="CompleteOutbound"/>/<see cref="CompleteControlOutbound"/>
        /// -- design.md group 9: "no new run after transport <c>Shutdown()</c>".
        /// <see cref="ArteryRemoting.Shutdown"/> is the only production caller of either
        /// <c>Complete*Outbound</c> method, so observing either flag set means this association's
        /// stream was deliberately torn down for good, and its stop handler keeps the gate latched.
        /// </summary>
        private volatile bool _outboundShutDown;
        private volatile bool _controlShutDown;

        /// <summary>
        /// Set by <see cref="CompleteLargeOutbound"/> -- the LARGE-MESSAGE analog of
        /// <see cref="_outboundShutDown"/>/<see cref="_controlShutDown"/>. See <see cref="IsOutboundShutDown"/>.
        /// </summary>
        private volatile bool _largeShutDown;

        /// <summary>
        /// Outbound reliable system-message delivery state: the current run's unacknowledged buffer,
        /// which every stop drains, and the next sequence number, which carries over to the next run to
        /// the same incarnation. See <see cref="SystemMessageDeliveryState"/>.
        /// </summary>
        private readonly SystemMessageDeliveryState _systemMessageDeliveryState = new();

        /// <summary>
        /// Per-uid "have we already logged a quarantine-drop for this uid" latch (task 6.6:
        /// "log once per association, not per message"). Keyed by uid (not just a single
        /// per-association flag) so a NEW incarnation -- a different uid, possibly quarantined
        /// again in the future -- gets its own fresh unlogged state.
        /// </summary>
        private readonly ConcurrentDictionary<long, bool> _quarantineDropLogged = new();

        private readonly Func<TimeSpan> _monotonicClock;

        // Monotonic ticks of the last heartbeat-triggered quarantine notice; long.MinValue = never.
        private long _lastHeartbeatQuarantineNoticeTicks = long.MinValue;

        /// <summary>
        /// Rate limit for the quarantine notices that heartbeats from a quarantined peer trigger
        /// (see <see cref="InboundQuarantineCheckStage.ShouldNotifyOrigin"/>). Returns
        /// <see langword="true"/> at most once per <paramref name="interval"/>, across every inbound
        /// stream and lane of this association. See #9010.
        /// </summary>
        /// <param name="interval">The minimum time between two heartbeat-triggered notices.</param>
        /// <returns><see langword="true"/> if the caller may send a notice now.</returns>
        public bool TryClaimHeartbeatQuarantineNotice(TimeSpan interval)
        {
            var now = _monotonicClock().Ticks;
            while (true)
            {
                var last = Volatile.Read(ref _lastHeartbeatQuarantineNoticeTicks);
                if (last != long.MinValue && now - last < interval.Ticks)
                    return false;

                if (Interlocked.CompareExchange(ref _lastHeartbeatQuarantineNoticeTicks, now, last) == last)
                    return true;
            }
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="Association"/> class.
        /// </summary>
        /// <param name="remoteAddress">The remote address this association is keyed by.</param>
        /// <param name="outboundQueueCapacity">Capacity of every ordinary-outbound lane channel, PER LANE (see <see cref="DefaultOutboundQueueCapacity"/>).</param>
        /// <param name="controlQueueCapacity">Capacity of the bounded CONTROL outbound channel (see <see cref="DefaultControlQueueCapacity"/>).</param>
        /// <param name="largeQueueCapacity">Capacity of the bounded LARGE-MESSAGE outbound channel (see <see cref="DefaultLargeQueueCapacity"/>).</param>
        /// <param name="outboundLanes">
        /// Number of independent, bounded ordinary-outbound channels this association owns (see
        /// <see cref="_laneChannels"/>'s remarks) -- <c>akka.remote.artery.advanced.outbound-lanes</c>
        /// (<see cref="ArterySettings.OutboundLanes"/>). Defaults to 1 -- today's single-channel
        /// shape (gate B). Clamped to a minimum of 1 defensively; <see cref="ArterySettings"/>
        /// already rejects a configured value below 1 at parse time.
        /// </param>
        /// <param name="monotonicClock">Monotonic clock; injectable for rate-limit tests.</param>
        public Association(
            Address remoteAddress,
            int outboundQueueCapacity = DefaultOutboundQueueCapacity,
            int controlQueueCapacity = DefaultControlQueueCapacity,
            int largeQueueCapacity = DefaultLargeQueueCapacity,
            int outboundLanes = 1,
            Func<TimeSpan>? monotonicClock = null)
        {
            _monotonicClock = monotonicClock ?? (() => Akka.Util.MonotonicClock.Elapsed);
            RemoteAddress = remoteAddress;
            OutboundQueueCapacity = outboundQueueCapacity;
            ControlQueueCapacity = controlQueueCapacity;
            LargeQueueCapacity = largeQueueCapacity;
            OutboundLanes = Math.Max(1, outboundLanes);
            _state = AssociationState.Create();

            _laneChannels = new Channel<IOutboundEnvelope>[OutboundLanes];
            for (var i = 0; i < OutboundLanes; i++)
            {
                _laneChannels[i] = Channel.CreateBounded<IOutboundEnvelope>(new BoundedChannelOptions(outboundQueueCapacity)
                {
                    SingleReader = true,
                    SingleWriter = false,
                    FullMode = BoundedChannelFullMode.Wait
                });
            }

            _controlChannel = Channel.CreateBounded<IOutboundEnvelope>(new BoundedChannelOptions(controlQueueCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });
            _controlReader = new OwedCountingReader(_controlChannel.Reader, _systemMessageDeliveryState);
            _largeChannel = Channel.CreateBounded<IOutboundEnvelope>(new BoundedChannelOptions(largeQueueCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });
        }

        /// <summary>
        /// The remote address this association is keyed by.
        /// </summary>
        public Address RemoteAddress { get; }

        /// <summary>
        /// This association's ORDINARY outbound queue capacity, as constructed (see
        /// <see cref="DefaultOutboundQueueCapacity"/>). Exposed so callers (<c>ArteryRemoting</c>'s
        /// overflow log messages) report the ACTUAL configured capacity rather than a hardcoded
        /// constant -- tests that pass a custom capacity would otherwise see a wrong number in the
        /// log.
        /// </summary>
        public int OutboundQueueCapacity { get; }

        /// <summary>
        /// This association's CONTROL outbound queue capacity, as constructed. See
        /// <see cref="OutboundQueueCapacity"/>.
        /// </summary>
        public int ControlQueueCapacity { get; }

        /// <summary>
        /// This association's LARGE-MESSAGE outbound queue capacity, as constructed (task 10.2).
        /// See <see cref="OutboundQueueCapacity"/>.
        /// </summary>
        public int LargeQueueCapacity { get; }

        /// <summary>
        /// The number of ordinary-outbound lanes this association was constructed with (see
        /// <see cref="_laneChannels"/>) -- <see cref="ArterySettings.OutboundLanes"/>. Always
        /// &gt;= 1. <c>ArteryRemoting</c> uses THIS value (not its own settings snapshot) as the
        /// single source of truth for lane-array bounds, so it can never drift from the actual
        /// shape of this association's channel array.
        /// </summary>
        public int OutboundLanes { get; }

        /// <summary>
        /// The current immutable state snapshot. Safe to read from any thread.
        /// </summary>
        public AssociationState CurrentState => _state;

        /// <summary>
        /// The reading side of this association's bounded ORDINARY outbound queue -- LANE 0.
        /// Consumed by exactly one materialized outbound stream
        /// (<see cref="Akka.Streams.Dsl.ChannelSource.FromReader{T}"/>), per
        /// <see cref="EnsureOutboundMaterialized"/>. At <c>outbound-lanes = 1</c> (the shipping
        /// default) this is the association's ONLY ordinary channel -- i.e. today's shape,
        /// unchanged (gate B). At <c>outbound-lanes &gt; 1</c>, use <see cref="LaneReader"/> to
        /// reach lanes 1..N-1; this property still resolves to lane 0 either way.
        /// </summary>
        public ChannelReader<IOutboundEnvelope> OutboundReader => _laneChannels[0].Reader;

        /// <summary>
        /// The reading side of ordinary-outbound LANE <paramref name="lane"/> (0-based,
        /// &lt; <see cref="OutboundLanes"/>). See <see cref="OutboundReader"/> for lane 0's
        /// equivalent accessor. Only ever called by <c>ArteryRemoting</c>'s lanes-aware
        /// materialization path (<c>outbound-lanes &gt; 1</c>).
        /// </summary>
        public ChannelReader<IOutboundEnvelope> LaneReader(int lane) => _laneChannels[lane].Reader;

        /// <summary>
        /// The reading side of this association's bounded CONTROL outbound queue -- separate
        /// infrastructure from <see cref="OutboundReader"/> (task 6.1). Consumed by exactly one
        /// materialized outbound stream, per <see cref="EnsureControlOutboundMaterialized"/>.
        /// </summary>
        public ChannelReader<IOutboundEnvelope> ControlReader => _controlReader;

        private readonly OwedCountingReader _controlReader;

        /// <summary>
        /// The control queue's reader, which takes each system message it reads off the owed count
        /// (<see cref="IsSystemMessageOwed"/>). Both the stream's source and the drains read through
        /// it, so a system message the run loses after reading it is in flight, not owed.
        /// </summary>
        private sealed class OwedCountingReader : ChannelReader<IOutboundEnvelope>
        {
            private readonly ChannelReader<IOutboundEnvelope> _inner;
            private readonly SystemMessageDeliveryState _delivery;

            public OwedCountingReader(ChannelReader<IOutboundEnvelope> inner, SystemMessageDeliveryState delivery)
            {
                _inner = inner;
                _delivery = delivery;
            }

            public override Task Completion => _inner.Completion;
            public override bool CanCount => _inner.CanCount;
            public override int Count => _inner.Count;
            public override bool CanPeek => _inner.CanPeek;
            public override bool TryPeek(out IOutboundEnvelope item) => _inner.TryPeek(out item!);

            public override bool TryRead(out IOutboundEnvelope item)
            {
                if (!_inner.TryRead(out item!))
                    return false;
                if (item.Message is ISystemMessage)
                    _delivery.SystemMessageTaken();
                return true;
            }

            public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default) =>
                _inner.WaitToReadAsync(cancellationToken);
        }

        /// <summary>
        /// The reading side of this association's bounded LARGE-MESSAGE outbound queue (task
        /// 10.2) -- separate infrastructure from <see cref="OutboundReader"/>/<see cref="ControlReader"/>.
        /// Consumed by exactly one materialized outbound stream, per <see cref="EnsureLargeOutboundMaterialized"/>
        /// -- only ever materialized by <c>ArteryRemoting</c> when <see cref="ArterySettings.LargeMessageChannelEnabled"/>
        /// is <see langword="true"/>.
        /// </summary>
        public ChannelReader<IOutboundEnvelope> LargeReader => _largeChannel.Reader;

        /// <summary>
        /// Whether <see cref="EnsureOutboundMaterialized"/> has already started (or finished)
        /// materializing this association's ORDINARY outbound stream. A cheap check callers can
        /// use to skip allocating a materialize callback on the (post-first-call) steady-state path.
        /// </summary>
        public bool IsOutboundMaterialized => _outboundGate.IsStarted;

        /// <summary>
        /// Whether <see cref="EnsureControlOutboundMaterialized"/> has already started (or
        /// finished) materializing this association's CONTROL outbound stream.
        /// </summary>
        public bool IsControlOutboundMaterialized => _controlGate.IsStarted;

        /// <summary>
        /// Whether <see cref="EnsureLargeOutboundMaterialized"/> has already started (or
        /// finished) materializing this association's LARGE-MESSAGE outbound stream (task 10.2).
        /// </summary>
        public bool IsLargeOutboundMaterialized => _largeGate.IsStarted;

        /// <summary>See <see cref="_systemMessageDeliveryState"/>.</summary>
        public SystemMessageDeliveryState SystemMessageDeliveryState => _systemMessageDeliveryState;

        private InboundSequenceEntry? _inboundSequence;

        /// <summary>
        /// The receiver-side system-message expectation for peer incarnation <paramref name="uid"/>. One entry per
        /// association: a new incarnation replaces the previous one's entry, so nothing is kept for dead peers.
        /// </summary>
        public InboundSequenceEntry InboundSequenceFor(long uid)
        {
            while (true)
            {
                var current = Volatile.Read(ref _inboundSequence);
                if (current != null && current.Uid == uid)
                    return current;

                var fresh = new InboundSequenceEntry(uid);
                if (ReferenceEquals(Interlocked.CompareExchange(ref _inboundSequence, fresh, current), current))
                    return fresh;
            }
        }

        /// <summary>
        /// Whether this association's ORDINARY outbound stream has been permanently torn down by
        /// <see cref="CompleteOutbound"/> (transport <see cref="ArteryRemoting.Shutdown"/>) -- design.md
        /// group 9's restart guard.
        /// </summary>
        public bool IsOutboundShutDown => _outboundShutDown;

        /// <summary>
        /// Whether this association's CONTROL outbound stream has been permanently torn down by
        /// <see cref="CompleteControlOutbound"/>. See <see cref="IsOutboundShutDown"/>.
        /// </summary>
        public bool IsControlShutDown => _controlShutDown;

        /// <summary>
        /// Whether this association's LARGE-MESSAGE outbound stream has been permanently torn
        /// down by <see cref="CompleteLargeOutbound"/> (task 10.2). See <see cref="IsOutboundShutDown"/>.
        /// </summary>
        public bool IsLargeShutDown => _largeShutDown;

        /// <summary>
        /// Resets the ORDINARY outbound stream's materialize-once gate so the next
        /// <see cref="EnsureOutboundMaterialized"/> call starts a new run.
        /// </summary>
        public void ResetOutboundGate() => _outboundGate.Reset();

        /// <summary>
        /// Resets the CONTROL outbound stream's materialize-once gate. See <see cref="ResetOutboundGate"/>.
        /// </summary>
        public void ResetControlGate() => _controlGate.Reset();

        /// <summary>
        /// Resets the LARGE-MESSAGE outbound stream's materialize-once gate (task 10.2). See
        /// <see cref="ResetOutboundGate"/>.
        /// </summary>
        public void ResetLargeGate() => _largeGate.Reset();

        /// <summary>
        /// Publishes <paramref name="run"/> as the current run of its stream. Called before the run
        /// materializes, so <see cref="StopRun"/> reaches a run that is still starting.
        /// </summary>
        public void SetRun(OutboundRun run)
        {
            switch (run.StreamId)
            {
                case ArteryStreamId.Control:
                    _controlRun = run;
                    break;
                case ArteryStreamId.Large:
                    _largeRun = run;
                    break;
                default:
                    _ordinaryRun = run;
                    break;
            }
        }

        /// <summary>Forgets <paramref name="run"/> if it is still the current run of its stream.</summary>
        public void ClearRun(OutboundRun run)
        {
            switch (run.StreamId)
            {
                case ArteryStreamId.Control:
                    Interlocked.CompareExchange(ref _controlRun, null, run);
                    break;
                case ArteryStreamId.Large:
                    Interlocked.CompareExchange(ref _largeRun, null, run);
                    break;
                default:
                    Interlocked.CompareExchange(ref _ordinaryRun, null, run);
                    break;
            }
        }

        /// <summary>
        /// Stops the current run of <paramref name="streamId"/>, if any. Its stop handler drains what it
        /// queued and held, so nothing is kept for the next run (design.md group 9 rule 2).
        /// </summary>
        /// <returns>Whether a run was running.</returns>
        public bool StopRun(ArteryStreamId streamId, Exception reason)
        {
            var run = CurrentRun(streamId);
            run?.Stop(reason);
            return run is not null;
        }

        /// <summary>The current run of <paramref name="streamId"/>, or <see langword="null"/>.</summary>
        public OutboundRun? CurrentRun(ArteryStreamId streamId) => streamId switch
        {
            ArteryStreamId.Control => _controlRun,
            ArteryStreamId.Large => _largeRun,
            _ => _ordinaryRun
        };

        /// <summary>
        /// Stops each message run whose handshake completed against a uid other than the current one
        /// (<paramref name="installed"/> if none): what it queued was meant for an incarnation that has
        /// gone (design.md group 9 rule 6). A run still waiting for its answer goes on to the new one.
        /// The current uid is read now, so a late call for an older uid leaves a newer run alone.
        /// </summary>
        public void StopMessageRunsNotFor(long installed)
        {
            var current = CurrentState.UniqueRemoteAddress?.Uid ?? installed;
            StopIfNotFor(_ordinaryRun, current);
            StopIfNotFor(_largeRun, current);
        }

        internal static void StopIfNotFor(OutboundRun? run, long uid)
        {
            if (run?.HandshakeUid is { } handshaked && handshaked != 0 && handshaked != uid)
                run.Stop(new OutboundStreamStoppedException(
                    $"uid [{handshaked}] was replaced by a new incarnation with uid [{uid}]"));
        }

        /// <summary>Stops every outbound stream of this association. See <see cref="StopRun"/>.</summary>
        /// <returns>Whether any run was running.</returns>
        public bool StopAllRuns(Exception reason)
        {
            var stopped = StopRun(ArteryStreamId.Ordinary, reason);
            stopped |= StopRun(ArteryStreamId.Large, reason);
            stopped |= StopRun(ArteryStreamId.Control, reason);
            return stopped;
        }

        /// <summary>
        /// Arms the stop of a quarantined association's streams. Returns <see langword="false"/> while a
        /// stop is already scheduled, so a burst of sends to a quarantined peer schedules one timer.
        /// </summary>
        public bool TryArmQuarantinedStop() => Interlocked.CompareExchange(ref _quarantinedStopArmed, 1, 0) == 0;

        /// <summary>
        /// The quarantined uid's idle time counts from now. Called when the uid is quarantined and when
        /// anything arrives from it; never for what this side sends (design.md group 9 rule 8).
        /// </summary>
        public void RestartQuarantinedIdle() => Interlocked.Exchange(ref _quarantinedTrafficTicks, _monotonicClock().Ticks);

        /// <summary>How long since <see cref="RestartQuarantinedIdle"/> was last called.</summary>
        public TimeSpan QuarantinedIdle => TimeSpan.FromTicks(_monotonicClock().Ticks - Interlocked.Read(ref _quarantinedTrafficTicks));

        /// <summary>
        /// Whether the caller logs this outage's lost connection at WARNING: true for the first stream
        /// of the association to lose one, until a connection is established again. The other attempts
        /// log at DEBUG.
        /// </summary>
        public bool TryClaimOutageWarning() => Interlocked.CompareExchange(ref _outageWarned, 1, 0) == 0;

        /// <summary>A connection was established: the next loss starts a new outage.</summary>
        public void EndOutage() => Volatile.Write(ref _outageWarned, 0);

        /// <summary>Records that the address was given up on (a quarantine without a uid) before it answered.</summary>
        public void GiveUpBeforeUid() => _givenUpBeforeUid = true;

        /// <summary>
        /// The system messages that waited when the address was given up on have been dropped: later
        /// ones may wait again (design.md group 9 rule 12).
        /// </summary>
        public void ClearGiveUpBeforeUid() => _givenUpBeforeUid = false;

        /// <summary>
        /// Whether system messages to this address may wait, with nothing running, for it to answer a
        /// handshake for the first time (design.md group 9 rule 12): no uid is known, and nothing has
        /// closed, quarantined or given up on the address.
        /// </summary>
        public bool CanKeepUnansweredSystemMessages =>
            CurrentState is { UniqueRemoteAddress: null } state && state.QuarantinedUids.IsEmpty &&
            state.ClosedUids.IsEmpty && !_givenUpBeforeUid;

        /// <summary>Called by the scheduled stop when it runs; see <see cref="TryArmQuarantinedStop"/>.</summary>
        public void DisarmQuarantinedStop() => Interlocked.Exchange(ref _quarantinedStopArmed, 0);

        /// <summary>
        /// Publishes the write-side completion task of <paramref name="streamId"/>'s current
        /// materialization so <see cref="ArteryRemoting.Shutdown"/> can wait on it while flushing
        /// -- see <see cref="_outboundStreamCompletion"/>. Called by the transport at the end of
        /// every (re-)materialization; the previous materialization's task is simply replaced.
        /// </summary>
        public void SetOutboundStreamCompletion(ArteryStreamId streamId, Task completion)
        {
            switch (streamId)
            {
                case ArteryStreamId.Control:
                    _controlStreamCompletion = completion;
                    break;
                case ArteryStreamId.Large:
                    _largeStreamCompletion = completion;
                    break;
                default:
                    _outboundStreamCompletion = completion;
                    break;
            }
        }

        /// <summary>
        /// Adds every currently-published outbound stream completion task (see
        /// <see cref="SetOutboundStreamCompletion"/>) to <paramref name="destination"/>. A stream
        /// that has never been materialized contributes nothing -- there is no writer to wait for,
        /// and whatever sits in its channel is accounted by the shutdown drain.
        /// </summary>
        public void CollectOutboundStreamCompletions(List<Task> destination)
        {
            if (_outboundStreamCompletion is { } outbound)
                destination.Add(outbound);
            if (_controlStreamCompletion is { } control)
                destination.Add(control);
            if (_largeStreamCompletion is { } large)
                destination.Add(large);
        }

        /// <summary>
        /// Records one FAULTED restart attempt of <paramref name="streamId"/>'s outbound stream and
        /// returns the new consecutive count (1 = first fault of a fresh outage). On the 0-&gt;1
        /// transition the outage's start timestamp is captured -- exactly one caller ever observes
        /// that transition (<see cref="Interlocked.Increment(ref int)"/> returns 1 to a single
        /// thread), so the timestamp write is single-writer. See <see cref="_outboundRestartFaults"/>.
        /// </summary>
        public int RegisterOutboundRestartFault(ArteryStreamId streamId)
        {
            switch (streamId)
            {
                case ArteryStreamId.Control:
                    return RegisterRestartFault(ref _controlRestartFaults, ref _controlOutageStartTicks);
                case ArteryStreamId.Large:
                    return RegisterRestartFault(ref _largeRestartFaults, ref _largeOutageStartTicks);
                default:
                    return RegisterRestartFault(ref _outboundRestartFaults, ref _outboundOutageStartTicks);
            }
        }

        private static int RegisterRestartFault(ref int counter, ref long outageStartTicks)
        {
            var attempt = Interlocked.Increment(ref counter);
            if (attempt == 1)
                Interlocked.Exchange(ref outageStartTicks, DateTime.UtcNow.Ticks);
            return attempt;
        }

        internal int OutboundRestartFaultCount(ArteryStreamId streamId) => streamId switch
        {
            ArteryStreamId.Control => Volatile.Read(ref _controlRestartFaults),
            ArteryStreamId.Large => Volatile.Read(ref _largeRestartFaults),
            _ => Volatile.Read(ref _outboundRestartFaults)
        };

        /// <summary>
        /// How long <paramref name="streamId"/>'s current outage has been going, measured from the
        /// timestamp <see cref="RegisterOutboundRestartFault"/> captured on its first fault.
        /// DIAGNOSTIC display only (log text) -- see <see cref="_outboundRestartFaults"/>.
        /// <see cref="TimeSpan.Zero"/> when no outage has ever been recorded.
        /// </summary>
        public TimeSpan OutboundOutageDuration(ArteryStreamId streamId)
        {
            var startTicks = streamId switch
            {
                ArteryStreamId.Control => Interlocked.Read(ref _controlOutageStartTicks),
                ArteryStreamId.Large => Interlocked.Read(ref _largeOutageStartTicks),
                _ => Interlocked.Read(ref _outboundOutageStartTicks)
            };
            return startTicks == 0 ? TimeSpan.Zero : TimeSpan.FromTicks(Math.Max(0, DateTime.UtcNow.Ticks - startTicks));
        }

        /// <summary>
        /// Resets <paramref name="streamId"/>'s consecutive-fault count (a subsequent
        /// materialization ESTABLISHED its TCP connection -- the outage is over) and returns the
        /// count that had accumulated, so the caller can report a genuine recovery (nonzero)
        /// exactly once. See <see cref="_outboundRestartFaults"/>.
        /// </summary>
        public int ResetOutboundRestartFaults(ArteryStreamId streamId)
        {
            switch (streamId)
            {
                case ArteryStreamId.Control:
                    return Interlocked.Exchange(ref _controlRestartFaults, 0);
                case ArteryStreamId.Large:
                    return Interlocked.Exchange(ref _largeRestartFaults, 0);
                default:
                    return Interlocked.Exchange(ref _outboundRestartFaults, 0);
            }
        }

        /// <summary>
        /// Whether <paramref name="streamId"/>'s queue holds anything. A run's stop handler checks this
        /// after resetting the gate: a send that raced the stop starts the next run (design.md group 9
        /// rule 3).
        /// </summary>
        public bool HasQueued(ArteryStreamId streamId) => streamId switch
        {
            ArteryStreamId.Control => _controlChannel.Reader.Count > 0,
            ArteryStreamId.Large => _largeChannel.Reader.Count > 0,
            _ => Array.Exists(_laneChannels, channel => channel.Reader.Count > 0)
        };

        /// <summary>
        /// Whether a system message waits in the control queue or for its acknowledgement. The control
        /// connection retries without limit while one does (design.md group 9 rule 1). Called only on
        /// the control stream's own thread.
        /// </summary>
        public bool IsSystemMessageOwed =>
            SystemMessageDeliveryState.QueuedForControl > 0 || SystemMessageDeliveryState.Buffer.Count > 0;

        /// <summary>Hands everything in <paramref name="streamId"/>'s queue to <paramref name="onDrained"/>.</summary>
        public void Drain(ArteryStreamId streamId, Action<IOutboundEnvelope> onDrained)
        {
            switch (streamId)
            {
                case ArteryStreamId.Control:
                    DrainControlToDropped(onDrained);
                    break;
                case ArteryStreamId.Large:
                    DrainLargeToDropped(onDrained);
                    break;
                default:
                    DrainOutboundToDropped(onDrained);
                    break;
            }
        }

        /// <summary>
        /// Attempts to enqueue <paramref name="element"/> onto ordinary-outbound LANE 0. Non-blocking
        /// (<see cref="ChannelWriter{T}.TryWrite"/>) -- NEVER awaits/blocks a producing actor thread
        /// on a slow remote (Decision 7). Returns <see langword="false"/> when the bounded queue is
        /// full; the caller (<c>ArteryRemoting</c>) applies the overflow policy (ordinary messages ->
        /// dead letters). Back-compat convenience overload for callers that do not route by lane
        /// (direct-<see cref="Association"/> unit tests; always correct at <c>outbound-lanes = 1</c>,
        /// where lane 0 is the association's ONLY ordinary channel). <c>ArteryRemoting</c>'s
        /// production send path always uses the lane-indexed overload below.
        /// </summary>
        public bool TryEnqueueOutbound(IOutboundEnvelope element) => TryEnqueueOutbound(element, 0);

        /// <summary>
        /// Attempts to enqueue <paramref name="element"/> onto ordinary-outbound LANE
        /// <paramref name="lane"/> (0-based, &lt; <see cref="OutboundLanes"/>) -- the lane-routing
        /// counterpart <c>ArteryRemoting.EnqueueOutbound</c> uses once it has resolved (and cached,
        /// per <see cref="SelectLane"/>) which lane a given send belongs on. Same non-blocking/
        /// overflow discipline as <see cref="TryEnqueueOutbound(IOutboundEnvelope)"/>.
        /// </summary>
        public bool TryEnqueueOutbound(IOutboundEnvelope element, int lane) => _laneChannels[lane].Writer.TryWrite(element);

        /// <summary>
        /// Deterministically selects which ordinary-outbound lane a message to
        /// <paramref name="recipientUid"/> should ride, Pekko-faithful (<c>Association.selectQueue</c>,
        /// <c>Association.scala:476-505</c>: <c>OrdinaryQueueIndex + math.abs(r.path.uid % outboundLanes)</c>)
        /// -- SAME recipient always resolves to the SAME lane (preserves per-recipient ordering),
        /// distinct recipients spread across every configured lane.
        ///
        /// <para>
        /// <b>Unsigned arithmetic, not <c>Math.Abs</c> (deliberate deviation from Pekko's literal
        /// formula).</b> Pekko's Scala <c>uid: Int</c> is 32-bit and its formula is
        /// <c>abs(uid % lanes)</c>; this port's <see cref="Akka.Actor.ActorPath.Uid"/> is a 64-bit
        /// <see langword="long"/>, and <c>Math.Abs(long.MinValue)</c> throws
        /// <see cref="OverflowException"/> (the exact edge <c>Math.Abs(int.MinValue)</c> has in the
        /// 32-bit case) -- an extremely unlikely but real uid value (actor incarnation uids are
        /// pseudo-random <see langword="long"/>s) would crash every send to that one recipient.
        /// Reinterpreting the signed uid's bits as <see langword="ulong"/> before the modulo sidesteps
        /// the overflow entirely (no throw for ANY input) while still deterministically mapping every
        /// uid into <c>[0, lanes)</c> -- functionally equivalent to "abs mod lanes" for partitioning
        /// purposes, just crash-proof.
        /// </para>
        ///
        /// <para>
        /// The uid is multiplied by a 64-bit odd constant and the high 32 bits of the product are
        /// taken before the modulo. Under Artery, actor UIDs come from a per-system counter, so actors
        /// created in a repeating pattern (an actor and its peer, created in turn) have UIDs with a
        /// fixed stride; a plain <c>uid % lanes</c> would put all of them on the same few lanes.
        /// The same uid always maps to the same lane, so per-recipient ordering is unchanged; the
        /// cost is one multiply and a shift per send.
        /// </para>
        /// </summary>
        public static int SelectLane(long recipientUid, int lanes) =>
            lanes <= 1 ? 0 : (int)((unchecked((ulong)recipientUid * 0x9E3779B97F4A7C15UL) >> 32) % (ulong)lanes);

        /// <summary>
        /// The lane for a message that carries both a sender and a recipient id, on the outbound
        /// side and on the inbound reader alike: a mix of the two ids, so one pair's messages always
        /// share a lane while different senders to the same recipient spread across lanes.
        /// </summary>
        public static int SelectPairLane(long senderId, long recipientId, int lanes) =>
            SelectLane(unchecked(senderId * -7046029254386353131L + recipientId), lanes);

        /// <summary>
        /// Attempts to enqueue <paramref name="element"/> for the CONTROL outbound stream to send.
        /// Non-blocking, same discipline as <see cref="TryEnqueueOutbound(IOutboundEnvelope)"/>. See the type-level
        /// remarks on <see cref="DefaultControlQueueCapacity"/> for the GROUP7 overflow-policy note.
        /// </summary>
        public bool TryEnqueueControl(IOutboundEnvelope element)
        {
            if (element.Message is not ISystemMessage)
                return _controlChannel.Writer.TryWrite(element);

            // Counted before the write, so the reader can never take it off the count first.
            SystemMessageDeliveryState.SystemMessageQueued();
            if (_controlChannel.Writer.TryWrite(element))
                return true;
            SystemMessageDeliveryState.SystemMessageTaken();
            return false;
        }

        /// <summary>
        /// The control stream's last check before encoding. A closed peer gets nothing but a handshake
        /// request; a reliable envelope numbered for another incarnation, or for a quarantined current uid,
        /// is not sent; a quarantine notice for a uid that a new incarnation replaced is not sent.
        /// </summary>
        public bool ShouldSendControl(IOutboundEnvelope element)
        {
            if (CurrentState.IsCurrentPeerClosed && element.Message is not HandshakeReq)
                return false;

            // A handshake can already hold a reliable envelope when quarantine is published.
            // The delivery owner cannot retract that element; reject it at the final wire gate.
            if (element.Message is SystemMessageEnvelope)
            {
                var association = CurrentState;
                // Numbered for a peer that has since restarted: the new one would take it as its own sequence (#9032).
                if (element is OutboundSystemMessageEnvelope numbered && numbered.Incarnation != association.Incarnation)
                    return false;
                return !(association.UniqueRemoteAddress is { } current && association.IsQuarantined(current.Uid));
            }
            if (element.Message is not ArteryQuarantined notification)
                return true;
            return !(CurrentState.UniqueRemoteAddress is { } peer && peer.Uid != notification.QuarantinedUid);
        }

        /// <summary>
        /// Attempts to enqueue <paramref name="element"/> for the LARGE-MESSAGE outbound stream to
        /// send (task 10.2). Non-blocking, same discipline as <see cref="TryEnqueueOutbound(IOutboundEnvelope)"/>.
        /// Overflow is a soft drop (<c>ArteryRemoting</c> publishes <see cref="Akka.Event.Dropped"/>),
        /// never a quarantine -- large-message traffic follows the ORDINARY overflow policy, not
        /// control's.
        /// </summary>
        public bool TryEnqueueLarge(IOutboundEnvelope element) => _largeChannel.Writer.TryWrite(element);

        /// <summary>
        /// The number of elements CURRENTLY buffered in ordinary-outbound LANE 0, awaiting a
        /// consumer. Test-observability surface added for design.md task 8.5 ("slow receiver tests
        /// proving queues do not grow unbounded") -- <c>System.Threading.Channels</c>' bounded
        /// channel implementation supports O(1) <see cref="ChannelReader{T}.Count"/>, so this is
        /// cheap enough to sample repeatedly from a test without perturbing the property under
        /// test. See <see cref="LaneQueueCount"/>
        /// for lanes 1..N-1.
        /// </summary>
        public int OutboundQueueCount => _laneChannels[0].Reader.Count;

        /// <summary>
        /// The LANE-indexed analog of <see cref="OutboundQueueCount"/>: the number of elements
        /// CURRENTLY buffered in ordinary-outbound LANE <paramref name="lane"/>. See
        /// <see cref="OutboundQueueCount"/>'s remarks.
        /// </summary>
        public int LaneQueueCount(int lane) => _laneChannels[lane].Reader.Count;

        /// <summary>
        /// The CONTROL-channel analog of <see cref="OutboundQueueCount"/>. See its remarks.
        /// </summary>
        public int ControlQueueCount => _controlChannel.Reader.Count;

        /// <summary>
        /// The LARGE-MESSAGE-channel analog of <see cref="OutboundQueueCount"/> (task 10.2). See
        /// its remarks.
        /// </summary>
        public int LargeQueueCount => _largeChannel.Reader.Count;

        /// <summary>
        /// Ensures this association's ORDINARY outbound stream is materialized exactly once, no
        /// matter how many threads call this concurrently. The callback is supplied by the
        /// transport (<c>ArteryRemoting</c>), which owns the Tcp extension / materializer / settings
        /// this pure state type deliberately does not know about.
        /// </summary>
        public void EnsureOutboundMaterialized(Action<Association> materialize) =>
            _outboundGate.EnsureStarted(() => materialize(this));

        /// <summary>
        /// Ensures this association's CONTROL outbound stream is materialized exactly once, no
        /// matter how many threads call this concurrently. See <see cref="EnsureOutboundMaterialized"/>.
        /// </summary>
        public void EnsureControlOutboundMaterialized(Action<Association> materialize) =>
            _controlGate.EnsureStarted(() => materialize(this));

        /// <summary>
        /// Ensures this association's LARGE-MESSAGE outbound stream is materialized exactly once
        /// (task 10.2), no matter how many threads call this concurrently. See
        /// <see cref="EnsureOutboundMaterialized"/>. Only ever called by <c>ArteryRemoting</c>
        /// when <see cref="ArterySettings.LargeMessageChannelEnabled"/> is <see langword="true"/>.
        /// </summary>
        public void EnsureLargeOutboundMaterialized(Action<Association> materialize) =>
            _largeGate.EnsureStarted(() => materialize(this));

        /// <summary>
        /// Marks EVERY ordinary-outbound lane channel complete (no further writes accepted) so
        /// their materialized <see cref="Akka.Streams.Dsl.ChannelSource.FromReader{T}"/> consumers
        /// all finish gracefully. Called on transport shutdown -- also latches
        /// <see cref="IsOutboundShutDown"/> so design.md group 9's reconnect logic never
        /// re-materializes this stream again. At <c>outbound-lanes = 1</c> this completes exactly
        /// the one lane channel that exists (gate B: unchanged).
        /// </summary>
        public void CompleteOutbound()
        {
            foreach (var laneChannel in _laneChannels)
                laneChannel.Writer.TryComplete();

            _outboundShutDown = true;
        }

        /// <summary>
        /// Marks the CONTROL outbound channel complete. See <see cref="CompleteOutbound"/>.
        /// </summary>
        public void CompleteControlOutbound()
        {
            // Latch BEFORE completing the writer: BoundedChannel guards both TryComplete and
            // TryWrite under the same monitor, so any thread that observes TryWrite == false
            // (writer completed) is guaranteed to observe _controlShutDown == true. In the old
            // order a control send landing between TryComplete and the latch write read the
            // latch as false and took HandleControlOverflow's ERROR + Quarantine branch during
            // graceful shutdown.
            _controlShutDown = true;
            _controlChannel.Writer.TryComplete();
        }

        /// <summary>
        /// Marks the LARGE-MESSAGE outbound channel complete (task 10.2). See
        /// <see cref="CompleteOutbound"/>. Safe to call unconditionally, whether or not the large
        /// stream was ever materialized for this association.
        /// </summary>
        public void CompleteLargeOutbound()
        {
            _largeChannel.Writer.TryComplete();
            _largeShutDown = true;
        }

        /// <summary>
        /// Drains every element still buffered in the ordinary-outbound lane channels, handing each
        /// to <paramref name="onDrained"/> (the transport publishes a <see cref="Akka.Event.Dropped"/>
        /// per element). Called on transport shutdown, AFTER <see cref="CompleteOutbound"/> has
        /// closed the writers (so no new element can race in behind the drain) but BEFORE the
        /// transport trips its shared kill switch -- the consuming stream may therefore still be
        /// LIVE during the drain, deliberately: an element the consumer wins is an element that
        /// still has a chance of actually being delivered (delivery beats a Dropped). The exact
        /// accounting is: every element still channel-resident at drain time gets a Dropped;
        /// elements the live consumer has already pulled into the stream stages and that die at the
        /// subsequent kill-switch shutdown are NOT accounted (bounded in-flight, at-most-once by
        /// contract). Without the drain, a completed channel strands its remaining elements forever,
        /// SILENTLY -- nothing will ever read them once the consumer is gone (observed live: 34 dead
        /// channels holding 456 undrained items). Drained elements are NEVER re-fed into any
        /// stream. Racing the live consumer is benign: <c>TryRead</c> hands each element to exactly
        /// one reader.
        /// </summary>
        public void DrainOutboundToDropped(Action<IOutboundEnvelope> onDrained)
        {
            foreach (var lane in _laneChannels)
                while (lane.Reader.TryRead(out var envelope))
                    onDrained(envelope);
        }

        /// <summary>
        /// The CONTROL-channel analog of <see cref="DrainOutboundToDropped"/>. See its remarks.
        /// </summary>
        public void DrainControlToDropped(Action<IOutboundEnvelope> onDrained)
        {
            while (_controlReader.TryRead(out var envelope))
                onDrained(envelope);
        }

        /// <summary>
        /// The LARGE-MESSAGE-channel analog of <see cref="DrainOutboundToDropped"/>. See its remarks.
        /// </summary>
        public void DrainLargeToDropped(Action<IOutboundEnvelope> onDrained)
        {
            while (_largeChannel.Reader.TryRead(out var envelope))
                onDrained(envelope);
        }

        /// <summary>
        /// Records (task 6.6: "log once per association, not per message") that a quarantine-drop
        /// warning has been logged for <paramref name="uid"/>. Returns <see langword="true"/> the
        /// FIRST time it is called for a given uid (the caller should log), and
        /// <see langword="false"/> every subsequent call for that same uid (the caller should stay
        /// silent).
        /// </summary>
        public bool ShouldLogQuarantineDrop(long uid) => _quarantineDropLogged.TryAdd(uid, true);

        /// <summary>
        /// Stages waiting for this association's handshake to advance, keyed by subscriber so a
        /// stage can register and deregister exactly its own entry. See
        /// <see cref="SubscribeHandshakeStateChanged"/>.
        /// </summary>
        private readonly ConcurrentDictionary<object, Action> _handshakeListeners = new();

        /// <summary>
        /// Registers <paramref name="listener"/>, invoked on EVERY completion this association
        /// records -- either direction -- so a waiting <see cref="OutboundHandshakeStage"/> learns
        /// about it immediately instead of finding out on its next retry tick (which cost the first
        /// message on a fresh association up to a full <c>handshake-retry-interval</c>).
        ///
        /// <para>
        /// Firing on BOTH directions, rather than only on <see cref="CompleteOutboundHandshake"/>,
        /// is deliberate and safe: this is a "something changed, re-check" nudge, and every
        /// subscriber re-verifies the association state against its OWN completion rule before
        /// acting (<c>OutboundHandshakeStage.RefreshCompletionFromContext</c>). A wake that does not
        /// satisfy that rule -- an inbound Req while an ordinary stream waits for its Rsp, or a
        /// completion belonging to a NEWER incarnation than the subscriber registered against --
        /// leaves the subscriber exactly as it was. The broader trigger costs one no-op callback and
        /// removes the same latency for the control stream and for reconnects.
        /// </para>
        ///
        /// <para>
        /// Listeners are invoked on whichever thread completed the handshake (an inbound stream's
        /// thread) and MUST NOT throw or block -- the only production subscriber hands over via
        /// <c>GraphStageLogic.GetAsyncCallback</c>, which merely enqueues to the subscriber's own
        /// interpreter (and is a documented no-op once that stage has stopped).
        /// </para>
        /// </summary>
        public void SubscribeHandshakeStateChanged(object subscriber, Action listener) =>
            _handshakeListeners[subscriber] = listener;

        /// <summary>Reverses <see cref="SubscribeHandshakeStateChanged"/>. Unknown keys are ignored.</summary>
        public void UnsubscribeHandshakeStateChanged(object subscriber) =>
            _handshakeListeners.TryRemove(subscriber, out _);

        /// <summary>
        /// Number of live <see cref="SubscribeHandshakeStateChanged"/> subscribers. Exposed so a
        /// test can assert that a stopped stream leaves no registration behind -- outbound streams
        /// are restarted repeatedly against an association that outlives them.
        /// </summary>
        public int HandshakeListenerCount => _handshakeListeners.Count;

        /// <summary>
        /// CAS loop applying <see cref="AssociationState.CompleteHandshake"/>. Returns both the
        /// snapshot immediately before this call's effective transition and the resulting
        /// snapshot, so <see cref="AssociationRegistry"/> can tell — without a separate,
        /// racy read — whether (and from what uid) an incarnation change just happened.
        /// </summary>
        public (AssociationState Previous, AssociationState Updated) CompleteHandshake(UniqueAddress peer) =>
            Transition(peer, static (state, p) => state.CompleteHandshake(p));

        /// <summary>
        /// As <see cref="CompleteHandshake"/>, but applying
        /// <see cref="AssociationState.CompleteOutboundHandshake"/> -- the only path that sets
        /// <see cref="AssociationState.OutboundHandshakeCompleted"/> (issue #8496).
        /// </summary>
        public (AssociationState Previous, AssociationState Updated) CompleteOutboundHandshake(UniqueAddress peer) =>
            Transition(peer, static (state, p) => state.CompleteOutboundHandshake(p));

        private (AssociationState Previous, AssociationState Updated) Transition(
            UniqueAddress peer,
            Func<AssociationState, UniqueAddress, AssociationState> transition)
        {
            while (true)
            {
                var current = _state;
                if (current.IsClosed(peer.Uid))
                    return (current, current);

                var updated = transition(current, peer);

                if (ReferenceEquals(updated, current))
                {
                    // A no-op on the snapshot still wakes waiting stages: each re-checks its own rule.
                    NotifyHandshakeStateChanged();
                    return (current, current);
                }

                // ReferenceEquals, not ==: AssociationState is a record, so == would be
                // compiler-generated VALUE equality and a lost CAS could masquerade as a won one.
                if (ReferenceEquals(Interlocked.CompareExchange(ref _state, updated, current), current))
                {
                    // After the state: the advance releases held traffic, which must see the new incarnation.
                    NotifyHandshakeStateChanged();
                    return (current, updated);
                }
            }
        }

        /// <summary>
        /// Nudges every <see cref="SubscribeHandshakeStateChanged"/> subscriber. Called after the
        /// state swap, so a woken subscriber always reads the snapshot the notification belongs to.
        /// </summary>
        private void NotifyHandshakeStateChanged()
        {
            foreach (var listener in _handshakeListeners.Values)
                listener();
        }

        /// <summary>
        /// CAS loop applying <see cref="AssociationState.Quarantine"/>. Returns <c>false</c> when
        /// <paramref name="uid"/> is not the current peer (it is remembered all the same) or
        /// repeating the request should have no side effects.
        /// </summary>
        public bool Quarantine(long uid)
        {
            while (true)
            {
                var current = _state;
                var (updated, acted) = current.Quarantine(uid);

                if (ReferenceEquals(updated, current))
                    return acted;

                // Reference comparison -- see the matching note in Transition.
                if (ReferenceEquals(Interlocked.CompareExchange(ref _state, updated, current), current))
                    return acted;
            }
        }

        internal bool IsClosed(long uid) => _state.IsClosed(uid);

        /// <summary>
        /// Forgets that the peer answered a <see cref="HandshakeReq"/> of ours. Called when a run stops
        /// and when the control stream reconnects: the next message-stream run, and the system messages
        /// of a reconnected control stream, then wait for a fresh answer, so a peer that came back under
        /// a new uid never receives what was meant for the old one (design.md group 9 rules 7 and 10).
        /// </summary>
        public void ResetOutboundHandshake()
        {
            while (true)
            {
                var current = _state;
                if (!current.OutboundHandshakeCompleted)
                    return;

                if (ReferenceEquals(Interlocked.CompareExchange(ref _state, current with { OutboundHandshakeCompleted = false }, current), current))
                {
                    NotifyHandshakeStateChanged();
                    return;
                }
            }
        }

        /// <summary>
        /// Records <paramref name="uid"/> as closed, as the cluster does for a gracefully removed member,
        /// so a later handshake from it is refused. When <paramref name="uid"/> is the current peer, or
        /// no handshake has told this association its peer's uid yet, every outbound stream stops and
        /// drains (design.md group 9 rule 9, #9297): nothing that was queued for the removed member is
        /// kept. A different, current uid belongs to a newer incarnation and is left alone.
        /// </summary>
        /// <returns>
        /// <see langword="null"/> when <paramref name="uid"/> was already closed; otherwise whether a
        /// running stream was stopped.
        /// </returns>
        internal bool? Close(long uid, Exception reason)
        {
            while (true)
            {
                var current = _state;
                if (current.IsClosed(uid))
                    return null;

                var closesCurrent = current.UniqueRemoteAddress is { } peer && peer.Uid == uid;
                var updated = current with
                {
                    ClosedUids = current.ClosedUids.Add(uid),
                    OutboundHandshakeCompleted = !closesCurrent && current.OutboundHandshakeCompleted
                };
                if (!ReferenceEquals(Interlocked.CompareExchange(ref _state, updated, current), current))
                    continue;

                return (closesCurrent || current.UniqueRemoteAddress is null) && StopAllRuns(reason);
            }
        }

        /// <summary>
        /// Whether <paramref name="uid"/> is currently quarantined for this association.
        /// </summary>
        public bool IsQuarantined(long uid) => _state.IsQuarantined(uid);
    }

    /// <summary>
    /// INTERNAL API.
    ///
    /// Address-keyed, CAS-materialized association registry plus a uid → association reverse
    /// index populated on handshake completion.
    ///
    /// <para>
    /// <b>Reverse-index policy (uid change).</b> When <see cref="CompleteHandshake"/> observes a
    /// peer uid different from the association's current one (a remote restart under the same
    /// address — a new incarnation), the OLD uid's reverse-index entry is removed: it does not
    /// carry over to the quarantined association, because a plain uid change does not
    /// auto-quarantine the old uid (see <see cref="AssociationState"/> remarks) — there is
    /// nothing meaningful for the old uid to resolve to anymore, so
    /// <see cref="TryGetByUid"/> returns <c>null</c> for it. The removal uses
    /// <see cref="ICollection{T}.Remove"/> on the exact <c>(uid, association)</c> pair (a
    /// conditional / compare-value removal on <see cref="ConcurrentDictionary{TKey,TValue}"/>),
    /// so a racing, newer update can never be clobbered by a stale one. If an association is
    /// later explicitly quarantined via <see cref="Association.Quarantine"/> for its CURRENT uid,
    /// the reverse-index entry for that (current) uid is untouched — it keeps resolving to the
    /// (now quarantined) association, matching design.md's "the old UID stays quarantined" for
    /// that scenario.
    /// </para>
    /// </summary>
    internal sealed class AssociationRegistry
    {
        private readonly ConcurrentDictionary<Address, Association> _byAddress = new();
        private readonly ConcurrentDictionary<long, Association> _byUid = new();
        private readonly int _outboundQueueCapacity;
        private readonly int _controlQueueCapacity;
        private readonly int _largeQueueCapacity;
        private readonly int _outboundLanes;
        private readonly Action<Association>? _onQuarantinedPeer;

        /// <summary>
        /// Initializes a new instance of the <see cref="AssociationRegistry"/> class.
        /// </summary>
        /// <param name="outboundQueueCapacity">
        /// Capacity of every materialized <see cref="Association"/>'s bounded ORDINARY outbound
        /// channel, PER LANE (see <see cref="Association.DefaultOutboundQueueCapacity"/>).
        /// </param>
        /// <param name="controlQueueCapacity">
        /// Capacity of every materialized <see cref="Association"/>'s bounded CONTROL outbound
        /// channel (see <see cref="Association.DefaultControlQueueCapacity"/>).
        /// </param>
        /// <param name="largeQueueCapacity">
        /// Capacity of every materialized <see cref="Association"/>'s bounded LARGE-MESSAGE
        /// outbound channel (task 10.2; see <see cref="Association.DefaultLargeQueueCapacity"/>).
        /// </param>
        /// <param name="outboundLanes">
        /// Number of ordinary-outbound lanes every materialized <see cref="Association"/> owns --
        /// <see cref="ArterySettings.OutboundLanes"/>. Defaults to 1 (today's single-channel shape,
        /// gate B).
        /// </param>
        /// <param name="onQuarantinedPeer">
        /// Called when a handshake gives an association a uid that was quarantined before it handshaked.
        /// </param>
        public AssociationRegistry(
            int outboundQueueCapacity = Association.DefaultOutboundQueueCapacity,
            int controlQueueCapacity = Association.DefaultControlQueueCapacity,
            int largeQueueCapacity = Association.DefaultLargeQueueCapacity,
            int outboundLanes = 1,
            Action<Association>? onQuarantinedPeer = null)
        {
            _onQuarantinedPeer = onQuarantinedPeer;
            _outboundQueueCapacity = outboundQueueCapacity;
            _controlQueueCapacity = controlQueueCapacity;
            _largeQueueCapacity = largeQueueCapacity;
            _outboundLanes = outboundLanes;
        }

        /// <summary>
        /// Returns the <see cref="Association"/> for <paramref name="remoteAddress"/>, creating
        /// it (via <see cref="ConcurrentDictionary{TKey,TValue}.GetOrAdd(TKey, System.Func{TKey,TValue})"/>)
        /// if this is the first reference to that address.
        /// </summary>
        public Association AssociationFor(Address remoteAddress) =>
            _byAddress.GetOrAdd(remoteAddress,
                static (addr, caps) => new Association(addr, caps.Outbound, caps.Control, caps.Large, caps.Lanes),
                (Outbound: _outboundQueueCapacity, Control: _controlQueueCapacity, Large: _largeQueueCapacity, Lanes: _outboundLanes));

        /// <summary>
        /// Looks up the association currently known to own <paramref name="uid"/>. Returns
        /// <c>null</c> before any handshake has completed for that uid, or after a uid change has
        /// superseded it (see the reverse-index policy in the type remarks).
        /// </summary>
        public Association? TryGetByUid(long uid) => _byUid.TryGetValue(uid, out var association) ? association : null;

        /// <summary>
        /// The acker entry of <paramref name="origin"/>, held by its association, or null (per-connection memory
        /// only) when the frame's uid does not match or the peer is not the association's current incarnation.
        /// </summary>
        public InboundSequenceEntry? GetInboundSequenceEntry(long originUid, UniqueAddress origin)
        {
            if (origin.Uid != originUid)
                return null;
            return _byUid.TryGetValue(originUid, out var association) && association.RemoteAddress.Equals(origin.Address)
                ? association.InboundSequenceFor(originUid)
                : null;
        }

        /// <summary>
        /// A point-in-time snapshot of every association currently known to this registry. Used by
        /// <c>ArteryRemoting.Shutdown</c> to complete every association's outbound channel.
        /// </summary>
        public ICollection<Association> AllAssociations => _byAddress.Values;

        /// <summary>
        /// Completes the handshake for <paramref name="remoteAddress"/> with peer
        /// <paramref name="peer"/>: materializes the address-keyed association if needed, applies
        /// the CAS transition, and maintains the uid reverse index per the policy documented on
        /// this type.
        /// </summary>
        public AssociationState CompleteHandshake(Address remoteAddress, UniqueAddress peer)
        {
            var association = AssociationFor(remoteAddress);
            return Complete(association, peer, association.CompleteHandshake(peer));
        }

        /// <summary>
        /// As <see cref="CompleteHandshake"/>, but records that the peer answered a
        /// <see cref="HandshakeReq"/> of OURS -- see
        /// <see cref="AssociationState.OutboundHandshakeCompleted"/>. Called only from
        /// <see cref="InboundHandshakeStage"/>'s <c>HandleRsp</c>.
        /// </summary>
        public AssociationState CompleteOutboundHandshake(Address remoteAddress, UniqueAddress peer)
        {
            var association = AssociationFor(remoteAddress);
            return Complete(association, peer, association.CompleteOutboundHandshake(peer));
        }

        private AssociationState Complete(
            Association association,
            UniqueAddress peer,
            (AssociationState Previous, AssociationState Updated) transition)
        {
            var (previous, updated) = transition;
            if (updated.IsClosed(peer.Uid))
                return updated;

            if (!ReferenceEquals(previous, updated) &&
                previous.UniqueRemoteAddress is { } previousPeer &&
                previousPeer.Uid != peer.Uid)
            {
                // Conditional remove: only removes if the old uid still points at THIS
                // association (a concurrent, newer mapping is never clobbered).
                ((ICollection<KeyValuePair<long, Association>>)_byUid).Remove(
                    new KeyValuePair<long, Association>(previousPeer.Uid, association));

                // What the message streams queued was meant for the incarnation that just went away
                // (design.md group 9 rule 6). Their stop handlers drop it; the next send starts again.
                association.StopMessageRunsNotFor(peer.Uid);
            }

            _byUid[peer.Uid] = association;

            // A uid quarantined before its handshake is cut off now that it has one (rule 11).
            if (!ReferenceEquals(previous, updated) && previous.UniqueRemoteAddress?.Uid != peer.Uid &&
                updated.IsQuarantined(peer.Uid))
                _onQuarantinedPeer?.Invoke(association);
            return updated;
        }
    }

    /// <summary>INTERNAL API. System-message expectation of an association's current peer incarnation, shared by its control connections; also the lock the acker handles its messages under.</summary>
    internal sealed class InboundSequenceEntry
    {
        public InboundSequenceEntry(long uid) => Uid = uid;

        /// <summary>The peer incarnation this expectation belongs to.</summary>
        public long Uid { get; }

        /// <summary>Next expected seq; guarded by lock (this).</summary>
        public long Next = 1;
    }
}
