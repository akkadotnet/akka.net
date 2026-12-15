//-----------------------------------------------------------------------
// <copyright file="ArteryInboundProcessingStage.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using System.Threading.Channels;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Event;
using Akka.Streams;
using Akka.Streams.Stage;

namespace Akka.Remote.Artery
{
    /// <summary>
    /// INTERNAL API.
    ///
    /// Per-connection inbound processing for one accepted Artery TCP (ordinary-stream) connection:
    /// parses the 5-byte connection preamble (<see cref="ArteryConnectionHeader"/>) exactly once,
    /// then incrementally frames (<see cref="ArteryFrameParser"/>), decodes
    /// (<see cref="ArteryEnvelopeCodec"/>), and deserializes the payload of every subsequent frame,
    /// wrapping each in an <see cref="IInboundEnvelope"/> -- a control envelope
    /// (<see cref="IInboundEnvelope.IsControl"/> true, <see cref="IInboundEnvelope.RecipientPath"/>
    /// <see langword="null"/>) for a handshake message, or an ordinary envelope (carrying its decoded
    /// frame, whose path literals the dispatcher decodes on demand) for a user message -- see design.md "G2 staging" and "Decode order
    /// (structural, not an optimization)".
    ///
    /// <para>
    /// <b>Why one combined stage instead of separate preamble/framing/decode stages.</b> All three
    /// steps share one piece of state -- "has the preamble been consumed yet" -- and none of them
    /// need an <c>.Async()</c> boundary between them (design.md Decision 2 rule 1: keep framing+decode
    /// in a single fused island on the hot path). Splitting them into multiple
    /// <see cref="GraphStage{TShape}"/>s would add nothing but ceremony at G2. Only classification
    /// (control vs. ordinary) happens here; <see cref="InboundHandshakeStage"/> itself is NOT
    /// reimplemented or forked -- it is composed downstream, unmodified, over this stage's
    /// <see cref="IInboundEnvelope"/> output.
    /// </para>
    ///
    /// <para>
    /// <b>Accepted connection preambles.</b> All three stream ids --
    /// <see cref="ArteryStreamId.Ordinary"/>, <see cref="ArteryStreamId.Control"/>, and (task
    /// 10.2) <see cref="ArteryStreamId.Large"/> -- are accepted; routing downstream is by the
    /// decoded envelope's <see cref="IInboundEnvelope.IsControl"/> flag (message type), not by
    /// which physical connection carried it (every preamble feeds the identical inbound shape:
    /// framing -&gt; decode -&gt; deserialize -&gt; <see cref="InboundHandshakeStage"/> -&gt;
    /// dispatch). The one thing that DOES vary by preamble is the frame-size limit the parser
    /// enforces: a <see cref="ArteryStreamId.Large"/> connection uses <see cref="MaxLargeFrameLength"/>
    /// instead of <see cref="MaxFrameLength"/> -- see <see cref="Logic.TryConsumePreamble"/>, which
    /// defers constructing the frame parser until the preamble reveals which one applies.
    /// </para>
    ///
    /// <para>
    /// <b>Per-frame error isolation.</b> A malformed ENVELOPE or an underlying serializer exception
    /// for a single frame is logged and that frame is dropped; the connection remains live (mirrors
    /// classic remoting's <c>EndpointReader</c> "Transient error ... association remains live" handling
    /// of deserialization failures). A framing-level problem (e.g. an oversized declared frame length --
    /// <see cref="ArteryFramingException"/> from <see cref="ArteryFrameParser.TryReadFrame"/>) is NOT
    /// caught here and is left to fail the stage/connection, since it indicates the peer is not
    /// speaking the protocol correctly.
    /// </para>
    ///
    /// <para>
    /// <b>Inbound lanes (only when <see cref="InboundLanes"/> &gt; 1 AND the connection's own
    /// preamble declares <see cref="ArteryStreamId.Ordinary"/>).</b> Lanes parallelize WITHIN one
    /// accepted connection: framing + header decode ALWAYS stay fused here (cheap, and required to
    /// even know which lane a frame belongs to), but the EXPENSIVE part of processing an ordinary
    /// message -- <see cref="Akka.Serialization.Serialization.Deserialize(System.Buffers.ReadOnlySequence{byte},int,string)"/>,
    /// <c>RemoteActorRefProvider.ResolveActorRefWithLocalAddress</c>, and the final
    /// <c>Tell</c> -- moves onto one of <see cref="InboundLanes"/> dedicated background consumer
    /// loops, each fed by its own bounded <see cref="Channel{T}"/> (capacity
    /// <see cref="InboundLaneBufferSize"/>). A message whose header carries both a sender and a
    /// recipient id is laned by a mix of the two ids (<c>Association.SelectPairLane</c>);
    /// any other message by a stable hash of its recipient path (<see cref="ArteryLaneHash"/>). So
    /// all traffic of one sender-recipient pair stays on one lane and is delivered in send order,
    /// while different senders to the same recipient may use different lanes.
    /// </para>
    ///
    /// <para>
    /// <b>What the reader does and what the lane does.</b> The reader decodes no string: it frames
    /// the bytes, decodes the fixed header, applies the control/origin/quarantine/blackhole
    /// checks, rejects compressed or missing recipient tags, and hashes the recipient literal's raw
    /// UTF-8 bytes (or mixes the header's two ref ids) to choose the lane. The lane that owns the recipient then decodes the manifest,
    /// sender and recipient literals and deserializes the payload, so that decode cost sits on that
    /// lane rather than on the reader. Without ref ids, the lane is always the one a hash of the
    /// decoded recipient string would give (<see cref="ArteryLaneHash.FromUtf8"/>). A queued lane item retains its
    /// entire frame body until it is processed (bounded by lanes x lane buffer size x maximum frame
    /// length).
    /// </para>
    ///
    /// <para>
    /// Frames are dropped in every failure case, with these log differences from the inline
    /// (lanes = 1) path: a malformed recipient literal is rejected on the reader; a malformed sender
    /// literal is rejected on the lane (same warning); and a malformed manifest literal is only
    /// evaluated after the origin, quarantine and blackhole checks, so from an unknown origin it
    /// produces the rate-limited unknown-origin warning, and from a quarantined or blackholed
    /// origin a debug log, instead of the transient-decode warning.
    /// </para>
    ///
    /// <para>
    /// <b>Why control/large connections and lanes=1 never touch this machinery.</b> An
    /// <see cref="ArteryStreamId.Control"/> connection carries handshake/heartbeat/quarantine-notice/
    /// reliable-system-message traffic (see <c>ArteryRemoting.MaterializeOutboundStream</c>'s
    /// remarks: every control-classified message is enqueued via <c>EnqueueControl</c>/
    /// <c>EnqueueSystemMessage</c>, which ALWAYS materializes the CONTROL outbound stream -- never
    /// the ordinary one), so an <see cref="ArteryStreamId.Ordinary"/> connection never carries a
    /// control-classified envelope in practice. Lane routing is therefore gated on the connection's
    /// OWN preamble (known the moment <see cref="Logic.TryConsumePreamble"/> parses it), not on a
    /// per-frame runtime check -- Control and Large connections always use the exact pre-lanes
    /// decode-and-deserialize-inline path, UNCHANGED, regardless of <see cref="InboundLanes"/>. A
    /// defensive SerializerId check (<see cref="ControlMessageSerializerId"/>) still catches a
    /// control-classified frame arriving on an Ordinary connection (should never happen) and routes
    /// it through the SAME inline control path instead of a lane, so a protocol violation degrades
    /// safely rather than being silently misrouted.
    /// </para>
    ///
    /// <para>
    /// <b>ActorSelectionMessage lane key (design investigation).</b> <c>ArteryRemoting.Send</c>
    /// resolves an <c>ActorSelectionMessage</c>'s wire <c>RecipientPath</c> from the SELECTION'S
    /// ANCHOR ref, not its final target -- and <c>ActorRefFactoryShared.ActorSelection(ActorPath)</c>
    /// anchors every selection into a given remote system at that system's ROOT GUARDIAN
    /// (<c>RemoteActorRefProvider.RootGuardianAt</c>). So EVERY <c>ActorSelectionMessage</c> sent to
    /// ANY actor on a given remote system carries the exact SAME <c>RecipientPath</c> string --
    /// hashing it directly would collapse every inbound selection from that peer onto ONE lane,
    /// regardless of <see cref="InboundLanes"/>. <see cref="Logic.BuildSelectionLaneKey"/> instead
    /// parses just the OUTER <c>SelectionEnvelope</c> wire wrapper (never the wrapped application
    /// message it carries -- that stays fully deferred to the lane, like every other ordinary
    /// message) to recover the selection's OWN target path elements and hashes THOSE, so distinct
    /// selection targets land on distinct lanes. Falls back to <c>RecipientPath</c> (same-lane, but
    /// never WRONG) if the wrapper cannot be parsed.
    /// </para>
    /// </summary>
    internal sealed class ArteryInboundProcessingStage : GraphStage<FlowShape<ReadOnlySequence<byte>, IInboundEnvelope>>
    {
        private readonly Func<Akka.Serialization.Serialization> _serializationProvider;
        /// <param name="maxFrameLength">
        /// Frame-size limit for connections whose preamble declares <see cref="ArteryStreamId.Ordinary"/>
        /// or <see cref="ArteryStreamId.Control"/> (they share one limit, matching Pekko's
        /// <c>maximum-frame-size</c>).
        /// </param>
        /// <param name="maxLargeFrameLength">
        /// Frame-size limit for a connection whose preamble declares <see cref="ArteryStreamId.Large"/>
        /// (task 10.2) -- matches Pekko's <c>maximum-large-frame-size</c>.
        /// </param>
        /// <param name="serialization">The receiving actor system's <see cref="Akka.Serialization.Serialization"/> extension.</param>
        /// <param name="timeProvider">
        /// Clock for the lane path's unknown-origin drop-warning rate limit -- see
        /// <see cref="TimeProvider"/>. <see langword="null"/> resolves to the materializing
        /// system's scheduler.
        /// </param>
        /// <param name="inboundLanes">
        /// Number of inbound lanes ordinary-stream messages are fanned out across (see the
        /// type-level "Inbound lanes" remarks). <see langword="1"/> (the default -- and the
        /// production default at <c>akka.remote.artery.advanced.inbound-lanes</c>) means the lane
        /// machinery below is NEVER materialized: every connection uses the exact pre-lanes
        /// fused decode-and-deserialize-inline path, regardless of which stream it turns out to
        /// carry. GATE: passing anything &gt; 1 REQUIRES <paramref name="inboundContext"/> and
        /// <paramref name="dispatchOrdinary"/> to be supplied.
        /// </param>
        /// <param name="inboundLaneBufferSize">
        /// Capacity of each lane's bounded <see cref="Channel{T}"/>, when <paramref name="inboundLanes"/>
        /// &gt; 1. Ignored (and may be 0) at the default <paramref name="inboundLanes"/> of 1.
        /// </param>
        /// <param name="inboundContext">
        /// Necessary only when <paramref name="inboundLanes"/> is more than 1.
        ///
        /// <para>
        /// The ordinary traffic of such a connection goes to the lanes. It does not go through
        /// <see cref="InboundHandshakeStage"/> or <see cref="InboundQuarantineCheckStage"/>. The
        /// type-level remarks tell why those two stages do nothing for such a connection.
        /// </para>
        ///
        /// <para>
        /// The lane path must do the checks of those two stages itself. It calls
        /// <see cref="IInboundContext.IsKnownOrigin"/> and
        /// <see cref="IInboundContext.IsQuarantined"/> for the checks, and
        /// <see cref="IInboundContext.SendControl"/> to send the quarantine notice.
        /// </para>
        /// </param>
        /// <param name="dispatchOrdinary">
        /// Needed ONLY when <paramref name="inboundLanes"/> &gt; 1: invoked by each lane's consumer
        /// loop, once per deserialized ordinary message, as <c>(message, decoded frame, the lane's remote-sender cache)</c>
        /// -- mirrors <c>ArteryRemoting.DispatchOrdinaryMessage</c> exactly (the same resolve-and-Tell
        /// logic <c>ArteryRemoting.DispatchInbound</c> uses for the lanes=1/non-lane path).
        /// </param>
        /// <param name="onLanesInitialized">
        /// Test-observability hook (see <see cref="ArteryTransportSetup.OnInboundLanesInitialized"/>):
        /// invoked once, with the actual lane count, the moment this connection's lane machinery is
        /// materialized. <see langword="null"/> (the default, and the only production value) does
        /// nothing. Never invoked when <paramref name="inboundLanes"/> is 1 (lanes are never
        /// materialized then) or for a Control/Large-stream connection (lanes are Ordinary-only).
        /// </param>
        /// <param name="testState">
        /// Failure-injection blackhole state for the lanes&gt;1 lane path
        /// (<c>akka.remote.artery.advanced.test-mode</c>) -- see <see cref="TestState"/>.
        /// <see langword="null"/> (the default, and the only value when test-mode is off) disables
        /// the lane-path blackhole check entirely.
        /// </param>
        public ArteryInboundProcessingStage(
            int maxFrameLength,
            int maxLargeFrameLength,
            Akka.Serialization.Serialization serialization,
            ITimeProvider? timeProvider = null,
            int inboundLanes = 1,
            int inboundLaneBufferSize = 0,
            IInboundContext? inboundContext = null,
            Action<object, ArteryEnvelopeDecoded, ArteryRemoteSenderCache>? dispatchOrdinary = null,
            Action<int>? onLanesInitialized = null,
            SharedTestState? testState = null)
            : this(
                maxFrameLength,
                maxLargeFrameLength,
                serialization is null
                    ? throw new ArgumentNullException(nameof(serialization))
                    : () => serialization,
                timeProvider,
                inboundLanes,
                inboundLaneBufferSize,
                inboundContext,
                dispatchOrdinary,
                onLanesInitialized,
                testState)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="ArteryInboundProcessingStage"/> class
        /// using a dynamic <see cref="Akka.Serialization.Serialization"/> provider so
        /// config-injection reloads (<c>Settings.InjectTopLevelFallback</c>) are observed by
        /// already-open streams.
        /// </summary>
        public ArteryInboundProcessingStage(
            int maxFrameLength,
            int maxLargeFrameLength,
            Func<Akka.Serialization.Serialization> serializationProvider,
            ITimeProvider? timeProvider = null,
            int inboundLanes = 1,
            int inboundLaneBufferSize = 0,
            IInboundContext? inboundContext = null,
            Action<object, ArteryEnvelopeDecoded, ArteryRemoteSenderCache>? dispatchOrdinary = null,
            Action<int>? onLanesInitialized = null,
            SharedTestState? testState = null)
        {
            if (inboundLanes < 1)
                throw new ArgumentOutOfRangeException(nameof(inboundLanes), inboundLanes, "Must be >= 1.");
            if (inboundLanes > 1 && (inboundContext is null || dispatchOrdinary is null))
                throw new ArgumentException(
                    $"{nameof(inboundContext)} and {nameof(dispatchOrdinary)} are required when {nameof(inboundLanes)} > 1.");

            _serializationProvider = serializationProvider ?? throw new ArgumentNullException(nameof(serializationProvider));
            MaxFrameLength = maxFrameLength;
            MaxLargeFrameLength = maxLargeFrameLength;
            TimeProvider = timeProvider;
            InboundLanes = inboundLanes;
            InboundLaneBufferSize = inboundLaneBufferSize;
            InboundContext = inboundContext;
            DispatchOrdinary = dispatchOrdinary;
            OnLanesInitialized = onLanesInitialized;
            TestState = testState;

            // Resolved ONCE per accepted connection (this stage is materialized per-connection),
            // never on the per-frame hot path -- and only when lanes are actually enabled, since
            // this is pure overhead at the InboundLanes=1 default. A miss (no binding found, which
            // should never happen for these built-in types) resolves to a sentinel that can never
            // match a real wire SerializerId, so the defensive checks below simply never trigger
            // rather than throwing.
            //
            // LOAD-BEARING INVARIANT: lane mode classifies a frame as "control" by comparing its
            // wire SerializerId to ControlMessageSerializerId (see ProcessFrameLaneMode) -- this is
            // equivalent to the non-lane path's `payload is IArteryControlMessage` check (see
            // DecodeFrame) ONLY as long as (a) every IArteryControlMessage type is serialized by
            // ArteryControlMessageSerializer and (b) nothing else is ever bound to that same
            // SerializerId. Both hold today (ArteryControlMessageSerializer is the sole serializer
            // registered for all nine control message types). If that ever changes -- e.g. a new
            // IArteryControlMessage type gets its own dedicated serializer, or
            // ArteryControlMessageSerializer starts handling a non-control type too -- this
            // SerializerId-based check and ProcessFrameLaneMode's classification must be updated
            // together, or lane mode will silently stop treating IsControl the same way the
            // non-lane path does for the affected type.
            if (dispatchOrdinary is not null)
            {
                var serialization = _serializationProvider();
                ControlMessageSerializerId = serialization.FindSerializerForType(typeof(HandshakeReq))?.Identifier ?? int.MinValue;
                SelectionMessageSerializerId = serialization.FindSerializerForType(typeof(ActorSelectionMessage))?.Identifier ?? int.MinValue;
            }
            else
            {
                ControlMessageSerializerId = int.MinValue;
                SelectionMessageSerializerId = int.MinValue;
            }

            Shape = new FlowShape<ReadOnlySequence<byte>, IInboundEnvelope>(In, Out);
        }

