//-----------------------------------------------------------------------
// <copyright file="ArteryRemoting.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Internal;
using Akka.Dispatch.SysMsg;
using Akka.Event;
using Akka.Remote.Transport;
using Akka.Streams;
using Akka.Streams.Dsl;
using Akka.Streams.Implementation;
using Akka.Util;
// Akka.IO types aliased individually rather than imported wholesale: `using Akka.IO;` would make
// Tcp/TcpExt ambiguous with the Akka.Streams.Dsl Tcp/TcpExt this file uses for the transport.
using Inet = Akka.IO.Inet;
using OwnedSequenceSegment = Akka.IO.OwnedSequenceSegment;
using TlsCertificateRotation = Akka.IO.TlsCertificateRotation;

namespace Akka.Remote.Artery
{
    /// <summary>
    /// INTERNAL API.
    ///
    /// <see cref="RemoteTransport"/> implementation for Artery TCP remoting (EXPERIMENTAL,
    /// under active development -- see <c>openspec/changes/artery-tcp-remoting/design.md</c>).
    ///
    /// <para>
    /// This now hosts task group 7, "Reliable System Messages" (design.md gate G3), on top of task
    /// group 6's control stream: each association materializes TWO independent outbound streams --
    /// ordinary (user messages) and control (handshake, heartbeat, quarantine notice, AND -- new at
    /// group 7 -- reliably-delivered system messages + their Ack/Nack replies) -- each on its own
    /// bounded queue and its own TCP connection (see <see cref="MaterializeOutboundStream"/>). The
    /// DeathWatch triple (Watch/Unwatch/DeathWatchNotification) + Terminate now ride the control
    /// stream through <see cref="SystemMessageDeliveryStage"/> (outbound) /
    /// <see cref="SystemMessageAckerStage"/> (inbound) for exactly-once, strictly-in-order delivery;
    /// every other system message type is unaffected. Remote deploy's <c>DaemonMsgCreate</c> -- not
    /// itself an <see cref="ISystemMessage"/> -- ALSO rides the control stream (as a plain, unwrapped
    /// envelope, bypassing <see cref="SystemMessageDeliveryStage"/>'s delivery/ack sequencing) so it is
    /// ordered ahead of the reliably-delivered <c>Watch</c> that remote deployment sends immediately
    /// afterwards; the two used to travel on independent, unordered streams, letting <c>Watch</c>
    /// systematically win the race against a not-yet-created actor (Pekko <c>Association.scala</c>
    /// parity). Since first ORDINARY messages can conversely still precede the create across the two
    /// streams, the inbound dispatch retries remote-deployed recipient resolution on a bounded
    /// schedule instead of dead-lettering (Pekko <c>Codecs.scala</c> parity -- see
    /// <see cref="RetryResolveRemoteDeployedRecipient"/>). Message sent -> received -> dispatched to
    /// the correct actor; classic remoting is unaffected.
    /// </para>
    ///
    /// <para>
    /// <b>Connection cardinality (verify against design.md).</b> Artery uses SEPARATE per-direction
    /// TCP connections -- there is no single bidirectional "association socket". When system A
    /// first sends to a B-hosted actor, A materializes an OUTBOUND ordinary connection A-&gt;B
    /// (whose <see cref="OutboundHandshakeStage"/> instance routes its <see cref="HandshakeReq"/>
    /// via the control side channel -- see <see cref="EnqueueControl"/>) plus, lazily, an OUTBOUND
    /// CONTROL connection A-&gt;B the first time any control message actually needs sending. B's
    /// <see cref="InboundHandshakeStage"/> replies with a <see cref="HandshakeRsp"/> via
    /// <see cref="IInboundContext.SendControl"/>, which ALSO routes through <see cref="EnqueueControl"/>
    /// keyed by A's address -- i.e. B materializes (or reuses) its OWN outbound CONTROL connection
    /// B-&gt;A to carry the reply. Neither system ever writes to a socket it accepted (inbound);
    /// every direction of every stream type gets its own independently-materialized outbound
    /// connection.
    /// </para>
    ///
    /// <para>
    /// <b>Reconnect (design.md group 9, "Association outbound-stream lifecycle: reconnect").</b>
    /// An outbound stream's TCP connection is no longer a one-shot affair: when either stream
    /// (ordinary or control) terminates for any reason -- other than this system's own
    /// <see cref="Shutdown"/> -- <see cref="ScheduleOutboundRestart"/> resets that stream's
    /// materialize-once gate and schedules re-materialization after <c>outbound-restart-backoff</c>
    /// (unlimited retries, fixed backoff, no restart-count give-up). The CONTROL stream always
    /// restarts (it pierces quarantine); the ORDINARY stream does not restart while the
    /// association's CURRENT peer uid is quarantined (<see cref="Send"/> already gates ordinary
    /// sends for that uid, so reconnecting would only waste a connection). See
    /// <see cref="MaterializeOutboundStream"/>'s "Reconnect" remarks for the full mechanism.
    /// </para>
    /// </summary>
    internal sealed class ArteryRemoting : RemoteTransport, IControlMessageSubscriber
    {
        private readonly ArterySettings _settings;
        private readonly ILoggingAdapter _log;
        private readonly AssociationRegistry _registry;

        /// <summary>
        /// <c>akka.remote.untrusted-mode</c> and <c>akka.remote.trusted-selection-paths</c>, read once.
        /// <see cref="DispatchToRecipient"/> applies them the way classic remoting's
        /// <see cref="DefaultMessageDispatcher"/> does.
        /// </summary>
        private readonly bool _untrustedMode;
        private readonly HashSet<string> _trustedSelectionPaths;

        /// <summary>
        /// Failure-injection blackhole state (<c>akka.remote.artery.advanced.test-mode</c>), or
        /// <see langword="null"/> when test-mode is off -- see <see cref="TestState"/>.
        /// </summary>
        private readonly SharedTestState? _testState;

        /// <summary>
        /// Test-observability accessor for <see cref="_registry"/> (design.md task 8.5, "slow
        /// receiver tests proving queues do not grow unbounded"): lets tests reach a live
        /// association's <see cref="Association.OutboundQueueCount"/>/<see cref="Association.ControlQueueCount"/>,
        /// and (via <see cref="AssociationRegistry.CompleteHandshake"/>) fake a completed handshake
        /// against a peer that will never actually respond, without needing a second real, reachable
        /// <see cref="ArteryRemoting"/> instance on the wire. Production code never reads this --
        /// every production access to associations goes through the instance methods above that
        /// already close over <see cref="_registry"/>.
        /// </summary>
        internal AssociationRegistry Registry => _registry;

        /// <summary>
        /// Subscribers notified (task 6.2) for every decoded, non-handshake inbound control
        /// message, across every association's control connection. <see cref="ArteryRemoting"/>
        /// subscribes itself in <see cref="Start"/> to handle <see cref="ArteryHeartbeat"/> /
        /// <see cref="ArteryQuarantined"/>; group 7's reliable system-message stages subscribe
        /// here too, once they land.
        /// </summary>
        private ImmutableList<IControlMessageSubscriber> _controlSubscribers = ImmutableList<IControlMessageSubscriber>.Empty;

        private volatile HashSet<Address>? _addresses;
        private volatile Address? _defaultAddress;

        private ActorMaterializer? _materializer;
        private TcpExt? _tcp;
        private Tcp.ServerBinding? _binding;

        // Transport-wide shutdown guard + teardown, mirroring Pekko's ArteryTransport (its
        // `hasBeenShutdown` AtomicBoolean + the shared "transportKillSwitch"). _isShutdown is set
        // FIRST in Shutdown() so no NEW outbound stream is materialized once teardown begins (see the
        // guard at the top of MaterializeOutboundStream). _killSwitch is woven into EVERY inbound and
        // outbound stream graph, so a single Shutdown() on it tears them all down at once. Shutdown()
        // DOES call _materializer.Shutdown(), but only after waiting for its streams to stop on their
        // own (see WaitForStreamsToStopAsync) -- see Shutdown's own remarks for why that wait matters.
        private volatile bool _isShutdown;
        private readonly SharedKillSwitch _killSwitch = KillSwitches.Shared("arteryTransportKillSwitch");
        private UniqueAddress _localUniqueAddress;
        private AssociationRegistryInboundContext? _inboundContext;

        /// <summary>
        /// The <see cref="ArrayPool{T}"/> every materialized outbound stream's
        /// <see cref="ArteryEncodeStage"/> rents its encode buffers from -- sourced from
        /// <see cref="ArteryTransportSetup.EncodeBufferPool"/> (read once in <see cref="Start"/>).
        /// When no override is supplied (the production default) this is a transport-scoped
        /// <see cref="ArrayPool{T}.Create()"/> instance rather than <see cref="ArrayPool{T}.Shared"/>:
        /// the encode buffer is rented on the materialization thread and returned on the TCP write
        /// thread, and a dedicated per-transport pool avoids thrashing <see cref="ArrayPool{T}.Shared"/>'s
        /// per-core buckets with that cross-thread traffic (see <see cref="Start"/> for the full
        /// rationale). Replaces the former mutable static test hook (<c>EncodePoolOverrideForTests</c>)
        /// -- see <see cref="ArteryTransportSetup"/> for why (per-<see cref="ExtendedActorSystem"/>
        /// configuration, not a process-wide static, so concurrently-running tests never race
        /// each other over it).
        /// </summary>
        private ArrayPool<byte>? _encodeBufferPool;

        /// <summary>
        /// The DEDICATED <see cref="ArrayPool{T}"/> the LARGE-MESSAGE outbound stream's
        /// <see cref="ArteryEncodeStage"/> rents its encode buffers from (task 10.2) -- kept
        /// SEPARATE from <see cref="_encodeBufferPool"/> rather than shared, since large-message
        /// buffers are (by construction) much bigger than ordinary/control ones and would
        /// otherwise pollute <see cref="_encodeBufferPool"/>'s bucket sizing. Sized directly from
        /// <see cref="ArterySettings.MaximumLargeFrameSize"/>/<see cref="ArterySettings.LargeBufferPoolSize"/>
        /// via <see cref="ArrayPool{T}.Create(int, int)"/> -- mapping Pekko's <c>EnvelopeBufferPool</c>
        /// (maximumFrameSize, bufferPoolSize) sizing onto this port's ArrayPool idiom (maxArrayLength,
        /// maxArraysPerBucket). Created unconditionally in <see cref="Start"/> (harmless bucket
        /// bookkeeping if the large stream is never used) -- see
        /// <see cref="Association.DefaultLargeQueueCapacity"/>'s remarks for the same
        /// "always allocate, only conditionally used" pattern.
        /// </summary>
        private ArrayPool<byte>? _largeEncodeBufferPool;

        /// <summary>
        /// Per-LANE dedicated <see cref="ArrayPool{T}"/> instances (outbound-lanes) -- one
        /// independent <see cref="ArrayPool{T}.Create()"/> per lane, NOT shared with each other,
        /// with <see cref="_encodeBufferPool"/> (which continues to serve the control stream, and
        /// the ordinary stream at the <c>outbound-lanes = 1</c> default), or with
        /// <see cref="_largeEncodeBufferPool"/>. Each lane's <see cref="ArteryEncodeStage"/> rents
        /// on its own lane's materialization thread and returns on the ONE shared TCP write
        /// thread -- giving every lane its own pool avoids the SAME cross-thread
        /// rent-here-return-there bucket-thrashing pattern <see cref="_encodeBufferPool"/>'s own
        /// remarks describe for <see cref="ArrayPool{T}.Shared"/> (measured ~10% throughput loss
        /// there), just one level down (lane vs. transport-wide). This is the CONSERVATIVE choice
        /// (favor isolation over pool-instance count); whether per-lane pools actually beat one
        /// pool shared across all lanes (fewer pool instances, at the cost of reintroducing
        /// cross-lane rent/return traffic) is an open question a micro-benchmark should answer
        /// before this gate signs off -- see the outbound-lanes report.
        ///
        /// <para>
        /// Empty (never indexed) at <c>outbound-lanes = 1</c> -- the ordinary stream at the default
        /// lane count never reads this array; it uses <see cref="_encodeBufferPool"/> via the
        /// UNCHANGED <see cref="MaterializeOutboundStream"/> path (gate B).
        /// </para>
        /// </summary>
        private ArrayPool<byte>[]? _laneEncodeBufferPools;

        /// <summary>
        /// Fault-injection test hook (design.md gate G3) -- see <see cref="ArteryTransportSetup.DropOutboundControlMessage"/>.
        /// Read once from <see cref="ArteryTransportSetup"/> in <see cref="Start"/>; <see langword="null"/>
        /// (production default) disables it entirely.
        /// </summary>
        private Func<object, bool>? _dropOutboundControlMessage;

        /// <summary>
        /// Bounded retry-resolve for REMOTE-DEPLOYED inbound recipients (Pekko <c>Codecs.scala</c>
        /// Decoder parity: <c>RetryResolveRemoteDeployedRecipient</c>, 20 attempts x 50ms). With
        /// <see cref="DaemonMsgCreate"/> riding the control stream, the FIRST ordinary messages to a
        /// freshly-deployed actor can arrive on the ordinary stream before the create has been
        /// processed; instead of dead-lettering them, the resolve is retried on this schedule and the
        /// messages buffered (per recipient path, FIFO) until the actor exists. After exhaustion the
        /// path is banned -- see <see cref="_bannedRemoteDeployedActorRefs"/> -- and everything
        /// buffered goes to dead letters via the <see cref="EmptyLocalActorRef"/> it resolved to.
        /// </summary>
        private static readonly TimeSpan RetryResolveRemoteDeployedRecipientInterval = TimeSpan.FromMilliseconds(50);
        private const int RetryResolveRemoteDeployedRecipientAttempts = 20;

        /// <summary>
        /// In-flight retry-resolve state, keyed by recipient path. An entry exists only while its
        /// retry timer chain is live; it is removed (after its <see cref="PendingRemoteDeployedResolve.Done"/>
        /// flag latches under the entry's own gate) once the resolve succeeds or gives up.
        /// <see cref="_pendingRemoteDeployedResolveCount"/> mirrors the entry count so the ordinary
        /// dispatch hot path can skip the dictionary lookup entirely with one volatile read.
        /// </summary>
        private readonly ConcurrentDictionary<string, PendingRemoteDeployedResolve> _pendingRemoteDeployedResolves = new();
        private int _pendingRemoteDeployedResolveCount;

        /// <summary>
        /// The default for <see cref="RemoteDeployedBufferCapacity"/>. Pekko's decoder holds one message
        /// per inbound stream while it retries. This transport buffers per recipient path instead, so it
        /// caps the total. A legitimate burst only fills the buffers between a remote deployment and the
        /// next retry tick (<see cref="RetryResolveRemoteDeployedRecipientInterval"/>).
        /// </summary>
        internal const int DefaultRemoteDeployedBufferCapacity = 10_000;

        /// <summary>
        /// How many inbound messages all remote-deploy retry buffers together may hold. The peer picks
        /// the recipient paths, so without a cap it could grow the buffers without limit. INTERNAL: a
        /// test may lower it before any traffic arrives.
        /// </summary>
        internal int RemoteDeployedBufferCapacity { get; set; } = DefaultRemoteDeployedBufferCapacity;

        /// <summary>Messages held in the remote-deploy retry buffers now. INTERNAL: exposed for tests.</summary>
        internal int BufferedRemoteDeployedMessageCount => Volatile.Read(ref _bufferedRemoteDeployedMessageCount);

        private int _bufferedRemoteDeployedMessageCount;
        private int _remoteDeployedBufferFullWarned;

        /// <summary>Local refs by the id the envelope header carries; see <see cref="ArteryLocalRefCache"/>.</summary>
        private readonly ArteryLocalRefCache _localRefs = new();

        /// <summary>
        /// Recipient paths whose retry-resolve was exhausted without the actor ever appearing --
        /// Pekko parity: further messages for a banned path skip the (expensive) retry machinery and
        /// dead-letter immediately, "if many messages are sent to such dead refs the resolve process
        /// will slow down other messages". Bounded exactly like Pekko's: cleared wholesale at 100
        /// entries. Guarded by its own lock (Pekko's is stage-local single-threaded state; this one
        /// is shared across inbound connections/lanes).
        /// </summary>
        private readonly HashSet<string> _bannedRemoteDeployedActorRefs = new();
        private readonly object _bannedRemoteDeployedGate = new();

        /// <summary>
        /// Per-recipient-path buffer + retry bookkeeping for <see cref="_pendingRemoteDeployedResolves"/>.
        /// All mutation of <see cref="Buffered"/>/<see cref="Done"/> happens under <see cref="Gate"/>;
        /// the final flush also DELIVERS under it, so a dispatch thread that observes
        /// <see cref="Done"/> is guaranteed the flush has fully completed -- preserving per-recipient
        /// FIFO between buffered and directly-delivered messages. <see cref="AttemptsLeft"/> is only
        /// touched by the (strictly sequential) retry timer chain.
        /// </summary>
        private sealed class PendingRemoteDeployedResolve
        {
            public readonly object Gate = new();
            public readonly Queue<(object Message, string? SenderPath, long OriginUid)> Buffered = new();
            public bool Done;
            public int AttemptsLeft = RetryResolveRemoteDeployedRecipientAttempts;
        }

        /// <summary>
        /// Test-observability hook (inbound lanes) -- see <see cref="ArteryTransportSetup.OnInboundLanesInitialized"/>.
        /// Read once from <see cref="ArteryTransportSetup"/> in <see cref="Start"/>; <see langword="null"/>
        /// (production default) disables it entirely.
        /// </summary>
        private Action<int>? _onInboundLanesInitialized;

        /// <summary>
        /// Test-observability hook (P5 regression guard) -- see <see cref="ArteryTransportSetup.OnBoundPortKnown"/>.
        /// Read once from <see cref="ArteryTransportSetup"/> in <see cref="Start"/>; <see langword="null"/>
        /// (production default) disables it entirely.
        /// </summary>
        private Action<bool>? _onBoundPortKnown;

        /// <summary>Fault-injection hook -- see <see cref="ArteryTransportSetup.OnOutboundControlStarted"/>.</summary>
        private Action<Address, Action>? _onOutboundControlStarted;

        /// <summary>
        /// Applied to EVERY Artery socket: the accepting <c>Tcp.Bind</c> and both outbound
        /// <c>Tcp.OutgoingConnection</c> call sites in <see cref="MaterializeOutboundStream"/>.
        /// Explicitly-pinned large socket buffers prevent the kernel shrinking the receiver's
        /// window below loopback's MSS under memory pressure, which springs a sender-side
        /// silly-window-syndrome stall (rwnd_limited forever, observed as an intermittent
        /// benchmark wedge; see ss evidence: notsent+persist-timer with all app layers idle).
        /// Pinning &gt;&gt; MSS makes the trap unreachable.
        ///
        /// <para>
        /// Also carries an <see cref="Inet.SO.PipeBufferSize"/> (<see cref="ArterySettings.TcpPipeBufferSize"/>,
        /// 1 MiB by default) so <c>TcpIncomingConnection</c>/<c>TcpOutgoingConnection</c> size their
        /// input pipe's pause/resume watermarks to match these socket buffers, instead of falling back
        /// to Akka.IO's much smaller default (derived from <c>akka.io.tcp.receive-buffer-size</c>,
        /// 8 KiB) -- that default throttles the read pump well below what these pinned sockets can
        /// sustain under high-in-flight or one-way flood traffic.
        /// </para>
        /// </summary>
        internal static IImmutableList<Inet.SocketOption> BuildArterySocketOptions(ArterySettings settings) =>
            ImmutableList.Create<Inet.SocketOption>(
                new Inet.SO.ReceiveBufferSize(1024 * 1024),
                new Inet.SO.SendBufferSize(1024 * 1024),
                new Inet.SO.PipeBufferSize(settings.TcpPipeBufferSize, minimumWriteSegmentSize: 64 * 1024, minimumReadSegmentSize: 32 * 1024));

        private Flow<ReadOnlySequence<byte>, ReadOnlySequence<byte>, Task<Tcp.OutgoingConnection>>
            CreateOutgoingConnection(EndPoint remoteEndpoint)
        {
            if (_tlsSettings is null)
                return _tcp!.OutgoingConnection(remoteEndpoint, options: _arterySocketOptions, halfClose: false);

            return _tcp!.OutgoingConnectionTls(remoteEndpoint, _tlsSettings.ClientSettings,
                options: _arterySocketOptions, halfClose: false);
        }

        private readonly IImmutableList<Inet.SocketOption> _arterySocketOptions;
        private ArteryTlsSettings? _tlsSettings;

        // Runs the certificate source's poll every TlsCertificateRotation.PollInterval, the same as the DotNetty transport.
        private ICancelable? _certificateSourcePoll;

        /// <summary>
        /// Initializes a new instance of the <see cref="ArteryRemoting"/> class.
        /// </summary>
        /// <param name="system">The actor system that owns this remoting transport.</param>
        /// <param name="provider">The remote actor reference provider used to resolve remote actor paths.</param>
        public ArteryRemoting(ExtendedActorSystem system, RemoteActorRefProvider provider)
            : base(system, provider)
        {
            _log = Logging.GetLogger(system, "artery");
            _settings = new ArterySettings(system.Settings.Config.GetConfig("akka.remote.artery"));
            _untrustedMode = provider.RemoteSettings.UntrustedMode;
            _trustedSelectionPaths = new HashSet<string>(provider.RemoteSettings.TrustedSelectionPaths);
            _arterySocketOptions = BuildArterySocketOptions(_settings);
            // Sized from THIS transport's own settings (fix for the 78x-undersized 256 default that
            // caused spurious quarantines under a mass-termination Unwatch burst) rather than the
            // registry's own hardcoded defaults -- see ArterySettings.OutboundMessageQueueSize /
            // OutboundControlQueueSize / OutboundLargeMessageQueueSize (task 10.2).
            _registry = new AssociationRegistry(
                _settings.OutboundMessageQueueSize, _settings.OutboundControlQueueSize, _settings.OutboundLargeMessageQueueSize,
                _settings.OutboundLanes, _settings.HandshakeTimeout);

            // advanced.test-mode (Pekko ArteryTransport parity): the shared blackhole state the
            // failure-injection test stages consult. Deliberately NULL (not merely empty) when
            // test-mode is off -- every insertion point gates on `_testState is not null` at
            // MATERIALIZATION time, so the off-mode pipelines are composed exactly as if this
            // feature did not exist (same discipline as the lanes=1 default).
            _testState = _settings.TestMode ? new SharedTestState() : null;
        }

        /// <summary>
        /// The shared failure-injection state (<c>advanced.test-mode</c>), or <see langword="null"/>
        /// when test-mode is off. INTERNAL: exposed for Akka.Remote.Tests assertions only.
        /// </summary>
        internal SharedTestState? TestState => _testState;

        /// <summary>
        /// Whether <c>akka.remote.artery.advanced.test-mode</c> is on. INTERNAL: consulted by the
        /// multi-node TestConductor (<c>Conductor.RequireTestConductorTransport</c>) to fail fast
        /// when a failure-injection command is issued against an artery transport without
        /// test-mode -- the artery analog of the classic trttl/gremlin adapter-protocol check.
        /// </summary>
        internal bool TestModeEnabled => _settings.TestMode;

