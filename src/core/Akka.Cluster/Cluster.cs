//-----------------------------------------------------------------------
// <copyright file="Cluster.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Internal;
using Akka.Configuration;
using Akka.Event;
using Akka.Remote;
using Akka.Util;
using Akka.Util.Internal;

namespace Akka.Cluster
{
    /// <summary>
    /// This class represents an <see cref="ActorSystem"/> provider used to create the cluster extension.
    /// </summary>
    public class ClusterExtension : ExtensionIdProvider<Cluster>
    {
        /// <summary>
        /// Creates the cluster extension using a given actor system.
        /// </summary>
        /// <param name="system">The actor system to use when creating the extension.</param>
        /// <returns>The extension created using the given actor system.</returns>
        public override Cluster CreateExtension(ExtendedActorSystem system)
        {
            return new Cluster((ActorSystemImpl)system);
        }
    }

    /// <summary>
    /// <para>
    /// This class represents an <see cref="ActorSystem"/> extension used to create, monitor and manage
    /// a cluster of member nodes hosted within the actor system.
    /// </para>
    /// <para>
    /// Each cluster <see cref="Akka.Cluster.Member"/> is identified by its <see cref="Akka.Actor.Address"/>
    /// and the cluster address of this actor system is <see cref="SelfAddress"/>. A member also has a
    /// <see cref="Akka.Cluster.MemberStatus">status</see>; initially <see cref="Akka.Cluster.MemberStatus.Joining"/>
    /// followed by <see cref="Akka.Cluster.MemberStatus.Up"/>.
    /// </para>
    /// </summary>
    public class Cluster : IExtension
    {
        private const string RemovedAutoDownConfigPath = "akka.cluster.auto-down-unreachable-after";

        /// <summary>
        /// Retrieves the extension from the specified actor system.
        /// </summary>
        /// <param name="system">The actor system from which to retrieve the extension.</param>
        /// <returns>The extension retrieved from the given actor system.</returns>
        public static Cluster Get(ActorSystem system)
        {
            return system.WithExtension<Cluster, ClusterExtension>();
        }

        static Cluster()
        {
            bool GetAssertInvariants()
            {
                var isOn = Environment.GetEnvironmentVariable("AKKA_CLUSTER_ASSERT")?.ToLowerInvariant();
                return isOn switch
                {
                    "on" => true,
                    _ => false
                };
            }

            IsAssertInvariantsEnabled = GetAssertInvariants();
        }

        /// <summary>
        /// Debug setting for internal purposes.
        /// </summary>
        internal static bool IsAssertInvariantsEnabled
        {
            get;
        }

        /// <summary>
        /// The settings for the cluster.
        /// </summary>
        public ClusterSettings Settings { get; }

        /// <summary>
        /// The current unique address for the cluster, which includes the UID.
        /// </summary>
        public UniqueAddress SelfUniqueAddress { get; }

        /// <summary>
        /// Used to retain the <see cref="InfoLogger"/> instance that decorates the cluster.
        /// </summary>
        internal InfoLogger CurrentInfoLogger { get; }