        public int MaxFrameLength { get; }

        /// <summary>Frame-size limit applied ONLY to a connection whose preamble declares <see cref="ArteryStreamId.Large"/> (task 10.2).</summary>
        public int MaxLargeFrameLength { get; }

        public Akka.Serialization.Serialization Serialization => _serializationProvider();

        /// <summary>
        /// Clock for the lane path's unknown-origin drop-warning rate limit, or
        /// <see langword="null"/> to use the materializing system's scheduler. See
        /// <see cref="InboundHandshakeStage.TimeProvider"/>, which owns the non-lane half of the
        /// same warning.
        /// </summary>
        public ITimeProvider? TimeProvider { get; }

        /// <summary>See the constructor parameter of the same name.</summary>
        public int InboundLanes { get; }

        /// <summary>See the constructor parameter of the same name.</summary>
        public int InboundLaneBufferSize { get; }

        /// <summary>See the constructor parameter of the same name. <see langword="null"/> when <see cref="InboundLanes"/> is 1.</summary>
        public IInboundContext? InboundContext { get; }

        /// <summary>See the constructor parameter of the same name. <see langword="null"/> when <see cref="InboundLanes"/> is 1.</summary>
        public Action<object, ArteryEnvelopeDecoded, ArteryRemoteSenderCache>? DispatchOrdinary { get; }