        /// <inheritdoc/>
        public override ISet<Address> Addresses => _addresses!;

        /// <inheritdoc/>
        public override Address DefaultAddress => _defaultAddress!;

        /// <inheritdoc/>
        public override void Start()
        {
            _log.Info("Starting Artery TCP remoting on [{0}:{1}]", _settings.CanonicalHostname, _settings.CanonicalPort);
            _log.Warning(
                "Artery TCP remoting is EXPERIMENTAL and under active development -- reliable system-message " +
                "delivery (seq/Ack/Nack/resend over the control stream), outbound lanes " +
                "(akka.remote.artery.advanced.outbound-lanes), and inbound lanes " +
                "(akka.remote.artery.advanced.inbound-lanes) have landed; no compression yet. " +
                "Do not use in production.");

            // /system, NOT /user. RemotingTerminator's TerminationHook -- the thing that eventually
            // calls Shutdown() below, including its outbound flush -- only fires once the SYSTEM
            // guardian observes Terminated(userGuardian) (BuiltInActors.cs's SystemGuardianActor;
            // RemoteActorRefProvider.cs's remoting-terminator/WaitDaemonShutdown). ActorMaterializer.Create(System)
            // hosts its StreamSupervisor as a /user actor (it is the process-wide DefaultMaterializer,
            // shared with ordinary Streams usage), so a graceful ActorSystem.Terminate() stops every
            // Artery stream -- via the ordinary /user guardian teardown -- BEFORE Shutdown() ever runs.
            // FlushOutboundStreamsAsync then finds every stream already faulted with
            // AbruptStageTerminationException, and akka.remote.artery.advanced.flush-wait-on-shutdown
            // flushes nothing. Classic remoting already avoids this by hosting its whole transport tree
            // under /system (Remoting.cs's /system/transports, /system/endpointManager); Pekko's artery
            // does the same for its own materializer (ArteryTransport.scala's SystemMaterializer). A
            // /system-hosted StreamSupervisor survives the /user teardown, so the outbound streams are
            // still alive -- and the flush has something left to flush -- when Shutdown() finally runs.
            // This transport still reaps it explicitly at the end of Shutdown() (materializer?.Shutdown()),
            // so its lifetime does not depend on when /system itself eventually tears down either.
            _materializer = CreateSystemMaterializer();
            _tcp = System.TcpStream();
            var tlsSetup = System.Settings.Setup.Get<ArteryTlsSetup>();
            // Each transport gets its own error limiter; two nodes that share one settings object share the source only.
            _tlsSettings = tlsSetup.HasValue ? tlsSetup.Value.Settings.ForTransport() : null;

            // A certificate source may need its first look-up before the node can present a certificate. Check it
            // before binding, as the DotNetty transport does, so a node with nothing to present never listens. The
            // check waits at most 30 seconds after the look-up started; it throws a ConfigurationException when
            // nothing is usable. Blocking here is forced by the synchronous Start contract (see the bind wait below).
            _tlsSettings?.CertificateSource?.CheckAtStartupAsync(_log).GetAwaiter().GetResult();

            var arteryTransportSetup = System.Settings.Setup.Get<ArteryTransportSetup>();
            // Default the encode pool to a transport-scoped ArrayPool<byte>.Create() instance rather
            // than ArrayPool<byte>.Shared (which is what a null value resolves to downstream). Shared is
            // a single process-wide pool; the outbound encode path rents on the stream's materialization
            // thread and returns on the TCP write thread, so under load the cross-thread rent/return
            // traffic thrashes Shared's per-core buckets (measured ~10% throughput loss). A dedicated
            // per-transport pool isolates that traffic. Created ONCE here in Start() (not per outbound
            // connection -- MaterializeOutboundStream reads this field), so every outbound lane in this
            // transport shares the one instance. A test-injected ArteryTransportSetup.EncodeBufferPool
            // (e.g. the poison pool) still overrides this.
            var encodePoolOverride = arteryTransportSetup.Select(s => s.EncodeBufferPool).GetOrElse(null);
            _encodeBufferPool = encodePoolOverride ?? ArrayPool<byte>.Create();
            _dropOutboundControlMessage = arteryTransportSetup.Select(s => s.DropOutboundControlMessage).GetOrElse(null);
            _onInboundLanesInitialized = arteryTransportSetup.Select(s => s.OnInboundLanesInitialized).GetOrElse(null);
            _onBoundPortKnown = arteryTransportSetup.Select(s => s.OnBoundPortKnown).GetOrElse(null);
            _onOutboundControlStarted = arteryTransportSetup.Select(s => s.OnOutboundControlStarted).GetOrElse(null);

            // Outbound lanes: one DEDICATED ArrayPool<byte>.Create() per lane (never Shared, never
            // reused across lanes) -- see _laneEncodeBufferPools' remarks. A test-injected
            // EncodeBufferPool override (the poison-pool regression hook) is honored uniformly
            // across every lane too, same as it is for _encodeBufferPool above. Left empty
            // (harmless -- never indexed) at the outbound-lanes = 1 default; see MaterializeOutbound.
            _laneEncodeBufferPools = _settings.OutboundLanes > 1
                ? BuildLaneEncodeBufferPools(_settings.OutboundLanes, encodePoolOverride)
                : Array.Empty<ArrayPool<byte>>();

            // Large-message stream (task 10.2): a dedicated pool, sized from the large-specific
            // settings -- see _largeEncodeBufferPool's remarks for why this is kept separate from
            // _encodeBufferPool. Created unconditionally, regardless of whether
            // ArterySettings.LargeMessageChannelEnabled is true -- harmless when unused (mirrors
            // Association's always-allocated-but-possibly-unused large channel).
            _largeEncodeBufferPool = ArrayPool<byte>.Create(_settings.MaximumLargeFrameSize, _settings.LargeBufferPoolSize);

            // halfClose: true is essential here, not cosmetic. Every accepted (inbound) connection's
            // WRITE side is `Source.Empty` (Artery uses separate per-direction connections -- see the
            // type-level "Connection cardinality" remarks -- so an accepted connection is read-only
            // and its write side "completes" the instant it materializes). With the Streams TCP
            // default (halfClose: false), that instant write-side completion makes
            // TcpConnectionStage send `Tcp.Close` (fully close, per `TcpStages.cs`'s
            // `onUpstreamFinish`), tearing down the READ side too -- killing the connection out from
            // under the peer within milliseconds of it being accepted. halfClose: true makes it send
            // `Tcp.ConfirmedClose` (FIN on the write half only) instead, keeping the read side open
            // for as long as the peer keeps sending.
            var inboundConnections = _tlsSettings is null
                ? _tcp.Bind(_settings.CanonicalHostname, _settings.CanonicalPort,
                    options: _arterySocketOptions, halfClose: true)
                : _tcp.BindTls(_settings.CanonicalHostname, _settings.CanonicalPort,
                    _tlsSettings.ServerSettings, options: _arterySocketOptions, halfClose: true);

            var (bindingTask, _) = inboundConnections
                .ToMaterialized(Sink.ForEach<Tcp.IncomingConnection>(HandleIncomingConnection), Keep.Both)
                .Run(_materializer);

            // RemoteTransport.Start() is a synchronous override (the base contract classic Remoting.cs
            // shares) that must not return until DefaultAddress is known -- canonical.port = 0 needs
            // the BOUND ephemeral port, which is only available once the bind Task completes. Classic
            // remoting blocks the exact same way on its own startup promise (Remoting.cs Start(),
            // `addressPromise.Task.Wait(...)`); mirrored here rather than invented. This is the one
            // place in this file where a blocking wait is unavoidable given the synchronous contract.
            if (!bindingTask.Wait(Provider.RemoteSettings.StartupTimeout))
                throw new RemoteTransportException(
                    $"Artery TCP remoting failed to bind to [{_settings.CanonicalHostname}:{_settings.CanonicalPort}] " +
                    $"within {Provider.RemoteSettings.StartupTimeout}.");

            _binding = bindingTask.GetAwaiter().GetResult();

            // Scheduled only once the bind worked, so a failed bind leaves nothing to cancel; Shutdown cancels it.
            if (_tlsSettings?.CertificateSource is { NeedsPolling: true })
                _certificateSourcePoll = System.Scheduler.Advanced.ScheduleRepeatedlyCancelable(
                    TlsCertificateRotation.PollInterval, TlsCertificateRotation.PollInterval, PollCertificateSource);

            var boundPort = ((IPEndPoint)_binding.Value.LocalAddress).Port;
            var address = new Address("akka", System.Name, _settings.CanonicalHostname, boundPort);

            // Publish these two BEFORE anything else that runs once the bound port is known (P5):
            // HandleIncomingConnection wires _inboundContext! into every inbound stage
            // (InboundHandshakeStage, InboundQuarantineCheckStage, SystemMessageAckerStage) the
            // moment an accepted connection is dispatched to it, and the underlying
            // ConnectionSourceStage already asked the TCP manager to ResumeAccepting as part of the
            // SAME "Bound" message turn that completed bindingTask above -- so a peer that is
            // already dialing this (possibly pinned) port can have a connection accepted and
            // dispatched on a DIFFERENT thread concurrently with this one resuming past the blocking
            // wait. Nothing can fully close that window without changing the underlying TCP stage,
            // but assigning these two fields as the very first thing this thread does once it knows
            // the port -- ahead of _defaultAddress/_addresses, SubscribeControl and the startup log
            // line below -- shrinks it to the smallest span reachable from here. Uid comes from
            // AddressUidExtension (this system's own uid, unrelated to the bind); the port comes
            // from bindingTask, the promise the bind itself completes.
            _localUniqueAddress = new UniqueAddress(address, AddressUidExtension.Uid(System));
            _inboundContext = new AssociationRegistryInboundContext(_registry, _localUniqueAddress, SendControlToAddress);

            _defaultAddress = address;
            _addresses = new HashSet<Address> { address };

            // Fire the P5 regression-guard hook only AFTER _defaultAddress/_addresses are
            // published, not right after _inboundContext above. The hook's argument is
            // `_inboundContext is not null`, read at this fixed point in the method -- so it
            // actually proves the ordering the comment above requires (inbound context
            // published before anything else that runs once the bound port is known), instead
            // of trivially reporting the field it inspects one statement after that same field
            // was assigned. If these four assignments are ever reordered so _inboundContext
            // stops being set first, this reads null here and reports false.
            _onBoundPortKnown?.Invoke(_inboundContext is not null);

            // Self-subscribe to handle ArteryHeartbeat (reply) and ArteryQuarantined (publish
            // ThisActorSystemQuarantinedEvent) -- see IControlMessageSubscriber.ControlMessageReceived.
            SubscribeControl(this);

            _log.Info("Artery TCP remoting started; listening on [{0}]", address);
        }

        /// <summary>
        /// Builds a materializer whose <see cref="StreamSupervisor"/> is a stable, named <c>/system</c>
        /// actor (<c>/system/artery-stream-supervisor</c>) rather than one of <see cref="StreamSupervisor.NextName"/>'s
        /// generated names, or the process-wide, <c>/user</c>-hosted one
        /// <see cref="ActorMaterializer.Create(Akka.Actor.IActorRefFactory,ActorMaterializerSettings,string)"/>
        /// returns -- see <see cref="Start"/>'s remarks for why that placement matters for a graceful
        /// shutdown's outbound flush, and the fixed name so every Artery stream has a known owner. It
        /// still has to be a real <see cref="StreamSupervisor"/>: <see cref="ActorMaterializerImpl"/>
        /// attaches interpreter actors straight to the supervisor's cell, but it still needs the
        /// <see cref="StreamSupervisor"/> message protocol for the not-yet-started
        /// <see cref="RepointableActorRef"/> case, and its <c>PostStop</c> sets the flag behind
        /// <see cref="ActorMaterializer.IsShutdown"/>. Assembled entirely from PUBLIC Akka.Streams API
        /// (<see cref="ActorMaterializerImpl"/>'s constructor, <see cref="StreamSupervisor.Props"/>,
        /// <see cref="EnumerableActorName.Create"/>, <see cref="ActorMaterializerSettings.Create"/>,
        /// <see cref="AtomicBoolean"/>), so this needs no <c>InternalsVisibleTo</c> and adds no new
        /// public surface of its own -- mirrors what <c>DefaultMaterializer</c> (<c>ActorMaterializer.cs</c>)
        /// already does for the ordinary <c>/user</c> case, with <see cref="ExtendedActorSystem.SystemActorOf"/>
        /// standing in for <c>system.ActorOf</c>.
        /// </summary>
        private ActorMaterializer CreateSystemMaterializer()
        {
            // ActorMaterializerSettings.Create(System) already injects the default materializer
            // config as a fallback (ActorMaterializer.cs), so no separate InjectTopLevelFallback
            // call is needed here.
            var settings = ActorMaterializerSettings.Create(System);
            var haveShutDown = new AtomicBoolean();
            var supervisor = System.SystemActorOf(
                StreamSupervisor.Props(settings, haveShutDown).WithDispatcher(settings.Dispatcher),
                "artery-stream-supervisor");

            return new ActorMaterializerImpl(
                system: System,
                settings: settings,
                dispatchers: System.Dispatchers,
                supervisor: supervisor,
                haveShutDown: haveShutDown,
                flowNames: EnumerableActorName.Create("remote"));
        }

        // Runs on the scheduler: it must never throw. Poll logs, and does not rethrow, what the source throws.
        private void PollCertificateSource() => _tlsSettings?.CertificateSource?.Poll(_log);

        /// <inheritdoc/>
        public override async Task Shutdown()
        {
            // Set the guard FIRST (mirrors Pekko's hasBeenShutdown.compareAndSet at the top of
            // shutdown()): from here on MaterializeOutboundStream refuses to start new streams, so a
            // late system message racing termination can no longer trigger a materialization.
            _isShutdown = true;
            _certificateSourcePoll?.Cancel();
            _log.Info("Shutting down Artery TCP remoting on [{0}]", _defaultAddress);

            // Snapshot the associations ONCE: the flush below awaits between the complete pass and
            // the drain pass, and both passes must cover exactly the same set. A send racing
            // shutdown can still register a new association, so re-reading the registry per pass
            // would let one slip through with a completed channel and no drain.
            var associations = new List<Association>(_registry.AllAssociations);

            // STEP 1 -- stop accepting new sends. Completing a channel does not discard what it
            // already holds; it tells the consuming stream "no more will arrive", which is what
            // lets that stream drain the backlog and finish. CompleteOutbound also latches the
            // per-association shutdown flags, so no restart is ever scheduled from here on.
            foreach (var association in associations)
            {
                association.CompleteOutbound();
                association.CompleteControlOutbound();
                association.CompleteLargeOutbound();
            }

            // STEP 2 -- give the already-accepted backlog a chance to reach the wire. Step 1 is
            // what makes this work: a completed channel drives its stream to read the remainder,
            // encode it and hand it to the socket, and only then report completion. Without this
            // wait, everything queued microseconds before shutdown went straight to Dropped and the
            // last messages a system sends -- acks, graceful notices, handshake replies -- were
            // exactly the ones lost. Classic remoting has always flushed this way
            // (akka.remote.flush-wait-on-shutdown); this is Artery's equivalent, same default.
            // The wait is bounded and never unbounded: see FlushOutboundStreamsAsync.
            // One deadline bounds this wait and the socket-close wait after the kill switch.
            var flushWait = _settings.FlushWaitOnShutdown;
            using var flushDeadline = flushWait > TimeSpan.Zero ? new CancellationTokenSource(flushWait) : null;
            if (flushDeadline is not null)
                await FlushOutboundStreamsAsync(associations, flushDeadline.Token);

            // STEP 3 -- account for everything the flush did not get out, publishing a Dropped per
            // element. This runs whether the flush completed or timed out: the streams are torn
            // down right below, so without the drain those elements would be stranded in the dead
            // channels forever, SILENTLY. At-most-once loss on shutdown is within contract; UNLOGGED loss is
            // not. Complete-then-drain is race-free: the closed writer admits nothing new behind
            // the drain.
            foreach (var association in associations)
            {
                var remoteAddress = association.RemoteAddress;
                association.DrainOutboundToDropped(envelope => PublishOutboundDrained(remoteAddress, envelope));
                association.DrainControlToDropped(envelope => System.EventStream.Publish(new Dropped(
                    envelope.Message,
                    $"Outbound Artery CONTROL queue to [{remoteAddress}] drained on transport shutdown",
                    ActorRefs.NoSender,
                    System.DeadLetters)));
                association.DrainLargeToDropped(envelope => System.EventStream.Publish(new Dropped(
                    envelope.Message,
                    $"Outbound Artery large-message queue to [{remoteAddress}] drained on transport shutdown",
                    ActorRefs.NoSender,
                    System.DeadLetters)));
            }

            // Drain the INBOUND remote-deploy retry buffers the same way: first-messages still
            // waiting for a DaemonMsgCreate that will now never be processed are published as
            // Dropped rather than silently vanishing when their retry timer chain dies with the
            // scheduler. Whoever wins an entry's Done latch -- this drain, or a concurrently-firing
            // RetryResolveRemoteDeployedRecipient tick -- flushes AND accounts (TryRemove +
            // counter decrement) that entry exactly once; the loser observes Done under the gate
            // and backs off without touching the accounting.
            foreach (var kvp in _pendingRemoteDeployedResolves)
            {
                var pendingResolve = kvp.Value;
                var wonDrain = false;
                lock (pendingResolve.Gate)
                {
                    if (!pendingResolve.Done)
                    {
                        wonDrain = true;
                        while (pendingResolve.Buffered.Count > 0)
                        {
                            var (message, _, _) = pendingResolve.Buffered.Dequeue();
                            ReleaseRemoteDeployedBufferSlot();
                            System.EventStream.Publish(new Dropped(
                                message,
                                $"Inbound message for unresolved remote-deployed recipient [{kvp.Key}] drained on transport shutdown",
                                ActorRefs.NoSender,
                                System.DeadLetters));
                        }

                        pendingResolve.Done = true;
                    }
                }

                if (wonDrain)
                {
                    _pendingRemoteDeployedResolves.TryRemove(kvp.Key, out _);
                    Interlocked.Decrement(ref _pendingRemoteDeployedResolveCount);
                }
            }

            // Tear every remaining stream down via the shared kill switch first (every inbound and
            // outbound graph is woven through it) -- the graceful path, mirroring Pekko's
            // transportKillSwitch abort.
            _killSwitch.Shutdown();

            // Unbind: stops the TcpListener, which stops its still-open accepted-connection
            // children, which each inbound stage's Watch(_connection) turns into a prompt failure.
            await (_binding?.Unbind() ?? Task.CompletedTask);

            // Let every remaining stream finish closing, within what is left of the same deadline.
            if (flushDeadline is not null)
                await WaitForStreamsToStopAsync(flushDeadline.Token);

            // ...then REAP the materializer. The kill switch alone is NOT sufficient: a stage parked
            // on an EXTERNAL signal (e.g. the TCP write stage awaiting a WriteAck from a connection
            // actor that died with the ack unsent) never processes the kill switch's completion and
            // sits parked forever -- its ActorGraphInterpreter can then never stop, the /system
            // guardian can never terminate, and ActorSystem.Terminate() hangs until CoordinatedShutdown's
            // actor-system-terminate phase times out (observed: 10s per system + zombie systems whose
            // remote-watchers kept firing into subsequent benchmark rounds, with ~31 leaked interpreter
            // actors in the heap). Materializer.Shutdown() force-stops those interpreters. This is
            // SAFE against the late-materialization IllegalStateException race that originally
            // motivated removing it, because _isShutdown was set FIRST (above) and
            // MaterializeOutboundStream both guards on _materializer.IsShutdown and catches the
            // residual race around Run().
            _materializer?.Shutdown();
            _log.Info("Artery TCP remoting shut down");
        }

        /// <summary>
        /// Waits, up to the bound carried by <paramref name="cancellationToken"/>
        /// (<c>akka.remote.artery.advanced.flush-wait-on-shutdown</c>), for every association's
        /// outbound streams to finish writing what they had already accepted. Called by
        /// <see cref="Shutdown"/> AFTER the outbound channels are completed and BEFORE the
        /// remaining backlog is drained to <see cref="Dropped"/>.
        ///
        /// <para>
        /// <b>What it waits on, and why that is the right signal.</b> Each association publishes
        /// its current materialization's WRITE-side termination watch (see
        /// <see cref="Association.SetOutboundStreamCompletion"/>) -- the same task the reconnect
        /// machinery treats as "this materialization has settled". That watch resolves only once
        /// the association-owned channel has reported completion, which a
        /// <see cref="System.Threading.Channels.ChannelReader{T}"/> does when its writer is closed
        /// AND its buffer is empty, and every element read out of it has travelled through the
        /// handshake and encode stages into the TCP connection stage, which forwards each write to
        /// its connection actor as it arrives. So it means precisely "everything this association
        /// accepted is on its way to the socket", not that the socket has closed;
        /// <see cref="WaitForStreamsToStopAsync"/> waits for that, under the same deadline.
        /// </para>
        ///
        /// <para>
        /// <b>Why it is bounded.</b> A backlog that cannot reach its peer -- dead connection,
        /// blackholed link, a peer that stopped reading -- produces no downstream demand, so its
        /// watch never resolves. Losing the race against the deadline is the expected outcome
        /// there, and the caller's drain then accounts every remaining element as
        /// <see cref="Dropped"/>. Nothing is ever lost silently, and shutdown never runs past the
        /// bound. A stalled peer costs the full bound.
        /// </para>
        /// </summary>
        private async Task FlushOutboundStreamsAsync(List<Association> associations, CancellationToken cancellationToken)
        {
            var completions = new List<Task>();
            foreach (var association in associations)
                association.CollectOutboundStreamCompletions(completions);

            if (completions.Count == 0)
                return;

            var settled = new Task[completions.Count];
            for (var i = 0; i < completions.Count; i++)
                settled[i] = SettledAsync(completions[i]);

            // The deadline is an infinite delay the caller's token cancels, so the race below can
            // only end two ways: every stream settled, or the bound expired. Both are handled here
            // and neither leaves the caller waiting.
            var deadline = Task.Delay(Timeout.Infinite, cancellationToken);
            var flushed = (await Task.WhenAny(Task.WhenAll(settled), deadline)) != deadline;

            if (flushed)
                _log.Debug("Artery outbound streams finished writing before shutdown tore the transport down.");
            else
                _log.Info(
                    "Artery outbound streams did not finish writing within {0} " +
                    "(akka.remote.artery.advanced.flush-wait-on-shutdown); whatever is still queued is published as Dropped.",
                    _settings.FlushWaitOnShutdown);
        }

        /// <summary>
        /// Awaits <paramref name="completion"/> for its SETTLEMENT rather than its success. An
        /// outbound stream's termination watch faults on any connection failure, and a faulted
        /// stream is just as finished as a gracefully completed one as far as flushing goes -- see
        /// <see cref="FlushOutboundStreamsAsync"/>.
        /// </summary>
        private async Task SettledAsync(Task completion)
        {
            try
            {
                await completion;
            }
            catch (Exception ex)
            {
                // Debug, not Warning: the stream's own termination continuation already reports the
                // failure at the right level and cadence. Catching it here also keeps the fault
                // observed instead of surfacing later as an unobserved task exception.
                _log.Debug(ex, "Artery outbound stream ended with a failure during the shutdown flush.");
            }
        }