        /// <summary>
        /// Initializes a new instance of the <see cref="Cluster"/> class.
        /// </summary>
        /// <param name="system">The actor system that hosts the cluster.</param>
        /// <exception cref="ConfigurationException">
        /// This exception is thrown if the <paramref name="system"/> does not have a <see cref="ClusterActorRefProvider"/> enabled in the configuration.
        /// </exception>
        public Cluster(ActorSystemImpl system)
        {
            System = system;
            Settings = new ClusterSettings(system.Settings.Config, system.Name);

            if (system.Provider is not IClusterActorRefProvider provider)
                throw new ConfigurationException(
                    $"ActorSystem {system} needs to have a 'IClusterActorRefProvider' enabled in the configuration, currently uses {system.Provider.GetType().FullName}");
            SelfUniqueAddress = new UniqueAddress(provider.Transport.DefaultAddress, AddressUidExtension.Uid(system));

            _log = Logging.GetLogger(system, "Cluster");

            if (system.Settings.Config.HasPath(RemovedAutoDownConfigPath)
                && system.Settings.Config.GetTimeSpanWithOffSwitch(RemovedAutoDownConfigPath) is not null)
            {
                _log.Warning(
                    "`akka.cluster.auto-down-unreachable-after` was removed in Akka.NET v1.6 and is ignored. " +
                    "The active downing provider is [{0}]{1}. " +
                    "See https://getakka.net/articles/clustering/split-brain-resolver.html for more details.",
                    Settings.DowningProviderType.Name,
                    Settings.DowningProviderType == typeof(NoDowning) ? ", so unreachable members are never downed automatically" : string.Empty);
            }

            // The V2 row only takes over when the serialization-v2 switch is on and no pin keeps the legacy serializer.
            WarnWhenLegacyHeartbeatIsIgnoredByV2(_log, Settings.UseLegacyHeartbeatMessage,
                system.Serialization.FindSerializerForType(typeof(ClusterHeartbeatSender.Heartbeat)).Identifier == Serialization.ClusterMessagePackSerializer.SerializerId);


            CurrentInfoLogger = new InfoLogger(_log, Settings, SelfAddress);

            LogInfo("Starting up...");

            FailureDetector = new DefaultFailureDetectorRegistry<Address>(() => FailureDetectorLoader.Load(Settings.FailureDetectorImplementationClass, Settings.FailureDetectorConfig,
                system));

            Scheduler = CreateScheduler(system);

            // it has to be lazy - otherwise if downing provider will init a cluster itself, it will deadlock
            _downingProvider = new Lazy<IDowningProvider>(() => Akka.Cluster.DowningProvider.Load(Settings.DowningProviderType, system, this), LazyThreadSafetyMode.ExecutionAndPublication);

            //create supervisor for daemons under path "/system/cluster"
            _clusterDaemons = system.SystemActorOf(Props.Create(() => new ClusterDaemon(Settings)).WithDeploy(Deploy.Local), "cluster");

            // Fire-and-forget: kick off non-blocking initialization of the cluster daemon tree. The
            // daemon creates its children on receipt of this Init and hands the resolved core-daemon
            // ref back via SetClusterCoreRef (which logs "Started up successfully"). The constructor
            // must NEVER wait on that round-trip - see the XML doc on ClusterCore; a blocking ask
            // here deadlocked small dispatcher pools for a decade.
            _clusterDaemons.Tell(new InternalClusterAction.Init(this));

            _readView = new ClusterReadView(this);

            system.RegisterOnTermination(Shutdown);
        }

        /// <summary>
        /// INTERNAL API. The V2 Cluster serializer always writes the current heartbeat manifests, so
        /// <c>use-legacy-heartbeat-message</c> only affects the legacy serializer. Say so once when both are on.
        /// </summary>
        internal static void WarnWhenLegacyHeartbeatIsIgnoredByV2(ILoggingAdapter log, bool useLegacyHeartbeatMessage, bool v2WritesHeartbeats)
        {
            if (useLegacyHeartbeatMessage && v2WritesHeartbeats)
            {
                log.Warning(
                    "akka.cluster.use-legacy-heartbeat-message is ignored for Cluster heartbeats because they are serialized by the " +
                    "V2 Cluster serializer (id 45), which always writes the current heartbeat manifests.");
            }
        }

        /// <summary>
        /// Subscribe to one or more cluster domain events.
        /// </summary>
        /// <param name="subscriber">The actor who'll receive the cluster domain events</param>
        /// <param name="to"><see cref="ClusterEvent.IClusterDomainEvent"/> subclasses</param>
        /// <remarks>A snapshot of <see cref="ClusterEvent.CurrentClusterState"/> will be sent to <paramref name="subscriber"/> as the first message</remarks>
        public void Subscribe(IActorRef subscriber, params Type[] to)
        {
            Subscribe(subscriber, ClusterEvent.SubscriptionInitialStateMode.InitialStateAsSnapshot, to);
        }

        /// <summary>
        /// Subscribe to one or more cluster domain events.
        /// </summary>
        /// <param name="subscriber">The actor who'll receive the cluster domain events</param>
        /// <param name="initialStateMode">
        /// If set to <see cref="ClusterEvent.SubscriptionInitialStateMode.InitialStateAsEvents"/>, then the events corresponding to the current state
        /// are sent to <paramref name="subscriber"/> to mimic what it would have seen if it were listening to the events when they occurred in the past.
        ///
        /// If set to <see cref="ClusterEvent.SubscriptionInitialStateMode.InitialStateAsSnapshot"/>, then a snapshot of
        /// <see cref="ClusterEvent.CurrentClusterState"/> will be sent to <paramref name="subscriber"/> as the first message.
        /// </param>
        /// <param name="to">An array of event types that the actor receives.</param>
        /// <exception cref="ArgumentException">
        /// This exception is thrown when the array of supplied types, <paramref name="to"/>, is empty
        /// or contains types that do not implement <see cref="ClusterEvent.IClusterDomainEvent"/>.
        /// </exception>
        public void Subscribe(IActorRef subscriber, ClusterEvent.SubscriptionInitialStateMode initialStateMode, params Type[] to)
        {
            if (to.Length == 0)
                throw new ArgumentException("At least one `IClusterDomainEvent` class is required", nameof(to));
            if (!to.All(t => typeof(ClusterEvent.IClusterDomainEvent).IsAssignableFrom(t)))
                throw new ArgumentException($"Subscribe to `IClusterDomainEvent` or subclasses, was [{string.Join(", ", to.Select(c => c.Name))}]", nameof(to));

            ClusterCore.Tell(new InternalClusterAction.Subscribe(subscriber, initialStateMode, ImmutableHashSet.Create(to)));
        }