        /// <summary>See the constructor parameter of the same name.</summary>
        public Action<int>? OnLanesInitialized { get; }

        /// <summary>
        /// Failure-injection blackhole state (<c>akka.remote.artery.advanced.test-mode</c>) for
        /// the lanes&gt;1 lane path -- lane-routed ordinary traffic bypasses the connection sink's
        /// <see cref="InboundTestStage"/>, so the SAME blackhole check runs inside
        /// <c>ProcessFrameLaneMode</c> instead (right after its existing
        /// <see cref="IInboundContext.IsKnownOrigin"/> gate; unknown-origin lane traffic is
        /// already dropped by that gate regardless of test-mode). <see langword="null"/> (the
        /// default, and the only value at test-mode off OR at the <see cref="InboundLanes"/>=1
        /// default, where the lane path never runs at all) disables the check -- the single
        /// nullable-field test it leaves on the lanes&gt;1 frame path is the unavoidable minimum,
        /// since a stage-internal consumer loop has no stream seam to conditionally insert a
        /// stage into.
        /// </summary>
        public SharedTestState? TestState { get; }

        /// <summary>
        /// The shared <see cref="ArteryControlMessageSerializer"/>'s SerializerId (probed via any
        /// one of the nine message types it handles) -- used ONLY as a defensive per-frame
        /// classification check when <see cref="InboundLanes"/> &gt; 1 (see the type-level "Why
        /// control/large connections and lanes=1 never touch this machinery" remarks). Never
        /// resolved (stays a sentinel that matches nothing) at the <see cref="InboundLanes"/>=1
        /// default.
        /// </summary>
        public int ControlMessageSerializerId { get; }

        /// <summary>
        /// <see cref="Akka.Actor.ActorSelectionMessage"/>'s SerializerId -- used ONLY to decide
        /// whether a frame needs the <see cref="Logic.BuildSelectionLaneKey"/> special case (see
        /// the type-level "ActorSelectionMessage lane key" remarks). Never resolved at the
        /// <see cref="InboundLanes"/>=1 default.
        /// </summary>
        public int SelectionMessageSerializerId { get; }

        public Inlet<ReadOnlySequence<byte>> In { get; } = new("ArteryInboundProcessing.in");
        public Outlet<IInboundEnvelope> Out { get; } = new("ArteryInboundProcessing.out");

        public override FlowShape<ReadOnlySequence<byte>, IInboundEnvelope> Shape { get; }

        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this);

        /// <summary>
        /// One ordinary message, handed from the fused per-connection stage to a lane's consumer
        /// loop. It carries only the WHOLE frame body (envelope header, literals and payload): the
        /// reader decodes no string, and the lane consumer re-decodes the header, resolves the
        /// manifest/sender/recipient literals and deserializes the payload.
        ///
        /// <para>
        /// Buffer lifetime: the frame body is a slice of freshly-allocated, never-pooled,
        /// never-mutated <c>byte[]</c>s owned by the TCP reads (see
        /// <c>Akka.IO.TcpConnection.PipeReadToActor.Read</c>, which copies OUT of the pipe's own
        /// pooled segments before <c>AdvanceTo</c> for exactly this reason), and
        /// <see cref="ArteryFrameParser"/> never copies or recycles them. It is therefore always safe
        /// to retain and decode later, on a different thread.
        /// </para>
        /// </summary>
        private readonly struct LaneWorkItem
        {
            public LaneWorkItem(ReadOnlySequence<byte> frameBody)
            {
                FrameBody = frameBody;
            }

            public ReadOnlySequence<byte> FrameBody { get; }
        }