        /// <summary>
        /// Waits, until <paramref name="cancellationToken"/> fires, for the materializer's supervisor
        /// to have no children. An interpreter stops only once every stage in it has, and the TCP
        /// stage completes only on <c>Closed</c> or on failure, so no children means every stream --
        /// inbound and outbound -- drained and closed, or died. Inbound stops because
        /// <see cref="Shutdown"/>'s <c>Unbind()</c> stops the listener and its connection-actor
        /// children, and each inbound stage watches its own connection actor.
        /// </summary>
        private async Task WaitForStreamsToStopAsync(CancellationToken cancellationToken)
        {
            // A second Shutdown() would otherwise ask the supervisor the first one already stopped.
            if (_materializer is not { IsShutdown: false, Supervisor: { } supervisor })
                return;

            var lastKnownCount = -1;
            while (true)
            {
                try
                {
                    // Own timeout, not the deadline, so an expired deadline still gets one real count.
                    var children = await supervisor.Ask<StreamSupervisor.Children>(
                        StreamSupervisor.GetChildren.Instance, timeout: StreamStopAskTimeout);
                    lastKnownCount = children.Refs.Count;
                }
                catch (AskTimeoutException) when (!cancellationToken.IsCancellationRequested)
                {
                    continue; // a slow reply on a busy machine; ask again
                }
                catch (AskTimeoutException)
                {
                    break;
                }

                if (lastKnownCount == 0)
                {
                    _log.Debug("Every Artery stream stopped before shutdown tore the transport down.");
                    return;
                }

                if (cancellationToken.IsCancellationRequested)
                    break;

                try
                {
                    await Task.Delay(StreamStopPollInterval, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            _log.Info(
                "Artery streams were still running after {0} " +
                "(akka.remote.artery.advanced.flush-wait-on-shutdown; last count: {1}); force-stopping.",
                _settings.FlushWaitOnShutdown, lastKnownCount < 0 ? "unknown" : lastKnownCount.ToString());
        }

        /// <inheritdoc/>
        public override void Send(object message, IActorRef sender, RemoteActorRef recipient)
        {
            var remoteAddress = recipient.RemoteAddress;
            var association = _registry.AssociationFor(remoteAddress);

            // Quarantine gating at the send-routing layer (design.md Invariants; task 6.6, resolved
            // for group 7 below): a quarantined association drops BOTH ordinary AND system-message
            // sends, logged ONCE per association (not per message) -- the sole carve-out is
            // ActorSelectionMessage (design.md "Blocked under quarantine except ActorSelectionMessage
            // / ClearSystemMessageDelivery"). Control HOUSEKEEPING messages (handshake/heartbeat/
            // quarantine-notice/Ack/Nack) never go through Send at all -- they always flow via
            // EnqueueControl -- so this gate cannot affect them; that is how the control channel
            // "pierces quarantine", not an exception carved out here.
            //
            // Local quarantine resets reliable state through the delivery owner's observation of
            // association state, independently of control-queue ordering. System messages do NOT
            // pierce quarantine either (unlike
            // control housekeeping traffic): once an incarnation's system-message delivery has been
            // quarantined (whether by an external Quarantine() call or by
            // SystemMessageDeliveryStage's own give-up), further Watch/Unwatch/DeathWatchNotification/
            // Terminate sends to that SAME (now-defunct) uid are pointless and are dropped here, same
            // as ordinary messages -- see SystemMessageDeliveryStage's give-up remarks for why this
            // is safe (nothing more will be sent under the given-up incarnation, so its immediate
            // local seqNo/buffer reset cannot desync a still-active peer).
            if (association.CurrentState.UniqueRemoteAddress is { } peer &&
                association.IsQuarantined(peer.Uid) &&
                message is not ActorSelectionMessage)
            {
                if (association.ShouldLogQuarantineDrop(peer.Uid))
                    _log.Warning(
                        "Dropping messages to quarantined association [{0}] (uid [{1}]); further drops for this " +
                        "association/uid will not be logged individually.", remoteAddress, peer.Uid);

                System.DeadLetters.Tell(message, sender);
                return;
            }

            if (message is ISystemMessage systemMessage)
            {
                var recipientPath = recipient.Path.ToSerializationFormatWithAddress(remoteAddress);
                // Reliable system-message delivery (design.md gate G3) rides the CONTROL stream,
                // wrapped by SystemMessageDeliveryStage -- never the ordinary stream/lanes (design.md
                // invariant 5: "system messages NEVER hashed onto ordinary lanes").
                EnqueueSystemMessage(remoteAddress, systemMessage, recipientPath);
                return;
            }

            // An ordinary send hands the encoder the sender's path, which it formats straight into the frame;
            // only the remote-deployment path below needs the sender path as a string.
            var senderActorPath = sender.IsNobody() ? null : sender.Path;

            if (message is DaemonMsgCreate)
            {
                // Remote deployment orders DaemonMsgCreate ahead of the Watch RemoteDaemon sends
                // immediately afterwards -- both used to ride DIFFERENT streams (this one ordinary,
                // Watch control) with no cross-stream ordering guarantee, so Watch systematically won
                // the race: the receiver watched a not-yet-created actor, replied
                // DeathWatchNotification(existenceConfirmed: false), and the deployer reaped the
                // routee before its Supervise landed. Enqueued as a PLAIN control-channel envelope --
                // NOT wrapped by SystemMessageDeliveryStage, no delivery/ack sequencing -- mirroring
                // Pekko's direct controlQueue.offer (Association.scala: "must be sent over the control
                // stream because remote deployment process depends on message ordering for
                // DaemonMsgCreate and Watch messages").
                EnqueueDaemonMsgCreate(remoteAddress, message, senderActorPath?.ToSerializationFormatWithAddress(DefaultAddress),
                    recipient.Path.ToSerializationFormatWithAddress(remoteAddress));
                return;
            }

            // Only a local sender carries an id: an id is unique only on the system that issued it.
            // Caching the sender here lets the reply to it skip path resolution.
            long senderId = 0;
            if (senderActorPath is not null && sender is IInternalActorRef { IsLocal: true } localSender)
            {
                senderId = ArteryLocalRefCache.IdOf(localSender);
                _localRefs.Put(senderId, localSender);
            }

            // The recipient literal is the ref's serialized path bytes, formatted at most once per ref.
            var recipientId = recipient.WireId != 0 ? recipient.WireId : recipient.PathUid;
            EnqueueOutbound(remoteAddress, message, senderActorPath, recipient.SerializedPathUtf8, recipient, senderId, recipientId);
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Artery test-mode failure injection (<c>akka.remote.artery.advanced.test-mode</c> --
        /// Pekko <c>ArteryTransport.managementCommand</c> parity): a <see cref="SetThrottle"/>
        /// carrying <see cref="Transport.Blackhole"/> or <see cref="Transport.Unthrottled"/>
        /// mutates the <see cref="SharedTestState"/> the (materialization-gated) test stages
        /// consult, and reports <see langword="true"/>. EVERYTHING else -- including rate
        /// throttles (<see cref="Transport.TokenBucket"/>) and
        /// <see cref="Transport.ForceDisassociate"/>, which classic remoting supports but artery
        /// does not (Pekko's artery does not either) -- reports <see langword="false"/>, so
        /// callers (e.g. the TestConductor Player) fail loudly instead of no-oping. With
        /// test-mode off there is no state to mutate and every command short-circuits to
        /// <see langword="false"/> without inspection.
        /// </remarks>
        public override Task<bool> ManagementCommand(object cmd)
        {
            // _localUniqueAddress is assigned in Start() (UniqueAddress is a struct -- before
            // Start() it is `default`, with a null Address); a command racing transport startup
            // has no local address to key the blackhole map with -- report unsupported rather
            // than NRE.
            if (_testState is not { } testState || _localUniqueAddress.Address is not { } localAddress)
                return Task.FromResult(false);

            switch (cmd)
            {
                case SetThrottle { Mode: Transport.Blackhole } setThrottle:
                    testState.Blackhole(localAddress, setThrottle.Address, setThrottle.Direction);
                    return Task.FromResult(true);

                case SetThrottle { Mode: Transport.Unthrottled } setThrottle:
                    testState.PassThrough(localAddress, setThrottle.Address, setThrottle.Direction);
                    return Task.FromResult(true);

                default:
                    return Task.FromResult(false);
            }
        }

        /// <inheritdoc/>
        public override Task<bool> ManagementCommand(object cmd, CancellationToken cancellationToken) =>
            ManagementCommand(cmd); // state mutation is a synchronous atomic CAS -- nothing to cancel.

        /// <inheritdoc/>
        public override Address LocalAddressForRemote(Address remote)
        {
            // Artery has exactly one transport address (no per-protocol transport table like
            // classic's DotNetty/TestTransport mapping) -- mirrors classic's RemoteTransportException
            // error style (Remoting.LocalAddressForRemote) for an unsupported protocol/scheme.
            if (remote.Protocol == "akka")
                return DefaultAddress;

            throw new RemoteTransportException(
                $"Cannot find LocalAddressForRemote for protocol [{remote.Protocol}] -- Artery TCP remoting " +
                "only supports the \"akka\" scheme.");
        }

        /// <inheritdoc/>
        public override void Quarantine(Address address, long? uid)
        {
            var association = _registry.AssociationFor(address);

            // Without a uid, quarantine the incarnation this system is associated with now. The caller
            // (RemoteWatcher, when it never got a heartbeat reply carrying the uid) judged the address
            // unreachable, and that is the incarnation it watched. With no completed handshake there is
            // no incarnation to quarantine: like Pekko's artery, ignore the request. Its held traffic is
            // already bounded by the handshake timeout.
            long u;
            if (uid is { } requested)
            {
                u = requested;
            }
            else if (association.CurrentState.UniqueRemoteAddress is { } current && current.Address.Equals(address))
            {
                u = current.Uid;
            }
            else
            {
                _log.Warning(
                    "Quarantine of [{0}] ignored: the uid is unknown and no handshake with that address has completed.",
                    address);
                return;
            }

            if (association.Quarantine(u))
            {
                _log.Warning("Quarantined association to [{0}] with uid [{1}]", address, u);
                System.EventStream.Publish(new QuarantinedEvent(address, u));

                // Notify the peer over the control stream (design.md task 6.5: "sent on
                // Quarantine()") -- control "pierces quarantine", so this always flows even
                // though ordinary sends to `address` are now gated off in Send().
                EnqueueControl(address, new ArteryQuarantined(_localUniqueAddress, u));

                // Reliable state is reset by its stage owner (or stopped-stream cleanup)
                // observing the quarantined current UID, before replay. A queued clear could
                // be obstructed by retained frames or accidentally tagged with a replacement
                // incarnation if a new handshake completes here.
            }
        }

        private void HandleIncomingConnection(Tcp.IncomingConnection connection)
        {
            _log.Debug("Accepted inbound Artery TCP connection from [{0}]", connection.RemoteAddress);

            // Ordinary, Control, AND (task 10.2) Large connections all feed this SAME inbound
            // shape -- ArteryInboundProcessingStage accepts any of the three preambles; routing
            // downstream is purely by the decoded envelope's IsControl flag, not by which
            // connection carried it. The stage itself picks the frame-size limit (ordinary/control
            // share MaximumFrameSize; large uses MaximumLargeFrameSize) once it has read enough of
            // the preamble to know which stream this particular connection is.
            // SystemMessageAckerStage (design.md gate G3) sits right after InboundHandshakeStage,
            // mirroring the reference "InboundHandshake -> InboundQuarantineCheck ->
            // [control only: SystemMessageAcker]" pipeline -- it is a no-op pass-through for every
            // element that is not a SystemMessageEnvelope, so composing it unconditionally here
            // (rather than only for control-preamble connections) is correct and simpler.
            //
            // GATE A (inbound lanes): on an Ordinary connection the stage itself applies the
            // known-origin, quarantine and test-mode blackhole checks to each ordinary frame and
            // dispatches it through DispatchOrdinaryMessage -- the SAME resolve-and-Tell logic
            // DispatchInbound's ordinary branch uses -- on one of InboundLanes lane consumers, or,
            // at the InboundLanes=1 default, inline on this connection's own stage thread. That
            // traffic never reaches InboundHandshakeStage/SystemMessageAckerStage/DispatchInbound
            // below; any (should never happen) control-classified frame on that same connection,
            // and everything on every Control/Large connection, still flows through them unchanged.
            var processingStage = new ArteryInboundProcessingStage(
                _settings.MaximumFrameSize, _settings.MaximumLargeFrameSize, () => System.Serialization, System.Scheduler,
                _settings.InboundLanes, _settings.InboundLaneBufferSize, _inboundContext!, DispatchOrdinaryMessage,
                _onInboundLanesInitialized, _testState);

            var decoded = Flow.Create<ReadOnlySequence<byte>>()
                .Via(_killSwitch.Flow<ReadOnlySequence<byte>>())
                .Via(processingStage);

            // advanced.test-mode failure injection: InboundTestStage sits right after the
            // deserializing processing stage and before InboundHandshakeStage, exactly like Pekko
            // (ArteryTransport.inboundSink/inboundControlSink: after createDeserializer, before
            // InboundHandshake). Gated on STAGE INSERTION at materialization -- with test-mode off
            // (_testState null, the default) this composes the identical chain as before, no test
            // stage and no per-element checks ever exist. Covers ALL accepted connections
            // (Ordinary/Control/Large feed this same shape).
            //
            // There is one exception. If inbound-lanes is more than 1, an ordinary connection sends
            // its traffic to the lanes and not to this sink. ProcessFrameLaneMode in
            // ArteryInboundProcessingStage therefore does the three per-envelope checks in its own
            // code: the known-origin check from InboundHandshakeStage, the test-mode blackhole check
            // from this stage, and the quarantine check from InboundQuarantineCheckStage. The
            // quarantine check calls the shared ShouldNotifyOrigin method.
            if (_testState is { } inboundTestState)
                decoded = decoded.Via(Flow.FromGraph(new InboundTestStage(_inboundContext!, inboundTestState)));

            // InboundQuarantineCheckStage discards traffic from a uid that this system has
            // quarantined, and sends the origin a new quarantine notice. Its remarks give the full
            // procedure.
            //
            // It goes here, after the handshake stage and before the system-message acker, because
            // system messages (Ack, Nack, Watch, Unwatch) must also be discarded. A later position
            // would let them reach the acker first.
            //
            // Ordinary, control and large connections all use this one sink, so one instance is
            // sufficient.
            // The inline path's remote-sender cache: one per connection, used only by this sink.
            var inlineSenders = new ArteryRemoteSenderCache();
            var inboundSink = decoded
                .Via(Flow.FromGraph(new InboundHandshakeStage(_inboundContext!, System.Scheduler)))
                .Via(Flow.FromGraph(new InboundQuarantineCheckStage(_inboundContext!)))
                .Via(Flow.FromGraph(new SystemMessageAckerStage(_inboundContext!)))
                .To(Sink.ForEach<IInboundEnvelope>(env => DispatchInbound(env, inlineSenders)));

            // Every accepted (inbound) connection is read-only: Artery uses SEPARATE per-direction
            // connections, so any reply (a HandshakeRsp, a heartbeat, ...) goes out over a
            // NEW/reused OUTBOUND connection this system originates back towards the peer -- see
            // the type-level "Connection cardinality" remarks. We never write to this socket.
            connection.HandleWith(Flow.FromSinkAndSource(inboundSink, Source.Empty<ReadOnlySequence<byte>>()), _materializer!);
        }

        private void DispatchInbound(IInboundEnvelope env, ArteryRemoteSenderCache senders)
        {
            if (env.IsControl)
            {
                // HandshakeReq/HandshakeRsp are consumed entirely inside InboundHandshakeStage and
                // never reach here; any OTHER control message (heartbeat, quarantine notice, ...)
                // is dispatched to the registered IControlMessageSubscribers (task 6.2).
                NotifyControlSubscribers(env.OriginUid, env.Message);
                return;
            }

            // An ordinary message decoded inline carries its frame; its paths are decoded on demand.
            if (env is InboundEnvelope { Frame: { } frame })
            {
                DispatchOrdinaryMessage(env.Message, frame, senders);
                return;
            }

            if (env.RecipientPath is null)
            {
                _log.Warning("Dropping inbound Artery ordinary-stream envelope with no recipient path, carrying [{0}]", env.Message.GetType());
                return;
            }

            if (env.Message is ISystemMessage systemMessage)
            {
                // Reliable system-message delivery (design.md gate G3): SystemMessageAckerStage has
                // already deduplicated/ordered this -- dispatch via SendSystemMessage, mirroring
                // classic's DefaultMessageDispatcher system-message path, NOT Tell. System messages
                // never carry a sender in practice (RemoteActorRef.SendSystemMessage always sends
                // with sender: null) -- see SystemMessageEnvelope's type-level remarks.
                IInternalActorRef systemRecipient;
                try
                {
                    systemRecipient = Provider.ResolveActorRefWithLocalAddress(env.RecipientPath, DefaultAddress);
                }
                catch (Exception ex) when (!Akka.IO.TlsCertificateSource.IsFatal(ex))
                {
                    LogUnresolvableInboundPath(ex, env.RecipientPath, "recipient", systemMessage, env.OriginUid);
                    return;
                }

                DispatchToRecipient(systemRecipient, env.RecipientPath, systemMessage, System.DeadLetters, env.OriginUid);
                return;
            }

            _log.Warning("Dropping inbound Artery ordinary-stream envelope without a decoded frame, carrying [{0}]", env.Message.GetType());
        }

        /// <summary>
        /// The ordinary-message half of <see cref="DispatchInbound"/> (resolve recipient, resolve
        /// sender or fall back to dead letters, <c>Tell</c>) -- factored out so it can ALSO be
        /// invoked directly by an inbound lane's consumer loop (<see cref="ArteryInboundProcessingStage"/>,
        /// when <see cref="ArterySettings.InboundLanes"/> &gt; 1) once it has deserialized the
        /// payload, bypassing this <see cref="Sink"/> entirely for that traffic. Identical logic,
        /// identical semantics, regardless of which caller invokes it -- lanes change WHERE this
        /// runs (a dedicated lane thread vs. this connection's own stage thread), never WHAT it does.
        /// </summary>
        private void DispatchOrdinaryMessage(object message, ArteryEnvelopeDecoded frame, ArteryRemoteSenderCache senders)
        {
            var originUid = frame.Header.OriginUid;
            var recipientId = frame.Header.RecipientId;

            // A recipient found by its id is used without decoding or resolving the recipient path.
            // A negative id is an Ask future, looked up in the temp container by its temp number;
            // a future that has completed is no longer there and takes the path route, as before.
            // Any other id is looked up in the local ref cache, which is skipped while messages wait
            // for a remote-deployed recipient to be created so later messages queue behind them.
            IInternalActorRef? recipient;
            var toFuture = false;
            if (recipientId < 0)
            {
                recipient = TempChildByWireId(recipientId);
                toFuture = recipient is not null;
            }
            else
            {
                recipient = Volatile.Read(ref _pendingRemoteDeployedResolveCount) == 0 ? _localRefs.Get(recipientId) : null;
            }

            string? recipientPath = null;
            if (recipient is null)
            {
                try
                {
                    frame.TryGetRecipientPath(out recipientPath);
                    recipient = Provider.ResolveActorRefWithLocalAddress(recipientPath!, DefaultAddress);
                }
                catch (Exception ex) when (!Akka.IO.TlsCertificateSource.IsFatal(ex))
                {
                    LogUnresolvableInboundPath(ex, recipientPath ?? string.Empty, "recipient", message, originUid);
                    return;
                }

                if (recipientId != 0 && ArteryLocalRefCache.IdOf(recipient) == recipientId)
                    _localRefs.Put(recipientId, recipient);
            }

            // Defensive-only safety branch mirroring DispatchInbound's ISystemMessage handling
            // above -- in practice UNREACHABLE for either of this method's callers: DispatchInbound
            // itself already special-cases ISystemMessage before ever reaching here (the lanes=1
            // path), and lane-routed traffic is Ordinary-stream-only by construction (every system
            // message rides the CONTROL stream, wrapped in a SystemMessageEnvelope, via
            // EnqueueSystemMessage -- never the ordinary queue lanes fan out from; see
            // ArteryInboundProcessingStage's "Why control/large connections and lanes=1 never touch
            // this machinery" remarks). Kept anyway so this method's dispatch semantics stay EXACTLY
            // identical to DispatchInbound's regardless of which caller -- the lanes=1 Sink.ForEach
            // above, or an inbound lane's consumer loop -- ends up invoking it.
            if (message is ISystemMessage systemMessage)
            {
                DispatchToRecipient(recipient, recipientPath, systemMessage, System.DeadLetters, originUid);
                return;
            }

            // Resolve the sender here, not at the final Tell, so a sender path that cannot be resolved
            // drops this one message before it is buffered or delivered. No sender means dead letters.
            // A sender with an id is a local actor of the origin system: it is built from the origin's
            // address and the raw path literal bytes, with no decode or parse, and reused for that
            // sender's next messages. Its path is parsed only if something reads it, so a malformed
            // sender path is no longer rejected here.
            // An Ask future ignores the sender of its reply, so that sender is not resolved at all.
            var senderId = frame.Header.SenderId;
            var sender = toFuture ? System.DeadLetters : senders.Get(originUid, senderId);
            string? senderPath = null;
            if (sender is null && senderId != 0 && frame.SenderKind == ArteryTagKind.Literal &&
                _inboundContext?.TryResolveOriginAddress(originUid) is { } originAddress)
            {
                byte[] senderPathUtf8;
                try
                {
                    senderPathUtf8 = frame.GetSenderLiteralBytes().ToArray();
                }
                catch (Exception ex) when (!Akka.IO.TlsCertificateSource.IsFatal(ex))
                {
                    LogUnresolvableInboundPath(ex, string.Empty, "sender", message, originUid);
                    return;
                }

                sender = new RemoteActorRef(this, DefaultAddress, originAddress, senderPathUtf8, senderId);

                // An Ask future (negative id) is a new sender every time; caching it would only evict others.
                if (senderId > 0)
                    senders.Put(originUid, senderId, sender);
            }

            if (sender is null)
            {
                try
                {
                    senderPath = frame.TryGetSenderPath(out var s) ? s : null;
                    sender = senderPath is null
                        ? System.DeadLetters
                        : Provider.ResolveActorRefWithLocalAddress(senderPath, DefaultAddress);
                }
                catch (Exception ex) when (!Akka.IO.TlsCertificateSource.IsFatal(ex))
                {
                    LogUnresolvableInboundPath(ex, senderPath ?? string.Empty, "sender", message, originUid);
                    return;
                }
            }

            // A remote-deployed recipient that does not exist YET: with DaemonMsgCreate riding the
            // control stream (see Send), the first ordinary messages to a freshly-deployed actor can
            // arrive ahead of its create -- retry the resolve on a bounded schedule instead of
            // dead-lettering (Pekko Codecs.scala parity: "The remote deployed actor might not be
            // created yet when resolving the recipient for the first message that is sent to it,
            // best effort retry"). Untrusted mode drops every DaemonMsgCreate, so no such actor can
            // appear there and the message goes straight to dead letters instead.
            if (recipientPath is not null && !_untrustedMode && IsUnresolvedRemoteDeployedRecipient(recipient))
            {
                BufferUnresolvedRemoteDeployedRecipient(recipientPath, message, senderPath ?? SenderPathOf(frame, sender), originUid, recipient);
                return;
            }

            // Per-recipient FIFO preservation: if EARLIER messages to this same (now-resolved)
            // recipient are still buffered awaiting a retried resolve, append behind them instead of
            // jumping the queue. The volatile counter keeps this a single read on the (overwhelmingly
            // common) no-pending-resolves hot path.
            if (recipientPath is not null &&
                Volatile.Read(ref _pendingRemoteDeployedResolveCount) > 0 &&
                _pendingRemoteDeployedResolves.TryGetValue(recipientPath, out var pending))
            {
                lock (pending.Gate)
                {
                    if (!pending.Done)
                    {
                        // Delivering it now would overtake the buffered messages, so a message over the
                        // cap is dropped instead.
                        if (TryReserveRemoteDeployedBufferSlot())
                            pending.Buffered.Enqueue((message, senderPath ?? SenderPathOf(frame, sender), originUid));
                        else
                            DropOverRemoteDeployedBufferCap(recipientPath, message, sender, recipient);
                        return;
                    }
                }
            }

            DispatchToRecipient(recipient, recipientPath, message, sender, originUid);
        }

        /// <summary>The Ask future registered in the temp container under the temp number in <paramref name="wireId"/>, or <see langword="null"/>.</summary>
        private IInternalActorRef? TempChildByWireId(long wireId) =>
            Provider.TempContainer is VirtualPathContainer temp &&
            temp.TryGetChild((wireId & ~MinimalActorRef.TempChildIdFlag).Base64Encode(), out var child)
                ? child
                : null;

        /// <summary>The sender path the remote-deploy buffers keep, for a sender that was not resolved from its path.</summary>
        private static string? SenderPathOf(in ArteryEnvelopeDecoded frame, IActorRef sender) =>
            frame.SenderKind == ArteryTagKind.Absent ? null : sender.Path.ToSerializationFormat();

        /// <summary>
        /// The last step of every inbound dispatch: the direct path, the system-message path and the
        /// remote-deploy retry flush (<see cref="RetryResolveRemoteDeployedRecipient"/>) all deliver
        /// through here. It applies classic remoting's <see cref="DefaultMessageDispatcher"/> rules,
        /// which Pekko's artery <c>MessageDispatcher</c> shares:
        /// <list type="bullet">
        /// <item><description>
        /// With <c>akka.remote.untrusted-mode = on</c>, a message for the remote daemon is dropped, so
        /// remote deployment is refused. So is an <see cref="ActorSelectionMessage"/>, unless it is
        /// anchored at the root guardian, targets a path in <c>akka.remote.trusted-selection-paths</c>
        /// and does not carry an <see cref="IPossiblyHarmful"/> message. Any other
        /// <see cref="IPossiblyHarmful"/> message (<see cref="PoisonPill"/>, <see cref="Terminated"/>,
        /// the <see cref="Terminate"/> system message, ...) is dropped too.
        /// </description></item>
        /// <item><description>
        /// A local recipient gets a system message through <c>SendSystemMessage</c> and anything else
        /// through <c>Tell</c>. An unresolvable path resolves to an <see cref="EmptyLocalActorRef"/>, whose
        /// <c>Tell</c> publishes the dead letter.
        /// </description></item>
        /// <item><description>
        /// A remote recipient gets the message only when the peer addressed it to one of this system's
        /// own addresses: that is a child this system deployed onto another node, which the local tree
        /// resolves to a remote ref. Untrusted mode refuses even that. Any other remote recipient is
        /// dropped. Forwarding it would relay the peer's message to a node the peer chose, under this
        /// node's identity.
        /// </description></item>
        /// </list>
        /// </summary>
        /// <param name="recipient">The resolved recipient.</param>
        /// <param name="recipientPath">The recipient path from the envelope, or <see langword="null"/> when the recipient was found by its id (always a local actor).</param>
        /// <param name="message">The deserialized message.</param>
        /// <param name="sender">The resolved sender, or dead letters.</param>
        /// <param name="originUid">The uid of the system that sent the message, for logging.</param>
        private void DispatchToRecipient(IInternalActorRef recipient, string? recipientPath, object message, IActorRef sender, long originUid)
        {
            var untrusted = _untrustedMode;
            if (untrusted && recipient.Equals(Provider.RemoteDaemon))
            {
                LogUntrustedModeDrop("daemon message", message, originUid);
                return;
            }

            switch (recipient)
            {
                case ILocalRef or RepointableActorRef when recipient.IsLocal:
                    if (untrusted && !IsAllowedInUntrustedMode(recipient, message, originUid))
                        return;

                    if (message is ISystemMessage localSystemMessage)
                        recipient.SendSystemMessage(localSystemMessage);
                    else
                        recipient.Tell(message, sender);
                    return;

                case IRemoteRef or RepointableActorRef when !untrusted && IsAddressedToThisSystem(recipientPath):
                    if (message is ISystemMessage remoteSystemMessage)
                        recipient.SendSystemMessage(remoteSystemMessage);
                    else
                        recipient.Tell(message, sender);
                    return;

                default:
                    LogNonLocalRecipientDrop(recipient, message, originUid);
                    return;
            }
        }

        /// <summary>
        /// The untrusted-mode filter for a message to a local recipient, as in classic remoting's
        /// <see cref="DefaultMessageDispatcher"/>. Logs and returns <see langword="false"/> for a message
        /// that must be dropped.
        /// </summary>
        internal bool IsAllowedInUntrustedMode(IInternalActorRef recipient, object message, long originUid)
        {
            switch (message)
            {
                case ActorSelectionMessage selection:
                    var selectionPath = DefaultMessageDispatcher.FormatActorPath(selection);
                    if (_trustedSelectionPaths.Contains(selectionPath) &&
                        selection.Message is not IPossiblyHarmful &&
                        recipient.Equals(Provider.RootGuardian))
                        return true;

                    if (_log.IsDebugEnabled)
                        _log.Debug(
                            "Operating in UntrustedMode, dropping inbound actor selection to [{0}] from [{1}#{2}]; allow it " +
                            "by adding the path to 'akka.remote.trusted-selection-paths' in configuration",
                            PeerText.ForLog(selectionPath), _inboundContext?.TryResolveOriginAddress(originUid), originUid);
                    return false;

                case IPossiblyHarmful:
                    LogUntrustedModeDrop("IPossiblyHarmful message", message, originUid);
                    return false;

                default:
                    return true;
            }
        }

        /// <summary>
        /// Whether <paramref name="recipientPath"/> names one of this system's own addresses -- the
        /// address check classic remoting's <see cref="DefaultMessageDispatcher"/> makes before it
        /// forwards to a remote-deployed child.
        /// </summary>
        internal bool IsAddressedToThisSystem(string? recipientPath) =>
            recipientPath is not null &&
            ActorPath.TryParseAddress(recipientPath, out var address) &&
            _addresses is { } addresses &&
            addresses.Contains(address!);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void LogUntrustedModeDrop(string what, object message, long originUid)
        {
            if (_log.IsDebugEnabled)
                _log.Debug(
                    "Operating in UntrustedMode, dropping inbound {0} of type [{1}] from [{2}#{3}]",
                    what, message.GetType(), _inboundContext?.TryResolveOriginAddress(originUid), originUid);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void LogNonLocalRecipientDrop(IInternalActorRef recipient, object message, long originUid)
        {
            _log.Warning(
                "Dropping inbound Artery message of type [{0}] from [{1}#{2}] for non-local recipient [{3}]: " +
                "this system only accepts messages addressed to [{4}]",
                message.GetType(), _inboundContext?.TryResolveOriginAddress(originUid), originUid,
                PeerText.ForLog(recipient.Path.ToString()), DefaultAddress);
        }

        /// <summary>
        /// Delivers a message that was buffered for a not-yet-created remote-deployed recipient. The
        /// sender PATH was buffered, not a resolved ref, and is resolved here at delivery time: the
        /// sender can itself be a remote-deployed actor whose creation arrives while the message waits,
        /// and a ref resolved earlier would be an <see cref="EmptyLocalActorRef"/> that never becomes
        /// the live actor. A sender path that cannot be resolved drops only this message (same warning
        /// as the direct path), so it cannot strand the messages buffered behind it.
        /// </summary>
        private void DeliverBufferedOrdinaryMessage(IInternalActorRef recipient, string recipientPath, object message, string? senderPath, long originUid)
        {
            IActorRef sender;
            if (senderPath is null)
            {
                sender = System.DeadLetters;
            }
            else
            {
                try
                {
                    sender = Provider.ResolveActorRefWithLocalAddress(senderPath, DefaultAddress);
                }
                catch (Exception ex) when (!Akka.IO.TlsCertificateSource.IsFatal(ex))
                {
                    LogUnresolvableInboundPath(ex, senderPath, "sender", message, originUid);
                    return;
                }
            }

            DispatchToRecipient(recipient, recipientPath, message, sender, originUid);
        }

        /// <summary>
        /// Handles the failure to resolve the sender or recipient path of ONE inbound message. An
        /// unparseable path (the path cache throws, for example, <see cref="FormatException"/> on a
        /// bad uid fragment) must not fail the inbound stream and abort the TCP connection for every
        /// other message on it. The failure is logged as one warning line (message type, origin,
        /// role, path and reason, the last two passed through <see cref="PeerText.ForLog"/> because
        /// they are peer-controlled) with the stack trace at debug level, and the caller drops the
        /// message. The callers' try blocks cover ONLY the resolve call: the recipient's Tell /
        /// SendSystemMessage stay outside, and fatal exceptions are never caught. Kept out of line so the success path carries no
        /// logging code.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void LogUnresolvableInboundPath(Exception ex, string path, string role, object message, long originUid)
        {
            _log.Warning(
                "Dropping inbound Artery message of type [{0}] from [{1}#{2}]: cannot resolve {3} path [{4}]. {5}: {6}",
                new object?[]
                {
                    message.GetType(), _inboundContext?.TryResolveOriginAddress(originUid), originUid, role,
                    PeerText.ForLog(path), ex.GetType().Name, PeerText.ForLog(ex.Message)
                });
            // The stack trace only: the exception's message repeats the peer's text in full.
            if (_log.IsDebugEnabled)
                _log.Debug("Cannot resolve inbound {0} path of a [{1}] message. {2} at:{3}{4}",
                    role, message.GetType(), ex.GetType().Name, Environment.NewLine, ex.StackTrace);
        }

        /// <summary>
        /// Pekko <c>Decoder.resolveRecipient</c> parity: an <see cref="EmptyLocalActorRef"/> whose
        /// path starts with <c>/remote</c> is a remote-DEPLOYED recipient that may simply not have
        /// been created yet (its <see cref="DaemonMsgCreate"/> may still be in flight on the control
        /// stream) -- ONLY those are retried; every other unresolved path keeps today's immediate
        /// dead-letter behavior. Note <see cref="DeadLetterActorRef"/> derives from
        /// <see cref="EmptyLocalActorRef"/> but lives at <c>/deadLetters</c>, so it never matches.
        /// </summary>
        private static bool IsUnresolvedRemoteDeployedRecipient(IActorRef recipient) =>
            recipient is EmptyLocalActorRef empty &&
            empty.Path.Elements.Count > 0 &&
            empty.Path.Elements[0] == "remote";

        /// <summary>
        /// Buffers an ordinary inbound message whose remote-deployed recipient has not been created
        /// yet and (for the FIRST such message per path) starts the bounded retry timer chain --
        /// Pekko <c>Codecs.scala</c>'s <c>RetryResolveRemoteDeployedRecipient</c> adapted from a
        /// stage-timer stall to a scheduler-driven per-path buffer (this dispatch path is a plain
        /// method on a stream/lane thread with no stage timers, and MUST NOT block). Banned paths
        /// (prior give-up) skip the machinery and dead-letter immediately, mirroring Pekko's banned
        /// branch verbatim.
        /// </summary>
        private void BufferUnresolvedRemoteDeployedRecipient(string recipientPath, object message, string? senderPath, long originUid, IInternalActorRef emptyRecipient)
        {
            // Shutdown guard: the transport is tearing down, so the DaemonMsgCreate this message is
            // waiting on will never be processed, Shutdown()'s drain of the pending buffers may
            // already have run, and starting a new retry chain could ScheduleOnce against a stopping
            // scheduler. Account the message to dead letters immediately instead.
            if (_isShutdown)
            {
                DeliverBufferedOrdinaryMessage(emptyRecipient, recipientPath, message, senderPath, originUid);
                return;
            }

            // The peer picks these paths, so the buffers are capped in total: past the cap the message
            // goes to dead letters at once, and no new retry chain starts. The slot reserved here is
            // kept only if the message is buffered; every other way out of the loop releases it.
            if (!TryReserveRemoteDeployedBufferSlot())
            {
                WarnRemoteDeployedBufferFull(recipientPath);
                DeliverBufferedOrdinaryMessage(emptyRecipient, recipientPath, message, senderPath, originUid);
                return;
            }

            while (true)
            {
                bool banned;
                lock (_bannedRemoteDeployedGate)
                {
                    banned = _bannedRemoteDeployedActorRefs.Contains(recipientPath);
                }

                if (banned)
                {
                    ReleaseRemoteDeployedBufferSlot();
                    _log.Warning(
                        "Message for banned (terminated, unresolved) remote deployed recipient [{0}].",
                        recipientPath);
                    DeliverBufferedOrdinaryMessage(emptyRecipient, recipientPath, message, senderPath, originUid);
                    return;
                }

                if (!_pendingRemoteDeployedResolves.TryGetValue(recipientPath, out var pending))
                {
                    var fresh = new PendingRemoteDeployedResolve();
                    if (_pendingRemoteDeployedResolves.TryAdd(recipientPath, fresh))
                    {
                        Interlocked.Increment(ref _pendingRemoteDeployedResolveCount);
                        pending = fresh;
                        System.Scheduler.Advanced.ScheduleOnce(
                            RetryResolveRemoteDeployedRecipientInterval,
                            () => RetryResolveRemoteDeployedRecipient(recipientPath, fresh));
                    }
                    else if (!_pendingRemoteDeployedResolves.TryGetValue(recipientPath, out pending))
                    {
                        // A racing creator won AND already completed/removed its entry -- re-check
                        // from the top (the path may now be banned, resolvable, or need a new entry).
                        if (TryDeliverIfNowResolved(recipientPath, message, senderPath, originUid))
                        {
                            ReleaseRemoteDeployedBufferSlot();
                            return;
                        }

                        continue;
                    }
                }

                lock (pending.Gate)
                {
                    if (!pending.Done)
                    {
                        pending.Buffered.Enqueue((message, senderPath, originUid));
                        return;
                    }
                }

                // The entry completed between lookup and lock: its flush has fully finished (Done
                // latches only after delivery, under the gate). Either the actor exists now, or the
                // path just got banned -- re-resolve and loop.
                if (TryDeliverIfNowResolved(recipientPath, message, senderPath, originUid))
                {
                    ReleaseRemoteDeployedBufferSlot();
                    return;
                }
            }
        }

        /// <summary>
        /// Takes one of the <see cref="RemoteDeployedBufferCapacity"/> slots shared by every
        /// remote-deploy retry buffer, or reports <see langword="false"/> when they are all taken.
        /// </summary>
        private bool TryReserveRemoteDeployedBufferSlot()
        {
            if (Interlocked.Increment(ref _bufferedRemoteDeployedMessageCount) <= RemoteDeployedBufferCapacity)
                return true;

            Interlocked.Decrement(ref _bufferedRemoteDeployedMessageCount);
            return false;
        }

        private void ReleaseRemoteDeployedBufferSlot() => Interlocked.Decrement(ref _bufferedRemoteDeployedMessageCount);

        /// <summary>
        /// Logs that the remote-deploy retry buffers are full. It logs once, and again only after a retry
        /// flush has freed slots, so a peer that keeps the buffers full cannot flood the log.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void WarnRemoteDeployedBufferFull(string recipientPath)
        {
            if (Interlocked.Exchange(ref _remoteDeployedBufferFullWarned, 1) == 0)
                _log.Warning(
                    "The buffers for messages to remote-deployed actors that do not exist yet are full ({0} messages). " +
                    "Such messages, starting with one for [{1}], go to dead letters until the buffers drain.",
                    RemoteDeployedBufferCapacity, PeerText.ForLog(recipientPath));
        }

        /// <summary>
        /// Drops a message for a recipient that exists, but whose earlier messages still wait in the
        /// full retry buffers: delivering it now would overtake them.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void DropOverRemoteDeployedBufferCap(string recipientPath, object message, IActorRef sender, IActorRef recipient)
        {
            WarnRemoteDeployedBufferFull(recipientPath);
            System.EventStream.Publish(new Dropped(
                message,
                "The buffers for messages to remote-deployed actors that do not exist yet are full",
                sender,
                recipient));
        }

        /// <summary>
        /// Re-resolves <paramref name="recipientPath"/> after a pending retry entry was observed
        /// completed; delivers and reports <see langword="true"/> if the recipient exists now,
        /// otherwise <see langword="false"/> so the caller loops back through the ban check /
        /// fresh-entry path.
        /// </summary>
        private bool TryDeliverIfNowResolved(string recipientPath, object message, string? senderPath, long originUid)
        {
            var recipient = Provider.ResolveActorRefWithLocalAddress(recipientPath, DefaultAddress);
            if (IsUnresolvedRemoteDeployedRecipient(recipient))
                return false;

            DeliverBufferedOrdinaryMessage(recipient, recipientPath, message, senderPath, originUid);
            return true;
        }

        /// <summary>
        /// One link of the retry timer chain for a single pending remote-deployed recipient --
        /// Pekko <c>Codecs.scala</c>'s <c>onTimer</c> <c>RetryResolveRemoteDeployedRecipient</c>
        /// branch: resolve again; deliver everything buffered (in FIFO order) on success; otherwise
        /// reschedule until <see cref="PendingRemoteDeployedResolve.AttemptsLeft"/> runs out, then
        /// ban the path (bounded set, cleared at 100 like Pekko's) and flush to the empty ref (i.e.
        /// dead letters). The flush happens UNDER the entry's gate and <see cref="PendingRemoteDeployedResolve.Done"/>
        /// latches only afterwards, so dispatch threads can never overtake buffered messages.
        /// </summary>
        private void RetryResolveRemoteDeployedRecipient(string recipientPath, PendingRemoteDeployedResolve pending)
        {
            var recipient = Provider.ResolveActorRefWithLocalAddress(recipientPath, DefaultAddress);
            var resolved = !IsUnresolvedRemoteDeployedRecipient(recipient);

            if (!resolved && --pending.AttemptsLeft > 0 && !_isShutdown)
            {
                System.Scheduler.Advanced.ScheduleOnce(
                    RetryResolveRemoteDeployedRecipientInterval,
                    () => RetryResolveRemoteDeployedRecipient(recipientPath, pending));
                return;
            }

            if (!resolved)
            {
                // Attempts exhausted (or the transport is shutting down): give up and ban, exactly
                // like Pekko -- "if the retried resolve isn't successful the ref is banned and we
                // will not do the delayed retry resolve again".
                lock (_bannedRemoteDeployedGate)
                {
                    if (_bannedRemoteDeployedActorRefs.Count >= 100)
                        _bannedRemoteDeployedActorRefs.Clear(); // keep it bounded
                    _bannedRemoteDeployedActorRefs.Add(recipientPath);
                }
            }

            lock (pending.Gate)
            {
                // Shutdown drain race: if Shutdown()'s drain of _pendingRemoteDeployedResolves won
                // this entry's Done latch first, it has already flushed the buffer (to Dropped) and
                // done the TryRemove + counter decrement -- back off without double-accounting.
                if (pending.Done)
                    return;

                while (pending.Buffered.Count > 0)
                {
                    var (message, senderPath, originUid) = pending.Buffered.Dequeue();
                    ReleaseRemoteDeployedBufferSlot();
                    DeliverBufferedOrdinaryMessage(recipient, recipientPath, message, senderPath, originUid);
                }

                pending.Done = true;
            }

            _pendingRemoteDeployedResolves.TryRemove(recipientPath, out _);
            Interlocked.Decrement(ref _pendingRemoteDeployedResolveCount);
            Volatile.Write(ref _remoteDeployedBufferFullWarned, 0);
        }

        /// <summary>
        /// Registers <paramref name="subscriber"/> to be notified (task 6.2) of every decoded
        /// non-handshake inbound control message, across every association. INTERNAL test/group-7
        /// hook -- see <see cref="IControlMessageSubscriber"/>.
        /// </summary>
        internal void SubscribeControl(IControlMessageSubscriber subscriber) =>
            ImmutableInterlocked.Update(ref _controlSubscribers, static (list, s) => list.Add(s), subscriber);

        /// <summary>
        /// Reverses <see cref="SubscribeControl"/>.
        /// </summary>
        internal void UnsubscribeControl(IControlMessageSubscriber subscriber) =>
            ImmutableInterlocked.Update(ref _controlSubscribers, static (list, s) => list.Remove(s), subscriber);

        private void NotifyControlSubscribers(long originUid, object message)
        {
            var subscribers = _controlSubscribers;
            foreach (var subscriber in subscribers)
            {
                try
                {
                    subscriber.ControlMessageReceived(originUid, message);
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "Control-message subscriber [{0}] threw while handling [{1}].", subscriber.GetType(), message.GetType());
                }
            }
        }

        /// <inheritdoc/>
        void IControlMessageSubscriber.ControlMessageReceived(long originUid, object message)
        {
            switch (message)
            {
                case ArteryQuarantined quarantined when quarantined.QuarantinedUid == _localUniqueAddress.Uid:
                    // Only act when the notification is about THIS system's CURRENT incarnation --
                    // a notification about a stale/superseded uid must not be acted on (design.md's
                    // UID-scoped invariant, mirrored on the receiving side).
                    //
                    // From is part of the payload, so a peer can name any system there. Act only when it
                    // names the system that sent the envelope: the uid in the header, which handshook with
                    // this system, and the address that handshake registered for it. Otherwise one node
                    // could make this system believe that another member quarantined it, and the split
                    // brain resolver downs a node that a member quarantined.
                    if (quarantined.From.Uid != originUid ||
                        _registry.TryGetByUid(originUid)?.RemoteAddress is not { } originAddress ||
                        !originAddress.Equals(quarantined.From.Address))
                    {
                        _log.Warning(
                            "Ignoring a quarantine notice that names [{0}#{1}] as its sender but came from [{2}#{3}].",
                            quarantined.From.Address, quarantined.From.Uid, _registry.TryGetByUid(originUid)?.RemoteAddress, originUid);
                        break;
                    }

                    _log.Warning(
                        "This system has been quarantined by [{0}] (uid [{1}]).",
                        quarantined.From.Address, quarantined.QuarantinedUid);
                    System.EventStream.Publish(new ThisActorSystemQuarantinedEvent(DefaultAddress, quarantined.From.Address, quarantined.From.Uid));
                    break;

                case ArteryHeartbeat:
                    // Best-effort reply -- see design.md "Ack/Nack best-effort" invariant analog;
                    // loss is fine, the sender's own idle timer will simply try again.
                    if (_registry.TryGetByUid(originUid) is { } association)
                        EnqueueControl(association.RemoteAddress, new ArteryHeartbeatRsp());
                    break;

                case ArteryHeartbeatRsp:
                    // No action needed at task group 6 -- a missed-heartbeat failure detector is
                    // later (group 7+) work; the Rsp's value today is purely observability (tests
                    // subscribe to see liveness/non-starvation -- see ArteryTransportSpec).
                    break;
            }
        }

        private void SendControlToAddress(Address to, object message) => EnqueueControl(to, message);

        /// <summary>
        /// <see cref="RemoteActorRef.CachedSendQueueIndex"/>'s sentinel: this ref's send route has
        /// not been resolved yet (see <see cref="ResolveSendRoute"/>).
        /// </summary>
        private const int UnresolvedSendRoute = -1;

        /// <summary>
        /// <see cref="RemoteActorRef.CachedSendQueueIndex"/> encoding for "route to the
        /// LARGE-MESSAGE stream" -- distinguished from every ordinary-lane index (always &gt;= 0)
        /// by being negative but distinct from <see cref="UnresolvedSendRoute"/>.
        /// </summary>
        private const int LargeMessageRoute = -2;

        /// <summary>
        /// Resolves (and caches, per <see cref="RemoteActorRef.CachedSendQueueIndex"/>) which
        /// outbound queue <paramref name="recipient"/>'s ordinary sends belong on -- Pekko's
        /// <c>Association.selectQueue</c>, computed ONCE per ref rather than on every single send
        /// (closing the review follow-up from the large-message-stream PR: this also eliminates
        /// that per-send <see cref="Akka.Util.WildcardIndex{T}.Find"/> call on the steady-state path
        /// once the ref's route is cached). Returns either <see cref="LargeMessageRoute"/> or an ordinary
        /// lane index in <c>[0, association.OutboundLanes)</c> (<see cref="Association.SelectLane"/>).
        /// </summary>
        private int ResolveSendRoute(RemoteActorRef recipient, Association association)
        {
            var cached = recipient.CachedSendQueueIndex;
            if (cached != UnresolvedSendRoute)
                return cached;

            var computed = _settings.LargeMessageChannelEnabled &&
                            _settings.LargeMessageDestinations.Find(recipient.Path.Elements) is not null
                ? LargeMessageRoute
                : Association.SelectLane(recipient.PathUid, association.OutboundLanes);

            recipient.CachedSendQueueIndex = computed;
            return computed;
        }

        private void EnqueueOutbound(Address remoteAddress, object message, ActorPath? senderPath, byte[] recipientPathUtf8, RemoteActorRef recipient,
            long senderId, long recipientId)
        {
            var association = _registry.AssociationFor(remoteAddress);
            var route = ResolveSendRoute(recipient, association);

            // Large-message stream routing (task 10.2), Pekko-faithful precedence: control > large
            // > ordinary. Control is already excluded by construction -- every system/control
            // message is diverted to EnqueueSystemMessage/EnqueueControl BEFORE this method is ever
            // called (see Send()), so it can never reach here regardless of whether its path
            // happens to match a large-message-destinations pattern. ActorSelectionMessage is
            // explicitly excluded too, matching Pekko's documented large-message-destinations
            // semantics ("Messages sent to ActorSelections will not be passed through the large
            // message stream") -- and in this port `recipient` for a selection send is the
            // selection's ANCHOR, not the final target, so it would essentially never match a
            // destination pattern anyway. This exclusion is applied PER-MESSAGE (never cached) so a
            // shared anchor ref's cached "large" route -- from some OTHER, non-selection send to
            // the same anchor -- never leaks into a selection send's routing.
            if (route == LargeMessageRoute && message is not ActorSelectionMessage)
            {
                if (!association.TryEnqueueLarge(new OutboundEnvelope(message, null, null, senderId, recipientId) { SenderActorPath = senderPath, RecipientPathUtf8 = recipientPathUtf8 }))
                {
                    // Same direct-to-event-stream Dropped semantics as the ordinary queue's PR
                    // #8346 fix (see below) -- soft drop, never a quarantine.
                    System.EventStream.Publish(new Dropped(
                        message,
                        $"Outbound Artery large-message queue to [{remoteAddress}] is full (capacity {association.LargeQueueCapacity})",
                        ActorRefs.NoSender,
                        System.DeadLetters));
                }

                if (!association.IsLargeOutboundMaterialized)
                    EnsureLargeOutboundMaterialized(remoteAddress, association);

                return;
            }

            // Either an ordinary lane index already, or an ActorSelectionMessage whose recipient's
            // cached route says "large" -- forced onto lane 0 for THIS send only (see the remarks
            // above; the ref's cache is left untouched for its own future non-selection sends).
            // A message that carries both ids rides its sender-recipient pair's lane instead.
            var laneIndex = route == LargeMessageRoute ? 0
                : senderId != 0 && recipientId != 0 ? Association.SelectPairLane(senderId, recipientId, association.OutboundLanes)
                : route;

            if (!association.TryEnqueueOutbound(new OutboundEnvelope(message, null, null, senderId, recipientId) { SenderActorPath = senderPath, RecipientPathUtf8 = recipientPathUtf8 }, laneIndex))
            {
                // Publish DIRECTLY to the event stream -- mirrors Pekko's Association.dropped().
                // NOT routed through System.DeadLetters.Tell (that would double-wrap: Tell to the
                // DeadLetters actor itself publishes a DeadLetter/Dropped wrapping whatever it's
                // handed). The existing DeadLetterListener already provides log-N-then-periodic-
                // summary behavior for Dropped via the akka.log-dead-letters settings, so no
                // separate log-once latch is needed here (see DeadLetterSuspensionSpec). The lane
                // index is named explicitly so an operator can tell WHICH lane backed up --
                // outbound-lanes drop-observability requirement.
                System.EventStream.Publish(new Dropped(
                    message,
                    $"Outbound Artery queue to [{remoteAddress}] lane [{laneIndex}] is full (capacity {association.OutboundQueueCapacity})",
                    ActorRefs.NoSender,
                    System.DeadLetters));
            }

            // Publish demand before checking the gate: a restart callback may release it and
            // choose to stay idle concurrently. Either that callback or this producer sees the work.
            if (!association.IsOutboundMaterialized)
                // isRestart is derived from the gate's OWN history (design.md group 9), not a
                // literal here -- this on-demand path can race ScheduleOutboundRestart's scheduled
                // callback for who actually wins EnsureOutboundMaterialized after a reset, and
                // BOTH must agree on whether a fresh handshake is required (see
                // Association.HasOutboundEverRestarted's remarks).
                EnsureOutboundMaterialized(remoteAddress, association);
        }

        // Kept out of line so the closure capturing remoteAddress is only allocated when materialization is needed.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void EnsureLargeOutboundMaterialized(Address remoteAddress, Association association)
            => association.EnsureLargeOutboundMaterialized(a => MaterializeLargeOutbound(remoteAddress, a, isRestart: a.HasLargeEverRestarted));

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void EnsureOutboundMaterialized(Address remoteAddress, Association association)
            => association.EnsureOutboundMaterialized(a => MaterializeOutbound(remoteAddress, a, isRestart: a.HasOutboundEverRestarted));

        /// <summary>
        /// Enqueues <paramref name="message"/> onto <paramref name="remoteAddress"/>'s CONTROL
        /// outbound queue for RELIABLE delivery (design.md gate G3): the raw
        /// <see cref="ISystemMessage"/> plus its resolved recipient path travel together (as an
        /// <see cref="OutboundEnvelope"/> whose <see cref="IOutboundEnvelope.RecipientPath"/> is
        /// populated, unlike every other control message) onto the SAME control channel handshake/
        /// heartbeat/quarantine-notice traffic uses. <see cref="SystemMessageDeliveryStage"/> --
        /// materialized ONLY on the control stream -- is what wraps it into a seq-numbered
        /// <see cref="SystemMessageEnvelope"/>; this method never constructs one directly.
        /// </summary>
        private void EnqueueSystemMessage(Address remoteAddress, ISystemMessage message, string recipientPath)
        {
            var association = _registry.AssociationFor(remoteAddress);

            // Early shutdown guard: graceful ActorSystem termination tears down every
            // association's control channel (ArteryRemoting.Shutdown() -> CompleteControlOutbound)
            // BEFORE RemoteWatcher finishes draining its own queued Unwatch work, so this method is
            // routinely called after the channel is already closed. Route straight to dead letters at
            // DEBUG instead of paying for a (pointless) materialize/enqueue attempt. This check alone
            // cannot close the race -- the channel can still complete between here and
            // TryEnqueueControl below -- so HandleControlOverflow applies the SAME check again,
            // race-free, after a failed enqueue.
            if (_isShutdown || association.IsControlShutDown)
            {
                _log.Debug(
                    "Outbound control channel to [{0}] already closed during shutdown; dropping {1} to dead letters.",
                    remoteAddress, message.GetType());
                System.DeadLetters.Tell(message, ActorRefs.NoSender);
                return;
            }

            if (!association.TryEnqueueControl(new OutboundEnvelope(message, null, recipientPath)))
                HandleControlOverflow(remoteAddress, association, message);

            if (!association.IsControlOutboundMaterialized)
                association.EnsureControlOutboundMaterialized(a => MaterializeControlOutbound(remoteAddress, a, isRestart: a.HasControlEverRestarted));
        }

        /// <summary>
        /// Enqueues a <see cref="DaemonMsgCreate"/> (remote deployment) onto
        /// <paramref name="remoteAddress"/>'s CONTROL outbound queue as a PLAIN envelope --
        /// mechanically identical to <see cref="EnqueueSystemMessage"/>'s control-channel usage (same
        /// shutdown guard, same materialize-on-first-use, same <see cref="HandleControlOverflow"/> on
        /// a full queue) but for a message that is NOT an <see cref="ISystemMessage"/>, so it is never
        /// wrapped by <see cref="SystemMessageDeliveryStage"/> -- that stage's <c>OnPush</c> default
        /// case forwards anything that is not an <see cref="ISystemMessage"/>/
        /// <see cref="ClearSystemMessageDelivery"/> straight through unwrapped, exactly like a
        /// housekeeping control message, with no delivery/ack sequencing (mirroring Pekko's direct
        /// <c>controlQueue.offer</c>). Both <paramref name="recipientPath"/> (the <c>/remote</c> daemon
        /// path, so the receiver's <see cref="DispatchInbound"/> resolves it and Tells
        /// <c>RemoteSystemDaemon</c>) and <paramref name="senderPath"/> are preserved -- unlike a raw
        /// <see cref="ISystemMessage"/> (always sent with no sender), <see cref="DaemonMsgCreate"/>
        /// keeps the sender the ordinary path used to carry. Riding the control channel orders this
        /// ahead of the Watch that remote deployment sends immediately afterwards (see <see cref="Send"/>).
        /// </summary>
        private void EnqueueDaemonMsgCreate(Address remoteAddress, object message, string? senderPath, string recipientPath)
        {
            var association = _registry.AssociationFor(remoteAddress);

            // Early shutdown guard -- see EnqueueSystemMessage's matching guard for the full rationale
            // (same race, same quiet drop-to-dead-letters path).
            if (_isShutdown || association.IsControlShutDown)
            {
                _log.Debug(
                    "Outbound control channel to [{0}] already closed during shutdown; dropping {1} to dead letters.",
                    remoteAddress, message.GetType());
                System.DeadLetters.Tell(message, ActorRefs.NoSender);
                return;
            }

            if (!association.TryEnqueueControl(new OutboundEnvelope(message, senderPath, recipientPath)))
                HandleControlOverflow(remoteAddress, association, message);

            if (!association.IsControlOutboundMaterialized)
                association.EnsureControlOutboundMaterialized(a => MaterializeControlOutbound(remoteAddress, a, isRestart: a.HasControlEverRestarted));
        }

        /// <summary>
        /// Enqueues <paramref name="message"/> onto <paramref name="remoteAddress"/>'s CONTROL
        /// outbound queue, materializing that association's control stream on first use (task
        /// group 6, task 6.1). This is the ONE path every HOUSEKEEPING control message travels:
        /// handshake Req/Rsp (via <see cref="OutboundHandshakeStage"/> / <see cref="InboundHandshakeStage"/>),
        /// heartbeats (<see cref="ArteryHeartbeatStage"/>), quarantine notices + <see cref="ClearSystemMessageDelivery"/>
        /// (<see cref="Quarantine"/>), and system-message <see cref="Ack"/>/<see cref="Nack"/> replies
        /// (<see cref="SystemMessageAckerStage"/>, via <see cref="SendControlToAddress"/>) all funnel
        /// through here. See <see cref="EnqueueSystemMessage"/> for the SEPARATE path a raw
        /// <see cref="ISystemMessage"/> destined for reliable delivery takes (also this same queue,
        /// but with its recipient path attached).
        /// </summary>
        private void EnqueueControl(Address remoteAddress, object message)
        {
            // Fault-injection test hook (design.md gate G3 correctness suite -- induced ack loss /
            // DeathWatch-under-loss). Production default is null (disabled) -- see
            // ArteryTransportSetup.DropOutboundControlMessage.
            if (_dropOutboundControlMessage?.Invoke(message) == true)
            {
                _log.Debug(
                    "Test hook: dropping outbound Artery control message of type [{0}] to [{1}] (simulated loss).",
                    message.GetType(), remoteAddress);
                return;
            }

            var association = _registry.AssociationFor(remoteAddress);

            // Early shutdown guard -- see EnqueueSystemMessage's matching guard for the full
            // rationale (same race, same quiet drop-to-dead-letters path).
            if (_isShutdown || association.IsControlShutDown)
            {
                _log.Debug(
                    "Outbound control channel to [{0}] already closed during shutdown; dropping {1} to dead letters.",
                    remoteAddress, message.GetType());
                System.DeadLetters.Tell(message, ActorRefs.NoSender);
                return;
            }

            if (!association.TryEnqueueControl(new OutboundEnvelope(message, null, null)))
                HandleControlOverflow(remoteAddress, association, message);

            if (!association.IsControlOutboundMaterialized)
                association.EnsureControlOutboundMaterialized(a => MaterializeControlOutbound(remoteAddress, a, isRestart: a.HasControlEverRestarted));
        }

        /// <summary>
        /// GROUP7 RESOLVED: design.md Decision 7 calls for control/system overflow to QUARANTINE
        /// (not merely drop) -- a control channel backed up enough to overflow (default capacity
        /// 256; low-volume housekeeping traffic plus whatever system-message volume is in flight)
        /// signals real trouble with this association, matching the same "give up, never a silent
        /// drop" philosophy <see cref="SystemMessageDeliveryStage"/>'s OWN (much larger,
        /// reliability-window-sized) internal buffer overflow uses. The overflowing message itself
        /// cannot be queued, so it is logged + dead-lettered either way.
        ///
        /// <para>
        /// <b>Re-entrancy guard.</b> <see cref="Quarantine"/> itself calls back into
        /// <see cref="EnqueueControl"/> (to send <see cref="ArteryQuarantined"/>) -- onto the SAME
        /// already-full channel, which would otherwise recurse straight back into this method forever. Only calling
        /// <see cref="Quarantine"/> when the uid is NOT already quarantined breaks the cycle: by the
        /// time <c>Quarantine</c>'s own follow-up <c>EnqueueControl</c> calls (possibly) overflow in
        /// turn, the CAS state flip has already happened, so the second re-entry's guard is false.
        /// </para>
        ///
        /// <para>
        /// <b>Closed-channel vs. actually-full (mirrors Pekko's <c>Association.sendControl</c>
        /// <c>isShutdown</c> gating).</b> <see cref="Association.TryEnqueueControl"/>'s underlying
        /// <see cref="System.Threading.Channels.ChannelWriter{T}.TryWrite"/> returns
        /// <see langword="false"/> BOTH when the bounded queue is genuinely at capacity AND when the
        /// writer has already been completed by <see cref="Association.CompleteControlOutbound"/> --
        /// which graceful <see cref="Shutdown"/> calls for every association BEFORE RemoteWatcher has
        /// necessarily finished draining its own queued Unwatch work. Checking
        /// <see cref="Association.IsControlShutDown"/> HERE, after the failed enqueue, is race-free
        /// (channel completion latches permanently) even though the guards at the top of
        /// <see cref="EnqueueControl"/>/<see cref="EnqueueSystemMessage"/> cannot close this TOCTOU
        /// gap by themselves. Treating a closed-channel drop the same as a genuinely full queue would
        /// otherwise spuriously log at ERROR and quarantine an otherwise perfectly healthy peer on
        /// every ordinary graceful shutdown.
        /// </para>
        /// </summary>
        private void HandleControlOverflow(Address remoteAddress, Association association, object message)
        {
            if (_isShutdown || association.IsControlShutDown)
            {
                _log.Debug(
                    "Outbound control channel to [{0}] already closed during shutdown; dropping {1} to dead letters.",
                    remoteAddress, message.GetType());
                System.DeadLetters.Tell(message, ActorRefs.NoSender);
                return;
            }

            var peer = association.CurrentState.UniqueRemoteAddress;
            var shouldQuarantine = peer is { } p && !association.IsQuarantined(p.Uid);

            _log.Error(
                "Outbound Artery CONTROL queue to [{0}] is full (capacity {1}); dropping control message of " +
                "type [{2}] to dead letters{3}.",
                remoteAddress, association.ControlQueueCapacity, message.GetType(),
                shouldQuarantine ? " and quarantining the association" : "");
            System.DeadLetters.Tell(message, ActorRefs.NoSender);

            if (shouldQuarantine)
                Quarantine(remoteAddress, peer!.Value.Uid);
        }

        /// <summary>
        /// <see cref="IOutboundContext.ReturnUndelivered"/>'s actual implementation for every
        /// <see cref="AssociationRegistryOutboundContext"/> this transport constructs: re-offers
        /// <paramref name="envelope"/> -- an element a gating <see cref="OutboundHandshakeStage"/>
        /// had already dequeued and was holding when its materialization stopped -- to the SAME
        /// association-owned channel <paramref name="streamId"/> (and, for the ordinary stream at
        /// <c>outbound-lanes &gt; 1</c>, <paramref name="lane"/>) reads from. A
        /// <see cref="SystemMessageEnvelope"/> is already retained by reliable delivery state;
        /// obsolete best-effort control messages are not returned either, since handshake and
        /// acknowledgment timers regenerate them without sustaining an idle restart loop. Publishes
        /// a <see cref="Dropped"/> event, exactly like every other full-queue path in this class, when
        /// the stream is shut down (or, late, the channel has no room) -- never a silent discard.
        ///
        /// <para>
        /// The element goes back in front of everything in the stream's channel, via the stream's
        /// carry-over slot (see <see cref="Association.TryCarryOver"/>). If a newer materialization
        /// has already started, it goes to the channel's tail instead, late and possibly out of order.
        /// </para>
        /// </summary>
        private void ReturnUndeliveredOutboundElement(
            Address remoteAddress, Association association, ArteryStreamId streamId, IOutboundEnvelope envelope, int carryGeneration, int lane = 0)
        {
            // On the CONTROL stream, SystemMessageDeliveryStage sits UPSTREAM of
            // OutboundHandshakeStage (see MaterializeControlOutbound), so a held element can
            // already be a SystemMessageEnvelope that stage wrapped and assigned a sequence
            // number to. That traffic has its own delivery guarantee independent of this
            // channel -- SystemMessageDeliveryStage's association-owned resend buffer keeps
            // retransmitting it until the peer's SystemMessageAckerStage acks that sequence
            // number -- so re-offering it here would only hand the same envelope back to a
            // fresh SystemMessageDeliveryStage instance on the next materialization, producing
            // a duplicate for the acker to discard rather than anything useful. This is exactly
            // what this method's own doc comment on IOutboundContext.ReturnUndelivered already
            // says is covered elsewhere; skip it here so the code agrees with that rationale.
            if (envelope.Message is SystemMessageEnvelope ||
                streamId == ArteryStreamId.Control &&
                (Association.IsBestEffortControlMessage(envelope.Message) || !association.ShouldSendControl(envelope)))
                return;

            // The held envelope is older than everything still in its stream's channel, so it goes back
            // in front of them, as carried-over envelopes do, not behind them.
            var slot = streamId switch
            {
                ArteryStreamId.Control => association.ControlCarrySlot,
                ArteryStreamId.Large => association.LargeCarrySlot,
                _ => lane
            };
            var requeued = association.TryCarryOver(slot, new Queue<IOutboundEnvelope>(new[] { envelope }), carryGeneration);

            if (requeued)
            {
                // A stalled upstream PostStop can return its held message after the backoff
                // already released an empty gate. Returning accepted work is a producer too:
                // wake that idle consumer, respecting shutdown and quarantine just like retry.
                if (!IsTransportTerminating())
                {
                    switch (streamId)
                    {
                        case ArteryStreamId.Control when association.ShouldRestartControl():
                            association.EnsureControlOutboundMaterialized(a => MaterializeControlOutbound(remoteAddress, a, a.HasControlEverRestarted));
                            break;
                        case ArteryStreamId.Large when association.ShouldRestartLargeOutbound():
                            association.EnsureLargeOutboundMaterialized(a => MaterializeLargeOutbound(remoteAddress, a, a.HasLargeEverRestarted));
                            break;
                        case ArteryStreamId.Ordinary when association.ShouldRestartOutbound():
                            association.EnsureOutboundMaterialized(a => MaterializeOutbound(remoteAddress, a, a.HasOutboundEverRestarted));
                            break;
                    }
                }
                return;
            }

            _log.Debug(
                "Outbound Artery {0} stream to [{1}] is shut down, so the undelivered {2} held by a stopped " +
                "handshake-stage materialization cannot be returned; dropping it.",
                streamId, remoteAddress, envelope.Message.GetType());

            System.EventStream.Publish(new Dropped(
                envelope.Message,
                $"Outbound Artery {streamId} stream to [{remoteAddress}] was shut down before an element held by a stopped handshake stage could be returned",
                ActorRefs.NoSender,
                System.DeadLetters));
        }

        private void PublishOutboundDrained(Address remoteAddress, IOutboundEnvelope envelope) =>
            System.EventStream.Publish(new Dropped(
                envelope.Message,
                $"Outbound Artery queue to [{remoteAddress}] drained on transport shutdown",
                ActorRefs.NoSender,
                System.DeadLetters));

        /// <summary>
        /// Hands the envelopes a stopped <see cref="ArteryBatchEncodeStage"/> still held to the next
        /// materialization of ordinary lane <paramref name="lane"/> (see <see cref="OrdinaryLaneSource"/>),
        /// or, once the transport has drained its queues for shutdown, reports each one as dropped
        /// exactly like that drain does.
        /// </summary>
        private void CarryOverHeldEnvelopes(
            Address remoteAddress, Association association, int lane, int carryGeneration, Queue<IOutboundEnvelope> held)
        {
            if (association.TryCarryOver(lane, held, carryGeneration))
                return;

            foreach (var envelope in held)
                PublishOutboundDrained(remoteAddress, envelope);
        }

        /// <summary>
        /// The source of ordinary lane <paramref name="lane"/>: the lane's channel, preceded by any
        /// envelopes the previous materialization's encode stage carried over, so they are sent first.
        /// Carried-over envelopes are taken one per pull, so any not yet taken when this
        /// materialization stops stay carried over.
        /// </summary>
        private static Source<IOutboundEnvelope, NotUsed> OrdinaryLaneSource(Association association, int lane) =>
            CarryOverSource(association, lane, association.LaneReader(lane));

        internal static Source<IOutboundEnvelope, NotUsed> CarryOverSource(
            Association association, int lane, System.Threading.Channels.ChannelReader<IOutboundEnvelope> reader)
        {
            var channel = ChannelSource.FromReader(reader);
            if (!association.HasCarryOver(lane))
                return channel;

            return Source.Unfold(lane, l => association.TakeCarryOver(l) is { } envelope
                    ? Option<(int, IOutboundEnvelope)>.Create((l, envelope))
                    : Option<(int, IOutboundEnvelope)>.None)
                .Concat(channel);
        }

        /// <summary>
        /// Materializes this association's ORDINARY outbound stream. GATE B: at
        /// <c>association.OutboundLanes &lt;= 1</c> (the shipping default) this is EXACTLY today's
        /// call -- <see cref="MaterializeOutboundStream"/>, unchanged, no merge/fan-in machinery
        /// ever materialized. Only at <c>OutboundLanes &gt; 1</c> does this branch into the
        /// N-lanes-&gt;-one-socket assembly (<see cref="MaterializeOrdinaryOutboundWithLanes"/>).
        /// Branches on <c>association.OutboundLanes</c> (the actual channel array's own lane
        /// count), not a separately-read settings snapshot, so this can never drift from the shape
        /// <see cref="Association"/> was actually constructed with.
        /// </summary>
        private void MaterializeOutbound(Address remoteAddress, Association association, bool isRestart = false)
        {
            if (association.OutboundLanes <= 1)
            {
                MaterializeOutboundStream(remoteAddress, association, ArteryStreamId.Ordinary, isRestart);
                return;
            }

            MaterializeOrdinaryOutboundWithLanes(remoteAddress, association, isRestart);
        }

        private void MaterializeControlOutbound(Address remoteAddress, Association association, bool isRestart = false) =>
            MaterializeOutboundStream(remoteAddress, association, ArteryStreamId.Control, isRestart);

        private void MaterializeLargeOutbound(Address remoteAddress, Association association, bool isRestart = false) =>
            MaterializeOutboundStream(remoteAddress, association, ArteryStreamId.Large, isRestart);

        /// <summary>
        /// Materializes this association's ORDINARY outbound stream when <c>outbound-lanes &gt; 1</c>:
        /// N independent lane chains --
        /// <c>ChannelSource.FromReader(laneReader) -&gt; OutboundHandshakeStage -&gt; ArteryBatchEncodeStage</c>,
        /// each with its OWN <see cref="OutboundHandshakeStage"/> instance (Pekko does this too --
        /// <c>ArteryTransport.scala:791-812</c>) and its OWN dedicated encode buffer pool
        /// (<see cref="_laneEncodeBufferPools"/>) -- merged via <see cref="MergeHub"/> into the
        /// SAME preamble/kill-switch/<c>Tcp.OutgoingConnection</c> tail
        /// <see cref="MaterializeOutboundStream"/> uses for the single-lane case: ONE socket per
        /// association, regardless of lane count. Frame atomicity is inherent -- <see cref="MergeHub"/>
        /// merges whole elements, and each <see cref="ArteryBatchEncodeStage"/> element is one or more
        /// complete framed messages, so interleaving happens only at frame boundaries.
        ///
        /// <para>
        /// <b>One restartable unit (Pekko's <c>streamKillSwitch</c> semantics,
        /// <c>Association.scala</c>'s <c>runOutboundOrdinaryMessagesStream</c>).</b> A single
        /// <see cref="SharedKillSwitch"/> (<paramref name="association"/>'s published
        /// <see cref="Association.SetOutboundKillSwitch"/> value for this materialization) is woven
        /// into EVERY lane chain AND the merge/socket tail. Whichever piece settles FIRST -- a lane
        /// chain failing, the merge/socket tail failing, or either completing gracefully -- trips
        /// this switch, which tears every OTHER piece down too; only once every piece's own
        /// termination task has then settled does the single overall termination watch fire
        /// <see cref="ScheduleOutboundRestart"/> for <see cref="ArteryStreamId.Ordinary"/> -- i.e.
        /// the whole N-lanes-plus-socket assembly restarts together, as Pekko does, never a lone
        /// lane silently going quiet while its siblings and the socket linger.
        /// </para>
        ///
        /// <para>
        /// Lane channels themselves survive this restart exactly the way the single ordinary
        /// channel does today -- they are <paramref name="association"/>-owned and outlive any one
        /// materialization (design.md group 9); only the stream graphs reading from them are torn
        /// down and rebuilt.
        /// </para>
        /// </summary>
        private void MaterializeOrdinaryOutboundWithLanes(Address remoteAddress, Association association, bool isRestart)
        {
            // Same shutdown/materializer-liveness guard as MaterializeOutboundStream -- see its
            // remarks for the full rationale (late system message racing teardown; materializer
            // reclaimed independently of _isShutdown; the materializer's StreamSupervisor is now a
            // /system actor, see CreateSystemMaterializer, so it does NOT start terminating at
            // /user teardown the way it used to -- IsTransportTerminating() covers the states that
            // remain: _isShutdown, materializer shutdown, the supervisor's own cell, Aborting,
            // WhenTerminated). Deliberately IsTransportTerminating(), not
            // IsActorSystemTerminating() -- see its remarks: this method is called for reconnects
            // and fresh associations formed DURING a graceful cluster leave, which runs for tens of
            // seconds with CoordinatedShutdown.ShutdownReason already set and this transport fully
            // alive.
            if (IsTransportTerminating())
            {
                // This callback runs INSIDE MaterializeOnceGate.EnsureStarted, which already
                // flipped the gate to "started" before invoking it and only resets on throw --
                // returning quietly here would otherwise latch the gate with NO stream
                // materialized and NO restart scheduled, the exact permanent wedge the catch
                // blocks below take care to avoid. Release it here too, same anti-wedge rationale.
                association.ResetOutboundGate();
                _log.Debug("Artery {0} outbound lanes stream to [{1}] not materialized: transport is terminating.", ArteryStreamId.Ordinary, remoteAddress);
                return;
            }

            var lanes = association.OutboundLanes;

            var outboundContext = new AssociationRegistryOutboundContext(
                _registry,
                _localUniqueAddress,
                remoteAddress,
                sendControl: message => EnqueueControl(remoteAddress, message),
                subscribeControl: SubscribeControl,
                unsubscribeControl: UnsubscribeControl,
                quarantine: (address, uid) => Quarantine(address, uid));

            var host = remoteAddress.Host
                ?? throw new RemoteTransportException($"Cannot open an Artery {ArteryStreamId.Ordinary} outbound connection to [{remoteAddress}]: missing host.");
            var port = remoteAddress.Port
                ?? throw new RemoteTransportException($"Cannot open an Artery {ArteryStreamId.Ordinary} outbound connection to [{remoteAddress}]: missing port.");
            var remoteEndpoint = IPAddress.TryParse(host, out var parsedHost)
                ? (EndPoint)new IPEndPoint(parsedHost, port)
                : new DnsEndPoint(host, port);

            // ONE switch, shared across every lane chain AND the merge/socket tail below -- see
            // this method's "one restartable unit" remarks. Named per-association for diagnosability.
            var laneKillSwitch = KillSwitches.Shared($"arteryOutboundLanesKillSwitch-{remoteAddress}");

            // null! satisfies definite-assignment (same pattern/rationale as MaterializeOutboundStream's
            // own terminationWatch): the catch clauses below always return, so these are only read
            // past the try block when it assigned them.
            Sink<ReadOnlySequence<byte>, NotUsed> mergeSink = null!;
            Task mergeTailTermination = null!;
            var laneTerminations = new Task[lanes];

            try
            {
                var mergeHubSource = MergeHub.Source<ReadOnlySequence<byte>>();

                // INNER CONNECTION RESTART (Pekko's connectionFlowWithRestart,
                // ArteryTcpTransport.scala): the TCP connection ALONE is wrapped in
                // RestartFlow.OnFailuresWithBackoff so a transient connect/write fault (connection
                // refused at a fresh materialization, a port-rebind race, a reset mid-burst) retries
                // the SOCKET -- with backoff, up to 3 times (Pekko's message-stream maxRestarts) --
                // WITHOUT tearing down the lane chains, the MergeHub, or the handshake stages. This
                // is the message-loss fix: before this wrapper, a single connect fault tripped the
                // shared kill switch and discarded every element already dequeued from the
                // (restart-safe) lane channels into the stream stages. Only after the inner retries
                // are exhausted does the failure propagate and settle the assembly, handing control
                // to the OUTER tier (ScheduleOutboundRestart) exactly as before.
                //
                // The [streamId] preamble is prepended INSIDE the restart factory -- load-bearing:
                // every reconnect materializes a fresh flow from this factory, so every new socket
                // re-sends the connection header first (Pekko does the same, prepending the header
                // inside its lazyFlow: ArteryTcpTransport.scala's connectionFlowWithRestart).
                //
                // OnFailures (NOT plain WithBackoff): our outbound connections are one-way --
                // the read side EOFs immediately and harmlessly -- and a
                // GRACEFUL completion (this system's own Shutdown()/CompleteOutbound draining
                // through) must complete the tail, not re-dial the peer.
                var restartSettings = RestartSettings.Create(
                        minBackoff: _settings.OutboundRestartBackoff,
                        maxBackoff: TimeSpan.FromTicks(_settings.OutboundRestartBackoff.Ticks * 5),
                        randomFactor: 0.1)
                    .WithMaxRestarts(OrdinaryConnectionMaxInnerRestarts, _settings.OutboundRestartBackoff);

                // halfClose: false - see WaitForStreamsToStopAsync.
                var connectionWithRestart = RestartFlow.OnFailuresWithBackoff(
                    () => Flow.Create<ReadOnlySequence<byte>>()
                        .Prepend(Source.Single(BuildPreamble(ArteryStreamId.Ordinary)))
                        .ViaMaterialized(CreateOutgoingConnection(remoteEndpoint), Keep.Right)
                        .MapMaterializedValue(connectionTask =>
                        {
                            // Runs at EVERY (re-)materialization of the socket flow -- including
                            // the inner RestartFlow retries -- so a successful establish anywhere
                            // in the retry tiers ends the reconnect-log outage cadence for this
                            // assembly, same recovery signal as the single-stream path. See
                            // ReportOutboundConnectionEstablished.
                            connectionTask.ContinueWith(ct =>
                            {
                                if (ct.IsCompletedSuccessfully)
                                    ReportOutboundConnectionEstablished(association, ArteryStreamId.Ordinary, remoteAddress);
                            }, TaskContinuationOptions.ExecuteSynchronously);
                            return NotUsed.Instance;
                        }),
                    restartSettings);

                // MergeHub -> transport-wide kill switch (Shutdown() tears every association's
                // streams down) -> this assembly's OWN shared kill switch -> watch termination
                // (write-side completion signal, exactly like MaterializeOutboundStream's
                // "TERMINATION SIGNAL" remarks) -> frame batching (below) -> restart-wrapped
                // OutgoingConnection (above).
                //
                // FRAME BATCHING: crossing into the restart-wrapped connection flow costs
                // per-ELEMENT, so under load the merge tail collapses whatever already-encoded
                // frames are immediately available into ONE multi-segment sequence of up to
                // LaneWriteBatchMaxBytes before crossing (AppendFrameToBatch chains the segments
                // zero-copy; see its remarks for the ownership-transfer invariant). Wire bytes are
                // IDENTICAL either way -- the inbound side parses frames off the byte stream and
                // never sees element boundaries. If bytes are still held (an aggregate or a pending
                // frame) when the stream stops, the stage reports them: onDropped logs the count and
                // publishes a Dropped event, because this late in the pipeline -- after encode and
                // the lane merge -- there is no IOutboundEnvelope left to hand back through
                // ReturnUndelivered.
                ((mergeSink, mergeTailTermination), _) = mergeHubSource
                    .Via(_killSwitch.Flow<ReadOnlySequence<byte>>())
                    .Via(laneKillSwitch.Flow<ReadOnlySequence<byte>>())
                    .WatchTermination(Keep.Both)
                    .Via(Flow.FromGraph(new LaneWriteBatchStage(LaneWriteBatchMaxBytes,
                        onDropped: bytes =>
                        {
                            _log.Debug(
                                "Outbound Artery ordinary-lanes write batch to [{0}] held {1} bytes of " +
                                "already-encoded frame data when its stream stopped; dropping it.",
                                remoteAddress, bytes);

                            System.EventStream.Publish(new Dropped(
                                $"{bytes} bytes of already-encoded Artery frame data",
                                $"Outbound Artery ordinary-lanes write batch to [{remoteAddress}] held {bytes} " +
                                "bytes of already-encoded frame data across one or more lanes when its stream stopped",
                                ActorRefs.NoSender,
                                System.DeadLetters));
                        })))
                    .Via(connectionWithRestart)
                    .ToMaterialized(Sink.Ignore<ReadOnlySequence<byte>>(), Keep.Both)
                    .Run(_materializer!);

                association.SetOutboundKillSwitch(laneKillSwitch);

                for (var i = 0; i < lanes; i++)
                {
                    // Captured (not the loop's own `i`) so each lane's ReturnUndelivered closure
                    // returns to THAT lane's own channel, not whatever lane the loop variable has
                    // reached by the time a materialization actually stops.
                    var lane = i;
                    var carryGeneration = association.BeginCarryGeneration(lane);

                    // A lane-specific context (not the shared outboundContext used for
                    // OutboundTestStage above/below) purely so ReturnUndelivered targets this
                    // lane's own channel (association.LaneReader(lane)) -- every other member reads
                    // through the same registry/remoteAddress either way.
                    var laneHandshakeContext = new AssociationRegistryOutboundContext(
                        _registry,
                        _localUniqueAddress,
                        remoteAddress,
                        sendControl: message => EnqueueControl(remoteAddress, message),
                        subscribeControl: SubscribeControl,
                        unsubscribeControl: UnsubscribeControl,
                        quarantine: (address, uid) => Quarantine(address, uid),
                        returnUndelivered: envelope =>
                            ReturnUndeliveredOutboundElement(remoteAddress, association, ArteryStreamId.Ordinary, envelope, carryGeneration, lane));

                    var handshakeStage = new OutboundHandshakeStage(
                        laneHandshakeContext, _settings.HandshakeRetryInterval, _settings.HandshakeTimeout,
                        _settings.InjectHandshakeInterval, isControlStream: false, forceReqOnStart: isRestart,
                        timeProvider: System.Scheduler);

                    var encodeStage = new ArteryBatchEncodeStage(
                        () => System.Serialization, _localUniqueAddress.Uid, OrdinaryEncodeBatchMaxFrames,
                        LaneWriteBatchMaxBytes, _laneEncodeBufferPools![i],
                        held => CarryOverHeldEnvelopes(remoteAddress, association, lane, carryGeneration, held), DefaultAddress,
                        _settings.MaximumFrameSize);

                    // RecoverWithRetries sits AFTER WatchTermination -- the ordering is load-bearing:
                    // the termination task (upstream of the recovery) must still observe the lane's
                    // FAILURE, so the trip-all continuation below Aborts the shared kill switch and
                    // the assembly restarts; while MergeHub (downstream of the recovery) sees only a
                    // graceful completion and never logs "Upstream producer failed" for a fault the
                    // assembly is already handling. Pekko does exactly this ("recover to avoid error
                    // logging by MergeHub", Association.scala's lane construction).
                    var laneSource = OrdinaryLaneSource(association, lane)
                        .Via(laneKillSwitch.Flow<IOutboundEnvelope>());

                    // advanced.test-mode failure injection: per-lane OutboundTestStage UPSTREAM of
                    // the lane's own handshake stage -- Pekko Association.scala's lanes>1
                    // construction places it identically (kill-switch flow -> outboundTestFlow ->
                    // outboundLane). Same materialization gating as everywhere else: test-mode off
                    // composes the identical lane chain.
                    if (_testState is { } laneTestState)
                        laneSource = laneSource.Via(Flow.FromGraph(new OutboundTestStage(outboundContext, laneTestState)));

                    var (laneTermination, _) = laneSource
                        .Via(Flow.FromGraph(handshakeStage))
                        .Via(Flow.FromGraph(encodeStage))
                        .WatchTermination(Keep.Right)
                        .Via(Flow.Create<ReadOnlySequence<byte>>()
                            .RecoverWithRetries(_ => Source.Empty<ReadOnlySequence<byte>>(), attempts: -1))
                        .ToMaterialized(mergeSink, Keep.Both)
                        .Run(_materializer!);

                    laneTerminations[i] = laneTermination;
                }
            }
            catch (Akka.Pattern.IllegalStateException) when (IsTransportTerminating())
            {
                // Same shutdown race MaterializeOutboundStream's matching catch documents -- lost
                // the race with teardown (materializer reclaimed between the guard above and Run()).
                // Trip the assembly's own kill switch FIRST so any piece a PARTIAL materialization
                // did manage to run (the merge tail and/or earlier lanes) is torn down
                // deterministically -- the no-double-consumer property must hold structurally, never
                // rest on "materialization exception implies the system is terminating".
                // Then release the materialize-once gate: this catch-and-return path otherwise
                // leaves the gate latched "started" with NO stream materialized and NO restart
                // scheduled -- a permanent wedge if the association outlives this race (producers
                // keep enqueueing, nothing ever drains). Harmless when the system really is dying;
                // curative when it is not.
                laneKillSwitch.Shutdown();
                association.ResetOutboundGate();
                _log.Debug("Artery {0} outbound lanes stream to [{1}] not materialized: materializer is shutting down.", ArteryStreamId.Ordinary, remoteAddress);
                return;
            }
            catch (InvalidOperationException) when (IsActorSystemTerminating())
            {
                // Same second shutdown race MaterializeOutboundStream's matching catch documents --
                // see its remarks for the full explanation of what this guards now that the
                // materializer's StreamSupervisor is a /system actor (CreateSystemMaterializer).
                // Narrowed by actual termination state (see IsActorSystemTerminating): a spurious
                // InvalidOperationException from a LIVE system propagates instead -- up through
                // MaterializeOnceGate.EnsureStarted, which resets the gate and rethrows, so the
                // failure is observable AND the next send can retry. Kill switch tripped before the
                // gate release -- same structural no-double-consumer teardown as the catch above --
                // and the gate released for the same anti-wedge rationale.
                laneKillSwitch.Shutdown();
                association.ResetOutboundGate();
                _log.Debug("Artery {0} outbound lanes stream to [{1}] not materialized: actor system is terminating.", ArteryStreamId.Ordinary, remoteAddress);
                return;
            }

            // Whichever piece (any lane, or the merge/socket tail) settles FIRST trips the shared
            // switch, tearing every OTHER piece down too -- see this method's "one restartable unit"
            // remarks. Idempotent (SharedKillSwitch.Shutdown()/Abort() are both first-caller-wins).
            var allPieces = new Task[lanes + 1];
            Array.Copy(laneTerminations, allPieces, lanes);
            allPieces[lanes] = mergeTailTermination;

            foreach (var piece in allPieces)
            {
                piece.ContinueWith(t =>
                {
                    if (t.IsFaulted)
                        laneKillSwitch.Abort(t.Exception!.GetBaseException());
                    else
                        laneKillSwitch.Shutdown();
                }, TaskContinuationOptions.ExecuteSynchronously);
            }

            // The SINGLE overall termination signal for this assembly: fires ScheduleOutboundRestart
            // exactly once, only after EVERY lane and the merge/socket tail have all themselves
            // settled (a direct consequence of the trip-on-first-settle wiring above cascading the
            // shutdown/abort through every OTHER piece's kill-switch-woven flow). It doubles as
            // this assembly's "finished writing" signal for the shutdown flush -- see Shutdown's
            // flush remarks and Association.SetOutboundStreamCompletion.
            var assemblySettled = Task.WhenAll(allPieces);
            association.SetOutboundStreamCompletion(ArteryStreamId.Ordinary, assemblySettled);

            assemblySettled.ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    // Same per-outage log cadence as MaterializeOutboundStream's fault continuation
                    // -- see the remarks there. Each OUTER assembly restart counts as one attempt
                    // (the inner RestartFlow's own socket retries are not individually counted).
                    var attempt = association.RegisterOutboundRestartFault(ArteryStreamId.Ordinary);
                    if (attempt == 1)
                        _log.Warning(
                            t.Exception?.GetBaseException(),
                            "Artery {0} outbound lanes stream to [{1}] failed; this association's ordinary outbound " +
                            "assembly ({2} lanes) has ended -- pending traffic retries after outbound-restart-backoff; " +
                            "an idle stream waits for the next send. Further attempts are logged at DEBUG, with a WARNING " +
                            "every {3} attempts while the outage persists.",
                            ArteryStreamId.Ordinary, remoteAddress, lanes, ReconnectWarningAttemptInterval);
                    else if (ShouldWarnReconnectAttempt(attempt))
                        _log.Warning(
                            t.Exception?.GetBaseException(),
                            "Still unable to reconnect Artery {0} outbound lanes stream to [{1}] ({2} lanes): attempt " +
                            "{3} over {4}; reconnect attempts continue while traffic remains pending.",
                            ArteryStreamId.Ordinary, remoteAddress, lanes, attempt,
                            association.OutboundOutageDuration(ArteryStreamId.Ordinary));
                    else
                        _log.Debug(
                            t.Exception?.GetBaseException(),
                            "Artery {0} outbound lanes stream to [{1}] failed ({2} lanes, reconnect attempt {3}); " +
                            "pending traffic retries after outbound-restart-backoff; idle streams wait for demand.",
                            ArteryStreamId.Ordinary, remoteAddress, lanes, attempt);
                }
                else
                    _log.Debug(
                        "Artery {0} outbound lanes stream to [{1}] completed ({2} lanes); reconnect will be " +
                        "attempted per outbound-restart-backoff unless shut down or quarantined.",
                        ArteryStreamId.Ordinary, remoteAddress, lanes);

                ScheduleOutboundRestart(remoteAddress, association, ArteryStreamId.Ordinary);
            }, TaskContinuationOptions.ExecuteSynchronously);
        }

        /// <summary>
        /// Materializes ONE outbound stream chain -- shared shape for BOTH the ordinary and
        /// control streams (design.md task group 6, task 6.1: "factor the shared shape into a
        /// helper rather than duplicating (both differ only in stream id + channel + handshake
        /// presence)"):
        /// <c>ChannelSource.FromReader(reader) -&gt; [control only: ArteryHeartbeatStage] -&gt;
        /// OutboundHandshakeStage -&gt; encode -&gt; prepend [streamId] preamble -&gt;
        /// Tcp().OutgoingConnection</c>.
        ///
        /// <para>
        /// Every stream -- control AND ordinary -- gets an <see cref="OutboundHandshakeStage"/>
        /// instance (task 6.3: "every stream handshakes"); only <paramref name="streamId"/> ==
        /// <see cref="ArteryStreamId.Control"/>'s instance is told <c>isControlStream: true</c>,
        /// which is what makes IT (and only it) inject its <see cref="HandshakeReq"/> inline onto
        /// its own <see cref="OutboundHandshakeStage.Out"/> -- the ordinary stream's instance
        /// instead routes its Req through <see cref="IOutboundContext.SendControl"/>, i.e. back
        /// through <see cref="EnqueueControl"/>.
        /// </para>
        /// <para>
        /// <b>Reconnect (design.md group 9, "Association outbound-stream lifecycle: reconnect").</b>
        /// The channel <paramref name="association"/> exposes (<see cref="Association.OutboundReader"/>/
        /// <see cref="Association.ControlReader"/>) is Association-owned and outlives any single
        /// materialization -- so when THIS materialization's completion Task settles (for ANY
        /// reason: connection refused/reset, <see cref="HandshakeTimeoutException"/>, write
        /// failure, or even a graceful peer-side close), <see cref="ScheduleOutboundRestart"/>
        /// resets that stream's materialize-once gate after <c>outbound-restart-backoff</c> and
        /// calls this method again only while queued or reliable work still needs delivery -- <see cref="ChannelSource.FromReader{T}"/>
        /// re-attaches a NEW consumer to the SAME channel, so any envelope enqueued but not yet
        /// dequeued by the old (now-dead) consumer is still there waiting (the "queue survives,
        /// consumer restarts" invariant this design has relied on since G2). Guarded against
        /// restarting after this system's own transport <see cref="Shutdown"/> and, for the
        /// ORDINARY stream only, against restarting while the CURRENT peer uid is quarantined --
        /// see <see cref="Association.ShouldRestartOutbound"/>/<see cref="Association.ShouldRestartControl"/>.
        /// </para>
        /// <para>
        /// <paramref name="isRestart"/> (design.md group 9) is <see langword="true"/> when THIS
        /// materialization is (or could be) a reconnect -- it forces <see cref="OutboundHandshakeStage"/>
        /// to always send a fresh <see cref="HandshakeReq"/> rather than trusting stale "already
        /// associated" state left over from a possibly-since-restarted peer -- see
        /// <see cref="OutboundHandshakeStage.ForceReqOnStart"/>'s remarks for why this is required
        /// for correctness (not merely defensive). Every caller derives this from
        /// <see cref="Association.HasOutboundEverRestarted"/>/<see cref="Association.HasControlEverRestarted"/>
        /// AT THE MOMENT its <c>EnsureOutboundMaterialized</c>/<c>EnsureControlOutboundMaterialized</c>
        /// callback actually runs (never a hardcoded literal) -- <see cref="ScheduleOutboundRestart"/>'s
        /// scheduled callback is not the ONLY caller that can win the race to materialize after a
        /// reset; an ordinary producer's on-demand enqueue call can too, and both must agree.
        /// </para>
        /// </summary>
        private void MaterializeOutboundStream(Address remoteAddress, Association association, ArteryStreamId streamId, bool isRestart = false)
        {
            // Transport is tearing down: do not materialize a new stream. A late system message (e.g.
            // RemoteWatcher's final Unwatch during CoordinatedShutdown) can otherwise reach here after
            // teardown has begun. Mirrors Pekko's `if (transport.isShutdown) throw ShuttingDown` guard
            // before run() (Association.scala) -- but we RETURN quietly rather than throw, since our
            // caller (RemoteActorRef.SendSystemMessage) logs a thrown exception as a noisy ERROR. We
            // ALSO check the materializer itself via IsTransportTerminating(): CreateSystemMaterializer
            // hosts the StreamSupervisor as a /system actor precisely so it does NOT get reclaimed by
            // the ordinary /user teardown, which means _materializer.IsShutdown no longer flips early
            // the way it used to -- IsTransportTerminating() covers what remains (the supervisor's
            // own cell, Aborting, WhenTerminated). Deliberately NOT IsActorSystemTerminating(): that
            // also trips on CoordinatedShutdown.ShutdownReason, which is set at the very first phase
            // of a graceful leave -- long before this transport, or /user, actually starts tearing
            // down -- and this method is exactly what a leave needs for a fresh association, a
            // reconnect after backoff, or a handshake reply while cluster-sharding-shutdown-region/
            // cluster-leave/cluster-exiting are still running. Refusing then would make graceful
            // leave undeliverable; see IsTransportTerminating's remarks. The message stays in the
            // association-owned channel undelivered -- correct, the transport is going away. The
            // residual race (materializer reclaimed between this check and Run() below) is caught
            // around Run().
            if (IsTransportTerminating())
            {
                // Same anti-wedge concern as MaterializeOrdinaryOutboundWithLanes' matching guard:
                // this callback runs inside MaterializeOnceGate.EnsureStarted, which already
                // latched the gate to "started" before invoking it and only resets on throw. A
                // quiet return here would leave it latched with no stream and no restart scheduled.
                ResetGateFor(association, streamId);
                _log.Debug("Artery {0} outbound stream to [{1}] not materialized: transport is terminating.", streamId, remoteAddress);
                return;
            }

            var isControlStream = streamId == ArteryStreamId.Control;
            var isLargeStream = streamId == ArteryStreamId.Large;
            var reader = streamId switch
            {
                ArteryStreamId.Control => association.ControlReader,
                ArteryStreamId.Large => association.LargeReader,
                _ => association.OutboundReader
            };

            var carrySlot = streamId switch
            {
                ArteryStreamId.Control => association.ControlCarrySlot,
                ArteryStreamId.Large => association.LargeCarrySlot,
                _ => 0
            };
            var carryGeneration = association.BeginCarryGeneration(carrySlot);

            var outboundContext = new AssociationRegistryOutboundContext(
                _registry,
                _localUniqueAddress,
                remoteAddress,
                sendControl: message => EnqueueControl(remoteAddress, message),
                subscribeControl: SubscribeControl,
                unsubscribeControl: UnsubscribeControl,
                quarantine: (address, uid) => Quarantine(address, uid),
                returnUndelivered: envelope => ReturnUndeliveredOutboundElement(remoteAddress, association, streamId, envelope, carryGeneration));

            var handshakeStage = new OutboundHandshakeStage(
                outboundContext, _settings.HandshakeRetryInterval, _settings.HandshakeTimeout,
                _settings.InjectHandshakeInterval, isControlStream: isControlStream, forceReqOnStart: isRestart,
                timeProvider: System.Scheduler);

            var host = remoteAddress.Host
                ?? throw new RemoteTransportException($"Cannot open an Artery {streamId} outbound connection to [{remoteAddress}]: missing host.");
            var port = remoteAddress.Port
                ?? throw new RemoteTransportException($"Cannot open an Artery {streamId} outbound connection to [{remoteAddress}]: missing port.");

            // The (string host, int port) OutgoingConnection convenience overload does not accept
            // socket options, so build the EndPoint ourselves (mirrors Streams.Dsl.Tcp's own
            // internal CreateEndpoint, which isn't visible from this assembly) to reach the
            // overload that does -- see BuildArterySocketOptions/_arterySocketOptions.
            var remoteEndpoint = IPAddress.TryParse(host, out var parsedHost)
                ? (EndPoint)new IPEndPoint(parsedHost, port)
                : new DnsEndPoint(host, port);

            // Large-message stream (task 10.2) rents from its OWN dedicated, large-sized pool --
            // see _largeEncodeBufferPool's remarks.
            // The ordinary stream may hand several frames downstream per element (see
            // ArteryBatchEncodeStage); control and large streams encode one frame per element.
            var encodeStage = streamId == ArteryStreamId.Ordinary
                ? (IGraph<FlowShape<IOutboundEnvelope, ReadOnlySequence<byte>>, NotUsed>)new ArteryBatchEncodeStage(
                    () => System.Serialization, _localUniqueAddress.Uid, OrdinaryEncodeBatchMaxFrames,
                    LaneWriteBatchMaxBytes, _encodeBufferPool,
                    held => CarryOverHeldEnvelopes(remoteAddress, association, 0, carryGeneration, held), DefaultAddress,
                    _settings.MaximumFrameSize)
                : new ArteryEncodeStage(
                    () => System.Serialization, _localUniqueAddress.Uid, DefaultAddress,
                    isLargeStream ? _settings.MaximumLargeFrameSize : _settings.MaximumFrameSize,
                    isLargeStream ? _largeEncodeBufferPool : _encodeBufferPool);

            var source = CarryOverSource(association, carrySlot, reader);

            // advanced.test-mode failure injection, ORDINARY/LARGE placement: the
            // OutboundTestStage sits UPSTREAM of the handshake stage (Pekko Association.scala's
            // runOutboundOrdinaryMessagesStream / runOutboundLargeMessagesStream placement), so
            // the handshake stage's own injected HandshakeReqs enter DOWNSTREAM of the test stage
            // and are never dropped here. The CONTROL stream's test stage goes immediately before
            // the encoder instead -- see below. Gated on STAGE INSERTION at materialization:
            // test-mode off (_testState null, the default) composes the identical chain.
            var maybeTested = _testState is { } outboundTestState && !isControlStream
                ? source.Via(Flow.FromGraph(new OutboundTestStage(outboundContext, outboundTestState)))
                : source;

            // Heartbeat stage is UPSTREAM of the handshake stage (control stream only) so a
            // self-generated heartbeat is subject to the exact same "hold until handshake
            // completes" gating as any other control-stream element -- see ArteryHeartbeatStage's
            // type-level remarks for why the ordering matters.
            var withHeartbeat = isControlStream
                ? maybeTested.Via(Flow.FromGraph(new ArteryHeartbeatStage(_settings.ControlHeartbeatInterval)))
                : maybeTested;

            // SystemMessageDeliveryStage (design.md gate G3) is CONTROL-STREAM ONLY (invariant 5:
            // system messages are never hashed onto ordinary lanes) and sits UPSTREAM of the
            // handshake stage -- so a freshly-wrapped SystemMessageEnvelope is gated by handshake
            // completion exactly like every other control-stream element (held behind
            // OutboundHandshakeStage's pendingMessage until the association completes, never
            // dropped) -- see that stage's own type-level placement remarks. The Association-owned
            // SystemMessageDeliveryState (design.md group 9 invariant 3) is passed in so a
            // restarted materialization attaches to the SAME unacked buffer/seqNo, instead of
            // starting from empty -- see that state type's remarks.
            var withSystemMessageDelivery = isControlStream
                ? withHeartbeat.Via(Flow.FromGraph(new SystemMessageDeliveryStage(
                    outboundContext, association.SystemMessageDeliveryState, _settings.SystemMessageBufferSize,
                    _settings.SystemMessageResendInterval, _settings.GiveUpSystemMessageAfter)))
                : withHeartbeat;

            var beforeEncode = withSystemMessageDelivery
                .Via(Flow.FromGraph(handshakeStage));

            // advanced.test-mode failure injection, CONTROL placement: immediately before the
            // encoder, DOWNSTREAM of SystemMessageDeliveryStage -- Pekko ArteryTransport's
            // outboundControl ("note that System messages must not be dropped before the
            // SystemMessageDelivery stage"): a blackholed system message is already recorded in
            // the delivery stage's resend buffer, so it is re-delivered once PassThrough heals
            // the link. Same materialization gating as the ordinary/large insertion above.
            if (isControlStream && _testState is { } controlTestState)
                beforeEncode = beforeEncode.Via(Flow.FromGraph(new OutboundTestStage(outboundContext, controlTestState)));

            // Recheck after handshake: it may hold a notice for a replaced UID or reliable
            // replay emitted before local quarantine. Neither belongs on this peer's wire.
            if (isControlStream)
                beforeEncode = beforeEncode.Where(association.ShouldSendControl);

            var frames = beforeEncode.Via(Flow.FromGraph(encodeStage));

            // TERMINATION SIGNAL (design.md group 9 -- empirically corrected from the design's
            // first-draft "RunWith result / Sink.Ignore task" wording; see the type-level
            // "Reconnect" remarks and the group 9 report for the full story). Artery's outbound
            // connections are ONE-WAY BY DESIGN (see the type-level "Connection cardinality"
            // remarks): the PEER's accepted (inbound) counterpart always writes `Source.Empty`
            // (see `HandleIncomingConnection`), which completes the INSTANT it materializes. That
            // makes THIS connection's READ side hit EOF almost immediately after every single
            // connect -- healthy or not -- so `Sink.Ignore`'s own materialized Task (which only
            // tracks that READ side) resolves near-instantly on EVERY materialization, including
            // perfectly healthy ones, which would busy-loop-restart a fine connection forever.
            // `WatchTermination` placed on the WRITE side (the `frames` source, upstream of
            // `OutgoingConnection`) instead reports the thing group 9 actually needs: it resolves
            // ONLY when the association's own channel completes (this system's `Shutdown` calling
            // `CompleteOutbound`/`CompleteControlOutbound` -- a deliberate, non-restart-worthy
            // completion) or when the WRITE direction genuinely fails/gets cancelled downstream
            // (a real connection failure) -- never merely because the read side (which nothing
            // ever writes to) reached EOF.
            // Woven through the transport-wide kill switch (same instance as the inbound streams) so
            // Shutdown() tears every outbound stream down at once -- see _killSwitch. Placed at the
            // head of the write side so an abort/shutdown propagates down through encode ->
            // OutgoingConnection and closes the socket.
            var preambleAndFrames = Source.Single(BuildPreamble(streamId)).Concat(frames)
                .Via(_killSwitch.Flow<ReadOnlySequence<byte>>());

            // The ORDINARY stream is fitted with a KillSwitch that is published to the Association so
            // the CONTROL stream -- which detects peer death RELIABLY via its periodic heartbeat,
            // unlike the keep-alive-less ordinary stream -- can drive it down when control's own
            // connection fails, instead of leaving an idle ordinary stream stranded on a dead socket
            // (design.md group 9's canonical reconnect fix; see Association._outboundKillSwitch). The
            // control stream itself needs no such switch -- it IS the reliable detector. Control also
            // captures its OutgoingConnection materialized task: when that connection is ESTABLISHED
            // it arms the once-per-death ordinary trip (MarkControlHealthy); a connection-refused
            // reconnect attempt faults that task instead, so the edge-detector stays disarmed and the
            // ordinary stream is not churned during a still-dead-peer reconnect loop.
            // null! satisfies definite-assignment: the catch below always returns, so terminationWatch
            // is only read past this block when the try assigned it.
            Task terminationWatch = null!;
            try
            {
                if (isControlStream)
                {
                    if (_onOutboundControlStarted is { } onControlStarted)
                    {
                        var connectionSwitch = KillSwitches.Shared($"arteryOutboundControlTestSwitch-{remoteAddress}");
                        preambleAndFrames = preambleAndFrames.Via(connectionSwitch.Flow<ReadOnlySequence<byte>>());
                        onControlStarted(remoteAddress, () => connectionSwitch.Abort(new IOException("Artery control connection aborted by test hook.")));
                    }

                    // halfClose: false on every outbound connection: upstream completion then
                    // sends Tcp.Close, which drains and closes, instead of ConfirmedClose (#8629).
                    Task connectionTask;
                    ((terminationWatch, connectionTask), _) = preambleAndFrames
                        .WatchTermination(Keep.Right)
                        .ViaMaterialized(CreateOutgoingConnection(remoteEndpoint), Keep.Both)
                        .ToMaterialized(Sink.Ignore<ReadOnlySequence<byte>>(), Keep.Both)
                        .Run(_materializer!);

                    connectionTask.ContinueWith(ct =>
                    {
                        if (ct.IsCompletedSuccessfully)
                        {
                            association.MarkControlHealthy();
                            ReportOutboundConnectionEstablished(association, streamId, remoteAddress);
                        }
                    }, TaskContinuationOptions.ExecuteSynchronously);
                }
                else
                {
                    // Ordinary AND large-message (task 10.2) streams share this branch -- neither
                    // has its own heartbeat, so both rely on the CONTROL stream's death detection
                    // to trip their kill switch (see the ordinary-vs-large kill switch dispatch
                    // just below, and the termination continuation's trip-both call).
                    //
                    // INNER CONNECTION RESTART (same fix, same rationale, and the same backoff
                    // parameters as MaterializeOrdinaryOutboundWithLanes' connectionWithRestart):
                    // the TCP connection ALONE is wrapped in RestartFlow.OnFailuresWithBackoff so a
                    // transient connect/write fault (connection refused at a fresh materialization,
                    // a port-rebind race, a reset mid-burst) retries the SOCKET -- with backoff, up
                    // to OrdinaryConnectionMaxInnerRestarts times -- WITHOUT tearing down the
                    // handshake/encode stages upstream. Before this wrapper, a single connect fault
                    // tripped this stream's kill switch and discarded whatever the upstream stages
                    // already had in flight. Only after the inner retries are exhausted does the
                    // failure propagate and settle this stream, handing control to the OUTER tier
                    // (ScheduleOutboundRestart) exactly as before.
                    //
                    // The [streamId] preamble is prepended INSIDE the restart factory --
                    // load-bearing, same as the lanes path: every reconnect materializes a fresh
                    // flow from this factory, so every new socket re-sends the connection header
                    // first.
                    var restartSettings = RestartSettings.Create(
                            minBackoff: _settings.OutboundRestartBackoff,
                            maxBackoff: TimeSpan.FromTicks(_settings.OutboundRestartBackoff.Ticks * 5),
                            randomFactor: 0.1)
                        .WithMaxRestarts(OrdinaryConnectionMaxInnerRestarts, _settings.OutboundRestartBackoff);

                    var connectionWithRestart = RestartFlow.OnFailuresWithBackoff(
                        () => Flow.Create<ReadOnlySequence<byte>>()
                            .Prepend(Source.Single(BuildPreamble(streamId)))
                            .ViaMaterialized(CreateOutgoingConnection(remoteEndpoint), Keep.Right)
                            .MapMaterializedValue(connectionTask =>
                            {
                                // Runs at EVERY (re-)materialization of the socket flow -- including
                                // the inner RestartFlow retries -- so a successful establish anywhere
                                // in the retry tiers ends the reconnect-log outage cadence for this
                                // stream, the same per-stream RECOVERY signal captured before this
                                // wrapper existed. See ReportOutboundConnectionEstablished.
                                connectionTask.ContinueWith(ct =>
                                {
                                    if (ct.IsCompletedSuccessfully)
                                        ReportOutboundConnectionEstablished(association, streamId, remoteAddress);
                                }, TaskContinuationOptions.ExecuteSynchronously);
                                return NotUsed.Instance;
                            }),
                        restartSettings);

                    UniqueKillSwitch killSwitch;
                    ((killSwitch, terminationWatch), _) = frames
                        .Via(_killSwitch.Flow<ReadOnlySequence<byte>>())
                        .ViaMaterialized(KillSwitches.Single<ReadOnlySequence<byte>>(), Keep.Right)
                        .WatchTermination(Keep.Both)
                        .Via(connectionWithRestart)
                        .ToMaterialized(Sink.Ignore<ReadOnlySequence<byte>>(), Keep.Both)
                        .Run(_materializer!);

                    if (isLargeStream)
                        association.SetLargeOutboundKillSwitch(killSwitch);
                    else
                        association.SetOutboundKillSwitch(killSwitch);
                }
            }
            catch (Akka.Pattern.IllegalStateException) when (IsTransportTerminating())
            {
                // Lost the race with teardown: the ActorSystem reclaimed the materializer (its
                // StreamSupervisor stopped) between the guard at the top of this method and Run() here,
                // so Materialize() threw. The transport is going away -- drop quietly. Gated on
                // IsTransportTerminating() so a genuine IllegalStateException from a live, non-terminating
                // transport still propagates. The stream's materialize-once gate is released first
                // -- this catch-and-return path otherwise leaves it latched "started" with NO stream
                // materialized and NO restart scheduled (a permanent wedge if the association
                // outlives the race: producers keep enqueueing, nothing ever drains).
                ResetGateFor(association, streamId);
                _log.Debug("Artery {0} outbound stream to [{1}] not materialized: materializer is shutting down.", streamId, remoteAddress);
                return;
            }
            catch (InvalidOperationException) when (IsActorSystemTerminating())
            {
                // A SECOND, DIFFERENT shutdown race (this transport's own flags don't cover it --
                // read on). CreateSystemMaterializer hosts the StreamSupervisor as a /system actor
                // (via System.SystemActorOf), so it does NOT start terminating at /user teardown the
                // way ActorMaterializer.Create(system)'s top-level /user actor used to -- it survives
                // until ArteryRemoting.Shutdown() runs (gated behind /system's RemotingTerminator
                // phase) and is reaped there (materializer?.Shutdown()) and again, structurally, when
                // the /system guardian itself stops. This catch still exists for the residual race
                // AROUND that teardown: the supervisor's cell can start terminating (ActorCell then
                // throws InvalidOperationException for any new graph-interpreter child Run() tries to
                // create) a moment before _isShutdown/_materializer.IsShutdown are set -- so the
                // filter consults actual termination state (the supervisor's own cell,
                // CoordinatedShutdown, WhenTerminated) instead of swallowing the whole exception
                // TYPE (see IsActorSystemTerminating): a spurious InvalidOperationException from a LIVE system
                // propagates up through MaterializeOnceGate.EnsureStarted (which resets the gate and
                // rethrows) instead of being silently eaten with the gate latched. Dropping the
                // message/ack this materialization would have carried is safe: the peer's
                // SystemMessageDeliveryStage resend/give-up protocol handles a missing ack. Gate
                // released here too, same anti-wedge rationale as the catch above.
                ResetGateFor(association, streamId);
                _log.Debug("Artery {0} outbound stream to [{1}] not materialized: actor system is terminating.", streamId, remoteAddress);
                return;
            }

            // Publish the write-side watch as this stream's "finished writing" signal, so a
            // graceful Shutdown() can wait on it while flushing -- see Shutdown's flush remarks
            // and Association.SetOutboundStreamCompletion.
            association.SetOutboundStreamCompletion(streamId, terminationWatch);

            terminationWatch.ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    // PER-OUTAGE LOG CADENCE (see Association.RegisterOutboundRestartFault): against
                    // an unreachable peer this continuation fires once per outbound-restart-backoff
                    // (~1/s at the default) per stream, so an unconditional Warning drowns test
                    // event filters and real warnings. The FIRST fault of an outage warns, every
                    // ReconnectWarningAttemptInterval-th attempt warns again with the attempt count
                    // and outage duration (persistent-failure visibility), and every other attempt
                    // logs at DEBUG. A successful reconnect resets the cadence and reports at INFO
                    // -- see ReportOutboundConnectionEstablished.
                    var attempt = association.RegisterOutboundRestartFault(streamId);
                    if (attempt == 1)
                        _log.Warning(
                            t.Exception?.GetBaseException(),
                            "Artery {0} outbound connection to [{1}] failed; this association's {0} outbound stream " +
                            "has ended -- pending traffic retries after outbound-restart-backoff; an idle stream " +
                            "waits for the next send. Further attempts are logged at DEBUG, with a WARNING " +
                            "every {2} attempts while the outage persists.",
                            streamId, remoteAddress, ReconnectWarningAttemptInterval);
                    else if (ShouldWarnReconnectAttempt(attempt))
                        _log.Warning(
                            t.Exception?.GetBaseException(),
                            "Still unable to reconnect Artery {0} outbound connection to [{1}]: attempt {2} over {3}; " +
                            "reconnect attempts continue while traffic or reliable delivery remains pending.",
                            streamId, remoteAddress, attempt, association.OutboundOutageDuration(streamId));
                    else
                        _log.Debug(
                            t.Exception?.GetBaseException(),
                            "Artery {0} outbound connection to [{1}] failed (reconnect attempt {2}); pending work " +
                            "retries after outbound-restart-backoff; an idle stream waits for demand.",
                            streamId, remoteAddress, attempt);
                }
                else
                    _log.Debug(
                        "Artery {0} outbound connection to [{1}] completed; pending work retries after " +
                        "outbound-restart-backoff; an idle stream waits for demand.", streamId, remoteAddress);

                // GROUP 9 canonical reconnect fix: when the CONTROL stream's connection genuinely
                // FAILS after having been ESTABLISHED (t.IsFaulted AND TryConsumeControlHealthy --
                // edge-triggered, once per death; a graceful shutdown-completion never faults, and a
                // connection-refused reconnect attempt against a still-dead peer never armed the
                // detector), drive the ORDINARY stream (and, task 10.2, the LARGE-MESSAGE stream --
                // it has no heartbeat of its own either) down ONCE so they reconnect alongside
                // control rather than lingering on a dead socket after a single write failed to
                // surface the death. Firing only on the edge avoids churning a healthy consumer
                // mid-handshake against the revived peer. Idempotent + null-safe when a stream is
                // not currently materialized. See Association._outboundKillSwitch/_largeOutboundKillSwitch.
                if (isControlStream && t.IsFaulted && association.TryConsumeControlHealthy())
                {
                    association.TripOutboundKillSwitch();
                    association.TripLargeOutboundKillSwitch();
                }

                ScheduleOutboundRestart(remoteAddress, association, streamId);
            }, TaskContinuationOptions.ExecuteSynchronously);
        }