        /// <summary>
        /// Stops the specific actor from receiving all types of cluster domain events.
        /// </summary>
        /// <param name="subscriber">The actor that no longer receives cluster domain events.</param>
        public void Unsubscribe(IActorRef subscriber)
        {
            Unsubscribe(subscriber, null);
        }

        /// <summary>
        /// Stops the specific actor from receiving a specific type of cluster domain event.
        /// </summary>
        /// <param name="subscriber">The actor that no longer receives cluster domain events.</param>
        /// <param name="to">The event type that the actor no longer receives.</param>
        public void Unsubscribe(IActorRef subscriber, Type to)
        {
            ClusterCore.Tell(new InternalClusterAction.Unsubscribe(subscriber, to));
        }

        /// <summary>
        /// Sends the current (full) state of the cluster to the specified actor.
        /// If you want this to happen periodically, you can use the <see cref="Scheduler"/> to schedule
        /// a call to this method. You can also call <see cref="State"/> directly for this information.
        /// </summary>
        /// <param name="receiver">The actor that receives the current cluster state.</param>
        public void SendCurrentClusterState(IActorRef receiver)
        {
            ClusterCore.Tell(new InternalClusterAction.SendCurrentClusterState(receiver));
        }

        /// <summary>
        /// Try to join this cluster node specified by <paramref name="address"/>.
        /// A <see cref="Join"/> command is sent to the node to join.
        ///
        /// An actor system can only join a cluster once. Additional attempts will be ignored.
        /// When it has successfully joined it must be restarted to be able to join another
        /// cluster or to join the same cluster again.
        /// </summary>
        /// <param name="address">The address of the node we want to join.</param>
        public void Join(Address address)
        {
            ClusterCore.Tell(new ClusterUserAction.JoinTo(FillLocal(address)));
        }

        /// <summary>
        /// Try to asynchronously join this cluster node specified by <paramref name="address"/>.
        /// A <see cref="Join"/> command is sent to the node to join. Returned task will be completed
        /// once current cluster node will be moved into <see cref="MemberStatus.Up"/> state,
        /// or cancelled when provided <paramref name="token"/> cancellation triggers. Cancelling this
        /// token doesn't prevent current node from joining the cluster, therefore a manuall
        /// call to <see cref="Leave(Address)"/>/<see cref="LeaveAsync()"/> may still be required in order to
        /// leave the cluster gracefully.
        ///
        /// An actor system can only join a cluster once. Additional attempts will be ignored.
        /// When it has successfully joined it must be restarted to be able to join another
        /// cluster or to join the same cluster again.
        ///
        /// Once cluster has been shutdown, <see cref="JoinAsync"/> will always fail until an entire
        /// actor system is manually restarted.
        /// </summary>
        /// <param name="address">The address of the node we want to join.</param>
        /// <param name="token">An optional cancellation token used to cancel returned task before it completes.</param>
        /// <returns>Task which completes, once current cluster node reaches <see cref="MemberStatus.Up"/> state.</returns>
        public Task JoinAsync(Address address, CancellationToken token = default)
        {
            if (_isTerminated.Value)
                throw new ClusterJoinFailedException("Cluster has already been terminated");

            if (IsUp)
                return Task.CompletedTask;

            var completion = new TaskCompletionSource<NotUsed>(TaskCreationOptions.RunContinuationsAsynchronously);

            if (token != default)
            {
                token.Register(() =>
                {
                    completion.TrySetException(new ClusterJoinFailedException(
                        $"Node has not managed to join the cluster using provided address: {address}"));
                });
            }

            RegisterOnMemberUp(() =>
            {
                completion.TrySetResult(NotUsed.Instance);
            });

            Join(address);

            return completion.Task;
        }

        private Address FillLocal(Address address)
        {
            // local address might be used if grabbed from IActorRef.Path.Address
            if (address.HasLocalScope && address.System == SelfAddress.System)
            {
                return SelfAddress;
            }
            else
            {
                return address;
            }
        }