        private sealed class Logic : GraphStageLogic, IInHandler, IOutHandler
        {
            /// <summary>
            /// Rate limit for this connection's unknown-origin drop warnings -- the lane path's
            /// half of the pair <see cref="InboundHandshakeStage"/> owns the other half of; see
            /// that stage for the rationale.
            /// </summary>
            private static readonly TimeSpan UnknownOriginWarnInterval = TimeSpan.FromSeconds(10);

            private readonly ArteryInboundProcessingStage _stage;
            private readonly Queue<IInboundEnvelope> _pending = new();
            /// <summary>
            /// Clock reading at the last warning; <see langword="null"/> until the first one. Uses
            /// <see cref="ITimeProvider.Now"/> -- the reading <c>TestScheduler</c> virtualizes.
            /// </summary>
            private DateTimeOffset? _lastUnknownOriginWarning;

            private long _suppressedUnknownOriginDrops;

            /// <summary>Resolved once at <see cref="PreStart"/>; see <see cref="ArteryInboundProcessingStage.TimeProvider"/>.</summary>
            private ITimeProvider _timeProvider = null!;

            private readonly byte[] _preambleBuffer = new byte[ArteryConnectionHeader.Length];
            private int _preambleFilled;
            private bool _preambleParsed;

            /// <summary>
            /// Deliberately NOT constructed until <see cref="TryConsumePreamble"/> has parsed the
            /// preamble (task 10.2): which of <see cref="ArteryInboundProcessingStage.MaxFrameLength"/>/
            /// <see cref="ArteryInboundProcessingStage.MaxLargeFrameLength"/> applies is only known
            /// once the connection's declared stream id is known. Always non-null by the time
            /// <see cref="AppendToParser"/>/<see cref="DrainReadyFrames"/> run -- <see cref="OnPush"/>
            /// always calls <see cref="TryConsumePreamble"/> first (and returns early if it hasn't
            /// finished) before either method is ever reached.
            /// </summary>
            private ArteryFrameParser? _frameParser;

            /// <summary>
            /// <see langword="true"/> only for a connection whose OWN preamble declared
            /// <see cref="ArteryStreamId.Ordinary"/> AND <see cref="ArteryInboundProcessingStage.InboundLanes"/>
            /// &gt; 1 -- set (once) at the end of <see cref="TryConsumePreamble"/>, never afterwards.
            /// Every other connection (Control, Large, or ANY connection when InboundLanes is 1)
            /// leaves this <see langword="false"/> for its entire lifetime, so
            /// <see cref="OnPush"/> always takes the untouched pre-lanes <see cref="DrainReadyFrames"/>
            /// path for it -- see the type-level "Why control/large connections and lanes=1 never
            /// touch this machinery" remarks.
            /// </summary>
            private bool _laneModeActive;

            /// <summary>The remote-sender cache of <see cref="DispatchInline"/>; used only by this stage's thread.</summary>
            private readonly ArteryRemoteSenderCache _inlineSenders = new();

            /// <summary>One bounded channel per lane; created once, lazily, by <see cref="InitLanes"/>.</summary>
            private Channel<LaneWorkItem>[]? _lanes;

            /// <summary>Captured once (interpreter thread, at lane init) so lane consumer loops never touch the stage's lazily-initialized <c>Log</c> from a background thread.</summary>
            private ILoggingAdapter? _laneLog;

            // Backpressure-parking state (standard async-GraphStage pattern -- mirrors
            // Akka.Streams.Implementation.ChannelSinkLogic's TryWrite/WaitToWriteAsync idiom). At
            // most ONE item can ever be parked at a time: DrainReadyFramesLaneMode is a plain
            // synchronous loop on the interpreter thread that stops the INSTANT a lane write would
            // block, so there is never more than one in-flight async write per connection.
            private LaneWorkItem _parkedItem;
            private int _parkedLaneIndex;
            private bool _writeInFlight;
            private Action<bool>? _onLaneWriteAvailable;
            private Action<Task<bool>>? _onLaneWriteReady;

            public Logic(ArteryInboundProcessingStage stage) : base(stage.Shape)
            {
                _stage = stage;
                SetHandler(stage.In, this);
                SetHandler(stage.Out, this);

                if (_stage.InboundLanes > 1)
                {
                    _onLaneWriteAvailable = GetAsyncCallback<bool>(OnLaneWriteAvailable);
                    _onLaneWriteReady = t =>
                    {
                        if (t.IsFaulted)
                            _onLaneWriteAvailable!(false);
                        else if (t.IsCanceled)
                            _onLaneWriteAvailable!(false);
                        else
                            _onLaneWriteAvailable!(t.Result);
                    };
                }
            }

            public override void PreStart() =>
                _timeProvider = _stage.TimeProvider
                                ?? (Materializer as ActorMaterializer)?.System.Scheduler
                                ?? throw new InvalidOperationException(
                                    "No ITimeProvider available: this stream was not materialized " +
                                    "by an ActorMaterializer, so pass one to the stage explicitly.");

            public void OnPush()
            {
                var chunk = Grab(_stage.In);

                if (!_preambleParsed)
                {
                    if (!TryConsumePreamble(ref chunk))
                        return; // either more input needed (already re-pulled), or the stage failed.
                }

                AppendToParser(chunk);

                if (_laneModeActive)
                    DrainReadyFramesLaneMode();
                else
                    DrainReadyFrames();

                DeliverOrPull();
            }

            public void OnPull()
            {
                // Lane mode stops draining at a control frame until the stages below have handled
                // it (see ProcessFrameLaneMode); this pull means they have, so resume with the
                // frames that followed it.
                if (_pending.Count == 0 && _laneModeActive && !_writeInFlight)
                    DrainReadyFramesLaneMode();

                if (_pending.Count > 0)
                {
                    Push(_stage.Out, _pending.Dequeue());
                }
                else if (IsClosed(_stage.In) && !_writeInFlight)
                {
                    CompleteInputStage();
                }
                // !_writeInFlight guards this exactly like DeliverOrPull's matching guard: while
                // parked on lane backpressure, do NOT request more input from the connection, even
                // if downstream re-signals demand (e.g. after consuming an earlier, defensively
                // routed control envelope) -- otherwise the frame parser's own unbounded internal
                // buffer would grow without limit while we wait for lane capacity, defeating the
                // whole point of backpressure. Always false (no-op) at InboundLanes=1.
                else if (!IsClosed(_stage.In) && !HasBeenPulled(_stage.In) && !_writeInFlight)
                {
                    Pull(_stage.In);
                }
            }

            public void OnUpstreamFinish()
            {
                if (NothingLeftToEmit)
                    CompleteInputStage();

                // else: swallow the termination and let OnPull (non-lane path, or lane mode behind a
                // control frame) / OnLaneWriteAvailable (lane path) drain the remainder, completing
                // once both are empty/clear.
            }

            /// <summary>
            /// No queued envelope, no item parked on a lane, and no control envelope still on its way
            /// through the stages below -- lane mode resumes draining the frames behind one only on
            /// the next <see cref="OnPull"/>.
            /// </summary>
            private bool NothingLeftToEmit =>
                _pending.Count == 0 && !_writeInFlight && (!_laneModeActive || IsAvailable(_stage.Out));