        /// <summary>
        /// Design.md group 9, "Association outbound-stream lifecycle: reconnect": called every
        /// time <paramref name="streamId"/>'s outbound stream for <paramref name="association"/>
        /// terminates (see <see cref="MaterializeOutboundStream"/>'s completion continuation).
        /// Resets that stream's materialize-once gate and schedules exactly one re-materialization
        /// call after <c>outbound-restart-backoff</c>, via <see cref="Actor.IActionScheduler.ScheduleOnce(TimeSpan, Action)"/>
        /// (the system scheduler -- never a raw <c>Thread</c>/<c>Task.Delay</c> loop). Retry while
        /// accepted traffic or unacknowledged system messages still need delivery. Otherwise leave
        /// the gate open for the next producer instead of polling a departed peer forever (#8857).
        /// Producers enqueue before checking the gate, so a send racing this idle decision cannot
        /// strand an accepted message. No queue is closed and reliable delivery state is retained.
        ///
        /// <para>
        /// Both the pre-schedule AND the post-backoff checks re-consult
        /// <see cref="Association.ShouldRestartOutbound"/>/<see cref="Association.ShouldRestartControl"/>
        /// -- this system's own <see cref="Shutdown"/> or (ordinary stream only) a quarantine of the
        /// current peer uid may happen at any point during the backoff window, and must still take
        /// effect even though the gate was already reset.
        /// </para>
        /// </summary>
        private void ScheduleOutboundRestart(Address remoteAddress, Association association, ArteryStreamId streamId)
        {
            if (streamId == ArteryStreamId.Control)
            {
                if (!association.ShouldRestartControl())
                    return;

                System.Scheduler.Advanced.ScheduleOnce(_settings.OutboundRestartBackoff, () =>
                {
                    if (!association.ShouldRestartControl())
                        return;

                    // Open the gate HERE, not before the backoff. EnqueueControl materializes on
                    // demand through this same gate (IsControlOutboundMaterialized), so resetting
                    // it early let any control enqueue that landed during the backoff window
                    // re-materialize immediately and bypass outbound-restart-backoff entirely.
                    // Measured effect of the early reset: 5.15 control reconnects/second against a
                    // configured 1/second (build 131174, attempts 10 -> 230 in 42.7s).
                    var hasUnacknowledgedMessages = association.PrepareControlRestart();
                    association.ResetControlGate();
                    if (hasUnacknowledgedMessages || association.ControlQueueCount > 0 || association.HasCarryOver(association.ControlCarrySlot))
                        association.EnsureControlOutboundMaterialized(a => MaterializeControlOutbound(remoteAddress, a, isRestart: a.HasControlEverRestarted));
                });

                return;
            }

            if (streamId == ArteryStreamId.Large)
            {
                if (!association.ShouldRestartLargeOutbound())
                {
                    // Same gate release as the ordinary branch below. See its remarks.
                    if (!association.IsLargeShutDown)
                        association.ResetLargeGate();
                    return;
                }

                System.Scheduler.Advanced.ScheduleOnce(_settings.OutboundRestartBackoff, () =>
                {
                    if (!association.ShouldRestartLargeOutbound())
                    {
                        // Same anti-wedge release as the pre-schedule check above. Quarantine is
                        // not permanent, and it (not a shutdown) can be exactly what refused this
                        // restart when the callback fires -- the peer's uid may have been
                        // quarantined at any point during the backoff window that just elapsed.
                        // Returning here with the gate still latched would wedge this stream
                        // forever: nothing else ever runs to release it, so every later large
                        // send -- including one to a new incarnation of the peer, once its
                        // handshake ends the quarantine -- would enqueue into a channel nothing
                        // drains. See the ordinary branch's longer remarks below.
                        if (!association.IsLargeShutDown)
                            association.ResetLargeGate();
                        return;
                    }

                    // Same move as the control branch above: open the gate only once the backoff
                    // has actually elapsed, so an on-demand large-message enqueue during the
                    // backoff window cannot re-materialize early and bypass outbound-restart-backoff.
                    association.ResetLargeGate();
                    if (association.LargeQueueCount > 0 || association.HasCarryOver(association.LargeCarrySlot))
                        association.EnsureLargeOutboundMaterialized(a => MaterializeLargeOutbound(remoteAddress, a, isRestart: a.HasLargeEverRestarted));
                });

                return;
            }

            if (!association.ShouldRestartOutbound())
            {
                // The quarantine, and not a shutdown, refused the restart from the timer. Release
                // the materialize-once gate.
                //
                // The gate must not stay latched with no stream behind it. In that condition the
                // on-demand path in EnqueueOutbound also cannot materialize a stream, because it
                // tests the same gate. Ordinary sends to this peer then stop permanently. Two sends
                // must still get through:
                //   - An ActorSelectionMessage, which Send() lets through a quarantine on purpose.
                //   - Any send to a new incarnation of the peer. A completed handshake replaces the
                //     uid, which ends the quarantine.
                // Neither can dial the peer while the gate is latched.
                //
                // The release does not start a reconnect. This method schedules nothing here, so
                // the transport still does not spend a connection on a quarantined peer. A real
                // send materializes the stream on demand, does a new handshake, and finds the peer
                // if it restarted.
                //
                // A permanent shutdown keeps the gate latched, because that stream must stay dead.
                if (!association.IsOutboundShutDown)
                    association.ResetOutboundGate();
                return;
            }

            System.Scheduler.Advanced.ScheduleOnce(_settings.OutboundRestartBackoff, () =>
            {
                if (!association.ShouldRestartOutbound())
                {
                    // Same anti-wedge release as the pre-schedule check above, and for the same
                    // reason: the callback runs after the backoff has ALREADY elapsed, and a
                    // quarantine of the peer's current uid can land at any point during that
                    // window. ShouldRestartOutbound() being false here is therefore not
                    // necessarily a permanent shutdown -- it may be exactly the transient
                    // quarantine case the pre-schedule remarks above describe. Returning with the
                    // gate still latched and no stream behind it, and nothing left to ever reset
                    // it, would permanently wedge ordinary sends to this peer -- including the two
                    // sends that must still get through a quarantine: an ActorSelectionMessage,
                    // and any send to a new incarnation of the peer once its handshake ends the
                    // quarantine. A permanent shutdown still keeps the gate latched, same as above.
                    if (!association.IsOutboundShutDown)
                        association.ResetOutboundGate();
                    return;
                }

                // Same move as the control branch above: open the gate only once the backoff has
                // actually elapsed, so an on-demand ordinary-message enqueue during the backoff
                // window cannot re-materialize early and bypass outbound-restart-backoff.
                association.ResetOutboundGate();
                if (association.HasQueuedOutbound)
                    association.EnsureOutboundMaterialized(a => MaterializeOutbound(remoteAddress, a, isRestart: a.HasOutboundEverRestarted));
            });
        }