        /// <summary>
        /// Joins the specified seed nodes without defining them in config.
        /// Especially useful from tests when Addresses are unknown before startup time.
        ///
        /// An actor system can only join a cluster once. Additional attempts will be ignored.
        /// When it has successfully joined it must be restarted to be able to join another
        /// cluster or to join the same cluster again.
        /// </summary>
        /// <param name="seedNodes">The seed-node addresses used to join the cluster.</param>
        public void JoinSeedNodes(IEnumerable<Address> seedNodes)
        {
            ClusterCore.Tell(
                new InternalClusterAction.JoinSeedNodes(seedNodes.Select(FillLocal).ToImmutableList()));
        }

        /// <summary>
        /// Joins the specified seed nodes without defining them in config.
        /// Especially useful from tests when Addresses are unknown before startup time.
        /// Returns a task, which completes once current cluster node has successfully joined the cluster
        /// or which cancels, when a cancellation <paramref name="token"/> has been cancelled. Cancelling this
        /// token doesn't prevent current node from joining the cluster, therefore a manuall
        /// call to <see cref="Leave(Address)"/>/<see cref="LeaveAsync()"/> may still be required in order to
        /// leave the cluster gracefully.
        ///
        /// An actor system can only join a cluster once. Additional attempts will be ignored.
        /// When it has successfully joined it must be restarted to be able to join another
        /// cluster or to join the same cluster again.
        ///
        /// Once cluster has been shutdown, <see cref="JoinSeedNodesAsync"/> will always fail until an entire
        /// actor system is manually restarted.
        /// </summary>
        /// <param name="seedNodes">The seed-node addresses used to join the cluster.</param>
        /// <param name="token">A token that can cancel the asynchronous join operation.</param>
        public Task JoinSeedNodesAsync(IEnumerable<Address> seedNodes, CancellationToken token = default)
        {
            if (_isTerminated.Value)
                throw new ClusterJoinFailedException("Cluster has already been terminated");

            if (IsUp)
                return Task.CompletedTask;

            var completion = new TaskCompletionSource<NotUsed>(TaskCreationOptions.RunContinuationsAsynchronously);
            var nodes = seedNodes.ToList();

            if (token != default)
            {
                token.Register(() =>
                {
                    completion.TrySetException(new ClusterJoinFailedException(
                        $"Node has not managed to join the cluster using provided addresses: [{string.Join(",", nodes)}]"));
                });
            }

            RegisterOnMemberUp(() =>
            {
                completion.TrySetResult(NotUsed.Instance);
            });

            JoinSeedNodes(nodes);

            return completion.Task;
        }

        /// <summary>
        /// Sends a command to issue state transition to LEAVING for the node specified by <paramref name="address"/>.
        /// The member will go through the status changes <see cref="MemberStatus.Leaving"/> (not published to
        /// subscribers) followed by <see cref="MemberStatus.Exiting"/> and finally <see cref="MemberStatus.Removed"/>.
        ///
        /// Note that this command can be issued to any member in the cluster, not necessarily the
        /// one that is leaving. The cluster extension, but not the actor system, of the leaving member will be shutdown after
        /// the leader has changed status of the member to <see cref="MemberStatus.Exiting"/>. Thereafter the member will be
        /// removed from the cluster. Normally this is handled automatically, but in case of network failures during
        /// this process it might still be necessary to set the node's status to <see cref="MemberStatus.Down"/> in order
        /// to complete the removal.
        /// </summary>
        /// <param name="address">The address of the node leaving the cluster.</param>
        public void Leave(Address address) => Leave(address, null);

#nullable enable annotations
        /// <summary>Request a graceful departure with a reason for local diagnostic readers.</summary>
        public void Leave(Address address, string? reason)
        {
            var target = FillLocal(address);
            if (target == SelfAddress)
            {
                LeaveSelf(MembershipRequestSource.Api, reason);
            }
            else
            {
                PublishRequest(target, MembershipOperation.Leave, MembershipRequestSource.Api, reason);
                ClusterCore.Tell(new ClusterUserAction.Leave(target));
            }
        }

        /// <summary>
        /// Causes the CURRENT node, i.e. the one calling this function, to leave the cluster.
        ///
        /// Once the returned <see cref="Task"/> completes, it means that the member has successfully been removed
        /// from the cluster.
        /// </summary>
        /// <returns>A <see cref="Task"/> that will return upon the current node being removed from the cluster.</returns>
        public Task LeaveAsync()
        {
            return LeaveSelf(MembershipRequestSource.Api);
        }

