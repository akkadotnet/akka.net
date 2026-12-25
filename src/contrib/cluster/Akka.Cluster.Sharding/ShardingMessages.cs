//-----------------------------------------------------------------------
// <copyright file="ShardingMessages.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Immutable;
using System.Linq;
using Akka.Actor;
using Akka.Cluster.Sharding.Serialization;
using Akka.Event;
using Akka.Serialization.V2;
using Akka.Util;

namespace Akka.Cluster.Sharding
{
    using ShardId = String;

    /// <summary>
    /// Marker interface for commands that can be sent to a <see cref="ShardRegion"/>.
    /// </summary>
    public interface IShardRegionCommand : INoSerializationVerificationNeeded { }
    
    /// <summary>
    /// Marker interface for read-only queries that can be sent to a <see cref="ShardRegion"/>.
    /// </summary>
    /// <remarks>
    /// These have no side-effects on the state of the sharding system. 
    /// </remarks>
    public interface IShardRegionQuery { }

    /// <summary>
    /// If the state of the entities are persistent you may stop entities that are not used to
    /// reduce memory consumption. This is done by the application specific implementation of
    /// the entity actors for example by defining receive timeout (<see cref="IActorContext.SetReceiveTimeout"/>).
    /// If a message is already enqueued to the entity when it stops itself the enqueued message
    /// in the mailbox will be dropped. To support graceful passivation without losing such
    /// messages the entity actor can send this <see cref="Passivate"/> message to its parent shard.
    /// If the shard starts passivation in response to this command, it sends the specified wrapped
    /// <see cref="StopMessage"/> to the entity, which is then expected to stop itself. The shard
    /// buffers incoming messages between the start of passivation and entity termination, then delivers
    /// those buffered messages to a new entity incarnation.
    ///
    /// <see cref="PoisonPill.Instance"/> is a perfectly fine <see cref="StopMessage"/>.
    /// </summary>
    [Serializable]
    public sealed class Passivate : IShardRegionCommand
    {
        /// <summary>
        /// Creates a passivation command containing the stop message that the shard sends if it starts passivation.
        /// </summary>
        /// <param name="stopMessage">The message to send to the entity to request that it stops.</param>
        public Passivate(object stopMessage)
        {
            StopMessage = stopMessage;
        }

        /// <summary>
        /// Gets the message the shard sends to the entity if it starts passivation.
        /// </summary>
        public object StopMessage { get; }
    }

    internal sealed record SupervisorStopDirectivePassivation(IActorRef Child, string Reason, Exception LastCause) : IShardRegionCommand;
    
    /// <summary>
    /// Send this message to a <see cref="ShardRegion"/> to request handoff of its hosted shards and then
    /// stop the region. The region stops after its shards and buffered messages are drained, but its
    /// graceful-shutdown timeout can stop it while some shards or buffered messages remain. You can
    /// <see cref="ICanWatch.Watch"/> the region to observe termination.
    /// </summary>
    [Serializable]
    public sealed class GracefulShutdown : IShardRegionCommand
    {
        /// <summary>
        /// Singleton message requesting graceful shard handoff followed by region shutdown.
        /// </summary>
        public static readonly GracefulShutdown Instance = new();

        private GracefulShutdown()
        {
        }
    }

    [Serializable]
    internal sealed class GracefulShutdownTimeout : IShardRegionCommand
    {
        /// <summary>
        /// Internal message sent when the shard region's graceful-shutdown timeout expires.
        /// </summary>
        public static readonly GracefulShutdownTimeout Instance = new();

        private GracefulShutdownTimeout()
        {
        }
    }


    /// <summary>
    /// We must be sure that a shard is initialized before to start send messages to it.
    /// Shard could be terminated during initialization.
    /// </summary>
    [Serializable]
    internal sealed class ShardInitialized : IEquatable<ShardInitialized>, INoSerializationVerificationNeeded
    {
        /// <summary>
        /// Gets the id of the shard whose initialization completed.
        /// </summary>
        public readonly string ShardId;

        /// <summary>
        /// Creates a notification that a shard has completed initialization.
        /// </summary>
        /// <param name="shardId">The id of the initialized shard.</param>
        public ShardInitialized(string shardId)
        {
            ShardId = shardId;
        }

        #region Equals
        
        public override bool Equals(object? obj)
        {
            return Equals(obj as ShardInitialized);
        }