        /// <summary>
        /// Reconnect-fault log cadence: the FIRST faulted restart attempt of an outage logs at
        /// WARNING, every multiple of this many attempts logs another WARNING (with the attempt
        /// count and outage duration, so a persistent failure stays visible), and every other
        /// attempt logs at DEBUG. Deliberately a constant, not a new HOCON key -- same reasoning
        /// as <see cref="OrdinaryConnectionMaxInnerRestarts"/>.
        /// </summary>
        private const int ReconnectWarningAttemptInterval = 10;

        /// <summary>
        /// Returns whether a failed reconnect attempt should remain operator-visible at WARNING.
        /// Attempt one announces the outage; every tenth attempt reports that it is still active.
        /// Kept pure so the cadence is covered without timing a live reconnect loop.
        /// </summary>
        internal static bool ShouldWarnReconnectAttempt(int attempt) =>
            attempt == 1 || attempt > 0 && attempt % ReconnectWarningAttemptInterval == 0;

        /// <summary>
        /// RECOVERY signal for the per-outage reconnect-log cadence: called when an outbound
        /// stream's <c>Tcp.OutgoingConnection</c> materialized task completes successfully, i.e.
        /// the TCP connection to the peer was actually ESTABLISHED. Resets that stream's
        /// consecutive-fault counter (<see cref="Association.ResetOutboundRestartFaults"/>) and,
        /// when the establish ends a real outage (nonzero counter), reports it ONCE at INFO.
        ///
        /// <para>
        /// <b>Why the connection task is the reset point.</b> The restart continuation cannot
        /// observe recovery: a HEALTHY materialization does not terminate at all, and the only
        /// non-faulted termination it ever sees is the deliberate channel completion at
        /// <see cref="Shutdown"/> -- so "next graceful completion" would report recovery exactly
        /// never (or, worse, at shutdown). Handshake completion is association-level state shared
        /// across streams (and arrives via the inbound control path), so it cannot be attributed
        /// to a specific stream's reconnect loop. The <c>OutgoingConnection</c> materialized task
        /// is already per-stream and per-materialization, is already consulted for exactly this
        /// establish-vs-refused distinction by the control stream's <see cref="Association.MarkControlHealthy"/>
        /// edge detector, FAULTS on a connection-refused attempt (so a still-dead peer never
        /// resets the cadence), and completes precisely when the reconnect loop stops churning --
        /// the cheapest correct signal available. A post-establish failure (e.g. a handshake
        /// timeout against a live-but-broken peer) faults the stream again and simply starts a
        /// NEW outage with a fresh first-fault WARNING -- exactly the persistent-failure
        /// visibility the cadence exists to preserve.
        /// </para>
        /// </summary>
        private void ReportOutboundConnectionEstablished(Association association, ArteryStreamId streamId, Address remoteAddress)
        {
            var failedAttempts = association.ResetOutboundRestartFaults(streamId);
            if (failedAttempts > 0)
                _log.Info(
                    "Artery {0} outbound connection to [{1}] reconnected after {2} failed attempt(s).",
                    streamId, remoteAddress, failedAttempts);
        }

