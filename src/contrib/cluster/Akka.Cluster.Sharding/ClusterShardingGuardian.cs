//-----------------------------------------------------------------------
// <copyright file="ClusterShardingGuardian.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using Akka.Actor;
using Akka.Cluster.Sharding.Internal;
using Akka.Cluster.Tools.Singleton;
using Akka.DistributedData;
using Akka.Event;
using Akka.Pattern;

namespace Akka.Cluster.Sharding
{
    /// <summary>
    /// INTERNAL API: <see cref="ShardRegion"/> and <see cref="PersistentShardCoordinator"/> actors are created as children of this actor.
    /// </summary>
    internal sealed class ClusterShardingGuardian : ReceiveActor, IWithTimers
    {
        #region messages

        private sealed record ReplicatorTerminated(string Role, IActorRef Replicator)
            : INoSerializationVerificationNeeded;

        private sealed record RecreateReplicator(string Role) : INoSerializationVerificationNeeded;

        /// <summary>
        /// Published to the local event stream after a sharding DData replicator that stopped has been replaced.
        /// Requests sent to the old replicator, or to its path while there was no replicator, are never answered,
        /// so actors that wait for a reply without a timeout of their own have to send their request again.
        /// </summary>
        internal sealed record ReplicatorRecreated(string Role) : INoSerializationVerificationNeeded
        {
            public bool IsFor(ClusterShardingSettings settings) => Role == RoleKey(settings);
        }

        /// <summary>
        /// Internal reply indicating that a shard region or proxy has been started.
        /// </summary>
        [Serializable]
        public sealed class Started : INoSerializationVerificationNeeded
        {
            /// <summary>
            /// The actor reference of the started shard region or proxy.
            /// </summary>
            public readonly IActorRef ShardRegion;

            /// <summary>
            /// Creates a successful guardian reply for the started shard region or proxy.
            /// </summary>
            /// <param name="shardRegion">The actor reference of the started region or proxy.</param>
            public Started(IActorRef shardRegion)
            {
                ShardRegion = shardRegion;
            }
        }

        /// <summary>
        /// Internal guardian command to start a shard region for an entity type.
        /// </summary>
        [Serializable]
        public sealed class Start : INoSerializationVerificationNeeded
        {
            /// <summary>
            /// The entity type name to register with sharding.
            /// </summary>
            public readonly string TypeName;
            /// <summary>
            /// Factory that creates actor properties for an entity id.
            /// </summary>
            public readonly Func<string, Props> EntityProps;
            /// <summary>
            /// The sharding settings for the region and its coordinator.
            /// </summary>
            public readonly ClusterShardingSettings Settings;
            
            public readonly IMessageExtractor MessageExtractor;
            
            /// <summary>
            /// The allocation and rebalance strategy for shards of this entity type.
            /// </summary>
            public readonly IShardAllocationStrategy AllocationStrategy;
            /// <summary>
            /// The message sent to an entity during shard handoff to request that it stops.
            /// </summary>
            public readonly object HandOffStopMessage;

            /// <summary>
            /// Creates a guardian command containing the configuration needed to start a shard region.
            /// </summary>
            /// <param name="typeName">The entity type name to register.</param>
            /// <param name="entityProps">A factory that creates actor properties for an entity id.</param>
            /// <param name="settings">The settings for this shard region and its coordinator.</param>
            /// <param name="extractor">The functions used to extract entity ids, shard ids, and entity messages.</param>
            /// <param name="allocationStrategy">The strategy used to allocate and rebalance shards.</param>
            /// <param name="handOffStopMessage">The message sent to an entity when its shard is handed off.</param>
            /// <exception cref="ArgumentNullException">
            /// This exception is thrown when the specified <paramref name="typeName"/> or <paramref name="entityProps"/> is undefined.
            /// </exception>
            public Start(
                string typeName,
                Func<string, Props> entityProps,
                ClusterShardingSettings settings,
                IMessageExtractor extractor,
                IShardAllocationStrategy allocationStrategy,
                object handOffStopMessage)
            {
                if (string.IsNullOrEmpty(typeName)) throw new ArgumentNullException(nameof(typeName), "ClusterSharding start requires type name to be provided");

                TypeName = typeName;
                EntityProps = entityProps ?? throw new ArgumentNullException(nameof(entityProps), $"ClusterSharding start requires Props for [{typeName}] to be provided");
                Settings = settings;
                MessageExtractor = extractor;
                AllocationStrategy = allocationStrategy;
                HandOffStopMessage = handOffStopMessage;
            }
        }