            private void CompleteInputStage()
            {
                // An unused connection can close cleanly. Once framing starts, natural EOF
                // must coincide with a preamble/frame boundary, including after lane backpressure.
                if ((!_preambleParsed && _preambleFilled != 0) || _frameParser is { HasBufferedBytes: true })
                {
                    FailStage(new ArteryFramingException("Artery input ended within a preamble or frame."));
                    return;
                }
                CompleteStage();
            }

            public void OnUpstreamFailure(Exception e) => FailStage(e);

            public void OnDownstreamFinish(Exception cause) => InternalOnDownstreamFinish(cause);

            /// <summary>
            /// Lane channels are completed on EVERY termination path (graceful completion,
            /// failure, or downstream cancellation all funnel through <see cref="PostStop"/> --
            /// the universal <see cref="GraphStageLogic"/> teardown hook), so a lane's consumer
            /// loop always eventually observes <see cref="ChannelReader{T}.WaitToReadAsync"/>
            /// returning <see langword="false"/> once it has drained whatever was already
            /// buffered, and exits on its own -- no orphaned tasks, and no message that had
            /// already been handed to a lane is ever silently dropped by teardown itself
            /// (only a message still sitting unread upstream in the TCP pipe, which was never
            /// going to be delivered anyway once the connection is gone).
            /// </summary>
            public override void PostStop()
            {
                if (_lanes is not null)
                {
                    foreach (var lane in _lanes)
                        lane.Writer.TryComplete();
                }
            }

            /// <summary>
            /// Consumes as much of the connection preamble as <paramref name="chunk"/> can supply.
            /// Returns <see langword="false"/> if the caller should stop processing this push (either
            /// because more input is needed -- already re-pulled -- or because the stage just failed
            /// on an unsupported stream id). Returns <see langword="true"/> once the preamble is fully
            /// consumed, with <paramref name="chunk"/> narrowed to only the bytes AFTER it.
            /// </summary>
            private bool TryConsumePreamble(ref ReadOnlySequence<byte> chunk)
            {
                var needed = ArteryConnectionHeader.Length - _preambleFilled;
                var take = (int)Math.Min(needed, chunk.Length);
                if (take > 0)
                {
                    chunk.Slice(0, take).CopyTo(_preambleBuffer.AsSpan(_preambleFilled));
                    _preambleFilled += take;
                    chunk = chunk.Slice(take);
                }

                if (_preambleFilled < ArteryConnectionHeader.Length)
                {
                    if (!IsClosed(_stage.In) && !HasBeenPulled(_stage.In))
                        Pull(_stage.In);
                    return false;
                }

                ArteryConnectionHeader.TryParse(new ReadOnlySequence<byte>(_preambleBuffer), out var streamId, out _);

                if (streamId != ArteryStreamId.Ordinary && streamId != ArteryStreamId.Control && streamId != ArteryStreamId.Large)
                {
                    // Defensive only -- ArteryConnectionHeader.TryParse already throws
                    // ArteryFramingException for any byte value outside {1, 2, 3}, so every
                    // ArteryStreamId value it CAN return is accepted above. Kept as a backstop in
                    // case a future stream id is added to the enum without updating this stage.
                    Log.Warning("Dropping inbound Artery connection: preamble declared unsupported stream id [{0}].", streamId);
                    FailStage(new ArteryFramingException($"Unsupported Artery connection stream id [{streamId}]."));
                    return false;
                }

                // The frame-size limit depends on which stream this connection carries (task
                // 10.2) -- construct the parser only now that the preamble has revealed it.
                _frameParser = streamId == ArteryStreamId.Large
                    ? new ArteryFrameParser(_stage.MaxLargeFrameLength)
                    : new ArteryFrameParser(_stage.MaxFrameLength);

                // GATE A: only an Ordinary-stream connection ever enters lane mode -- every
                // Control/Large connection is untouched from here on (see the type-level remarks).
                // With InboundLanes = 1 there are no lanes: the checked ordinary frames are
                // dispatched inline (see DispatchInline).
                if (streamId == ArteryStreamId.Ordinary && _stage.DispatchOrdinary is not null)
                {
                    _laneModeActive = true;
                    if (_stage.InboundLanes > 1)
                        InitLanes();
                }

                _preambleParsed = true;
                return true;
            }

            private void AppendToParser(ReadOnlySequence<byte> data)
            {
                if (data.IsEmpty)
                    return;

                // Non-null by construction here -- see _frameParser's remarks: OnPush always
                // resolves the preamble (and thus constructs the parser) before ever reaching this
                // call.
                var frameParser = _frameParser!;

                if (data.IsSingleSegment)
                {
                    frameParser.Append(data.First);
                    return;
                }

                foreach (var segment in data)
                    frameParser.Append(segment);
            }

            private void DrainReadyFrames()
            {
                while (_frameParser!.TryReadFrame(out var frameBody))
                {
                    IInboundEnvelope? element;
                    try
                    {
                        element = DecodeFrame(frameBody);
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "Transient error decoding an inbound Artery frame; connection remains live.");
                        continue;
                    }

                    if (element is not null)
                        _pending.Enqueue(element);
                }
            }

            private IInboundEnvelope? DecodeFrame(ReadOnlySequence<byte> frameBody)
            {
                var decoded = ArteryEnvelopeCodec.Decode(frameBody);

                if (!decoded.TryGetManifestBytes(out var manifest))
                {
                    Log.Warning("Dropping inbound Artery frame: COMPRESSED manifest tag (ref/manifest compression is not implemented at G2).");
                    return null;
                }

                var payload = _stage.Serialization.Deserialize(decoded.Payload, decoded.Header.SerializerId, manifest);

                if (payload is IArteryControlMessage)
                {
                    // Control messages are rare and are not dispatched from their frame, so they keep the string.
                    decoded.TryGetManifest(out var controlManifest);
                    return new InboundEnvelope(payload, null, null, decoded.Header.OriginUid, decoded.Header.SerializerId, controlManifest);
                }

                var recipientKind = decoded.RecipientKind;
                if (recipientKind == ArteryTagKind.Compressed)
                {
                    Log.Warning(
                        "Dropping inbound ordinary-stream message of type [{0}]: COMPRESSED recipient tag " +
                        "(ref compression is not implemented at G2).", payload.GetType());
                    return null;
                }

                if (recipientKind == ArteryTagKind.Absent)
                {
                    Log.Warning(
                        "Dropping inbound ordinary-stream message of type [{0}] with no recipient.", payload.GetType());
                    return null;
                }

                // The dispatcher decodes the sender and recipient literals, and only when needed.
                return new InboundEnvelope(payload, null, null, decoded.Header.OriginUid, decoded.Header.SerializerId, string.Empty)
                {
                    Frame = decoded
                };
            }

            private void DeliverOrPull()
            {
                if (_pending.Count > 0)
                {
                    if (IsAvailable(_stage.Out))
                        Push(_stage.Out, _pending.Dequeue());

                    return;
                }

                // Parked on lane backpressure -- do NOT request more input from the connection
                // until the lane frees up room (this IS the connection-level backpressure signal:
                // stop reading more off the TCP pipe while a decoded item is stuck waiting for its
                // lane).
                if (_writeInFlight)
                    return;

                if (!IsClosed(_stage.In) && !HasBeenPulled(_stage.In))
                    Pull(_stage.In);
            }

            #region Lane mode (InboundLanes > 1, Ordinary-stream connections only)