        /// <summary>
        /// Maximum number of INNER connection restarts (the <see cref="RestartFlow"/> wrapped
        /// around a stream's <c>Tcp.OutgoingConnection</c> -- both the ordinary-lanes assembly's
        /// merged socket in <see cref="MaterializeOrdinaryOutboundWithLanes"/> and the
        /// single-lane ordinary/large socket in <see cref="MaterializeOutboundStream"/> use this
        /// same constant) before the failure is allowed to propagate and settle the whole stream,
        /// handing control to the OUTER restart tier (<see cref="ScheduleOutboundRestart"/>).
        /// Deliberately a constant, not a new HOCON key.
        /// </summary>
        private const int OrdinaryConnectionMaxInnerRestarts = 3;

        /// <summary>Poll interval for <see cref="WaitForStreamsToStopAsync"/>.</summary>
        private static readonly TimeSpan StreamStopPollInterval = TimeSpan.FromMilliseconds(30);
        private static readonly TimeSpan StreamStopAskTimeout = TimeSpan.FromMilliseconds(500);

        /// <summary>
        /// Weight cap for <see cref="LaneWriteBatchStage"/> on the ordinary-lanes merge tail: the most
        /// bytes of already-encoded frames one batched element may carry. Mirrors the TCP
        /// write-coalescing cap it feeds into
        /// (<c>Akka.Streams.Implementation.IO.TcpStages.TcpStreamLogic.WriteBufferCap</c>, 16 KiB):
        /// that is the largest accumulation the connection stage itself builds before it stops
        /// pulling, so batching further upstream past it buys nothing.
        /// </summary>
        private const long LaneWriteBatchMaxBytes = 16 * 1024;