        /// <summary>
        /// Internal guardian command to start a proxy for an entity type without hosting its entities on this node.
        /// </summary>
        [Serializable]
        public sealed class StartProxy : INoSerializationVerificationNeeded
        {
            /// <summary>
            /// The entity type name to register with the proxy.
            /// </summary>
            public readonly string TypeName;
            /// <summary>
            /// The sharding settings used by the proxy.
            /// </summary>
            public readonly ClusterShardingSettings Settings;

            public IMessageExtractor MessageExtractor;

            /// <summary>
            /// Creates a guardian command containing the configuration needed to start a shard proxy.
            /// </summary>
            /// <param name="typeName">The entity type name to register.</param>
            /// <param name="settings">The settings used by the proxy.</param>
            /// <param name="messageExtractor">The functions used to extract entity ids, shard ids, and entity messages.</param>
            /// <exception cref="ArgumentException">
            /// This exception is thrown when the specified <paramref name="typeName"/> is undefined.
            /// </exception>
            public StartProxy(
                string typeName,
                ClusterShardingSettings settings,
               IMessageExtractor messageExtractor)
            {
                if (string.IsNullOrEmpty(typeName)) throw new ArgumentNullException(nameof(typeName), "ClusterSharding start proxy requires type name to be provided");

                TypeName = typeName;
                Settings = settings;
                MessageExtractor = messageExtractor;
            }
        }

        #endregion

        private readonly Cluster _cluster = Cluster.Get(Context.System);
        private readonly ClusterSharding _sharding = ClusterSharding.Get(Context.System);
        private readonly ILoggingAdapter _log = Context.GetLogger();

        private readonly int _majorityMinCap = Context.System.Settings.Config.GetInt("akka.cluster.sharding.distributed-data.majority-min-cap", 0);
        private readonly Dictionary<string, RoleReplicator> _replicatorsByRole = new();

        private readonly ConcurrentDictionary<string, IActorRef> _regions;
        private readonly ConcurrentDictionary<string, IActorRef> _proxies;
        private readonly ConcurrentDictionary<IActorRef, string> _typeLookup = new();

        public ITimerScheduler Timers { get; set; }

        /// <summary>
        /// The DData replicator of one role, and what is needed to replace it when it stops. The first shard type
        /// started for the role supplies the settings, including the back-off.
        /// </summary>
        private sealed class RoleReplicator
        {
            private readonly TimeSpan _minBackoff;
            private readonly TimeSpan _maxBackoff;
            private readonly Stopwatch _uptime = new();
            private int _failures;

            public RoleReplicator(ReplicatorSettings settings, TimeSpan minBackoff)
            {
                Settings = settings;
                _minBackoff = minBackoff;
                _maxBackoff = new TimeSpan(minBackoff.Ticks * 5);
            }

            public ReplicatorSettings Settings { get; }

            /// <summary>The running replicator, or null while there is none.</summary>
            public IActorRef Current { get; private set; }

            public void Started(IActorRef replicator)
            {
                Current = replicator;
                _uptime.Restart();
            }

            /// <summary>
            /// Records that the replicator stopped and returns how long to wait before replacing it. The first
            /// replacement is immediate. If replacements keep stopping, for instance because the durable store
            /// can't be opened, the delay grows to five times the minimum plus jitter. It starts over once a
            /// replicator has run for longer than five times the minimum.
            /// </summary>
            public TimeSpan Stopped()
            {
                Current = null;
                if (_uptime.Elapsed > _maxBackoff)
                    _failures = 0;

                var delay = _failures == 0
                    ? TimeSpan.Zero
                    : BackoffSupervisor.CalculateDelay(_failures - 1, _minBackoff, _maxBackoff, 0.2);
                _failures++;
                return delay;
            }
        }