        /// <summary>
        /// Causes the CURRENT node, i.e. the one calling this function, to leave the cluster.
        ///
        /// Once the returned <see cref="Task"/> completes in completed or cancelled state, it means that the member has successfully been removed
        /// from the cluster or cancellation token cancelled the task.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token to cancel awaiting.</param>
        /// <returns>A <see cref="Task"/> that will return upon the current node being removed from the cluster, or if await was cancelled.</returns>
        /// <remarks>
        /// The cancellation token doesn't cancel leave from the cluster, it only lets to give up on awaiting (by timeout for example).
        /// </remarks>
        public Task LeaveAsync(CancellationToken cancellationToken)
        {
            return LeaveSelf(MembershipRequestSource.Api).WithCancellation(cancellationToken);
        }

        private Task _leaveTask;

        internal Task LeaveSelf(MembershipRequestSource source, string? reason = null)
        {
            var tcs = new TaskCompletionSource<object>();
            var leaveTask = Interlocked.CompareExchange(ref _leaveTask, tcs.Task, null);

            // It's assumed here that once the member left the cluster, it won't get back again.
            // So, the member removal event being memoized in TaskCompletionSource and never reset.
            if (leaveTask == null)
            {
                // Subscribe to MemberRemoved events. Only the call that wins the CAS above needs to
                // do this -- every later call returns the same memoized task.
                _clusterDaemons.Tell(new InternalClusterAction.AddOnMemberRemovedListener(() =>
                {
                    tcs.TrySetResult(null);
                }));
            }

            // Send the leave message on every call, outside the CAS-guarded block above, so that a
            // later LeaveAsync()/Leave() re-sends it. A single Leave can be lost in the field (most
            // notably while the core daemon is still starting up -- see the comment on ClusterCore),
            // and without a retry that loss used to wedge every subsequent LeaveAsync() call for the
            // lifetime of the process, since the task was already memoized above. Re-sending is safe:
            // ClusterCoreDaemon.Leaving(address) is idempotent for a member that isn't
            // Joining/WeaklyUp/Up, so a Leave that arrives after the member already left is a no-op.
            PublishRequest(SelfAddress, MembershipOperation.Leave, source, reason);
            ClusterCore.Tell(new ClusterUserAction.Leave(SelfAddress));

            return leaveTask ?? tcs.Task;
        }

        /// <summary>
        /// Sends a command to DOWN the node specified by <paramref name="address"/>.
        ///
        /// When a member is considered by the failure detector to be unreachable the leader is not
        /// allowed to perform its duties, such as changing status of new joining members to <see cref="MemberStatus.Up"/>.
        /// The status of the unreachable member must be changed to <see cref="MemberStatus.Down"/>, which can be done with
        /// this method.
        /// </summary>
        /// <param name="address">The address of the node we're going to mark as <see cref="MemberStatus.Down"/></param>
        public void Down(Address address) => Down(address, null);

        /// <summary>Request downing with a reason for local diagnostic readers.</summary>
        public void Down(Address address, string? reason) => Down(address, MembershipRequestSource.Api, reason);

        internal void Down(UniqueAddress node, MembershipRequestSource source) =>
            Down(node.Address, source, incarnation: node);

        internal void Down(Address address, MembershipRequestSource source, string? reason = null,
            UniqueAddress? incarnation = null)
        {
            var target = FillLocal(address);
            PublishRequest(target, MembershipOperation.Down, source, reason, incarnation);
            ClusterCore.Tell(new ClusterUserAction.Down(target));
        }

        private static Member? FindMember(ImmutableSortedSet<Member> members, Address target, UniqueAddress? incarnation)
        {
            // The set is ordered by unique address. Never fall back to a replacement at the same address.
            if (incarnation is not null)
                return members.TryGetValue(Member.Removed(incarnation), out var match) ? match : null;

            foreach (var candidate in members)
            {
                if (candidate.Address == target)
                    return candidate;
            }

            return null;
        }

        private void PublishRequest(Address target, MembershipOperation operation, MembershipRequestSource source,
            string? reason, UniqueAddress? incarnation = null)
        {
            var state = State;
            var member = FindMember(state.Members, target, incarnation);

            System.EventStream.Publish(new MembershipChangeRequested(SelfUniqueAddress, target, member,
                member == null ? null : !state.Unreachable.Contains(member), operation, source, reason));
        }
#nullable restore annotations

        /// <summary>
        /// Registers the supplied callback to run once when the current cluster member is <see cref="MemberStatus.Up"/>.
        /// Typically used together with configuration option 'akka.cluster.min-nr-of-members' to defer some action,
        /// such as starting actors, until the cluster has reached a certain size.
        /// </summary>
        /// <param name="callback">The callback that is run whenever the current member achieves a status of <see cref="MemberStatus.Up"/></param>
        public void RegisterOnMemberUp(Action callback)
        {
            if (IsUp)
                callback();
            else
                _clusterDaemons.Tell(new InternalClusterAction.AddOnMemberUpListener(callback));
        }