        /// <summary>
        /// Most envelopes an ordinary-stream <see cref="ArteryBatchEncodeStage"/> holds while
        /// downstream is busy, and so the most frames it hands downstream as one element (each such
        /// element is also capped at <see cref="LaneWriteBatchMaxBytes"/>).
        /// </summary>
        private const int OrdinaryEncodeBatchMaxFrames = 32;

        /// <summary>
        /// Aggregate operation used by <see cref="LaneWriteBatchStage"/> on the ordinary-lanes merge tail (see
        /// <see cref="MaterializeOrdinaryOutboundWithLanes"/>): chains every segment of
        /// <paramref name="frame"/> onto the tail of <paramref name="batch"/>'s segment chain --
        /// zero-copy, no memcpy anywhere -- and returns a single <see cref="ReadOnlySequence{T}"/>
        /// spanning both. The ownership transfer follows
        /// <c>Akka.Streams.Implementation.IO.TcpStages.TcpStreamLogic.AppendToWriteBuffer</c>
        /// exactly (<see cref="OwnedSequenceSegment.MoveLink"/>): a whole source segment is linked onto
        /// the batch as is, and a sliced one is wrapped by a new link that takes over its owner, so
        /// every pooled buffer always has exactly one segment responsible for
        /// eventually disposing it. Mutating the batch's tail here is safe: the Batch stage's logic
        /// is single-threaded, and a pushed batch is never aggregated onto again (the next
        /// accumulation starts from a fresh seed).
        ///
        /// <para>
        /// <b>Invariant (throws if violated).</b> Both inputs are always
        /// <see cref="OwnedSequenceSegment"/>-backed. Every element on this path is pushed by
        /// <see cref="ArteryBatchEncodeStage"/> as a chain of one or more owner-carrying
        /// <see cref="OwnedSequenceSegment"/>s holding whole frames, and reaches the batch stage
        /// unchanged: the kill-switch flows, <c>WatchTermination</c>, <c>RecoverWithRetries</c> and
        /// the <c>MergeHub</c> are all pass-through, and the connection preamble is prepended
        /// INSIDE the downstream restart factory, so it never passes through this stage. The batch
        /// side holds by induction: <see cref="LaneWriteBatchStage"/> seeds from the first frame, so an accumulator
        /// is either a raw encode-stage frame or a previous return value of this method. A
        /// violation means a foreign producer got wired into the merge tail -- failing the stage
        /// loudly (settling the assembly, whose restart tier takes over) beats silently copying, or
        /// worse dropping, bytes of unknown provenance.
        /// </para>
        /// </summary>
        /// <param name="batch">The accumulated batch. Its backing chain is extended in place.</param>
        /// <param name="frame">The incoming encoded frame whose segments (and their owners) move onto the batch.</param>
        /// <returns>One sequence over the batch's head through the newly appended tail.</returns>
        internal static ReadOnlySequence<byte> AppendFrameToBatch(ReadOnlySequence<byte> batch, ReadOnlySequence<byte> frame)
        {
            if (batch.Start.GetObject() is not OwnedSequenceSegment head ||
                batch.End.GetObject() is not OwnedSequenceSegment tail)
                throw new InvalidOperationException(
                    "Artery lane frame batching requires OwnedSequenceSegment-backed batches, got " +
                    $"[{batch.Start.GetObject()?.GetType().ToString() ?? "null"}]: every ordinary-lanes " +
                    "element must originate from ArteryBatchEncodeStage.");

            if (frame.Start.GetObject() is not ReadOnlySequenceSegment<byte> startObject)
                throw new InvalidOperationException(
                    "Artery lane frame batching requires segment-backed frames, got a memory-backed " +
                    $"sequence of [{frame.Length}] bytes: every ordinary-lanes element must originate " +
                    "from ArteryBatchEncodeStage.");

            // Same bounded, slice-aware walk as AppendToWriteBuffer: never run past the tail this
            // sequence actually references, and honor the frame's own start/end offsets on the
            // first/last links.
            var endSegment = frame.End.GetObject() as ReadOnlySequenceSegment<byte>;
            var startIndex = frame.Start.GetInteger();
            var endIndex = frame.End.GetInteger();

            var segment = startObject;
            while (segment is not null)
            {
                var memory = segment.Memory;
                var isFirst = ReferenceEquals(segment, startObject);
                var isLast = ReferenceEquals(segment, endSegment);

                if (isFirst)
                    memory = memory.Slice(startIndex);
                if (isLast)
                    memory = memory.Slice(0, isFirst ? endIndex - startIndex : endIndex);

                if (segment is not OwnedSequenceSegment { HasOwner: true })
                    throw new InvalidOperationException(
                        $"Artery lane frame batching found a frame segment ([{segment.GetType()}]) " +
                        "carrying no live pooled-buffer owner: every ordinary-lanes frame segment " +
                        "must carry the ownership ArteryEncodeStage minted for it.");

                // A whole frame segment is linked as is; a sliced one is wrapped and its owner moves.
                tail = OwnedSequenceSegment.MoveLink(tail, segment, memory, isLast);

                if (isLast)
                    break;

                segment = segment.Next;
            }

            return new ReadOnlySequence<byte>(head, batch.Start.GetInteger(), tail, tail.Memory.Length);
        }