            private void InitLanes()
            {
                var laneCount = _stage.InboundLanes;
                _laneLog = Log;
                var lanes = new Channel<LaneWorkItem>[laneCount];
                var onConsumerFailed = GetAsyncCallback<Exception>(FailStage);

                for (var i = 0; i < laneCount; i++)
                {
                    var channel = Channel.CreateBounded<LaneWorkItem>(new BoundedChannelOptions(_stage.InboundLaneBufferSize)
                    {
                        SingleWriter = true,
                        SingleReader = true,
                        AllowSynchronousContinuations = false,
                        FullMode = BoundedChannelFullMode.Wait
                    });
                    lanes[i] = channel;

                    var reader = channel.Reader;
                    var log = _laneLog;
                    var serializationProvider = _stage._serializationProvider;
                    var dispatch = _stage.DispatchOrdinary!;
                    var senders = new ArteryRemoteSenderCache();
                    // A consumer that ends abnormally would leave its lane unread: fail the stage so the connection restarts.
                    Task.Run(() => RunLaneConsumer(reader, serializationProvider, dispatch, senders, log))
                        .ContinueWith(t => onConsumerFailed(t.Exception!.GetBaseException()), TaskContinuationOptions.OnlyOnFaulted);
                }

                _lanes = lanes;

                // Test-observability only (see ArteryTransportSetup.OnInboundLanesInitialized) --
                // null (the production default) does nothing.
                _stage.OnLanesInitialized?.Invoke(laneCount);
            }

            /// <summary>
            /// Reads the next item, spinning briefly for one before giving up. Only reached after the
            /// consumer has just processed an item: when it then parks, the reader's next write to this
            /// lane has to wake it through the thread pool, a hand-off paid on the reader's thread.
            /// </summary>
            private static bool TryReadOrSpin(ChannelReader<LaneWorkItem> reader, out LaneWorkItem item)
            {
                if (reader.TryRead(out item))
                    return true;

                var spinner = new System.Threading.SpinWait();
                for (var i = 0; i < LaneSpinIterations; i++)
                {
                    spinner.SpinOnce(sleep1Threshold: -1);
                    if (reader.TryRead(out item))
                        return true;
                }

                return false;
            }

            // Ten iterations stay within SpinWait's busy-spin phase (no yields): a few microseconds at most.
            private const int LaneSpinIterations = 10;

            /// <summary>
            /// One lane's long-running consumer loop (design's benchmark-locked mechanism: one
            /// bounded <see cref="Channel{T}"/> per lane, one dedicated consumer loop per lane --
            /// runs on the default .NET ThreadPool via <see cref="Task.Run(Action)"/>, no dedicated
            /// dispatcher/thread). Awaits only BETWEEN messages
            /// (<see cref="ChannelReader{T}.WaitToReadAsync"/>/<see cref="ChannelReader{T}.TryRead"/>)
            /// -- <see cref="Akka.Serialization.Serialization.Deserialize(System.Buffers.ReadOnlySequence{byte},int,string)"/>
            /// is a plain synchronous call with NO internal <see langword="await"/>, so it always
            /// runs start-to-finish on whichever thread invokes it, which is exactly what keeps
            /// <see cref="Akka.Serialization.Serialization.CurrentTransportInformation"/> (a
            /// <c>[ThreadStatic]</c>) correct here even though different loop iterations may
            /// legitimately resume on different pool threads.
            /// </summary>
            private static async Task RunLaneConsumer(
                ChannelReader<LaneWorkItem> reader,
                Func<Akka.Serialization.Serialization> serializationProvider,
                Action<object, ArteryEnvelopeDecoded, ArteryRemoteSenderCache> dispatch,
                ArteryRemoteSenderCache senders,
                ILoggingAdapter log)
            {
                try
                {
                    while (await reader.WaitToReadAsync().ConfigureAwait(false))
                    {
                        while (TryReadOrSpin(reader, out var item))
                        {
                            // Decode on the lane: the reader left every literal undecoded. A
                            // malformed literal (or any other decode error) drops only this item.
                            // The dispatcher decodes the sender and recipient literals, and only
                            // when needed.
                            ArteryEnvelopeDecoded decoded;
                            ReadOnlySequence<byte> manifest;
                            try
                            {
                                decoded = ArteryEnvelopeCodec.Decode(item.FrameBody);
                                decoded.TryGetManifestBytes(out manifest);
                            }
                            catch (Exception ex)
                            {
                                log.Warning(ex, "Transient error decoding an inbound Artery frame; connection remains live.");
                                continue;
                            }

                            try
                            {
                                var message = serializationProvider().Deserialize(decoded.Payload, decoded.Header.SerializerId, manifest);
                                dispatch(message, decoded, senders);
                            }
                            catch (Exception ex) when (!Akka.IO.TlsCertificateSource.IsFatal(ex))
                            {
                                log.Warning(
                                    ex,
                                    "Transient error deserializing/dispatching an inbound Artery lane message " +
                                    "(serializer id [{0}], manifest [{1}]); connection remains live.",
                                    decoded.Header.SerializerId, Encoding.UTF8.GetString(in manifest));
                            }
                        }
                    }
                }
                catch (Exception ex) when (!Akka.IO.TlsCertificateSource.IsFatal(ex))
                {
                    log.Warning(ex, "Inbound Artery lane consumer loop terminated unexpectedly.");
                    throw;
                }
            }