        /// <summary>
        /// Registers the supplied callback to run once when the current cluster member is <see cref="MemberStatus.Removed"/>.
        ///
        /// Typically used in combination with <see cref="Leave(Address)"/> and <see cref="ActorSystem.Terminate"/>.
        /// </summary>
        /// <param name="callback">The callback that is run once when the current member achieves a status of <see cref="MemberStatus.Removed"/></param>
        public void RegisterOnMemberRemoved(Action callback)
        {
            if (IsTerminated)
                callback();
            else
                _clusterDaemons.Tell(new InternalClusterAction.AddOnMemberRemovedListener(callback));
        }

        /// <summary>
        /// Generates the remote actor path by replacing the <see cref="ActorPath.Address"/> in the RootActorPath for the given
        /// ActorRef with the cluster's <see cref="SelfAddress"/>, unless address' host is already defined
        /// </summary>
        /// <param name="actorRef">An <see cref="IActorRef"/> belonging to the current node.</param>
        /// <returns>The absolute remote <see cref="ActorPath"/> of <paramref name="actorRef"/>.</returns>
        public ActorPath RemotePathOf(IActorRef actorRef)
        {
            var path = actorRef.Path;
            if (!string.IsNullOrEmpty(path.Address.Host))
            {
                return path;
            }
            else
            {
                return (new RootActorPath(path.Root.Address
                    .WithProtocol(SelfAddress.Protocol)
                    .WithSystem(SelfAddress.System)
                    .WithHost(SelfAddress.Host)
                    .WithPort(SelfAddress.Port)) / string.Join("/", path.Elements)).WithUid(path.Uid);
            }
        }

        /// <summary>
        /// The address of this cluster member.
        /// </summary>
        public Address SelfAddress
        {
            get { return SelfUniqueAddress.Address; }
        }

        /// <summary>
        /// The roles that this cluster member is currently a part.
        /// </summary>
        public ImmutableHashSet<string> SelfRoles
        {
            get { return Settings.Roles; }
        }

        /// <summary>
        /// The current snapshot state of the cluster.
        /// </summary>
        public ClusterEvent.CurrentClusterState State { get { return _readView._state; } }

        /// <summary>
        /// Access to the current member info for this node.
        /// </summary>
        public Member SelfMember => _readView.Self;

        private readonly AtomicBoolean _isTerminated = new(false);

        /// <summary>
        /// Determine whether or not this cluster instance has been shutdown.
        /// </summary>
        public bool IsTerminated { get { return _isTerminated.Value; } }

        /// <summary>
        /// Determine whether the cluster is in the UP state.
        /// </summary>
        public bool IsUp => SelfMember.Status is MemberStatus.Up or MemberStatus.WeaklyUp;

        /// <summary>
        /// The underlying <see cref="ActorSystem"/> supported by this plugin.
        /// </summary>
        public ExtendedActorSystem System { get; }

        private readonly Lazy<IDowningProvider> _downingProvider;
        private readonly ILoggingAdapter _log;
        private readonly ClusterReadView _readView;

        /// <summary>
        /// The internal read view that supplies the cluster's locally observed state.
        /// </summary>
        internal ClusterReadView ReadView { get { return _readView; } }

        /// <summary>
        /// The set of failure detectors used for monitoring one or more nodes in the cluster.
        /// </summary>
        public DefaultFailureDetectorRegistry<Address> FailureDetector { get; }

        /// <summary>
        /// The downing provider used to execute automatic downing inside Akka.Cluster.
        /// </summary>
        public IDowningProvider DowningProvider => _downingProvider.Value;

        // ========================================================
        // ===================== WORK DAEMONS =====================
        // ========================================================

        /// <summary>
        /// The scheduler used for cluster operations.
        /// </summary>
        internal IScheduler Scheduler { get; }

        private static IScheduler CreateScheduler(ActorSystem system)
        {
            return system.Scheduler;
        }

        /// <summary>
        /// INTERNAL API.
        ///
        /// Shuts down all connections to other members, the cluster daemon and the periodic gossip and cleanup tasks.
        /// This should not be called directly by the user
        ///
        /// The user can issue a <see cref="Leave(Address)"/> command which will tell the node
        /// to go through graceful handoff process <c>LEAVE -> EXITING ->  REMOVED -> SHUTDOWN</c>.
        /// </summary>
        internal void Shutdown()
        {
            if (_isTerminated.CompareAndSet(false, true))
            {
                LogInfo("Shutting down...");
                System.Stop(_clusterDaemons);

                _readView?.Dispose();

                LogInfo("Successfully shut down");
            }
        }

        private readonly IActorRef _clusterDaemons;