        public bool Equals(ShardInitialized? other)
        {
            if (ReferenceEquals(other, null)) return false;
            if (ReferenceEquals(other, this)) return true;

            return Equals(ShardId, other.ShardId);
        }
        
        public override int GetHashCode()
        {
            return ShardId.GetHashCode();
        }
        
        public override string ToString() => $"ShardInitialized({ShardId})";

        #endregion
    }

    /// <summary>
    /// Send this message to the <see cref="ShardRegion"/> actor to request for <see cref="CurrentRegions"/>,
    /// which contains the addresses of all registered regions.
    /// Intended for testing purpose to see when cluster sharding is "ready" or to monitor
    /// the state of the shard regions.
    /// </summary>
    [Serializable]
    [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.GetCurrentRegionsManifest, AllowEmpty = true)]
    public sealed class GetCurrentRegions : IShardRegionQuery, IClusterShardingSerializable, IShardingWireMessage
    {
        /// <summary>
        /// Singleton query requesting the addresses of the registered shard regions.
        /// </summary>
        public static readonly GetCurrentRegions Instance = new();

        private GetCurrentRegions()
        {
        }
        
        public override string ToString() => "GetCurrentRegions";
    }

    /// <summary>
    /// Send this message to a <see cref="ShardRegion"/> actor to determine the location and liveness
    /// of a specific entity actor in the region.
    ///
    /// Creates a <see cref="EntityLocation"/> message in response.
    /// </summary>
    /// <remarks>
    /// This is used primarily for testing and telemetry purposes.
    ///
    /// In order for this query to work, the <see cref="MessageExtractor"/> must support <see cref="ShardRegion.StartEntity"/>,
    /// which is also used when remember-entities=on.
    /// </remarks>
    public sealed class GetEntityLocation : IShardRegionQuery, INoSerializationVerificationNeeded
    {
        public GetEntityLocation(string entityId, TimeSpan timeout)
        {
            EntityId = entityId;
            Timeout = timeout;
        }

        /// <summary>
        /// The id of the entity we're searching for.
        /// </summary>
        public string EntityId { get; }
        
        /// <summary>
        /// Used to timeout the Ask{T} operation used to identify whether or not
        /// this entity actor currently exists.
        /// </summary>
        public TimeSpan Timeout { get; }
    }

    /// <summary>
    /// Response to a <see cref="GetEntityLocation"/> query.
    /// </summary>
    /// <remarks>
    /// In the event that no ShardId can be extracted for the given <see cref="EntityId"/>, we will return
    /// <see cref="string.Empty"/> and <see cref="Address.AllSystems"/> for the shard and shard region respectively.
    /// </remarks>
    public sealed class EntityLocation : INoSerializationVerificationNeeded
    {
        public EntityLocation(string entityId, string shardId, Address shardRegion, Option<IActorRef> entityRef)
        {
            EntityId = entityId;
            ShardId = shardId;
            ShardRegion = shardRegion ?? Address.AllSystems;
            EntityRef = entityRef;
        }

        /// <summary>
        /// The Id of the entity.
        /// </summary>
        public string EntityId { get; }
        
        /// <summary>
        /// The shard Id that would host this entity.
        /// </summary>
        public string ShardId { get; }
        
        /// <summary>
        /// The <see cref="ShardRegion"/> in the cluster that would host
        /// this particular entity.
        /// </summary>
        public Address ShardRegion { get; }
        
        /// <summary>
        /// Optional - a reference to this entity actor, if it's alive.
        /// </summary>
        public Option<IActorRef> EntityRef { get; }
    }

    /// <summary>
    /// Reply to <see cref="GetCurrentRegions"/>.
    /// </summary>
    [Serializable]
    [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.CurrentRegionsManifest)]
    public sealed class CurrentRegions : IClusterShardingSerializable, IEquatable<CurrentRegions>, IShardingWireMessage
    {
        /// <summary>
        /// Gets the addresses of the shard regions reported by the reply to <see cref="GetCurrentRegions"/>.
        /// </summary>
        [AkkaField(1)]
        public readonly IImmutableSet<Address> Regions;
        /// <summary>
        /// Creates a reply containing the reported shard-region addresses.
        /// </summary>
        /// <param name="regions">The addresses of the shard regions included in this reply.</param>
        public CurrentRegions(IImmutableSet<Address> regions)
        {
            Regions = regions;
        }

        #region Equals
        
        public override bool Equals(object? obj)
        {
            return Equals(obj as CurrentRegions);
        }

        public bool Equals(CurrentRegions? other)
        {
            if (ReferenceEquals(other, null)) return false;
            if (ReferenceEquals(other, this)) return true;

            return Regions.SetEquals(other.Regions);
        }
        
        public override int GetHashCode()
        {
            unchecked
            {
                int hashCode = 0;
                foreach (var s in Regions)
                    hashCode = (hashCode * 397) ^ s.GetHashCode();
                return hashCode;
            }
        }
        
        public override string ToString() => $"CurrentRegions({string.Join(", ", Regions.Select(r => $"[{r}]"))})";

        #endregion
    }

    /// <summary>
    /// Send this message to the <see cref="ShardRegion"/> actor to request for <see cref="ClusterShardingStats"/>,
    /// which contains statistics about the currently running sharded entities in the
    /// entire cluster. If the `timeout` is reached without answers from all shard regions
    /// the reply will contain an empty map of regions.
    ///
    /// Intended for testing purpose to see when cluster sharding is "ready" or to monitor
    /// the state of the shard regions.
    /// </summary>
    [Serializable]
    [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.GetClusterShardingStatsManifest)]
    public sealed class GetClusterShardingStats : IShardRegionQuery, IClusterShardingSerializable, IEquatable<GetClusterShardingStats>, IShardingWireMessage
    {
        /// <summary>
        /// The timeout for this operation.
        /// </summary>
        [AkkaField(1)]
        public readonly TimeSpan Timeout;

        /// <summary>
        /// Creates a new GetClusterShardingStats message instance.
        /// </summary>
        /// <param name="timeout">The amount of time to allow this operation to run.</param>
        public GetClusterShardingStats(TimeSpan timeout)
        {
            Timeout = timeout;
        }

        #region Equals
        
        public override bool Equals(object? obj)
        {
            return Equals(obj as GetClusterShardingStats);
        }

        public bool Equals(GetClusterShardingStats? other)
        {
            if (ReferenceEquals(other, null)) return false;
            if (ReferenceEquals(other, this)) return true;

            return Timeout.Equals(other.Timeout);
        }
        
        public override int GetHashCode()
        {
            return Timeout.GetHashCode();
        }
        
        public override string ToString() => $"GetClusterShardingStats({Timeout})";

        #endregion
    }

    /// <summary>
    /// Reply to <see cref="GetClusterShardingStats"/>, contains statistics about all the sharding regions in the cluster.
    /// </summary>
    [Serializable]
    [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.ClusterShardingStatsManifest)]
    public sealed class ClusterShardingStats : IClusterShardingSerializable, IEquatable<ClusterShardingStats>, IShardingWireMessage
    {
        /// <summary>
        /// All of the statistics for a specific shard region organized per-node.
        /// </summary>
        [AkkaField(1)]
        public readonly IImmutableDictionary<Address, ShardRegionStats> Regions;

        /// <summary>
        /// Creates a new ClusterShardingStats message.
        /// </summary>
        /// <param name="regions">The set of sharding statistics per-node.</param>
        public ClusterShardingStats(IImmutableDictionary<Address, ShardRegionStats> regions)
        {
            Regions = regions;
        }

        #region Equals
        
        public override bool Equals(object? obj)
        {
            return Equals(obj as ClusterShardingStats);
        }

        public bool Equals(ClusterShardingStats? other)
        {
            if (ReferenceEquals(other, null)) return false;
            if (ReferenceEquals(other, this)) return true;

            return Regions.Keys.SequenceEqual(other.Regions.Keys)
                && Regions.Values.SequenceEqual(other.Regions.Values);
        }
        
        public override int GetHashCode()
        {
            unchecked
            {
                int hashCode = 0;
                foreach (var r in Regions)
                    hashCode = (hashCode * 397) ^ r.Key.GetHashCode();
                return hashCode;
            }
        }
        
        public override string ToString() => $"ClusterShardingStats({string.Join(", ", Regions.Select(r => $"[{r.Key}]:[{r.Value}]"))})";

        #endregion
    }

    /// <summary>
    /// Send this message to the <see cref="ShardRegion"/> actor to request for <see cref="ShardRegionStats"/>,
    /// which contains statistics about the currently running sharded entities in the
    /// entire region.
    /// Intended for testing purpose to see when cluster sharding is "ready" or to monitor
    /// the state of the shard regions.
    ///
    /// For the statistics for the entire cluster, see <see cref="GetClusterShardingStats"/>.
    /// </summary>
    [Serializable]
    [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.GetShardRegionStatsManifest, AllowEmpty = true)]
    public sealed class GetShardRegionStats : IShardRegionQuery, IClusterShardingSerializable, IShardingWireMessage
    {
        /// <summary>
        /// Singleton query requesting allocation statistics for the shard region.
        /// </summary>
        public static readonly GetShardRegionStats Instance = new();

        private GetShardRegionStats()
        {
        }
        
        public override string ToString() => "GetShardRegionStats";
    }

    /// <summary>
    /// Entity allocation statistics for a specific shard region.
    /// </summary>
    [Serializable]
    [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.ShardRegionStatsManifest)]
    public sealed class ShardRegionStats : IClusterShardingSerializable, IEquatable<ShardRegionStats>, IShardingWireMessage
    {
        /// <summary>
        /// the region stats mapping of `ShardId` to number of entities
        /// </summary>
        [AkkaField(1)]
        public readonly IImmutableDictionary<ShardId, int> Stats;
        /// <summary>
        /// set of shards if any failed to respond within the timeout
        /// </summary>
        [AkkaField(2)]
        public readonly IImmutableSet<string> Failed;

        /// <summary>
        /// Creates a new ShardRegionStats instance.
        /// </summary>
        /// <param name="stats">the region stats mapping of `ShardId` to number of entities</param>
        [Obsolete("Use constructor with `failed` argument. Obsolete since 1.5.0-alpha1")]
        public ShardRegionStats(IImmutableDictionary<ShardId, int> stats)
            : this(stats, ImmutableHashSet<ShardId>.Empty)
        {
        }
        
        /// <summary>
        /// Creates a new ShardRegionStats instance.
        /// </summary>
        /// <param name="stats">the region stats mapping of `ShardId` to number of entities</param>
        /// <param name="failed">set of shards if any failed to respond within the timeout</param>
        public ShardRegionStats(IImmutableDictionary<ShardId, int> stats, IImmutableSet<ShardId> failed)
        {
            Stats = stats;
            Failed = failed;
        }

        #region Equals
        
        public override bool Equals(object? obj)
        {
            return Equals(obj as ShardRegionStats);
        }

        public bool Equals(ShardRegionStats? other)
        {
            if (ReferenceEquals(other, null)) return false;
            if (ReferenceEquals(other, this)) return true;

            return Stats.Keys.SequenceEqual(other.Stats.Keys)
                && Stats.Values.SequenceEqual(other.Stats.Values)
                && Failed.SetEquals(other.Failed);
        }
        
        public override int GetHashCode()
        {
            unchecked
            {
                int hashCode = 0;
                foreach (var s in Stats)
                    hashCode = (hashCode * 397) ^ s.Key.GetHashCode();
                hashCode = (hashCode * 397) ^ Failed.Count.GetHashCode();
                return hashCode;
            }
        }
        
        public override string ToString()
        {
            return $"ShardRegionStats[stats={string.Join(", ", Stats.Select(i => $"({i.Key}:{i.Value})"))}, failed={string.Join(", ", Failed)}]";
        }

        #endregion
    }

    /// <summary>
    /// Send this message to a <see cref="ShardRegion"/> actor instance to request a
    /// <see cref="CurrentShardRegionState"/> which describes the current state of the region.
    /// The state contains information about what shards are running in this region
    /// and what entities are running on each of those shards.
    /// </summary>
    [Serializable]
    [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.GetShardRegionStateManifest, AllowEmpty = true)]
    public sealed class GetShardRegionState : IShardRegionQuery, IClusterShardingSerializable, IShardingWireMessage
    {
        /// <summary>
        /// Singleton query requesting the current shard and entity state of the shard region.
        /// </summary>
        public static readonly GetShardRegionState Instance = new();

        private GetShardRegionState()
        {
        }
        
        public override string ToString() => "GetShardRegionState";
    }

    /// <summary>
    /// Reply to <see cref="GetShardRegionState"/>
    ///
    /// If gathering the shard information times out the set of shards will be empty.
    /// </summary>
    [Serializable]
    [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.CurrentShardRegionStateManifest)]
    public sealed class CurrentShardRegionState : IClusterShardingSerializable, IEquatable<CurrentShardRegionState>, IShardingWireMessage
    {
        /// <summary>
        /// Gets the shard states included in this region-state reply.
        /// </summary>
        [AkkaField(1)]
        public readonly IImmutableSet<ShardState> Shards;
        [AkkaField(2)]
        public readonly IImmutableSet<string> Failed;

        /// <summary>
        /// Creates a region-state reply with the supplied shard states and no failed shard queries.
        /// </summary>
        /// <param name="shards">The shard states gathered for the region.</param>
        [Obsolete("Use constructor with `failed` argument. Obsolete since 1.5.0-alpha1")]
        public CurrentShardRegionState(IImmutableSet<ShardState> shards)
            : this(shards, ImmutableHashSet<ShardId>.Empty)
        {
        }
        
        /// <summary>
        /// Creates a region-state reply with the gathered shard states and failed shard ids.
        /// </summary>
        /// <param name="shards">The shard states gathered successfully for the region.</param>
        /// <param name="failed">The ids of shards whose state could not be gathered.</param>
        public CurrentShardRegionState(IImmutableSet<ShardState> shards, IImmutableSet<ShardId> failed)
        {
            Shards = shards;
            Failed = failed;
        }


        #region Equals
        
        public override bool Equals(object? obj)
        {
            return Equals(obj as CurrentShardRegionState);
        }

        public bool Equals(CurrentShardRegionState? other)
        {
            if (ReferenceEquals(other, null)) return false;
            if (ReferenceEquals(other, this)) return true;

            return Shards.SetEquals(other.Shards)
                && Failed.SetEquals(other.Failed);
        }
        
        public override int GetHashCode()
        {
            unchecked
            {
                int hashCode = 0;
                foreach (var s in Shards)
                    hashCode = (hashCode * 397) ^ s.GetHashCode();
                hashCode = (hashCode * 397) ^ Failed.Count.GetHashCode();
                return hashCode;
            }
        }
        
        public override string ToString()
        {
            return $"CurrentShardRegionState[shards={string.Join(", ", Shards)}, failed={string.Join(", ", Failed)}]";
        }

        #endregion
    }


    /// <summary>
    /// Describes the entity ids reported for one shard in a <see cref="CurrentShardRegionState"/> reply.
    /// </summary>
    [Serializable]
    [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.ShardStateManifest)]
    public sealed class ShardState : IClusterShardingSerializable, IEquatable<ShardState>, IShardingWireMessage
    {
        /// <summary>
        /// Gets the id of this shard.
        /// </summary>
        [AkkaField(1)]
        public readonly string ShardId;
        /// <summary>
        /// Gets the entity ids reported for this shard.
        /// </summary>
        [AkkaField(2)]
        public readonly IImmutableSet<string> EntityIds;

        /// <summary>
        /// Creates a shard-state value from the shard id and its reported entity ids.
        /// </summary>
        /// <param name="shardId">The id of the shard.</param>
        /// <param name="entityIds">The entity ids reported as running on the shard.</param>
        public ShardState(string shardId, IImmutableSet<string> entityIds)
        {
            ShardId = shardId;
            EntityIds = entityIds;
        }

        #region Equals
        
        public override bool Equals(object? obj)
        {
            return Equals(obj as ShardState);
        }

        public bool Equals(ShardState? other)
        {
            if (ReferenceEquals(other, null)) return false;
            if (ReferenceEquals(other, this)) return true;

            return ShardId == other.ShardId
                && EntityIds.SetEquals(other.EntityIds);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hashCode = 0;
                hashCode = (hashCode * 397) ^ ShardId.GetHashCode();
                foreach (var e in EntityIds)
                    hashCode = (hashCode * 397) ^ e.GetHashCode();
                return hashCode;
            }
        }
        
        public override string ToString()
        {
            return $"ShardState[shardId={ShardId}, entityIds={string.Join(", ", EntityIds)}]";
        }

        #endregion
    }

    /// <summary>
    /// Discover if the shard region is registered with the coordinator.
    /// Not serializable as only to be sent to the local shard region
    /// Response is [[ShardRegionState]]
    /// </summary>
    internal sealed class GetShardRegionStatus : IShardRegionQuery, INoSerializationVerificationNeeded
    {
        public static readonly GetShardRegionStatus Instance = new();

        private GetShardRegionStatus()
        {
        }
    }

    /// <summary>
    /// Status of a ShardRegion. Only for local requests so not serializable.
    /// </summary>
    internal sealed class ShardRegionStatus : INoSerializationVerificationNeeded
    {
        public readonly string TypeName;
        public readonly bool RegisteredWithCoordinator;

        public ShardRegionStatus(string typeName, bool registeredWithCoordinator)
        {
            TypeName = typeName;
            RegisteredWithCoordinator = registeredWithCoordinator;
        }
    }
}