            private void DrainReadyFramesLaneMode()
            {
                if (_writeInFlight)
                    return;

                while (_frameParser!.TryReadFrame(out var frameBody))
                {
                    bool handled;
                    try
                    {
                        handled = ProcessFrameLaneMode(frameBody);
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "Transient error decoding an inbound Artery frame; connection remains live.");
                        continue;
                    }

                    if (!handled)
                        return; // parked on a lane, or a control frame must pass the stages below first.
                }
            }

            /// <summary>
            /// Decodes the header (no string and no application payload on the normal path) of one frame on an
            /// Ordinary-stream, lane-enabled connection, then either (a) routes a genuine
            /// control-classified frame (should never happen here -- defensive only, see the type-level
            /// remarks) through the SAME inline path <see cref="DecodeFrame"/> uses, unchanged, or (b)
            /// hashes its raw recipient bytes (or, for a selection, its target path elements) to a lane
            /// and hands it off.
            /// Returns <see langword="false"/> only when (b) had to park on a full lane channel --
            /// the caller must stop draining further frames until that clears.
            /// </summary>
            private bool ProcessFrameLaneMode(ReadOnlySequence<byte> frameBody)
            {
                var decoded = ArteryEnvelopeCodec.Decode(frameBody);

                // Resolve borrowed manifest bytes only on the thread that deserializes this frame.
                var manifest = ReadOnlySequence<byte>.Empty;
                if (decoded.ManifestKind == ArteryTagKind.Compressed)
                {
                    Log.Warning("Dropping inbound Artery frame: COMPRESSED manifest tag (ref/manifest compression is not implemented at G2).");
                    return true;
                }

                if (decoded.Header.SerializerId == _stage.ControlMessageSerializerId)
                {
                    // Defensive only: a control-classified frame is not expected on an Ordinary
                    // connection (see the type-level remarks) -- deserialize INLINE exactly as the
                    // non-lane path does and push it through the ordinary Out pipeline so
                    // InboundHandshakeStage/SystemMessageAckerStage/DispatchInbound still see it.
                    // Draining stops here until those stages have handled it, so a later frame of the
                    // same read is checked only after, e.g., a handshake has registered its origin.
                    decoded.TryGetManifestBytes(out manifest);
                    var controlPayload = _stage.Serialization.Deserialize(decoded.Payload, decoded.Header.SerializerId, manifest);
                    decoded.TryGetManifest(out var controlManifest);
                    _pending.Enqueue(new InboundEnvelope(controlPayload, null, null, decoded.Header.OriginUid, decoded.Header.SerializerId, controlManifest));
                    return false;
                }

                // Mirrors InboundHandshakeStage.IsKnownOrigin gating exactly (same shared-registry
                // method, reused rather than reimplemented) -- "handshake completes before
                // user-message dispatch per connection" holds for the lane path too.
                if (!_stage.InboundContext!.IsKnownOrigin(decoded.Header.OriginUid))
                {
                    var now = _timeProvider.Now;
                    if (_lastUnknownOriginWarning is not { } lastWarning ||
                        now - lastWarning >= UnknownOriginWarnInterval)
                    {
                        Log.Warning(
                            "Dropping inbound lane-routed Artery message from unknown origin uid [{0}]: no completed handshake for this uid yet. " +
                            "The message is LOST - ordinary messages are not resent. [{1}] further drop(s) suppressed since the last warning.",
                            decoded.Header.OriginUid, _suppressedUnknownOriginDrops);
                        _lastUnknownOriginWarning = now;
                        _suppressedUnknownOriginDrops = 0;
                    }
                    else
                    {
                        _suppressedUnknownOriginDrops++;
                    }

                    return true;
                }

                // advanced.test-mode failure injection for the lane path (lane-routed traffic
                // bypasses the connection sink's InboundTestStage) -- the same known-origin
                // blackhole check that stage performs, keyed identically as
                // (localAddress, originAddress), and like that stage it runs before the quarantine
                // check, so a blackholed origin gets no quarantine notice. Unknown origins never
                // reach here (dropped by the IsKnownOrigin gate above, test-mode or not), so the
                // InboundTestStage's pre-handshake HandshakeReq special case has no lane-path
                // analog. See TestState's property remarks for the off-mode cost rationale.
                if (_stage.TestState is { } testState)
                {
                    var origin = _stage.InboundContext!.TryResolveOriginAddress(decoded.Header.OriginUid);
                    if (origin is not null &&
                        testState.IsBlackhole(_stage.InboundContext!.LocalAddress.Address, origin))
                    {
                        Log.Debug(
                            "dropping inbound lane-routed message from [{0}] with UID [{1}] because of blackhole",
                            origin, decoded.Header.OriginUid);
                        return true;
                    }
                }

                // The quarantine check for the lane path. It does what InboundQuarantineCheckStage
                // does, because lane traffic does not go through the sink that holds that stage.
                // The checks from InboundHandshakeStage and InboundTestStage are inlined here for
                // the same reason.
                //
                // This code deserializes the message here, which lane mode otherwise leaves to the
                // lane consumer. Two reasons make this acceptable:
                //   - Only frames from a quarantined uid get this far, so a healthy connection
                //     never runs this code.
                //   - ShouldNotifyOrigin must examine the message to decide about the notice.
                if (_stage.InboundContext!.IsClosed(decoded.Header.OriginUid))
                    return true;

                if (_stage.InboundContext.IsQuarantined(decoded.Header.OriginUid))
                {
                    var quarantinedOrigin = _stage.InboundContext!.TryResolveOriginAddress(decoded.Header.OriginUid);
                    object quarantinedMessage;
                    try
                    {
                        decoded.TryGetManifestBytes(out manifest);
                        quarantinedMessage = _stage.Serialization.Deserialize(decoded.Payload, decoded.Header.SerializerId, manifest);
                    }
                    catch (Exception ex)
                    {
                        // The code discards the frame in all conditions. A deserialization failure
                        // only prevents the notice for this one frame. The next discarded frame
                        // sends it.
                        Log.Debug(
                            ex,
                            "Dropping message (serializer id [{0}]) from [{1}#{2}] because the system is quarantined (payload not deserializable).",
                            decoded.Header.SerializerId, quarantinedOrigin, decoded.Header.OriginUid);
                        return true;
                    }

                    Log.Debug(
                        "Dropping message [{0}] from [{1}#{2}] because the system is quarantined",
                        quarantinedMessage.GetType(), quarantinedOrigin, decoded.Header.OriginUid);

                    if (quarantinedOrigin is not null && InboundQuarantineCheckStage.ShouldNotifyOrigin(quarantinedMessage, _stage.InboundContext!, decoded.Header.OriginUid))
                    {
                        _stage.InboundContext!.SendControl(
                            quarantinedOrigin,
                            new ArteryQuarantined(_stage.InboundContext!.LocalAddress, decoded.Header.OriginUid));
                    }

                    return true;
                }

                return RouteByRecipientBytes(decoded, frameBody);
            }

            /// <summary>
            /// Routes by the raw recipient bytes. Checks the recipient tag, validates the recipient literal's
            /// bounds, hashes its raw UTF-8 bytes to a lane without creating a string, and hands the
            /// whole frame body to the lane. A malformed recipient literal throws
            /// <see cref="ArteryEnvelopeException"/>, which the drain loop logs and treats as a drop
            /// of this one frame. The manifest and sender literals are validated when the lane
            /// decodes them.
            /// </summary>
            private bool RouteByRecipientBytes(in ArteryEnvelopeDecoded decoded, ReadOnlySequence<byte> frameBody)
            {
                var recipientKind = decoded.RecipientKind;
                if (recipientKind == ArteryTagKind.Compressed)
                {
                    Log.Warning(
                        "Dropping inbound ordinary-stream message (serializer id [{0}]): COMPRESSED recipient tag " +
                        "(ref compression is not implemented at G2).", decoded.Header.SerializerId);
                    return true;
                }

                if (recipientKind == ArteryTagKind.Absent)
                {
                    Log.Warning("Dropping inbound ordinary-stream message (serializer id [{0}]) with no recipient.", decoded.Header.SerializerId);
                    return true;
                }

                if (_lanes is null)
                    return DispatchInline(decoded);

                var recipientBytes = decoded.GetRecipientLiteralBytes();

                // Lane choice. ActorSelectionMessage keeps its string key (BuildSelectionLaneKey + char
                // hash); a message with both a sender and a recipient id takes its pair's lane; anything
                // else hashes the recipient literal's raw bytes. All are pure functions of the frame
                // contents, so a given sender-recipient pair always maps to one lane.
                var laneIndex = -1;
                if (decoded.Header.SerializerId == _stage.SelectionMessageSerializerId)
                {
                    var selectionKey = BuildSelectionLaneKey(decoded.Payload);
                    if (selectionKey is not null)
                        laneIndex = LaneFor(selectionKey, _stage.InboundLanes);
                }

                if (laneIndex < 0)
                {
                    var header = decoded.Header;
                    laneIndex = header.SenderId != 0 && header.RecipientId != 0
                        ? Association.SelectPairLane(header.SenderId, header.RecipientId, _stage.InboundLanes)
                        : ArteryLaneHash.FromUtf8(recipientBytes, _stage.InboundLanes);
                }

                return TryRouteToLane(laneIndex, new LaneWorkItem(frameBody));
            }

            /// <summary>
            /// InboundLanes = 1: deserializes and dispatches a checked ordinary frame right here, on
            /// this stage's own thread, as a lane consumer would. A deserialization failure throws
            /// to the drain loop, which logs it and drops only this frame.
            /// </summary>
            private bool DispatchInline(in ArteryEnvelopeDecoded decoded)
            {
                decoded.TryGetManifestBytes(out var manifest);
                var message = _stage.Serialization.Deserialize(decoded.Payload, decoded.Header.SerializerId, manifest);
                _stage.DispatchOrdinary!(message, decoded, _inlineSenders);
                return true;
            }

            /// <summary>
            /// Parses ONLY the outer <c>SelectionEnvelope</c> wire wrapper (<c>MessageContainerSerializer</c>'s
            /// format) to recover an <c>ActorSelectionMessage</c>'s OWN target path elements, WITHOUT
            /// deserializing the wrapped application message it carries (that stays fully deferred to
            /// the lane, exactly like any other ordinary message) -- see the type-level
            /// "ActorSelectionMessage lane key" remarks for why <c>RecipientPath</c> alone cannot be
            /// used here. Returns <see langword="null"/> (safe fallback to <c>RecipientPath</c>-based
            /// hashing -- same-lane, never WRONG) if the wrapper has no pattern elements or fails to
            /// parse for any reason.
            /// </summary>
            private static string? BuildSelectionLaneKey(in ReadOnlySequence<byte> payload)
            {
                try
                {
                    var bytes = payload.IsSingleSegment ? payload.FirstSpan.ToArray() : payload.ToArray();
                    var envelope = Akka.Remote.Serialization.Proto.Msg.SelectionEnvelope.Parser.ParseFrom(bytes);
                    if (envelope.Pattern.Count == 0)
                        return null;

                    var sb = new StringBuilder();
                    foreach (var element in envelope.Pattern)
                        sb.Append('/').Append(element.Matcher);

                    return sb.ToString();
                }
                catch
                {
                    return null;
                }
            }

            /// <summary>
            /// Deterministic FNV-1a hash of <paramref name="key"/>, unsigned-mod'd into
            /// <c>[0, lanes)</c>. Unsigned mod (not <see cref="Math.Abs(int)"/> on a signed hash)
            /// deliberately avoids the classic <c>Math.Abs(int.MinValue)</c> overflow trap (which
            /// returns <see cref="int.MinValue"/> unchanged, still negative).
            /// </summary>
            private static int LaneFor(string key, int lanes) => ArteryLaneHash.FromChars(key, lanes);

            /// <summary>
            /// Attempts to hand <paramref name="item"/> to lane <paramref name="laneIndex"/>'s
            /// channel. Returns <see langword="true"/> if it was written (or safely dropped because
            /// the lane's channel is already completing -- a teardown race, not a capacity problem).
            /// Returns <see langword="false"/> if the channel was full: the item is PARKED (never
            /// dropped) and re-attempted once <see cref="ChannelWriter{T}.WaitToWriteAsync"/>'s
            /// continuation fires (<see cref="OnLaneWriteAvailable"/>) -- the caller must stop
            /// draining further frames from this connection until then, which is exactly the
            /// backpressure signal design.md calls for (never block a stage thread; never drop).
            /// </summary>
            private bool TryRouteToLane(int laneIndex, LaneWorkItem item)
            {
                var writer = _lanes![laneIndex].Writer;
                if (writer.TryWrite(item))
                    return true;

                var continuation = writer.WaitToWriteAsync();
                if (continuation.IsCompletedSuccessfully)
                {
                    var available = continuation.GetAwaiter().GetResult();
                    if (available && writer.TryWrite(item))
                        return true;

                    // Either the channel was completed underneath us (available == false -- a
                    // teardown race) or another writer already took the freed slot -- SingleWriter
                    // means the latter cannot happen here, so this is the teardown race. Drop with
                    // a debug log rather than parking on a channel that will never accept another
                    // write.
                    Log.Debug("Dropping inbound Artery ordinary message: lane [{0}]'s channel is already completing.", laneIndex);
                    return true;
                }

                _parkedLaneIndex = laneIndex;
                _parkedItem = item;
                _writeInFlight = true;
                continuation.AsTask().ContinueWith(_onLaneWriteReady!, TaskContinuationOptions.ExecuteSynchronously);
                return false;
            }

            private void OnLaneWriteAvailable(bool available)
            {
                _writeInFlight = false;
                var writer = _lanes![_parkedLaneIndex].Writer;

                if (available && writer.TryWrite(_parkedItem))
                {
                    _parkedItem = default;
                }
                else
                {
                    // Channel completed underneath us (connection tearing down) -- drop; teardown
                    // is already in progress, there is nothing further to do for this element.
                    if (!available)
                        Log.Debug("Dropping inbound Artery ordinary message: lane [{0}]'s channel completed while parked.", _parkedLaneIndex);
                    _parkedItem = default;
                }

                // Resume: drain whatever further frames are already buffered, then either push a
                // pending control envelope, pull more input, or -- if upstream had ALREADY
                // finished while we were parked -- complete the stage now (nothing else will
                // re-trigger that check for a connection carrying only ordinary/lane traffic).
                DrainReadyFramesLaneMode();
                DeliverOrPull();

                if (NothingLeftToEmit && IsClosed(_stage.In))
                    CompleteInputStage();
            }

            #endregion
        }
    }

    /// <summary>
    /// INTERNAL API. FNV-1a lane hashing for inbound lane routing.
    /// </summary>
    internal static class ArteryLaneHash
    {
        private const uint OffsetBasis = 2166136261;
        private const uint Prime = 16777619;

        /// <summary>
        /// FNV-1a over the chars of <paramref name="key"/>, unsigned-mod'd into <c>[0, lanes)</c>.
        /// Unsigned mod avoids the <c>Math.Abs(int.MinValue)</c> overflow trap.
        /// </summary>
        public static int FromChars(string key, int lanes)
        {
            var hash = OffsetBasis;
            foreach (var c in key)
            {
                hash ^= c;
                hash *= Prime;
            }

            return (int)(hash % (uint)lanes);
        }

        /// <summary>
        /// The lane for a recipient literal, computed from its raw UTF-8 bytes. The lane is always the
        /// one <see cref="FromChars"/> would give for <c>Encoding.UTF8.GetString(bytes)</c>, so the
        /// lane key is identical to hashing the decoded string for every input. Pure-ASCII bytes
        /// (every valid actor path) are hashed in one pass with the same FNV-1a constants and no
        /// string is created, because each ASCII byte equals its char. On the first byte >= 0x80 the
        /// literal takes a slow path: it is decoded with the same replacement-fallback decoder and the
        /// chars are hashed, which keeps byte strings that decode to the same string (for example a
        /// trailing 0x80 and 0x81) on one lane.
        /// </summary>
        public static int FromUtf8(in ReadOnlySequence<byte> utf8, int lanes)
        {
            var hash = OffsetBasis;
            if (utf8.IsSingleSegment)
            {
                if (!TryMixAscii(ref hash, utf8.First.Span))
                    return FromChars(Encoding.UTF8.GetString(utf8.ToArray()), lanes);
            }
            else
            {
                foreach (var segment in utf8)
                {
                    if (!TryMixAscii(ref hash, segment.Span))
                        return FromChars(Encoding.UTF8.GetString(utf8.ToArray()), lanes);
                }
            }

            return (int)(hash % (uint)lanes);
        }

        private static bool TryMixAscii(ref uint hash, ReadOnlySpan<byte> bytes)
        {
            var h = hash;
            for (var i = 0; i < bytes.Length; i++)
            {
                var b = bytes[i];
                if (b >= 0x80)
                    return false;

                h ^= b;
                h *= Prime;
            }

            hash = h;
            return true;
        }
    }
}