        /// <summary>
        /// INTERNAL API.
        ///
        /// Confirms that the <see cref="ClusterCoreSupervisor"/> has finished creating the
        /// core-daemon actor tree, and emits the "Started up successfully" log line. The resolved
        /// ref is intentionally not retained: <see cref="ClusterCore"/> always targets
        /// <c>/system/cluster</c> instead, for the reasons documented there.
        /// </summary>
        /// <param name="clusterCore">The resolved cluster core daemon (not stored; kept as a parameter so the call site stays unchanged).</param>
        internal void SetClusterCoreRef(IActorRef clusterCore)
        {
            LogInfo("Started up successfully");
        }

        /// <summary>
        /// INTERNAL API.
        ///
        /// The actor that all cluster commands (Subscribe, Join, Leave, Down, ...) are sent to.
        /// <para>
        /// Always <c>/system/cluster</c> (the <see cref="ClusterDaemon"/>), for the entire lifetime
        /// of the extension. This getter used to switch to a direct reference to the resolved core
        /// daemon once one became available, but that broke ordering: Akka's FIFO delivery guarantee
        /// holds only per (sender, receiver) pair, and re-targeting mid-stream changes the receiver
        /// between two sends from the same caller. A caller that issued a <c>Join</c> before the
        /// switch and a <c>Leave</c> right after it (no <c>await</c> in between) could have the two
        /// commands ride different mailboxes for part of the trip and arrive at the core daemon
        /// out of order. <see cref="ClusterCoreDaemon"/>'s <c>Uninitialized</c> behavior does not
        /// handle <see cref="ClusterUserAction.Leave"/> or <see cref="ClusterUserAction.Down"/>, so a
        /// reordered <c>Leave</c> was silently dead-lettered instead of applied -- and because
        /// <c>LeaveSelf</c> used to send its <c>Leave</c> only once, that loss was unrecoverable for
        /// the life of the process. Keeping the receiver fixed at <c>/system/cluster</c> restores the
        /// FIFO guarantee for everything a user can issue, at the cost of two extra local mailbox
        /// hops on what is a low-traffic control plane (a handful of subscriptions at startup, one
        /// join, one leave). Peer gossip, <c>ExitingConfirmed</c>, and heartbeats are unaffected --
        /// they address the daemon actors directly by path, not through this getter.
        /// </para>
        /// <para>
        /// This getter is unconditionally non-blocking and never returns null: until
        /// <see cref="InternalClusterAction.Init"/> has been processed, sends are buffered by
        /// <see cref="ClusterDaemon"/>'s stash and forwarded on once initialized. It never issues an
        /// <c>Ask</c>. A blocking implementation here -- an <c>Ask</c> bounded by
        /// <c>akka.actor.creation-timeout</c> -- deadlocked small dispatcher pools for a decade: an
        /// actor spawned during startup that reached this getter parked the only thread the daemon
        /// needed in order to reply, the ask timed out, and the timeout handler shut a healthy node
        /// down. <c>ClusterStartupFuzzSpec</c> is the regression gate for that class of failure.
        /// </para>
        /// </summary>
        internal IActorRef ClusterCore => _clusterDaemons;

        /// <summary>
        /// INTERNAL API.
        ///
        /// Used for logging important messages with the cluster's address appended.
        /// </summary>
        internal class InfoLogger
        {
            private readonly ILoggingAdapter _log;
            private readonly ClusterSettings _settings;
            private readonly Address _selfAddress;

            public InfoLogger(ILoggingAdapter log, ClusterSettings settings, Address selfAddress)
            {
                _log = log;
                _settings = settings;
                _selfAddress = selfAddress;
            }

            /// <summary>
            /// Creates an <see cref="Akka.Event.LogLevel.DebugLevel"/> log entry with the specific message.
            /// </summary>
            /// <param name="message">The message being logged.</param>
            internal void LogDebug(string message)
            {
                if (_log.IsDebugEnabled)
                    _log.Debug("Cluster Node [{0}] - {1}", _selfAddress, message);
            }

            /// <summary>
            /// Creates an <see cref="Akka.Event.LogLevel.DebugLevel"/> log entry with the specific template and arguments.
            /// </summary>
            /// <param name="template">The template being rendered and logged.</param>
            /// <param name="arg1">The argument that fills in the template placeholder.</param>
            internal void LogDebug(string template, object arg1)
            {
                if (_log.IsDebugEnabled)
                    _log.Debug("Cluster Node [{1}] - " + template, arg1, _selfAddress);
            }