        /// <summary>
        /// Creates the guardian with the dictionaries used to track started regions and proxies.
        /// </summary>
        public ClusterShardingGuardian(
            ConcurrentDictionary<string, IActorRef> regions,
            ConcurrentDictionary<string, IActorRef> proxies)
        {
            _regions = regions;
            _proxies = proxies;
            
            Receive<Start>(start =>
            {
                try
                {
                    var settings = start.Settings;
                    var replicator = Replicator(settings);

                    IRememberEntitiesProvider rememberEntitiesStoreProvider = null;
                    if (settings.RememberEntities)
                    {
                        // with the deprecated persistence state store mode we always use the event sourced provider for shard regions
                        // and no store for coordinator (the coordinator is a PersistentActor in that case)
                        var rememberEntitiesProvider =
                          (settings.StateStoreMode == StateStoreMode.Persistence) ?
                            RememberEntitiesStore.Eventsourced : settings.RememberEntitiesStore;

                        switch (rememberEntitiesProvider)
                        {
                            case RememberEntitiesStore.DData:
                                rememberEntitiesStoreProvider = new DDataRememberEntitiesProvider(start.TypeName, settings, _majorityMinCap, replicator);
                                break;
                            case RememberEntitiesStore.Eventsourced:
                                rememberEntitiesStoreProvider = new EventSourcedRememberEntitiesProvider(start.TypeName, settings);
                                break;
                            case RememberEntitiesStore.Custom:
                                rememberEntitiesStoreProvider = new CustomStateStoreModeProvider(start.TypeName, Context.System, settings);
                                break;
                        }
                    }

                    var encName = Uri.EscapeDataString(start.TypeName);
                    var coordinatorSingletonManagerName = CoordinatorSingletonManagerName(encName);
                    var coordinatorPath = CoordinatorPath(encName);

                    var shardRegion = Context.Child(encName).GetOrElse(() =>
                    {
                        if (Equals(Context.Child(coordinatorSingletonManagerName), ActorRefs.Nobody))
                        {
                            var minBackoff = settings.TuningParameters.CoordinatorFailureBackoff;
                            var maxBackoff = new TimeSpan(minBackoff.Ticks * 5);
                            var coordinatorProps = settings.StateStoreMode == StateStoreMode.Persistence
                                ? PersistentShardCoordinator.Props(start.TypeName, settings, start.AllocationStrategy)
                                : DDataShardCoordinator.Props(start.TypeName, settings, start.AllocationStrategy, replicator, _majorityMinCap, rememberEntitiesStoreProvider);

                            var singletonProps = BackoffSupervisor.Props(
                                Backoff.OnStop(
                                    childProps: coordinatorProps,
                                    childName: "coordinator",
                                    minBackoff: minBackoff,
                                    maxBackoff: maxBackoff,
                                    randomFactor: 0.2,
                                    maxNrOfRetries: -1)
                                .WithFinalStopMessage(m => m is ShardCoordinator.Terminate))
                                .WithDeploy(Deploy.Local);

                            var singletonSettings = settings.CoordinatorSingletonSettings.WithSingletonName("singleton").WithRole(settings.Role);
                            Context.ActorOf(ClusterSingletonManager.Props(singletonProps, ShardCoordinator.Terminate.Instance, singletonSettings).WithDispatcher(Context.Props.Dispatcher), coordinatorSingletonManagerName);
                        }
                        return Context.ActorOf(ShardRegion.Props(
                            typeName: start.TypeName,
                            entityProps: start.EntityProps,
                            settings: settings,
                            coordinatorPath: coordinatorPath,
                            messageExtractor: start.MessageExtractor,
                            handOffStopMessage: start.HandOffStopMessage,
                            rememberEntitiesStoreProvider)
                            .WithDispatcher(Context.Props.Dispatcher), encName);
                    });

                    _regions.TryAdd(start.TypeName, shardRegion);
                    _typeLookup.TryAdd(shardRegion, start.TypeName);
                    Context.Watch(shardRegion);
                    Sender.Tell(new Started(shardRegion));
                }
                catch (Exception ex)
                {
                    //TODO: JVM version matches NonFatal. Can / should we do something similar?
                    // don't restart
                    // could be invalid ReplicatorSettings, or InvalidActorNameException
                    // if it has already been started
                    Sender.Tell(new Status.Failure(ex));
                }
            });

            Receive<StartProxy>(startProxy =>
            {
                try
                {
                    var settings = startProxy.Settings;
                    var encName = Uri.EscapeDataString(startProxy.TypeName + "Proxy");
                    var coordinatorPath = CoordinatorPath(Uri.EscapeDataString(startProxy.TypeName));
                    var shardRegion = Context.Child(encName).GetOrElse(() => Context.ActorOf(ShardRegion.ProxyProps(
                        typeName: startProxy.TypeName,
                        settings: settings,
                        coordinatorPath: coordinatorPath,
                        messageExtractor: startProxy.MessageExtractor)
                        .WithDispatcher(Context.Props.Dispatcher), encName));

                    _proxies.TryAdd(startProxy.TypeName, shardRegion);
                    _typeLookup.TryAdd(shardRegion, startProxy.TypeName);
                    Context.Watch(shardRegion);
                    Sender.Tell(new Started(shardRegion));
                }
                catch (Exception ex)
                {
                    //TODO: JVM version matches NonFatal. Can / should we do something similar?
                    // don't restart
                    // could be InvalidActorNameException if it has already been started
                    Sender.Tell(new Status.Failure(ex));
                }
            });

            Receive<ReplicatorTerminated>(HandleReplicatorTermination);
            Receive<RecreateReplicator>(recreate => HandleRecreateReplicator(recreate.Role));

            Receive<Terminated>(msg =>
            {
                if (!_typeLookup.TryGetValue(msg.ActorRef, out var typeName)) 
                    return;
                
                _typeLookup.TryRemove(msg.ActorRef, out _);

                if (_regions.TryGetValue(typeName, out var regionActor) && regionActor.Equals(msg.ActorRef))
                {
                    _regions.TryRemove(typeName, out _);
                    return;
                }
                
                if(_proxies.TryGetValue(typeName, out var proxyActor) && proxyActor.Equals(msg.ActorRef))
                    _proxies.TryRemove(typeName, out _);
            });

        }