        /// <summary>
        /// Whether THIS transport's own streams are going away: the materializer/StreamSupervisor
        /// side of termination, deliberately WITHOUT <see cref="CoordinatedShutdown.ShutdownReason"/>.
        /// Used by the up-front materialize guards (<see cref="MaterializeOrdinaryOutboundWithLanes"/>,
        /// <see cref="MaterializeOutboundStream"/>) precisely BECAUSE it excludes that broader
        /// clause: <c>ShutdownReason</c> is set as the first statement of <c>CoordinatedShutdown.Run</c>
        /// (before phase one), and the whole graceful-leave sequence --
        /// <c>cluster-sharding-shutdown-region</c>, <c>cluster-leave</c>, <c>cluster-exiting</c> --
        /// runs behind it with <c>/user</c> still alive and this transport very much not tearing
        /// down. Refusing to materialize (or reconnect, or answer a handshake) for that whole
        /// window would make graceful leave undeliverable, exactly the failure mode Pekko avoids by
        /// gating only on the transport's own <c>isShutdown</c> flag (<c>Association.scala</c>).
        /// </summary>
        private bool IsTransportTerminating()
        {
            if (_isShutdown)
                return true;

            if (_materializer is { IsShutdown: true })
                return true;

            if (IsStreamSupervisorTerminating())
                return true;

            if (System is ActorSystemImpl { Aborting: true })
                return true;

            // No null-materializer check: _materializer is assigned as Start()'s first statement,
            // so nothing can materialize before Start() runs -- null here means "not started", not
            // "terminating".
            return System.WhenTerminated.IsCompleted;
        }

        /// <summary>
        /// Broader than <see cref="IsTransportTerminating"/>: also true once
        /// <see cref="CoordinatedShutdown.ShutdownReason"/> is set. Only for the materialization
        /// catches' exception filters, never a materialize guard -- see
        /// <see cref="IsTransportTerminating"/> for why.
        /// </summary>
        private bool IsActorSystemTerminating()
        {
            if (IsTransportTerminating())
                return true;

            return System.TryGetExtension<CoordinatedShutdown>(out var coordinatedShutdown)
                   && coordinatedShutdown.ShutdownReason != null;
        }

        /// <summary>
        /// Whether the materializer's StreamSupervisor -- the cell every <c>Run()</c> in this
        /// class attaches its graph-interpreter children to -- is terminating or terminated.
        /// <c>ActorRefWithCell.Underlying</c> unifies the <c>LocalActorRef</c>/<c>RepointableActorRef</c>
        /// cases; an <c>UnstartedCell</c> (supervisor still spinning up) reports an empty,
        /// non-terminating container, so this can never false-positive during startup.
        /// </summary>
        private bool IsStreamSupervisorTerminating()
        {
            if (_materializer?.Supervisor is not ActorRefWithCell { Underlying: { } supervisorCell })
                return false;

            return supervisorCell.IsTerminated || supervisorCell.ChildrenContainer.IsTerminating;
        }

        /// <summary>
        /// Releases <paramref name="streamId"/>'s materialize-once gate on
        /// <paramref name="association"/> -- the anti-wedge counterpart to the
        /// materialization catch blocks' quiet <c>return</c> paths: without it the gate stays
        /// latched "started" with no stream materialized and no restart scheduled, so producers
        /// enqueue forever and nothing ever drains. Safe against the concurrent
        /// <c>EnsureStarted</c> race: the failed materialization has nothing left to run, so a
        /// racing caller re-materializing immediately is exactly the desired outcome.
        /// </summary>
        private static void ResetGateFor(Association association, ArteryStreamId streamId)
        {
            switch (streamId)
            {
                case ArteryStreamId.Control:
                    association.ResetControlGate();
                    break;
                case ArteryStreamId.Large:
                    association.ResetLargeGate();
                    break;
                default:
                    association.ResetOutboundGate();
                    break;
            }
        }

        private static ReadOnlySequence<byte> BuildPreamble(ArteryStreamId streamId)
        {
            var buffer = new byte[ArteryConnectionHeader.Length];
            ArteryConnectionHeader.WriteTo(buffer, streamId);
            return new ReadOnlySequence<byte>(buffer);
        }

        /// <summary>
        /// Builds <paramref name="lanes"/> independent <see cref="ArrayPool{T}"/> instances for
        /// <see cref="_laneEncodeBufferPools"/> -- see that field's remarks for why each lane gets
        /// its own <see cref="ArrayPool{T}.Create()"/> rather than sharing one. When
        /// <paramref name="testOverride"/> is supplied (the poison-pool regression hook), every
        /// lane uses that SAME override instance instead, mirroring how <see cref="_encodeBufferPool"/>
        /// honors the override.
        /// </summary>
        private static ArrayPool<byte>[] BuildLaneEncodeBufferPools(int lanes, ArrayPool<byte>? testOverride)
        {
            var pools = new ArrayPool<byte>[lanes];
            for (var i = 0; i < lanes; i++)
                pools[i] = testOverride ?? ArrayPool<byte>.Create();

            return pools;
        }
    }
}