            /// <summary>
            /// Creates an <see cref="Akka.Event.LogLevel.InfoLevel"/> log entry with the specific message.
            /// </summary>
            /// <param name="message">The message being logged.</param>
            internal void LogInfo(string message)
            {
                if (_settings.LogInfo)
                    _log.Info("Cluster Node [{0}] - {1}", _selfAddress, message);
            }

            /// <summary>
            /// Creates an <see cref="Akka.Event.LogLevel.InfoLevel"/> log entry with the specific template and arguments.
            /// </summary>
            /// <param name="template">The template being rendered and logged.</param>
            /// <param name="arg1">The argument that fills in the template placeholder.</param>
            internal void LogInfo(string template, object arg1)
            {
                if (_settings.LogInfo)
                    _log.Info("Cluster Node [{1}] - " + template, arg1, _selfAddress);
            }

            /// <summary>
            /// Creates an <see cref="Akka.Event.LogLevel.InfoLevel"/> log entry with the specific template and arguments.
            /// </summary>
            /// <param name="template">The template being rendered and logged.</param>
            /// <param name="arg1">The first argument that fills in the corresponding template placeholder.</param>
            /// <param name="arg2">The second argument that fills in the corresponding template placeholder.</param>
            internal void LogInfo(string template, object arg1, object arg2)
            {
                if (_settings.LogInfo)
                    _log.Info("Cluster Node [{2}] - " + template, arg1, arg2, _selfAddress);
            }

            /// <summary>
            /// Creates an <see cref="Akka.Event.LogLevel.InfoLevel"/> log entry with the specific template and arguments.
            /// </summary>
            /// <param name="template">The template being rendered and logged.</param>
            /// <param name="arg1">The first argument that fills in the corresponding template placeholder.</param>
            /// <param name="arg2">The second argument that fills in the corresponding template placeholder.</param>
            /// <param name="arg3">The third argument that fills in the corresponding template placeholder.</param>
            internal void LogInfo(string template, object arg1, object arg2, object arg3)
            {
                if (_settings.LogInfo)
                    _log.Info("Cluster Node [{3}] - " + template, arg1, arg2, arg3, _selfAddress);
            }
        }

        /// <summary>
        /// Creates an <see cref="Akka.Event.LogLevel.InfoLevel"/> log entry with the specific message.
        /// </summary>
        /// <param name="message">The message being logged.</param>
        internal void LogInfo(string message)
        {
            CurrentInfoLogger.LogInfo(message);
        }

        /// <summary>
        /// Creates an <see cref="Akka.Event.LogLevel.InfoLevel"/> log entry with the specific template and arguments.
        /// </summary>
        /// <param name="template">The template being rendered and logged.</param>
        /// <param name="arg1">The argument that fills in the template placeholder.</param>
        internal void LogInfo(string template, object arg1)
        {
            CurrentInfoLogger.LogInfo(template, arg1);
        }

        /// <summary>
        /// Creates an <see cref="Akka.Event.LogLevel.InfoLevel"/> log entry with the specific template and arguments.
        /// </summary>
        /// <param name="template">The template being rendered and logged.</param>
        /// <param name="arg1">The first argument that fills in the corresponding template placeholder.</param>
        /// <param name="arg2">The second argument that fills in the corresponding template placeholder.</param>
        internal void LogInfo(string template, object arg1, object arg2)
        {
            CurrentInfoLogger.LogInfo(template, arg1, arg2);
        }

        /// <summary>
        /// Creates an <see cref="Akka.Event.LogLevel.InfoLevel"/> log entry with the specific template and arguments.
        /// </summary>
        /// <param name="template">The template being rendered and logged.</param>
        /// <param name="arg1">The first argument that fills in the corresponding template placeholder.</param>
        /// <param name="arg2">The second argument that fills in the corresponding template placeholder.</param>
        /// <param name="arg3">The second argument that fills in the corresponding template placeholder.</param>
        internal void LogInfo(string template, object arg1, object arg2, object arg3)
        {
            CurrentInfoLogger.LogInfo(template, arg1, arg2, arg3);
        }
    }

    /// <summary>
    /// Exception thrown, when <see cref="Cluster.JoinAsync"/> or <see cref="Cluster.JoinSeedNodesAsync"/> fails to succeed.
    /// </summary>
    public class ClusterJoinFailedException : AkkaException
    {
        public ClusterJoinFailedException(string message) : base(message)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="ClusterJoinFailedException"/> class.
        /// </summary>
        /// <param name="info">The <see cref="SerializationInfo"/> that holds the serialized object data about the exception being thrown.</param>
        /// <param name="context">The <see cref="StreamingContext"/> that contains contextual information about the source or destination.</param>
        protected ClusterJoinFailedException(SerializationInfo info, StreamingContext context)
            : base(info, context)
        {
        }
    }
}