        internal static ReplicatorSettings GetReplicatorSettings(ClusterShardingSettings shardingSettings)
        {
            var config = Context.System.Settings.Config.GetConfig("akka.cluster.sharding.distributed-data")
                .WithFallback(Context.System.Settings.Config.GetConfig("akka.cluster.distributed-data"));
            var configuredSettings = ReplicatorSettings.Create(config);
            var settingsWithRoles = configuredSettings.WithRole(shardingSettings.Role);
            if (shardingSettings.RememberEntities && shardingSettings.RememberEntitiesStore == RememberEntitiesStore.DData)
                return settingsWithRoles; // only enable durable keys when using DData for remember-entities
            else
                return settingsWithRoles.WithDurableKeys(ImmutableHashSet<string>.Empty);
        }

        private ICanTell Replicator(ClusterShardingSettings settings)
        {
            if (settings.StateStoreMode is StateStoreMode.DData or StateStoreMode.Custom)
            {
                // one replicator per role
                var role = RoleKey(settings);
                var name = ReplicatorName(role);
                if (!_replicatorsByRole.ContainsKey(role))
                {
                    var roleReplicator = new RoleReplicator(GetReplicatorSettings(settings), settings.TuningParameters.CoordinatorFailureBackoff);
                    _replicatorsByRole.Add(role, roleReplicator);
                    CreateReplicator(role, roleReplicator);
                }

                return Context.ActorSelection(Self.Path / name);
            }
            else
                return Context.System.DeadLetters;
        }

        private void CreateReplicator(string role, RoleReplicator roleReplicator)
        {
            var replicator = Context.ActorOf(DistributedData.Replicator.Props(roleReplicator.Settings), ReplicatorName(role));
            Context.WatchWith(replicator, new ReplicatorTerminated(role, replicator));
            roleReplicator.Started(replicator);
        }

        private void HandleReplicatorTermination(ReplicatorTerminated terminated)
        {
            if (!_replicatorsByRole.TryGetValue(terminated.Role, out var roleReplicator)
                || !terminated.Replicator.Equals(roleReplicator.Current))
                return;

            var delay = roleReplicator.Stopped();
            if (IsShuttingDown)
                return;

            if (delay == TimeSpan.Zero)
            {
                _log.Error(
                    "Cluster Sharding DData replicator [{0}] for role [{1}] terminated; recreating it at the same path",
                    terminated.Replicator.Path, DisplayRole(terminated.Role));
                HandleRecreateReplicator(terminated.Role);
            }
            else
            {
                _log.Error(
                    "Cluster Sharding DData replicator [{0}] for role [{1}] terminated again; recreating it at the same path in [{2}] ms",
                    terminated.Replicator.Path, DisplayRole(terminated.Role), (long)delay.TotalMilliseconds);
                var recreate = new RecreateReplicator(terminated.Role);
                Timers.StartSingleTimer(recreate, recreate, delay);
            }
        }

        private void HandleRecreateReplicator(string role)
        {
            if (IsShuttingDown)
                return;

            var roleReplicator = _replicatorsByRole[role];
            CreateReplicator(role, roleReplicator);
            _log.Info("Recreated Cluster Sharding DData replicator [{0}] for role [{1}]",
                roleReplicator.Current.Path, DisplayRole(role));
            Context.System.EventStream.Publish(new ReplicatorRecreated(role));
        }

        private bool IsShuttingDown =>
            _cluster.IsTerminated || CoordinatedShutdown.Get(Context.System).ShutdownReason is not null;

        private static string RoleKey(ClusterShardingSettings settings) => settings.Role ?? string.Empty;

        private static string ReplicatorName(string role) =>
            string.IsNullOrEmpty(role) ? "replicator" : Uri.EscapeDataString(role) + "Replicator";

        private static string DisplayRole(string role) => string.IsNullOrEmpty(role) ? "<all>" : role;

        private string CoordinatorPath(string encName)
        {
            return (Self.Path / CoordinatorSingletonManagerName(encName) / "singleton" / "coordinator").ToStringWithoutAddress();
        }

        private static string CoordinatorSingletonManagerName(string encName)
        {
            return encName + "Coordinator";
        }

    }
}
