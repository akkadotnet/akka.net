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
using System.Net.Sockets;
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
    /// bounded queue and its own TCP connection (see <see cref="RunOutbound"/>). The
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
    /// <b>Outbound stream lifecycle (design.md group 9, following Pekko).</b> A send starts a stream
    /// run when none is running. Inside a run the TCP connection is opened again after a loss, without
    /// limit while the peer's uid is unknown and up to three times in a row once it is known (control
    /// keeps going while a system message is owed). A run that stops drops what it queued and held;
    /// the next send starts a new one. See <see cref="RunOutbound"/>.
    /// </para>
    /// </summary>
    internal sealed class ArteryRemoting : RemoteTransport, IControlMessageSubscriber
    {
        private readonly ArterySettings _settings;

        // How long a quarantined uid must be quiet before its streams stop: never less than three
        // control heartbeat intervals. A live peer heartbeats or answers a heartbeat at least once in
        // two, so it keeps one connection (design.md group 9 rule 8).
        private readonly TimeSpan _quarantinedIdleLimit;
        private readonly ILoggingAdapter _log;

        // Null when akka.remote.log-frame-size-exceeding is off, so that costs a send one null check.
        private readonly RemoteMetricsOn? _remoteMetrics;
        private readonly AssociationRegistry _registry;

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
        // guard at the top of RunOutbound). _killSwitch is woven into EVERY inbound and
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
        /// UNCHANGED <see cref="RunOutbound"/> path (gate B).
        /// </para>
        /// </summary>
        private ArrayPool<byte>[]? _laneEncodeBufferPools;

        /// <summary>
        /// Fault-injection test hook (design.md gate G3) -- see <see cref="ArteryTransportSetup.DropOutboundControlMessage"/>.
        /// Read once from <see cref="ArteryTransportSetup"/> in <see cref="Start"/>; <see langword="null"/>
        /// (production default) disables it entirely.
        /// </summary>
        internal Func<object, bool>? DropOutboundControlMessage { private get; set; }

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

        /// <summary>Fault-injection hook -- see <see cref="ArteryTransportSetup.OnOutboundConnectionStarted"/>.</summary>
        private Action<Address, ArteryStreamId, Action>? _onOutboundConnectionStarted;

        /// <summary>
        /// Applied to EVERY Artery socket: the accepting <c>Tcp.Bind</c> and both outbound
        /// <c>Tcp.OutgoingConnection</c> call sites in <see cref="RunOutbound"/>.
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
                return _tcp!.OutgoingConnection(remoteEndpoint, options: _arterySocketOptions, halfClose: false,
                    connectionTimeout: AbandonedConnectLimit);

            return _tcp!.OutgoingConnectionTls(remoteEndpoint, _tlsSettings.ClientSettings,
                options: _arterySocketOptions, halfClose: false, connectionTimeout: AbandonedConnectLimit);
        }

        // How long an outbound connect may take (see ConnectionWithRestart). With TLS the connect
        // completes only after the TLS handshake, which has its own timeout.
        private TimeSpan ConnectDeadline => _tlsSettings is null
            ? _settings.TcpConnectionTimeout
            : _settings.TcpConnectionTimeout + _tlsSettings.HandshakeTimeout;

        // The TCP layer's own connect timeout ends a connect that Artery's deadline abandoned. It must
        // be later than the deadline, which is the one that counts.
        private TimeSpan AbandonedConnectLimit => ConnectDeadline + _settings.TcpConnectionTimeout + _settings.TcpConnectionTimeout;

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
            _remoteMetrics = RemoteMetricsExtension.Create(system) as RemoteMetricsOn;
            _settings = new ArterySettings(system.Settings.Config.GetConfig("akka.remote.artery"));
            _quarantinedIdleLimit = TimeSpan.FromTicks(Math.Max(
                _settings.StopQuarantinedAfterIdle.Ticks, 3 * _settings.ControlHeartbeatInterval.Ticks));
            _arterySocketOptions = BuildArterySocketOptions(_settings);
            // Sized from THIS transport's own settings (fix for the 78x-undersized 256 default that
            // caused spurious quarantines under a mass-termination Unwatch burst) rather than the
            // registry's own hardcoded defaults -- see ArterySettings.OutboundMessageQueueSize /
            // OutboundControlQueueSize / OutboundLargeMessageQueueSize (task 10.2).
            _registry = new AssociationRegistry(
                _settings.OutboundMessageQueueSize, _settings.OutboundControlQueueSize, _settings.OutboundLargeMessageQueueSize,
                _settings.OutboundLanes,
                onQuarantinedPeer: association => ArmQuarantinedStop(association.RemoteAddress, association));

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

        internal EndPoint? BoundEndpoint => _binding?.LocalAddress;

        /// <inheritdoc/>
        public override void Start()
        {
            _log.Info("Starting Artery TCP remoting on [{0}:{1}]", _settings.BindHostname, _settings.BindPort);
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
            // connection -- RunOutbound reads this field), so every outbound lane in this
            // transport shares the one instance. A test-injected ArteryTransportSetup.EncodeBufferPool
            // (e.g. the poison pool) still overrides this.
            var encodePoolOverride = arteryTransportSetup.Select(s => s.EncodeBufferPool).GetOrElse(null);
            _encodeBufferPool = encodePoolOverride ?? ArrayPool<byte>.Create();
            DropOutboundControlMessage = arteryTransportSetup.Select(s => s.DropOutboundControlMessage).GetOrElse(null);
            _onInboundLanesInitialized = arteryTransportSetup.Select(s => s.OnInboundLanesInitialized).GetOrElse(null);
            _onBoundPortKnown = arteryTransportSetup.Select(s => s.OnBoundPortKnown).GetOrElse(null);
            _onOutboundConnectionStarted = arteryTransportSetup.Select(s => s.OnOutboundConnectionStarted).GetOrElse(null);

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
                ? _tcp.Bind(_settings.BindHostname, _settings.BindPort,
                    options: _arterySocketOptions, halfClose: true)
                : _tcp.BindTls(_settings.BindHostname, _settings.BindPort,
                    _tlsSettings.ServerSettings, options: _arterySocketOptions, halfClose: true);

            var inboundReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var beforeInboundContextInitialized = arteryTransportSetup.Select(s => s.BeforeInboundContextInitialized).GetOrElse(null);
            var firstConnectionReached = beforeInboundContextInitialized is null
                ? null
                : new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task<Tcp.IncomingConnection> WaitForInboundReady(Tcp.IncomingConnection connection)
            {
                await inboundReady.Task.ConfigureAwait(false);
                return connection;
            }

            // The TCP source can accept connections as soon as it binds. Hold them until startup
            // publishes the inbound context and local address used to build their flows.
            var (bindingTask, acceptCompletion) = inboundConnections
                .SelectAsync(1, connection =>
                {
                    var readyConnection = WaitForInboundReady(connection);
                    // Signal only when the connection is actually parked at the gate, so the startup
                    // test cannot be released by this stage if the gate is ever removed.
                    if (firstConnectionReached is not null && !readyConnection.IsCompleted)
                        firstConnectionReached.TrySetResult();
                    return readyConnection;
                })
                .ToMaterialized(Sink.ForEach<Tcp.IncomingConnection>(connection =>
                    HandleIncomingConnection(connection, firstConnectionReached)), Keep.Both)
                .Run(_materializer);
            _ = acceptCompletion.ContinueWith(t =>
                {
                    // The materializer stopped under the stream: that is a shutdown, not an accept failure.
                    if (t.Exception!.GetBaseException() is not AbruptStageTerminationException and var cause)
                        _log.Error(cause, "Artery TCP accept stream failed.");
                },
                TaskContinuationOptions.OnlyOnFaulted);

            var bindTimeout = _settings.BindTimeout ?? Provider.RemoteSettings.StartupTimeout;
            try
            {
                // Start is synchronous and must return with DefaultAddress set. For canonical.port = 0,
                // the port is only available once the bind task completes.
                if (!bindingTask.Wait(bindTimeout))
                    throw new RemoteTransportException(
                        $"Artery TCP remoting failed to bind to [{_settings.BindHostname}:{_settings.BindPort}] " +
                        $"within {bindTimeout}.");

                _binding = bindingTask.GetAwaiter().GetResult();

                // Scheduled only once the bind worked; Shutdown cancels it.
                if (_tlsSettings?.CertificateSource is { NeedsPolling: true })
                    _certificateSourcePoll = System.Scheduler.Advanced.ScheduleRepeatedlyCancelable(
                        TlsCertificateRotation.PollInterval, TlsCertificateRotation.PollInterval, PollCertificateSource);

                var boundEndpoint = (IPEndPoint)_binding.Value.LocalAddress;
                beforeInboundContextInitialized?.Invoke(boundEndpoint, firstConnectionReached!.Task)
                    .GetAwaiter().GetResult();

                var advertisedPort = _settings.CanonicalPort == 0 ? boundEndpoint.Port : _settings.CanonicalPort;
                var advertisedHost = _settings.CanonicalHostname;
                if (IPAddress.TryParse(advertisedHost, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
                    advertisedHost = IpExtensions.SafeMapIPv6(ip);
                var address = new Address("akka", System.Name, advertisedHost, advertisedPort);
                _localUniqueAddress = new UniqueAddress(address, AddressUidExtension.Uid(System));
                _inboundContext = new AssociationRegistryInboundContext(_registry, _localUniqueAddress, SendControlToAddress);
                _defaultAddress = address;
                _addresses = new HashSet<Address> { address };
                _onBoundPortKnown?.Invoke(_inboundContext is not null);

                // Self-subscribe to handle ArteryHeartbeat and ArteryQuarantined before processing traffic.
                SubscribeControl(this);
                inboundReady.SetResult();

                _log.Info("Artery TCP remoting started; listening on [{0}], advertising [{1}]",
                    boundEndpoint, address);
            }
            catch
            {
                inboundReady.TrySetCanceled();
                _certificateSourcePoll?.Cancel();
                // A timed-out bind can still succeed after Start has thrown.
                _ = bindingTask.ContinueWith(static task => task.GetAwaiter().GetResult().Unbind(),
                    CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default).Unwrap();
                throw;
            }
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
            // shutdown()): from here on RunOutbound refuses to start new streams, so a
            // late system message racing termination can no longer trigger a materialization.
            _isShutdown = true;
            _certificateSourcePoll?.Cancel();
            _log.Info("Shutting down Artery TCP remoting on [{0}]", _defaultAddress);

            // Snapshot the associations ONCE: the flush below awaits between the complete pass and
            // the drain pass, and both passes must cover exactly the same set. A send racing
            // shutdown can still register a new association, so re-reading the registry per pass
            // would let one slip through with a completed channel and no drain.
            var associations = new List<Association>(_registry.AllAssociations);
            var notice = _settings.FlushWaitOnShutdown > TimeSpan.Zero
                ? new ActorSystemTerminating(_localUniqueAddress)
                : null;

            // STEP 1 -- stop accepting new sends. Completing a channel does not discard what it
            // already holds; it tells the consuming stream "no more will arrive", which is what
            // lets that stream drain the backlog and finish. CompleteOutbound also latches the
            // per-association shutdown flags, so no restart is ever scheduled from here on.
            foreach (var association in associations)
            {
                association.CompleteOutbound();
                if (notice is not null && association.IsControlOutboundMaterialized &&
                    association.CurrentState is { UniqueRemoteAddress: { } peer } state && !state.IsQuarantined(peer.Uid) && !state.IsClosed(peer.Uid))
                    association.TryEnqueueControl(new OutboundEnvelope(notice, null, null));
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

                // System messages that waited, with no run, for an address that never answered. Under
                // the gate, which a quarantine dropping them at the same time also takes; a running
                // control stream drops them when it stops.
                association.EnsureControlOutboundMaterialized(a =>
                {
                    a.SystemMessageDeliveryState.DropBuffer(envelope => DropOutbound(envelope,
                        $"System message to [{remoteAddress}] dropped on transport shutdown"));
                    a.ResetControlGate();
                });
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

            // Shut down the inbound and outbound connection streams first. The listener stays
            // active until explicit unbind so it can dispatch any remaining accepted connections.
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
            // RunOutbound both guards on _materializer.IsShutdown and catches the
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
            var state = association.CurrentState;
            if (state.IsCurrentPeerClosed)
            {
                // Remote-watch heartbeats use actor selection but must not restart a closed peer.
                if (message is ActorSelectionMessage { Message: RemoteWatcher.Heartbeat })
                    return;

                if (message is not ActorSelectionMessage)
                {
                    System.DeadLetters.Tell(message, sender);
                    return;
                }
            }

            if (state.UniqueRemoteAddress is { } peer && state.IsQuarantined(peer.Uid))
            {
                // A selection pierces the quarantine and may start a stream, and a uid quarantined
                // before its handshake may have streams running: stop them again later.
                ArmQuarantinedStop(remoteAddress, association);
                if (message is not ActorSelectionMessage)
                {
                    if (association.ShouldLogQuarantineDrop(peer.Uid))
                        _log.Warning(
                            "Dropping messages to quarantined association [{0}] (uid [{1}]); further drops for this " +
                            "association/uid will not be logged individually.", remoteAddress, peer.Uid);

                    System.DeadLetters.Tell(message, sender);
                    return;
                }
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
            if (uid is { } u)
            {
                var association = _registry.AssociationFor(address);
                if (association.Quarantine(u))
                {
                    _log.Warning("Quarantined association to [{0}] with uid [{1}]", address, u);
                    System.EventStream.Publish(new QuarantinedEvent(address, u));

                    // Notify the peer over the control stream (design.md task 6.5: "sent on
                    // Quarantine()") -- control "pierces quarantine", so this always flows even
                    // though ordinary sends to `address` are now gated off in Send().
                    EnqueueControl(address, new ArteryQuarantined(_localUniqueAddress, u));

                    // Reliable state is reset by the delivery stage when it sees the quarantined
                    // current uid. The streams stop once the notice has had time to go out.
                    association.RestartQuarantinedIdle();
                    ArmQuarantinedStop(address, association);
                }
                else
                {
                    // Not the current uid: remembered, and the peer may never have answered.
                    DropUnansweredSystemMessages(address, association, $"uid [{u}] was quarantined");
                }
            }
            else
            {
                // Full non-uid quarantine semantics (gating without a known uid, matching classic's
                // "stop the current endpoint writer and gate the address" behavior) land at gate G3
                // alongside the control stream + reliable system-message delivery -- see design.md
                // "Reliable system-message delivery (gate G3)". Logging (not throwing) is the
                // reasonable G2 behavior: a uid-less quarantine request must not crash the caller.
                // The remote watcher gives up this way on an address that never answered: system
                // messages kept for it are dropped, and later ones are not kept.
                _log.Warning("Quarantine requested for [{0}] without a uid. Only system messages that wait for " +
                             "it to answer are dropped.", address);
                var association = _registry.AssociationFor(address);
                association.GiveUpBeforeUid();
                DropUnansweredSystemMessages(address, association, "the address was given up before it answered");
            }
        }

        /// <summary>
        /// Stops the outbound streams of a uid that a quarantine left idle (design.md group 9 rule 8;
        /// Pekko's stop-quarantined-after-idle). One timer per association at a time.
        /// </summary>
        /// <remarks>
        /// Armed by every send and control message toward a quarantined uid, and when a uid quarantined
        /// before its handshake handshakes, so a run that traffic started again stops again. It counts
        /// the peer's idle time against the larger of stop-quarantined-after-idle and three control
        /// heartbeat intervals: only what arrives from the quarantined uid, its answers to this side's
        /// heartbeats included, pushes the stop back (<see cref="Association.RestartQuarantinedIdle"/>).
        /// Nothing this side sends does, so a peer that is gone cannot keep the streams to it running,
        /// and a live one keeps one control connection rather than a new one every few seconds.
        /// </remarks>
        private void ArmQuarantinedStop(Address remoteAddress, Association association)
        {
            if (association.TryArmQuarantinedStop())
                ScheduleQuarantinedStop(remoteAddress, association, _quarantinedIdleLimit);
        }

        private void ScheduleQuarantinedStop(Address remoteAddress, Association association, TimeSpan delay)
        {
            try
            {
                System.Scheduler.Advanced.ScheduleOnce(delay, () => OnQuarantinedStopDue(remoteAddress, association));
            }
            catch (SchedulerException)
            {
                // The actor system is terminating and its scheduler takes no more work. Arming can
                // happen on an inbound stream's thread, which must not see this; shutdown stops the
                // streams anyway.
                association.DisarmQuarantinedStop();
            }
        }

        private void OnQuarantinedStopDue(Address remoteAddress, Association association)
        {
            // Disarmed before the idle time is read: traffic after this either is seen here, or finds
            // the stop disarmed and arms a new one.
            association.DisarmQuarantinedStop();
            if (RearmIfTalked(remoteAddress, association))
                return;

            var state = association.CurrentState;
            if (state.UniqueRemoteAddress is not { } peer || !state.IsQuarantined(peer.Uid))
                return;

            // Read again just before stopping: the peer may have talked since, and that traffic may
            // have started a run that must not stop now.
            if (RearmIfTalked(remoteAddress, association))
                return;

            if (association.StopAllRuns(new OutboundStreamStoppedException($"uid [{peer.Uid}] is quarantined")))
                _log.Debug("Stopped the outbound streams to quarantined [{0}] uid [{1}].", remoteAddress, peer.Uid);
        }

        /// <summary>
        /// When the quarantined uid has been quiet for less than the limit, schedules the stop for the
        /// rest of it and returns <see langword="true"/>.
        /// </summary>
        private bool RearmIfTalked(Address remoteAddress, Association association)
        {
            var idle = association.QuarantinedIdle;
            if (idle >= _quarantinedIdleLimit)
                return false;

            if (association.TryArmQuarantinedStop())
                ScheduleQuarantinedStop(remoteAddress, association, _quarantinedIdleLimit - idle);
            return true;
        }

        /// <summary>
        /// Drops the system messages that wait for an address with no known uid to answer (design.md
        /// group 9 rule 12). Only while no control run owns them; a running one drops them when it stops.
        /// </summary>
        private void DropUnansweredSystemMessages(Address remoteAddress, Association association, string reason)
        {
            if (association.CurrentState.UniqueRemoteAddress is not null)
                return;

            association.EnsureControlOutboundMaterialized(a =>
            {
                var delivery = a.SystemMessageDeliveryState;
                delivery.DropBuffer(envelope => DropOutbound(envelope, $"System message to [{remoteAddress}] dropped: {reason}"));
                delivery.NextSeq = 1;
                a.ClearGiveUpBeforeUid();
                a.ResetControlGate();
                if (a.HasQueued(ArteryStreamId.Control))
                    StartOutbound(remoteAddress, a, ArteryStreamId.Control);
            });
        }

        /// <summary>
        /// Records <paramref name="uid"/> as closed, as the cluster does for a member it removed
        /// gracefully, and stops the outbound streams if they serve that member (design.md group 9
        /// rule 9, #9297). Logs at INFO only when a running stream stopped.
        /// </summary>
        internal void CloseAssociation(Address address, long uid, string reason)
        {
            if (_isShutdown)
                return;

            var association = _registry.AssociationFor(address);
            var closed = association.Close(uid, new OutboundStreamStoppedException($"uid [{uid}] was closed: {reason}"));
            DropUnansweredSystemMessages(address, association, $"uid [{uid}] was closed");
            switch (closed)
            {
                case true:
                    _log.Info("Association to [{0}] with uid [{1}] closed: {2}", address, uid, reason);
                    break;
                case false:
                    _log.Debug("Association to [{0}] with uid [{1}] marked closed; no stream was running: {2}", address, uid, reason);
                    break;
            }
        }

        private void HandleIncomingConnection(Tcp.IncomingConnection connection, TaskCompletionSource? firstConnectionReached)
        {
            var inboundContext = _inboundContext!;
            // The startup test can release Start here, so capture the context before signaling.
            firstConnectionReached?.TrySetResult();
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
                _settings.InboundLanes, _settings.InboundLaneBufferSize, inboundContext, DispatchOrdinaryMessage,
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
                decoded = decoded.Via(Flow.FromGraph(new InboundTestStage(inboundContext, inboundTestState)));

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
                .Via(Flow.FromGraph(new InboundHandshakeStage(inboundContext, System.Scheduler)))
                .Via(Flow.FromGraph(new InboundQuarantineCheckStage(inboundContext)))
                .Via(Flow.FromGraph(new SystemMessageAckerStage(inboundContext)))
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

                systemRecipient.SendSystemMessage(systemMessage);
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
                recipient.SendSystemMessage(systemMessage);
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
            // best effort retry").
            if (recipientPath is not null && IsUnresolvedRemoteDeployedRecipient(recipient))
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
                        pending.Buffered.Enqueue((message, senderPath ?? SenderPathOf(frame, sender), originUid));
                        return;
                    }
                }
            }

            DeliverOrdinaryMessage(recipient, message, sender);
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
        /// The final Tell of the ordinary dispatch path -- factored out of
        /// <see cref="DispatchOrdinaryMessage"/> so the remote-deploy retry-resolve flush
        /// (<see cref="RetryResolveRemoteDeployedRecipient"/>) delivers with EXACTLY the same
        /// semantics as a direct dispatch.
        /// </summary>
        private static void DeliverOrdinaryMessage(IActorRef recipient, object message, IActorRef sender)
        {
            // Mirrors classic's DefaultMessageDispatcher semantics without depending on classic types:
            // an unresolvable recipient resolves to an EmptyLocalActorRef, whose Tell publishes a
            // DeadLetter automatically.
            recipient.Tell(message, sender);
        }

        /// <summary>
        /// Delivers a message that was buffered for a not-yet-created remote-deployed recipient. The
        /// sender PATH was buffered, not a resolved ref, and is resolved here at delivery time: the
        /// sender can itself be a remote-deployed actor whose creation arrives while the message waits,
        /// and a ref resolved earlier would be an <see cref="EmptyLocalActorRef"/> that never becomes
        /// the live actor. A sender path that cannot be resolved drops only this message (same warning
        /// as the direct path), so it cannot strand the messages buffered behind it.
        /// </summary>
        private void DeliverBufferedOrdinaryMessage(IActorRef recipient, object message, string? senderPath, long originUid)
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

            DeliverOrdinaryMessage(recipient, message, sender);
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
        private void BufferUnresolvedRemoteDeployedRecipient(string recipientPath, object message, string? senderPath, long originUid, IActorRef emptyRecipient)
        {
            // Shutdown guard: the transport is tearing down, so the DaemonMsgCreate this message is
            // waiting on will never be processed, Shutdown()'s drain of the pending buffers may
            // already have run, and starting a new retry chain could ScheduleOnce against a stopping
            // scheduler. Account the message to dead letters immediately instead.
            if (_isShutdown)
            {
                DeliverBufferedOrdinaryMessage(emptyRecipient, message, senderPath, originUid);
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
                    _log.Warning(
                        "Message for banned (terminated, unresolved) remote deployed recipient [{0}].",
                        recipientPath);
                    DeliverBufferedOrdinaryMessage(emptyRecipient, message, senderPath, originUid);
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
                            return;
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
                    return;
            }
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

            DeliverBufferedOrdinaryMessage(recipient, message, senderPath, originUid);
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
                    DeliverBufferedOrdinaryMessage(recipient, message, senderPath, originUid);
                }

                pending.Done = true;
            }

            _pendingRemoteDeployedResolves.TryRemove(recipientPath, out _);
            Interlocked.Decrement(ref _pendingRemoteDeployedResolveCount);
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

                case ActorSystemTerminating { From: var from } when !_isShutdown && from.Uid == originUid &&
                    _registry.TryGetByUid(originUid) is { } departing && departing.CurrentState.UniqueRemoteAddress == from:
                    // Give the departing system time to flush its remaining streams.
                    System.Scheduler.Advanced.ScheduleOnce(_settings.FlushWaitOnShutdown,
                        () => CloseAssociation(from.Address, from.Uid, "the peer terminated"));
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

            // Enqueue before checking the gate: a stopping run resets the gate and then checks the
            // queue, so either that run's stop handler or this producer sees the work.
            if (!association.IsOutboundMaterialized)
                EnsureOutboundMaterialized(remoteAddress, association);
        }

        // Kept out of line so the closure capturing remoteAddress is only allocated when materialization is needed.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void EnsureLargeOutboundMaterialized(Address remoteAddress, Association association)
            => association.EnsureLargeOutboundMaterialized(a => MaterializeLargeOutbound(remoteAddress, a));

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void EnsureOutboundMaterialized(Address remoteAddress, Association association)
            => association.EnsureOutboundMaterialized(a => MaterializeOutbound(remoteAddress, a));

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
                association.EnsureControlOutboundMaterialized(a => MaterializeControlOutbound(remoteAddress, a));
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
                association.EnsureControlOutboundMaterialized(a => MaterializeControlOutbound(remoteAddress, a));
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
            if (DropOutboundControlMessage?.Invoke(message) == true)
            {
                _log.Debug(
                    "Test hook: dropping outbound Artery control message of type [{0}] to [{1}] (simulated loss).",
                    message.GetType(), remoteAddress);
                return;
            }

            var association = _registry.AssociationFor(remoteAddress);

            if (association.CurrentState.IsCurrentPeerClosed && message is not HandshakeReq)
                return;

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
                association.EnsureControlOutboundMaterialized(a => MaterializeControlOutbound(remoteAddress, a));

            // A notice or a reply to a quarantined peer may have started control again (Pekko arms
            // its idle stop on every send).
            if (association.CurrentState is { UniqueRemoteAddress: { } peer } state && state.IsQuarantined(peer.Uid))
                ArmQuarantinedStop(remoteAddress, association);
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

        private void PublishOutboundDrained(Address remoteAddress, IOutboundEnvelope envelope) =>
            System.EventStream.Publish(new Dropped(
                envelope.Message,
                $"Outbound Artery queue to [{remoteAddress}] drained on transport shutdown",
                ActorRefs.NoSender,
                System.DeadLetters));

        /// <summary>
        /// Reports an envelope that a stopped run queued or held and will never write (design.md group 9
        /// rule 3). Housekeeping control messages are made again when needed, so they go quietly.
        /// </summary>
        /// <returns>Whether <paramref name="envelope"/> carried a system message.</returns>
        private bool DropOutbound(IOutboundEnvelope envelope, string reason)
        {
            var message = envelope.Message is SystemMessageEnvelope numbered ? numbered.Message : envelope.Message;
            if (message is IArteryControlMessage)
                return false;

            System.EventStream.Publish(new Dropped(message, reason, ActorRefs.NoSender, System.DeadLetters));
            return message is ISystemMessage;
        }

        /// <summary>
        /// Quarantines the current peer after a system message to it was lost, as Pekko does: the two
        /// systems no longer agree on what was watched or delivered. Not when the uid is unknown,
        /// closed or already quarantined, and not while the transport shuts down.
        /// </summary>
        /// <returns>Whether it quarantined the current uid.</returns>
        private bool QuarantineForLostSystemMessage(Address remoteAddress, Association association)
        {
            if (IsTransportTerminating() ||
                association.CurrentState is not { UniqueRemoteAddress: { } peer } state ||
                state.IsQuarantined(peer.Uid) || state.IsClosed(peer.Uid))
                return false;

            _log.Warning(
                "A system message to [{0}] was dropped when its stream stopped. Quarantining uid [{1}].",
                remoteAddress, peer.Uid);
            Quarantine(remoteAddress, peer.Uid);
            return true;
        }

        private void MaterializeOutbound(Address remoteAddress, Association association) =>
            RunOutbound(remoteAddress, association, ArteryStreamId.Ordinary);

        private void MaterializeControlOutbound(Address remoteAddress, Association association) =>
            RunOutbound(remoteAddress, association, ArteryStreamId.Control);

        private void MaterializeLargeOutbound(Address remoteAddress, Association association) =>
            RunOutbound(remoteAddress, association, ArteryStreamId.Large);

        /// <summary>Starts a run of <paramref name="streamId"/> unless one is running.</summary>
        private void StartOutbound(Address remoteAddress, Association association, ArteryStreamId streamId)
        {
            switch (streamId)
            {
                case ArteryStreamId.Control:
                    association.EnsureControlOutboundMaterialized(a => MaterializeControlOutbound(remoteAddress, a));
                    break;
                case ArteryStreamId.Large:
                    association.EnsureLargeOutboundMaterialized(a => MaterializeLargeOutbound(remoteAddress, a));
                    break;
                default:
                    association.EnsureOutboundMaterialized(a => MaterializeOutbound(remoteAddress, a));
                    break;
            }
        }

        /// <summary>
        /// Runs one outbound stream of <paramref name="association"/> until it stops (design.md group 9).
        /// Called inside the stream's materialize-once gate, by the send that found the stream not
        /// running.
        ///
        /// <para>
        /// The chain is the stream's queue -> [test stage, not control] -> [heartbeat, control] ->
        /// [system-message delivery, control] -> handshake -> [test stage, control] -> [last control
        /// check] -> encode -> the run's TCP connection, which <see cref="ConnectionWithRestart"/> opens
        /// again after a loss within the retry budget. At <c>outbound-lanes &gt; 1</c> the ordinary
        /// stream runs one such chain per lane into one connection.
        /// </para>
        ///
        /// <para>
        /// The run stops when its handshake times out, its connection budget runs out, its queue is
        /// completed by <see cref="Shutdown"/>, or something stops it on purpose (quarantine, cluster
        /// removal, a new incarnation, the control stream stopping). Once every stage has stopped,
        /// <see cref="OnRunStopped"/> drops what is left and lets the next send start a new run.
        /// </para>
        /// </summary>
        private void RunOutbound(Address remoteAddress, Association association, ArteryStreamId streamId)
        {
            // A late send during teardown (e.g. RemoteWatcher's last Unwatch) must not start a stream.
            // IsTransportTerminating, not IsActorSystemTerminating: a graceful cluster leave runs for a
            // long time with CoordinatedShutdown under way and still needs new streams. The gate is
            // released so the association is not left latched with nothing running.
            if (IsTransportTerminating())
            {
                _log.Debug("Artery {0} outbound stream to [{1}] not started: transport is terminating.", streamId, remoteAddress);
                DropQueueAndRelease(remoteAddress, association, streamId, "the transport is terminating");
                return;
            }

            var run = new OutboundRun(streamId, _settings.OutboundRestartBackoff, _settings.GiveUpSystemMessageAfter);
            association.SetRun(run);

            // Every stage that reports what it held when it stops, plus the write side of the run.
            var stopped = new List<Task>();
            Task written;
            try
            {
                var host = remoteAddress.Host
                    ?? throw new RemoteTransportException($"Cannot open an Artery {streamId} outbound connection to [{remoteAddress}]: missing host.");
                var port = remoteAddress.Port
                    ?? throw new RemoteTransportException($"Cannot open an Artery {streamId} outbound connection to [{remoteAddress}]: missing port.");

                // The (host, port) OutgoingConnection overload takes no socket options, so build the
                // EndPoint here to reach the overload that does.
                var remoteEndpoint = IPAddress.TryParse(host, out var parsedHost)
                    ? (EndPoint)new IPEndPoint(parsedHost, port)
                    : new DnsEndPoint(host, port);

                var connection = ConnectionWithRestart(remoteAddress, association, run, remoteEndpoint);
                if (streamId == ArteryStreamId.Ordinary && association.OutboundLanes > 1)
                {
                    written = RunOrdinaryLanes(remoteAddress, association, run, connection, stopped);
                }
                else
                {
                    var reader = streamId switch
                    {
                        ArteryStreamId.Control => association.ControlReader,
                        ArteryStreamId.Large => association.LargeReader,
                        _ => association.OutboundReader
                    };
                    var pool = streamId == ArteryStreamId.Large ? _largeEncodeBufferPool! : _encodeBufferPool!;

                    // The transport-wide kill switch lets Shutdown() tear every stream down at once.
                    // WatchTermination sits on the write side: the read side of an outbound connection
                    // ends as soon as it opens, because the peer never writes back on it.
                    written = Frames(remoteAddress, association, run, reader, pool, stopped)
                        .Via(_killSwitch.Flow<ReadOnlySequence<byte>>())
                        .WatchTermination(Keep.Right)
                        .To(connection)
                        .Run(_materializer!);
                }
            }
            catch (Exception e) when (e is Akka.Pattern.IllegalStateException && IsTransportTerminating() ||
                                      e is InvalidOperationException && IsActorSystemTerminating())
            {
                // Lost the race with teardown: the materializer went away between the check above and
                // Run(). Stop whatever part of the run did start, then drop the queue.
                run.Stop(new OutboundStreamStoppedException("transport is terminating"));
                association.ClearRun(run);
                _log.Debug("Artery {0} outbound stream to [{1}] not started: transport is terminating.", streamId, remoteAddress);
                DropQueueAndRelease(remoteAddress, association, streamId, "the transport is terminating");
                return;
            }
            catch (Exception e)
            {
                // Nothing would read the queue until the next send, which may never come, so drop it now.
                run.Stop(new OutboundStreamStoppedException("the stream failed to start"));
                association.ClearRun(run);
                _log.Error(e, "Artery {0} outbound stream to [{1}] failed to start. Queued messages are dropped.",
                    streamId, remoteAddress);
                if (DropQueueAndRelease(remoteAddress, association, streamId, $"the stream failed to start: {e.Message}"))
                    QuarantineForLostSystemMessage(remoteAddress, association);
                return;
            }

            // Shutdown waits on the write side while it flushes; see FlushOutboundStreamsAsync.
            association.SetOutboundStreamCompletion(streamId, written);
            stopped.Add(written);

            // The message runs alive when control's connection side ended. Its stop handler stops only
            // these, not a run started by a send after the peer came back (design.md group 9 rule 5).
            Task<(OutboundRun? Ordinary, OutboundRun? Large)>? runsAtStop = null;
            if (streamId == ArteryStreamId.Control)
            {
                runsAtStop = written.ContinueWith(_ => (association.CurrentRun(ArteryStreamId.Ordinary), association.CurrentRun(ArteryStreamId.Large)),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                stopped.Add(runsAtStop);
            }
            // Not inline: the last task may complete inside a stopping stage. TaskScheduler.Default:
            // the send that started the run may be running on an actor's task scheduler, and a
            // continuation queued there is lost when that actor stops, latching the gate for good.
            Task.WhenAll(stopped).ContinueWith(_ => OnRunStopped(remoteAddress, association, run, written, runsAtStop?.Result),
                CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }

        /// <summary>
        /// Drops what a run that never started left in the queue. Drain, release the gate, then drain
        /// again: a send that found the gate still latched is caught by the second drain, a later one
        /// starts its own run (or, while the transport terminates, is dropped the same way).
        /// </summary>
        /// <returns>Whether a system message was dropped.</returns>
        private bool DropQueueAndRelease(Address remoteAddress, Association association, ArteryStreamId streamId, string why)
        {
            var reason = $"Outbound Artery {streamId} stream to [{remoteAddress}] not started: {why}";
            var droppedSystemMessage = false;
            association.Drain(streamId, envelope => droppedSystemMessage |= DropOutbound(envelope, reason));
            ResetGateFor(association, streamId);
            association.Drain(streamId, envelope => droppedSystemMessage |= DropOutbound(envelope, reason));
            return droppedSystemMessage;
        }

        /// <summary>
        /// The stages of one outbound chain, from <paramref name="reader"/> to encoded frames. Adds the
        /// task of each stage that reports what it held on stop to <paramref name="stopped"/>.
        /// </summary>
        private Source<ReadOnlySequence<byte>, NotUsed> Frames(
            Address remoteAddress, Association association, OutboundRun run,
            System.Threading.Channels.ChannelReader<IOutboundEnvelope> reader, ArrayPool<byte> encodeBufferPool,
            List<Task> stopped)
        {
            var streamId = run.StreamId;
            var isControlStream = streamId == ArteryStreamId.Control;
            var dropReason = $"Outbound Artery {streamId} stream to [{remoteAddress}] stopped before writing it";
            var context = new AssociationRegistryOutboundContext(
                _registry,
                _localUniqueAddress,
                remoteAddress,
                sendControl: message => EnqueueControl(remoteAddress, message),
                subscribeControl: SubscribeControl,
                unsubscribeControl: UnsubscribeControl,
                quarantine: (address, uid) =>
                {
                    if (!IsTransportTerminating())
                        Quarantine(address, uid);
                },
                dropped: envelope => DropOutbound(envelope, dropReason),
                handshakeCompleted: uid =>
                {
                    // Recorded first, then checked: a new incarnation that came in meanwhile either sees
                    // this uid on the run or is seen here (design.md group 9 rule 6).
                    run.HandshakeCompleted(uid);
                    Association.StopIfNotFor(run, association.CurrentState.UniqueRemoteAddress?.Uid ?? uid);
                },
                isTransportTerminating: IsTransportTerminating);

            // The head of the chain is where a stop of the run takes effect: it stops reading and fails
            // with the run's reason, so the failure flows down and each stage reports what it held.
            var head = new OutboundQueueSource(reader, run.StopSignal);
            stopped.Add(head.Stopped);
            var source = Source.FromGraph(head);

            // Test-mode failure injection. On ordinary and large streams it sits before the handshake
            // stage, so the stage's own HandshakeReqs are never dropped (Pekko's placement).
            if (_testState is { } testState && !isControlStream)
                source = source.Via(Flow.FromGraph(new OutboundTestStage(context, testState)));

            if (isControlStream)
            {
                var delivery = new SystemMessageDeliveryStage(
                    context, association.SystemMessageDeliveryState, _settings.SystemMessageBufferSize,
                    _settings.SystemMessageResendInterval, _settings.GiveUpSystemMessageAfter);
                stopped.Add(delivery.Stopped);
                var heartbeat = new ArteryHeartbeatStage(_settings.ControlHeartbeatInterval,
                    envelope => DropOutbound(envelope, dropReason));
                source = source.Via(ControlStages(delivery, heartbeat));
            }

            var handshake = new OutboundHandshakeStage(
                context, _settings.HandshakeRetryInterval, _settings.HandshakeTimeout,
                _settings.InjectHandshakeInterval, isControlStream: isControlStream, timeProvider: System.Scheduler);
            stopped.Add(handshake.Stopped);
            source = source.Via(Flow.FromGraph(handshake));

            if (isControlStream)
            {
                // Control's test stage sits after system-message delivery, so a blackholed system
                // message stays in the resend buffer (Pekko: "System messages must not be dropped
                // before the SystemMessageDelivery stage").
                if (_testState is { } controlTestState)
                    source = source.Via(Flow.FromGraph(new OutboundTestStage(context, controlTestState)));

                // Last check after the handshake: it may have held a notice for a replaced uid, or a
                // resend numbered before a quarantine. It also notes whether the element that passed
                // last was a system message; see ConnectionWithRestart.
                source = source.Where(element =>
                {
                    var send = association.ShouldSendControl(element);
                    run.LastSentWasSystemMessage = send && element.Message is SystemMessageEnvelope;
                    return send;
                });
            }

            // The ordinary stream may put several frames in one element; control and large encode one
            // frame per element.
            var encode = streamId == ArteryStreamId.Ordinary
                ? (IGraph<FlowShape<IOutboundEnvelope, ReadOnlySequence<byte>>, NotUsed>)new ArteryBatchEncodeStage(
                    () => System.Serialization, _localUniqueAddress.Uid, OrdinaryEncodeBatchMaxFrames,
                    LaneWriteBatchMaxBytes, encodeBufferPool,
                    held =>
                    {
                        foreach (var envelope in held)
                            DropOutbound(envelope, dropReason);
                    },
                    DefaultAddress, _settings.MaximumFrameSize, _remoteMetrics)
                : new ArteryEncodeStage(
                    () => System.Serialization, _localUniqueAddress.Uid, DefaultAddress,
                    streamId == ArteryStreamId.Large ? _settings.MaximumLargeFrameSize : _settings.MaximumFrameSize,
                    encodeBufferPool, _remoteMetrics);

            return source.Via(Flow.FromGraph(encode));
        }

        /// <summary>
        /// The control stream's own stages, both before the handshake stage, so what they emit waits for
        /// the handshake like everything else. The heartbeat stage comes after system-message delivery:
        /// an element it holds has left the queue, and a system message among them is then already in the
        /// delivery buffer, which sends it again or reports it when the run stops.
        /// </summary>
        internal static Flow<IOutboundEnvelope, IOutboundEnvelope, NotUsed> ControlStages(
            SystemMessageDeliveryStage delivery, ArteryHeartbeatStage heartbeat) =>
            Flow.FromGraph(delivery).Via(Flow.FromGraph(heartbeat));

        /// <summary>
        /// The ordinary stream at <c>outbound-lanes &gt; 1</c>: one chain per lane, merged into one
        /// connection, one socket per association (Pekko does the same). Whichever of the lanes and the
        /// merge tail ends first ends the run, which stops each lane at its head. The tail ends once
        /// every lane has: ended sooner, it would cancel the lanes from below while their stop flows
        /// down from the head.
        /// </summary>
        /// <returns>The write side of the merge tail.</returns>
        private Task RunOrdinaryLanes(
            Address remoteAddress, Association association, OutboundRun run,
            Sink<ReadOnlySequence<byte>, NotUsed> connection, List<Task> stopped)
        {
            // Crossing into the connection costs per element, so under load the tail joins the frames
            // already waiting into one element of up to LaneWriteBatchMaxBytes. Bytes still held when
            // the stream stops are already encoded, so they are reported as a count.
            var tailSwitch = KillSwitches.Shared($"artery-outbound-lanes-{remoteAddress}");
            var (mergeSink, written) = MergeHub.Source<ReadOnlySequence<byte>>()
                .Via(_killSwitch.Flow<ReadOnlySequence<byte>>())
                .Via(tailSwitch.Flow<ReadOnlySequence<byte>>())
                .WatchTermination(Keep.Both)
                .Via(Flow.FromGraph(new LaneWriteBatchStage(LaneWriteBatchMaxBytes,
                    onDropped: bytes => System.EventStream.Publish(new Dropped(
                        $"{bytes} bytes of already-encoded Artery frame data",
                        $"Outbound Artery ordinary-lanes write batch to [{remoteAddress}] held {bytes} bytes when its stream stopped",
                        ActorRefs.NoSender,
                        System.DeadLetters)))))
                .To(connection)
                .Run(_materializer!);

            StopRunWhenDone(run, written, "the ordinary lanes' connection");

            var lanes = new Task[association.OutboundLanes];
            try
            {
                for (var lane = 0; lane < association.OutboundLanes; lane++)
                {
                    // RecoverWithRetries after WatchTermination: the lane's own task still sees a failure,
                    // while MergeHub sees a plain completion and does not log it (Pekko does the same).
                    var laneWritten = Frames(remoteAddress, association, run, association.LaneReader(lane), _laneEncodeBufferPools![lane], stopped)
                        .WatchTermination(Keep.Right)
                        .Via(Flow.Create<ReadOnlySequence<byte>>()
                            .RecoverWithRetries(_ => Source.Empty<ReadOnlySequence<byte>>(), attempts: -1))
                        .To(mergeSink)
                        .Run(_materializer!);

                    StopRunWhenDone(run, laneWritten, $"ordinary lane {lane}");
                    stopped.Add(laneWritten);
                    lanes[lane] = laneWritten;
                }
            }
            catch (Exception e)
            {
                // The caller stops the run; the lanes that did start stop at their heads.
                tailSwitch.Abort(e);
                throw;
            }

            // A lane ends only when the run does, so the run's reason is set by the time the last one has.
            Task.WhenAll(lanes).ContinueWith(t =>
            {
                run.End(t.IsFaulted ? t.Exception!.GetBaseException() : null);
                if (run.StopSignal.Result is { } reason)
                    tailSwitch.Abort(reason);
                else
                    tailSwitch.Shutdown();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

            return written;
        }

        private static void StopRunWhenDone(OutboundRun run, Task part, string name) =>
            part.ContinueWith(t =>
            {
                run.End(t.IsFaulted ? t.Exception!.GetBaseException() : null);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        /// <summary>
        /// The run's TCP connection, opened again after a loss (design.md group 9 rule 1). Each
        /// connection sends the stream's preamble first. A connection's read side is ignored; a lost
        /// write side, clean or not, counts against the budget. Inside the budget nothing upstream
        /// stops, so a short blip keeps the queue. When the budget runs out the factory throws, which
        /// fails the run.
        /// </summary>
        private Sink<ReadOnlySequence<byte>, NotUsed> ConnectionWithRestart(
            Address remoteAddress, Association association, OutboundRun run, EndPoint remoteEndpoint)
        {
            var streamId = run.StreamId;
            var settings = RestartSettings.Create(
                minBackoff: _settings.OutboundRestartBackoff,
                maxBackoff: TimeSpan.FromTicks(_settings.OutboundRestartBackoff.Ticks * 5),
                randomFactor: 0.1);

            return RestartSink.WithBackoff(() =>
            {
                // No retry limit while the peer's uid is unknown (handshake-timeout ends the run), nor
                // on control while a system message waits in its queue or for its acknowledgement.
                // give-up-system-message-after without a connection ends that, even for a message the
                // delivery stage never pulled. Heartbeats alone do not count.
                var unlimited = association.CurrentState.UniqueRemoteAddress is null ||
                                streamId == ArteryStreamId.Control && association.IsSystemMessageOwed;
                var first = run.Connections == 0;
                if (!run.TryStartConnection(unlimited))
                    throw new OutboundStreamStoppedException(
                        $"its connection was lost {OutboundRun.MaxRestartsAfterHandshake + 1} times in a row",
                        LogLevel.InfoLevel);

                if (!first)
                {
                    LogReconnectAttempt(remoteAddress, association, streamId);

                    // The new connection may reach a new incarnation at the same address. System
                    // messages wait until the peer answers again (design.md group 9 rule 10).
                    if (streamId == ArteryStreamId.Control)
                        association.ResetOutboundHandshake();
                }

                var flow = Flow.Create<ReadOnlySequence<byte>>();

                // The first element a new control connection gets may be one the lost connection never
                // took, left waiting in the restart stage. If it is a numbered system message, it was
                // passed before this reconnect reset the handshake, and a new incarnation at the address
                // must not get it before it answers. It stays in the delivery buffer, which sends it again.
                if (streamId == ArteryStreamId.Control && !first)
                {
                    var firstElement = true;
                    flow = flow.Where(frame =>
                    {
                        if (!firstElement)
                            return true;
                        firstElement = false;
                        if (!run.LastSentWasSystemMessage)
                            return true;
                        Akka.IO.OwnedSequenceSegmentExtensions.DisposeOwnedSegments(frame);
                        return false;
                    });
                }

                flow = flow
                    .Prepend(Source.Single(BuildPreamble(streamId)))
                    .WatchTermination((mat, lost) =>
                    {
                        lost.ContinueWith(_ => run.ConnectionLost(),
                            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        return mat;
                    });
                if (_onOutboundConnectionStarted is { } hook)
                {
                    var connectionSwitch = KillSwitches.Shared($"artery-outbound-connection-{streamId}-{remoteAddress}");
                    flow = flow.Via(connectionSwitch.Flow<ReadOnlySequence<byte>>());
                    hook(remoteAddress, streamId,
                        () => connectionSwitch.Abort(new IOException("Artery outbound connection aborted by test hook.")));
                }

                // The connect must complete within its deadline, whatever the TCP layer retries.
                // A late one fails this attempt the way a refused one does: the switch cancels the
                // connection's read side, which closes the connection if it is open, and the restart
                // counts the attempt. It sits on the read side, which carries nothing on an outbound
                // connection, so no written frame passes through it.
                var attempt = new OutboundConnectAttempt();
                var deadline = KillSwitches.Shared($"artery-outbound-connect-{streamId}-{remoteAddress}");

                // halfClose: false - see WaitForStreamsToStopAsync.
                return flow
                    .ViaMaterialized(CreateOutgoingConnection(remoteEndpoint), Keep.Right)
                    .Via(deadline.Flow<ReadOnlySequence<byte>>())
                    .ToMaterialized(Sink.Ignore<ReadOnlySequence<byte>>(), Keep.Left)
                    .MapMaterializedValue(connected =>
                    {
                        var timeout = ConnectDeadline;
                        var timer = System.Scheduler.Advanced.ScheduleOnceCancelable(timeout, () =>
                        {
                            if (attempt.TryExpire())
                                deadline.Abort(new TimeoutException(
                                    $"Artery {streamId} outbound connect to [{remoteAddress}] did not complete within {timeout}."));
                        });
                        connected.ContinueWith(ct =>
                        {
                            timer.Cancel();
                            if (!ct.IsCompletedSuccessfully || !attempt.TryConnect())
                                return;
                            run.ConnectionEstablished();
                            ReportOutboundConnectionEstablished(association, streamId, remoteAddress);
                        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        return NotUsed.Instance;
                    });
            }, settings);
        }

        private void LogReconnectAttempt(Address remoteAddress, Association association, ArteryStreamId streamId)
        {
            var attempt = association.RegisterOutboundRestartFault(streamId);
            if (attempt == 1 && association.TryClaimOutageWarning())
                _log.Warning(
                    "Artery {0} outbound connection to [{1}] lost; reconnecting. Further attempts are logged at DEBUG.",
                    streamId, remoteAddress);
            else
                _log.Debug("Artery {0} outbound connection to [{1}] lost; reconnecting (attempt {2}).", streamId, remoteAddress, attempt);
        }

        /// <summary>
        /// Runs once every stage of <paramref name="run"/> has stopped (design.md group 9 rules 2, 3 and
        /// 5): drops what is still queued, stops the message streams when control stopped, then lets the
        /// next send start a new run. A send that raced the stop found the gate still latched; the
        /// re-check after the reset starts the run it needs.
        /// </summary>
        private void OnRunStopped(Address remoteAddress, Association association, OutboundRun run, Task written,
            (OutboundRun? Ordinary, OutboundRun? Large)? runsAtStop)
        {
            association.ClearRun(run);
            var streamId = run.StreamId;
            var cause = written.IsFaulted ? written.Exception!.GetBaseException() : null;
            var shutDown = IsTransportTerminating() || streamId switch
            {
                ArteryStreamId.Control => association.IsControlShutDown,
                ArteryStreamId.Large => association.IsLargeShutDown,
                _ => association.IsOutboundShutDown
            };

            LogRunStopped(remoteAddress, streamId, cause, shutDown);

            var reason = cause is null
                ? $"Outbound Artery {streamId} stream to [{remoteAddress}] stopped"
                : $"Outbound Artery {streamId} stream to [{remoteAddress}] stopped: {cause.Message}";
            var droppedSystemMessage = false;
            var delivery = association.SystemMessageDeliveryState;
            var keep = false;
            if (streamId == ArteryStreamId.Control &&
                (shutDown || association.CurrentState.UniqueRemoteAddress is null))
            {
                // No uid: no peer has seen these system messages. After a handshake timeout they wait
                // for the address to answer, with nothing running (design.md group 9 rule 12). At
                // shutdown they are dropped whatever the uid: a handshake that completed just before
                // this handler ran left them to it.
                keep = !shutDown && cause is HandshakeTimeoutException && association.CanKeepUnansweredSystemMessages;
                if (!keep)
                {
                    delivery.DropBuffer(envelope => DropOutbound(envelope, reason));
                    delivery.NextSeq = 1;
                    association.ClearGiveUpBeforeUid();
                }
            }

            // One pass decides, per message, whether it waits or is dropped.
            association.Drain(streamId, envelope =>
            {
                if (keep && envelope.Message is ISystemMessage systemMessage && delivery.Buffer.Count < _settings.SystemMessageBufferSize)
                    delivery.Add(systemMessage, envelope.RecipientPath, _localUniqueAddress);
                else
                    droppedSystemMessage |= DropOutbound(envelope, reason);
            });
            if (keep && delivery.Buffer.Count > 0)
                delivery.WaitingForFirstUid = true;

            // Shutdown keeps the gate latched: that stream must stay down.
            if (shutDown)
                return;

            // The quarantine notice alone must not start control again: the peer learns of its
            // quarantine from its next message. Only when a quarantine happened: with no uid none does,
            // and what senders queued meanwhile (a handshake reply, say) must stay.
            if (droppedSystemMessage && QuarantineForLostSystemMessage(remoteAddress, association) &&
                streamId == ArteryStreamId.Control)
                association.Drain(streamId, envelope => DropOutbound(envelope, reason));

            // The next message-stream run waits for the peer to answer again before it sends.
            association.ResetOutboundHandshake();

            if (streamId == ArteryStreamId.Control && cause is not HandshakeTimeoutException)
            {
                // Only the control stream notices a dead peer (heartbeats); the message streams follow it.
                // Not after a handshake timeout: no peer answered, and a message run started since has
                // its own handshake timeout and may be talking to a system that has just started.
                var controlStopped = new OutboundStreamStoppedException($"the control stream to [{remoteAddress}] stopped");
                runsAtStop?.Ordinary?.Stop(controlStopped);
                runsAtStop?.Large?.Stop(controlStopped);
            }

            ResetGateFor(association, streamId);
            if (association.HasQueued(streamId))
                StartOutbound(remoteAddress, association, streamId);
        }

        private void LogRunStopped(Address remoteAddress, ArteryStreamId streamId, Exception? cause, bool shutDown)
        {
            switch (cause)
            {
                case null:
                    _log.Debug("Artery {0} outbound stream to [{1}] completed.", streamId, remoteAddress);
                    break;
                case OutboundStreamStoppedException stop when !shutDown:
                    _log.Log(stop.LogLevel, "Artery {0} outbound stream to [{1}] stopped: {2}. Queued messages are dropped; " +
                        "the next send starts it again.", new object[] { streamId, remoteAddress, stop.Message });
                    break;
                case HandshakeTimeoutException when !shutDown:
                    _log.Warning("Artery {0} outbound stream to [{1}] stopped: {2} Queued messages are dropped; " +
                        "the next send starts it again.", streamId, remoteAddress, cause.Message);
                    break;
                default:
                    if (shutDown)
                        _log.Debug(cause, "Artery {0} outbound stream to [{1}] stopped during shutdown.", streamId, remoteAddress);
                    else
                        _log.Warning(cause, "Artery {0} outbound stream to [{1}] failed. Queued messages are dropped; " +
                            "the next send starts it again.", streamId, remoteAddress);
                    break;
            }
        }


        /// <summary>
        /// Called when an outbound TCP connection is established: ends the reconnect-log cadence for
        /// the stream and, after a real outage, reports the recovery once at INFO.
        /// </summary>
        private void ReportOutboundConnectionEstablished(Association association, ArteryStreamId streamId, Address remoteAddress)
        {
            var failedAttempts = association.ResetOutboundRestartFaults(streamId);
            association.EndOutage();
            if (failedAttempts > 0)
                _log.Info(
                    "Artery {0} outbound connection to [{1}] reconnected after {2} failed attempt(s).",
                    streamId, remoteAddress, failedAttempts);
        }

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
        /// <see cref="RunOrdinaryLanes"/>): chains every segment of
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
        /// Used by the up-front materialize guards (<see cref="RunOrdinaryLanes"/>,
        /// <see cref="RunOutbound"/>) precisely BECAUSE it excludes that broader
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
