//-----------------------------------------------------------------------
// <copyright file="ClusterShardingMessageSerializer.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Cluster.Sharding.Internal;
using Akka.Cluster.Sharding.Serialization.Proto.Msg;
using Akka.Remote.Serialization;
using Akka.Remote.Serialization.Proto.Msg;
using Akka.Serialization;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using ActorRefMessage = Akka.Remote.Serialization.Proto.Msg.ActorRefData;

namespace Akka.Cluster.Sharding.Serialization
{
    /// <summary>
    /// INTERNAL API: Protobuf serializer of Cluster.Sharding messages.
    /// </summary>
    public class ClusterShardingMessageSerializer : SerializerWithStringManifest
    {
        private static readonly byte[] Empty = Array.Empty<byte>();

        #region manifests

        internal const string ShardingEnvelopeManifest = "a";
        internal const string CoordinatorStateManifest = "AA";
        internal const string ShardRegionRegisteredManifest = "AB";
        internal const string ShardRegionProxyRegisteredManifest = "AC";
        internal const string ShardRegionTerminatedManifest = "AD";
        internal const string ShardRegionProxyTerminatedManifest = "AE";
        internal const string ShardHomeAllocatedManifest = "AF";
        internal const string ShardHomeDeallocatedManifest = "AG";

        internal const string RegisterManifest = "BA";
        internal const string RegisterProxyManifest = "BB";
        internal const string RegisterAckManifest = "BC";
        internal const string GetShardHomeManifest = "BD";
        internal const string ShardHomeManifest = "BE";
        internal const string HostShardManifest = "BF";
        internal const string ShardStartedManifest = "BG";
        internal const string BeginHandOffManifest = "BH";
        internal const string BeginHandOffAckManifest = "BI";
        internal const string HandOffManifest = "BJ";
        internal const string ShardStoppedManifest = "BK";
        internal const string GracefulShutdownReqManifest = "BL";
        internal const string RegionStoppedManifest = "BM";

        internal const string EntityStateManifest = "CA";
        internal const string EntityStartedManifest = "CB";
        internal const string EntityStoppedManifest = "CD";
        internal const string EntitiesStartedManifest = "CE";
        internal const string EntitiesStoppedManifest = "CF";

        internal const string StartEntityManifest = "EA";
        internal const string StartEntityAckManifest = "EB";

        internal const string GetShardStatsManifest = "DA";
        internal const string ShardStatsManifest = "DB";
        internal const string GetShardRegionStatsManifest = "DC";
        internal const string ShardRegionStatsManifest = "DD";
        internal const string GetClusterShardingStatsManifest = "GS"; // This is "DE" in JVM
        internal const string ClusterShardingStatsManifest = "CS"; // This is "DF" in JVM
        internal const string GetCurrentRegionsManifest = "DG";
        internal const string CurrentRegionsManifest = "DH";

        internal const string GetCurrentShardStateManifest = "FA";
        internal const string CurrentShardStateManifest = "FB";
        internal const string GetShardRegionStateManifest = "FC";
        internal const string ShardStateManifest = "FD";
        internal const string CurrentShardRegionStateManifest = "FE";

        internal const string EventSourcedRememberShardsMigrationMarkerManifest = "SM";
        internal const string EventSourcedRememberShardsState = "SS";

        #endregion

        private readonly Dictionary<string, Func<byte[], object>> _fromBinaryMap;
        private readonly WrappedPayloadSupport _payloadSupport;

        /// <summary>
        /// Initializes a new instance of the <see cref="ClusterShardingMessageSerializer"/> class.
        /// </summary>
        /// <param name="system">The actor system to associate with this serializer.</param>
        public ClusterShardingMessageSerializer(ExtendedActorSystem system) : base(system)
        {
            _payloadSupport = new WrappedPayloadSupport(system);
            _fromBinaryMap = new Dictionary<string, Func<byte[], object>>
            {
                {  ShardingEnvelopeManifest, bytes => ShardingEnvelopeFromBinary(bytes) },
                { EntityStateManifest, bytes => EntityStateFromBinary(bytes) },
                { EntityStartedManifest, bytes => EntityStartedFromBinary(bytes) },
                { EntitiesStartedManifest, bytes => EntitiesStartedFromBinary(bytes) },
                { EntityStoppedManifest, bytes => EntityStoppedFromBinary(bytes) },
                { EntitiesStoppedManifest, bytes => EntitiesStoppedFromBinary(bytes) },

                { CoordinatorStateManifest, CoordinatorStateFromBinary},
                { ShardRegionRegisteredManifest, bytes => new ShardCoordinator.ShardRegionRegistered(ActorRefMessageFromBinary(bytes)) },
                { ShardRegionProxyRegisteredManifest, bytes => new ShardCoordinator.ShardRegionProxyRegistered(ActorRefMessageFromBinary(bytes)) },
                { ShardRegionTerminatedManifest, bytes => new ShardCoordinator.ShardRegionTerminated(ActorRefMessageFromBinary(bytes)) },
                { ShardRegionProxyTerminatedManifest, bytes => new ShardCoordinator.ShardRegionProxyTerminated(ActorRefMessageFromBinary(bytes)) },
                { ShardHomeAllocatedManifest, ShardHomeAllocatedFromBinary},
                { ShardHomeDeallocatedManifest, bytes => new ShardCoordinator.ShardHomeDeallocated(ShardIdMessageFromBinary(bytes)) },

                { RegisterManifest, RegisterFromBinary },
                { RegisterProxyManifest, bytes => new ShardCoordinator.RegisterProxy(ActorRefMessageFromBinary(bytes)) },
                { RegisterAckManifest, bytes => new ShardCoordinator.RegisterAck(ActorRefMessageFromBinary(bytes)) },
                { GetShardHomeManifest, bytes => new ShardCoordinator.GetShardHome(ShardIdMessageFromBinary(bytes)) },
                { ShardHomeManifest, bytes => ShardHomeFromBinary(bytes) },
                { HostShardManifest, bytes => new ShardCoordinator.HostShard(ShardIdMessageFromBinary(bytes)) },
                { ShardStartedManifest, bytes => new ShardCoordinator.ShardStarted(ShardIdMessageFromBinary(bytes)) },
                { BeginHandOffManifest, bytes => new ShardCoordinator.BeginHandOff(ShardIdMessageFromBinary(bytes)) },
                { BeginHandOffAckManifest, bytes => new ShardCoordinator.BeginHandOffAck(ShardIdMessageFromBinary(bytes)) },
                { HandOffManifest, bytes => new ShardCoordinator.HandOff(ShardIdMessageFromBinary(bytes)) },
                { ShardStoppedManifest, bytes => new ShardCoordinator.ShardStopped(ShardIdMessageFromBinary(bytes)) },
                { GracefulShutdownReqManifest, bytes => new ShardCoordinator.GracefulShutdownRequest(ActorRefMessageFromBinary(bytes)) },
                { RegionStoppedManifest, bytes => new ShardCoordinator.RegionStopped(ActorRefMessageFromBinary(bytes)) },

                { GetShardStatsManifest, _ => Shard.GetShardStats.Instance },
                { ShardStatsManifest, bytes => ShardStatsFromBinary(bytes) },
                { GetShardRegionStatsManifest, _ => GetShardRegionStats.Instance },
                { ShardRegionStatsManifest, bytes => ShardRegionStatsFromBinary(bytes) },

                { GetClusterShardingStatsManifest, bytes => GetClusterShardingStatsFromBinary(bytes) },
                { ClusterShardingStatsManifest, bytes => ClusterShardingStatsFromBinary(bytes) },

                { GetCurrentRegionsManifest, _ => GetCurrentRegions.Instance },
                { CurrentRegionsManifest, bytes => CurrentRegionsFromBinary(bytes) },

                { StartEntityManifest, bytes => StartEntityFromBinary(bytes) },
                { StartEntityAckManifest, bytes => StartEntityAckFromBinary(bytes) },

                { GetCurrentShardStateManifest, _ => Shard.GetCurrentShardState.Instance },
                { CurrentShardStateManifest, bytes => CurrentShardStateFromBinary(bytes) },
                { GetShardRegionStateManifest, _ => GetShardRegionState.Instance },
                { ShardStateManifest, bytes => ShardStateFromBinary(bytes) },
                { CurrentShardRegionStateManifest, bytes => CurrentShardRegionStateFromBinary(bytes) },
                { EventSourcedRememberShardsMigrationMarkerManifest, _ => EventSourcedRememberEntitiesCoordinatorStore.MigrationMarker.Instance},
                { EventSourcedRememberShardsState, bytes => RememberShardsStateFromBinary(bytes) }
            };
        }

        /// <inheritdoc />
        /// <remarks>
        /// A subclass keeps resolving its own id from HOCON via <see cref="Serializer.Identifier"/>.
        /// </remarks>
        public override int Identifier => GetType() == typeof(ClusterShardingMessageSerializer) ? 13 : base.Identifier;

        private ShardingEnvelope ShardingEnvelopeFromBinary(byte[] bytes)
        {
            var proto = Proto.Msg.ShardingEnvelope.Parser.ParseFrom(bytes);
            var payload = _payloadSupport.PayloadFrom(proto.Message);
            return new ShardingEnvelope(proto.EntityId, payload);
        }

        /// <summary>
        /// Serializes the given object into a byte array
        /// </summary>
        /// <param name="obj">The object to serialize</param>
        /// <exception cref="ArgumentException">
        /// This exception is thrown when the specified <paramref name="obj"/> is of an unknown type.
        /// </exception>
        /// <returns>A byte array containing the serialized object</returns>
        public override byte[] ToBinary(object obj)
        {
            switch (obj)
            {
                case ShardingEnvelope o: return ShardingEnvelopeToProto(o).ToByteArray();
                case ShardCoordinator.CoordinatorState o: return CoordinatorStateToProto(o).ToByteArray();
                case ShardCoordinator.ShardRegionRegistered o: return ActorRefMessageToProto(o.Region).ToByteArray();
                case ShardCoordinator.ShardRegionProxyRegistered o: return ActorRefMessageToProto(o.RegionProxy).ToByteArray();
                case ShardCoordinator.ShardRegionTerminated o: return ActorRefMessageToProto(o.Region).ToByteArray();
                case ShardCoordinator.ShardRegionProxyTerminated o: return ActorRefMessageToProto(o.RegionProxy).ToByteArray();
                case ShardCoordinator.ShardHomeAllocated o: return ShardHomeAllocatedToProto(o).ToByteArray();
                case ShardCoordinator.ShardHomeDeallocated o: return ShardIdMessageToProto(o.Shard).ToByteArray();

                case ShardCoordinator.Register o: return RegisterToProto(o).ToByteArray();
                case ShardCoordinator.RegisterProxy o: return ActorRefMessageToProto(o.ShardRegionProxy).ToByteArray();
                case ShardCoordinator.RegisterAck o: return ActorRefMessageToProto(o.Coordinator).ToByteArray();
                case ShardCoordinator.GetShardHome o: return ShardIdMessageToProto(o.Shard).ToByteArray();
                case ShardCoordinator.ShardHome o: return ShardHomeToProto(o).ToByteArray();
                case ShardCoordinator.HostShard o: return ShardIdMessageToProto(o.Shard).ToByteArray();
                case ShardCoordinator.ShardStarted o: return ShardIdMessageToProto(o.Shard).ToByteArray();
                case ShardCoordinator.BeginHandOff o: return ShardIdMessageToProto(o.Shard).ToByteArray();
                case ShardCoordinator.BeginHandOffAck o: return ShardIdMessageToProto(o.Shard).ToByteArray();
                case ShardCoordinator.HandOff o: return ShardIdMessageToProto(o.Shard).ToByteArray();
                case ShardCoordinator.ShardStopped o: return ShardIdMessageToProto(o.Shard).ToByteArray();
                case ShardCoordinator.GracefulShutdownRequest o: return ActorRefMessageToProto(o.ShardRegion).ToByteArray();
                case ShardCoordinator.RegionStopped o: return ActorRefMessageToProto(o.ShardRegion).ToByteArray();

                case EventSourcedRememberEntitiesShardStore.State o: return EntityStateToProto(o).ToByteArray();
                case EventSourcedRememberEntitiesShardStore.EntitiesStarted o: return EntitiesStartedToProto(o).ToByteArray();
                case EventSourcedRememberEntitiesShardStore.EntitiesStopped o: return EntitiesStoppedToProto(o).ToByteArray();

                case ShardRegion.StartEntity o: return StartEntityToProto(o).ToByteArray();
                case ShardRegion.StartEntityAck o: return StartEntityAckToProto(o).ToByteArray();

                case Shard.GetShardStats _: return Empty;
                case Shard.ShardStats o: return ShardStatsToProto(o).ToByteArray();
                case GetShardRegionStats _: return Empty;
                case ShardRegionStats o: return ShardRegionStatsToProto(o).ToByteArray();
                case GetClusterShardingStats o: return GetClusterShardingStatsToProto(o).ToByteArray();
                case ClusterShardingStats o: return ClusterShardingStatsToProto(o).ToByteArray();
                case GetCurrentRegions _: return Empty;
                case CurrentRegions o: return CurrentRegionsToProto(o).ToByteArray();

                case Shard.GetCurrentShardState _: return Empty;
                case Shard.CurrentShardState o: return CurrentShardStateToProto(o).ToByteArray();
                case GetShardRegionState _: return Empty;
                case ShardState o: return ShardStateToProto(o).ToByteArray();
                case CurrentShardRegionState o: return CurrentShardRegionStateToProto(o).ToByteArray();

                case EventSourcedRememberEntitiesCoordinatorStore.MigrationMarker _: return Empty;
                case EventSourcedRememberEntitiesCoordinatorStore.State o: return RememberShardsStateToProto(o).ToByteArray();
            }
            throw new ArgumentException($"Can't serialize object of type [{obj.GetType()}] in [{GetType()}]");
        }

        /// <summary>
        /// Deserializes a byte array into an object using an optional <paramref name="manifest" /> (type hint).
        /// </summary>
        /// <param name="bytes">The array containing the serialized object</param>
        /// <param name="manifest">The type hint used to deserialize the object contained in the array.</param>
        /// <exception cref="ArgumentException">
        /// This exception is thrown when the specified <paramref name="bytes"/>cannot be deserialized using the specified <paramref name="manifest"/>.
        /// </exception>
        /// <returns>The object contained in the array</returns>
        public override object FromBinary(byte[] bytes, string manifest)
        {
            if (_fromBinaryMap.TryGetValue(manifest, out var factory))
                return factory(bytes);

            throw new SerializationException($"Unimplemented deserialization of message with manifest [{manifest}] in [{GetType()}]");
        }

        /// <summary>
        /// Returns the manifest (type hint) that will be provided in the <see cref="FromBinary(byte[], string)" /> method.
        /// <note>
        /// This method returns <see cref="string.Empty" /> if a manifest is not needed.
        /// </note>
        /// </summary>
        /// <param name="o">The object for which the manifest is needed.</param>
        /// <exception cref="ArgumentException">
        /// This exception is thrown when the specified <paramref name="o"/> does not have an associated manifest.
        /// </exception>
        /// <returns>The manifest needed for the deserialization of the specified <paramref name="o" />.</returns>
        internal static string GetManifest(object o)
            => o switch
            {
                ShardingEnvelope _ => ShardingEnvelopeManifest,
                EventSourcedRememberEntitiesShardStore.State _ => EntityStateManifest,
                EventSourcedRememberEntitiesShardStore.EntitiesStarted _ => EntitiesStartedManifest,
                EventSourcedRememberEntitiesShardStore.EntitiesStopped _ => EntitiesStoppedManifest,

                ShardCoordinator.CoordinatorState _ => CoordinatorStateManifest,
                ShardCoordinator.ShardRegionRegistered _ => ShardRegionRegisteredManifest,
                ShardCoordinator.ShardRegionProxyRegistered _ => ShardRegionProxyRegisteredManifest,
                ShardCoordinator.ShardRegionTerminated _ => ShardRegionTerminatedManifest,
                ShardCoordinator.ShardRegionProxyTerminated _ => ShardRegionProxyTerminatedManifest,
                ShardCoordinator.ShardHomeAllocated _ => ShardHomeAllocatedManifest,
                ShardCoordinator.ShardHomeDeallocated _ => ShardHomeDeallocatedManifest,

                ShardCoordinator.Register _ => RegisterManifest,
                ShardCoordinator.RegisterProxy _ => RegisterProxyManifest,
                ShardCoordinator.RegisterAck _ => RegisterAckManifest,
                ShardCoordinator.GetShardHome _ => GetShardHomeManifest,
                ShardCoordinator.ShardHome _ => ShardHomeManifest,
                ShardCoordinator.HostShard _ => HostShardManifest,
                ShardCoordinator.ShardStarted _ => ShardStartedManifest,
                ShardCoordinator.BeginHandOff _ => BeginHandOffManifest,
                ShardCoordinator.BeginHandOffAck _ => BeginHandOffAckManifest,
                ShardCoordinator.HandOff _ => HandOffManifest,
                ShardCoordinator.ShardStopped _ => ShardStoppedManifest,
                ShardCoordinator.GracefulShutdownRequest _ => GracefulShutdownReqManifest,
                ShardCoordinator.RegionStopped _ => RegionStoppedManifest,

                ShardRegion.StartEntity _ => StartEntityManifest,
                ShardRegion.StartEntityAck _ => StartEntityAckManifest,

                Shard.GetShardStats _ => GetShardStatsManifest,
                Shard.ShardStats _ => ShardStatsManifest,
                GetShardRegionStats _ => GetShardRegionStatsManifest,
                ShardRegionStats _ => ShardRegionStatsManifest,
                GetClusterShardingStats _ => GetClusterShardingStatsManifest,
                ClusterShardingStats _ => ClusterShardingStatsManifest,
                GetCurrentRegions _ => GetCurrentRegionsManifest,
                CurrentRegions _ => CurrentRegionsManifest,

                Shard.GetCurrentShardState _ => GetCurrentShardStateManifest,
                Shard.CurrentShardState _ => CurrentShardStateManifest,
                GetShardRegionState _ => GetShardRegionStateManifest,
                ShardState _ => ShardStateManifest,
                CurrentShardRegionState _ => CurrentShardRegionStateManifest,

                EventSourcedRememberEntitiesCoordinatorStore.MigrationMarker _ => EventSourcedRememberShardsMigrationMarkerManifest,
                EventSourcedRememberEntitiesCoordinatorStore.State _ => EventSourcedRememberShardsState,

                _ => string.Empty
            };
        
        /// <summary>
        /// Returns the manifest (type hint) that will be provided in the <see cref="FromBinary(byte[], string)" /> method.
        /// </summary>
        /// <param name="o">The object for which the manifest is needed.</param>
        /// <exception cref="ArgumentException">
        /// This exception is thrown when the specified <paramref name="o"/> does not have an associated manifest.
        /// </exception>
        /// <returns>The manifest needed for the deserialization of the specified <paramref name="o" />.</returns>
        public override string Manifest(object o)
        {
            var man = GetManifest(o);
            if(ReferenceEquals(man, string.Empty))
                throw new ArgumentException($"Can't serialize object of type [{o.GetType()}] in [{GetType()}]");
            return man;
        }
        
        /// <summary>
        /// ShardingEnvelope binary serialization
        /// </summary>
        private Proto.Msg.ShardingEnvelope ShardingEnvelopeToProto(ShardingEnvelope shardingEnvelope)
        {
            return new Proto.Msg.ShardingEnvelope
            {
                Message = _payloadSupport.PayloadToProto(shardingEnvelope.Message),
                EntityId = shardingEnvelope.EntityId,
            };
        }

        //
        // EventSourcedRememberEntitiesCoordinatorStore.State
        //
        private static Proto.Msg.RememberedShardState RememberShardsStateToProto(EventSourcedRememberEntitiesCoordinatorStore.State state)
        {
            var message = new Proto.Msg.RememberedShardState();
            message.ShardId.AddRange(state.Shards);
            message.Marker = state.WrittenMigrationMarker;
            return message;
        }

        private static EventSourcedRememberEntitiesCoordinatorStore.State RememberShardsStateFromBinary(byte[] bytes)
        {
            var message = Proto.Msg.RememberedShardState.Parser.ParseFrom(bytes);
            return new EventSourcedRememberEntitiesCoordinatorStore.State(message.ShardId.ToImmutableHashSet(), message.Marker);
        }

        //
        // ShardStats
        //
        private static Proto.Msg.ShardStats ShardStatsToProto(Shard.ShardStats shardStats)
        {
            var message = new Proto.Msg.ShardStats();
            message.Shard = shardStats.ShardId;
            message.EntityCount = shardStats.EntityCount;
            return message;
        }

        private static Shard.ShardStats ShardStatsFromBinary(byte[] bytes)
        {
            var message = Proto.Msg.ShardStats.Parser.ParseFrom(bytes);
            return new Shard.ShardStats(message.Shard, message.EntityCount);
        }

        //
        // ShardRegion.StartEntity
        //
        private static Proto.Msg.StartEntity StartEntityToProto(ShardRegion.StartEntity startEntity)
        {
            var message = new Proto.Msg.StartEntity();
            message.EntityId = startEntity.EntityId;
            return message;
        }

        private static ShardRegion.StartEntity StartEntityFromBinary(byte[] bytes)
        {
            var message = Proto.Msg.StartEntity.Parser.ParseFrom(bytes);
            return new ShardRegion.StartEntity(message.EntityId);
        }

        //
        // ShardRegion.StartEntityAck
        //
        private static Proto.Msg.StartEntityAck StartEntityAckToProto(ShardRegion.StartEntityAck startEntityAck)
        {
            var message = new Proto.Msg.StartEntityAck();
            message.EntityId = startEntityAck.EntityId;
            message.ShardId = startEntityAck.ShardId;
            return message;
        }

        private static ShardRegion.StartEntityAck StartEntityAckFromBinary(byte[] bytes)
        {
            var message = Proto.Msg.StartEntityAck.Parser.ParseFrom(bytes);
            return new ShardRegion.StartEntityAck(message.EntityId, message.ShardId);
        }

        //
        // EntityStarted
        //
        private static EventSourcedRememberEntitiesShardStore.EntitiesStarted EntityStartedFromBinary(byte[] bytes)
        {
            var message = Proto.Msg.EntityStarted.Parser.ParseFrom(bytes);
            return new EventSourcedRememberEntitiesShardStore.EntitiesStarted(ImmutableHashSet.Create(message.EntityId));
        }

        //
        // EntitiesStarted
        //
        private static Proto.Msg.EntitiesStarted EntitiesStartedToProto(EventSourcedRememberEntitiesShardStore.EntitiesStarted entitiesStarted)
        {
            var message = new Proto.Msg.EntitiesStarted();
            message.EntityId.AddRange(entitiesStarted.Entities);
            return message;
        }

        private static EventSourcedRememberEntitiesShardStore.EntitiesStarted EntitiesStartedFromBinary(byte[] bytes)
        {
            var message = Proto.Msg.EntitiesStarted.Parser.ParseFrom(bytes);
            return new EventSourcedRememberEntitiesShardStore.EntitiesStarted(message.EntityId.ToImmutableHashSet());
        }

        //
        // EntityStopped
        //
        private static EventSourcedRememberEntitiesShardStore.EntitiesStopped EntityStoppedFromBinary(byte[] bytes)
        {
            var message = Proto.Msg.EntityStopped.Parser.ParseFrom(bytes);
            return new EventSourcedRememberEntitiesShardStore.EntitiesStopped(ImmutableHashSet.Create(message.EntityId));
        }

        //
        // EntityStopped
        //
        private static Proto.Msg.EntitiesStopped EntitiesStoppedToProto(EventSourcedRememberEntitiesShardStore.EntitiesStopped entitiesStopped)
        {
            var message = new Proto.Msg.EntitiesStopped();
            message.EntityId.AddRange(entitiesStopped.Entities);
            return message;
        }

        private static EventSourcedRememberEntitiesShardStore.EntitiesStopped EntitiesStoppedFromBinary(byte[] bytes)
        {
            var message = Proto.Msg.EntitiesStopped.Parser.ParseFrom(bytes);
            return new EventSourcedRememberEntitiesShardStore.EntitiesStopped(message.EntityId.ToImmutableHashSet());
        }

        //
        // ShardCoordinator.CoordinatorState
        //
        private static Proto.Msg.CoordinatorState CoordinatorStateToProto(ShardCoordinator.CoordinatorState state)
        {
            var message = new Proto.Msg.CoordinatorState();
            message.Shards.AddRange(state.Shards.Select(entry =>
            {
                var coordinatorState = new Proto.Msg.CoordinatorState.Types.ShardEntry();
                coordinatorState.ShardId = entry.Key;
                coordinatorState.RegionRef = Akka.Serialization.Serialization.SerializedActorPath(entry.Value);
                return coordinatorState;
            }));

            message.Regions.AddRange(state.Regions.Keys.Select(Akka.Serialization.Serialization.SerializedActorPath));
            message.RegionProxies.AddRange(state.RegionProxies.Select(Akka.Serialization.Serialization.SerializedActorPath));
            message.UnallocatedShards.AddRange(state.UnallocatedShards);

            return message;
        }

        private ShardCoordinator.CoordinatorState CoordinatorStateFromBinary(byte[] bytes)
        {
            var state = Proto.Msg.CoordinatorState.Parser.ParseFrom(bytes);
            var shards = ImmutableDictionary.CreateRange(state.Shards.Select(entry => new KeyValuePair<string, IActorRef>(entry.ShardId, ResolveActorRef(entry.RegionRef))));
            var regionsZero = ImmutableDictionary.CreateRange(state.Regions.Select(region => new KeyValuePair<IActorRef, IImmutableList<string>>(ResolveActorRef(region), ImmutableList<string>.Empty)));
            var regions = shards.Aggregate(regionsZero, (acc, entry) => acc.SetItem(entry.Value, acc[entry.Value].Add(entry.Key)));
            var proxies = state.RegionProxies.Select(ResolveActorRef).ToImmutableHashSet();
            var unallocatedShards = state.UnallocatedShards.ToImmutableHashSet();

            return new ShardCoordinator.CoordinatorState(
                shards: shards,
                regions: regions,
                regionProxies: proxies,
                unallocatedShards: unallocatedShards);
        }

        //
        // ShardCoordinator.ShardHomeAllocated
        //
        private static Proto.Msg.ShardHomeAllocated ShardHomeAllocatedToProto(ShardCoordinator.ShardHomeAllocated shardHomeAllocated)
        {
            var message = new Proto.Msg.ShardHomeAllocated();
            message.Shard = shardHomeAllocated.Shard;
            message.Region = Akka.Serialization.Serialization.SerializedActorPath(shardHomeAllocated.Region);
            return message;
        }

        private ShardCoordinator.ShardHomeAllocated ShardHomeAllocatedFromBinary(byte[] bytes)
        {
            var msg = Proto.Msg.ShardHomeAllocated.Parser.ParseFrom(bytes);
            return new ShardCoordinator.ShardHomeAllocated(msg.Shard, ResolveActorRef(msg.Region));
        }

        //
        // ShardCoordinator.ShardHome
        //
        private static Proto.Msg.ShardHome ShardHomeToProto(ShardCoordinator.ShardHome shardHome)
        {
            var message = new Proto.Msg.ShardHome();
            message.Shard = shardHome.Shard;
            message.Region = Akka.Serialization.Serialization.SerializedActorPath(shardHome.Ref);
            return message;
        }

        private ShardCoordinator.ShardHome ShardHomeFromBinary(byte[] bytes)
        {
            var msg = Proto.Msg.ShardHome.Parser.ParseFrom(bytes);
            return new ShardCoordinator.ShardHome(msg.Shard, ResolveActorRef(msg.Region));
        }

        //
        // ShardCoordinator.Register
        //
        private static Proto.Msg.Register RegisterToProto(ShardCoordinator.Register register)
        {
            var message = new Proto.Msg.Register
            {
                Region = Akka.Serialization.Serialization.SerializedActorPath(register.ShardRegion)
            };
            if (register.Shards is not null)
                message.Shards.AddRange(register.Shards);
            return message;
        }

        private ShardCoordinator.Register RegisterFromBinary(byte[] bytes)
        {
            // older versions send an ActorRefData, which has the same region field and no shards
            var message = Proto.Msg.Register.Parser.ParseFrom(bytes);
            return new ShardCoordinator.Register(ResolveActorRef(message.Region), message.Shards.ToImmutableHashSet());
        }

        //
        // ActorRefMessage
        //
        private ActorRefMessage ActorRefMessageToProto(IActorRef actorRef)
        {
            var message = new ActorRefMessage();
            message.Path = Akka.Serialization.Serialization.SerializedActorPath(actorRef);
            return message;
        }

        private IActorRef ActorRefMessageFromBinary(byte[] binary)
        {
            return ResolveActorRef(ActorRefMessage.Parser.ParseFrom(binary).Path);
        }

        //
        // EventSourcedRememberEntitiesShardStore.State
        //
        private static Proto.Msg.EntityState EntityStateToProto(EventSourcedRememberEntitiesShardStore.State entityState)
        {
            var message = new Proto.Msg.EntityState();
            message.Entities.AddRange(entityState.Entities);
            return message;
        }

        private static EventSourcedRememberEntitiesShardStore.State EntityStateFromBinary(byte[] bytes)
        {
            var msg = Proto.Msg.EntityState.Parser.ParseFrom(bytes);
            return new EventSourcedRememberEntitiesShardStore.State(msg.Entities.ToImmutableHashSet());
        }

        //
        // ShardIdMessage
        //
        private Proto.Msg.ShardIdMessage ShardIdMessageToProto(string shard)
        {
            var message = new Proto.Msg.ShardIdMessage();
            message.Shard = shard;
            return message;
        }

        // ShardRegionStats
        private static Proto.Msg.ShardRegionStats ShardRegionStatsToProto(ShardRegionStats s)
        {
            var message = new Proto.Msg.ShardRegionStats();
            message.Stats.Add((IDictionary<string, int>)s.Stats);
            message.Failed.Add(s.Failed);
            return message;
        }

        private static ShardRegionStats ShardRegionStatsFromBinary(byte[] b)
        {
            var p = Proto.Msg.ShardRegionStats.Parser.ParseFrom(b);
            return new ShardRegionStats(p.Stats.ToImmutableDictionary(), p.Failed.ToImmutableHashSet());
        }

        // GetClusterShardingStats
        private static Proto.Msg.GetClusterShardingStats GetClusterShardingStatsToProto(GetClusterShardingStats stats)
        {
            var p = new Proto.Msg.GetClusterShardingStats();
            p.Timeout = Duration.FromTimeSpan(stats.Timeout);
            return p;
        }

        private static GetClusterShardingStats GetClusterShardingStatsFromBinary(byte[] b)
        {
            var p = Proto.Msg.GetClusterShardingStats.Parser.ParseFrom(b);
            return new GetClusterShardingStats(p.Timeout.ToTimeSpan());
        }

        // ClusterShardingStats
        private static Proto.Msg.ClusterShardingStats ClusterShardingStatsToProto(ClusterShardingStats stats)
        {
            var p = new Proto.Msg.ClusterShardingStats();
            foreach (var s in stats.Regions)
            {
                p.Stats.Add(new ClusterShardingStatsEntry() { Address = AddressToProto(s.Key), Stats = ShardRegionStatsToProto(s.Value) });
            }

            return p;
        }

        private static ClusterShardingStats ClusterShardingStatsFromBinary(byte[] b)
        {
            var p = Proto.Msg.ClusterShardingStats.Parser.ParseFrom(b);
            var dict = new Dictionary<Address, ShardRegionStats>();
            foreach (var s in p.Stats)
            {
                dict[AddressFrom(s.Address)] = new ShardRegionStats(s.Stats.Stats.ToImmutableDictionary(), s.Stats.Failed.ToImmutableHashSet());
            }
            return new ClusterShardingStats(dict.ToImmutableDictionary());
        }

        //CurrentRegions
        private static Proto.Msg.CurrentRegions CurrentRegionsToProto(CurrentRegions regions)
        {
            var p = new Proto.Msg.CurrentRegions();
            p.Regions.AddRange(regions.Regions.Select(AddressToProto));
            return p;
        }

        private static CurrentRegions CurrentRegionsFromBinary(byte[] b)
        {
            var p = Proto.Msg.CurrentRegions.Parser.ParseFrom(b);
            return new CurrentRegions(p.Regions.Select(AddressFrom).ToImmutableHashSet());
        }

        //CurrentShardState
        private static Proto.Msg.CurrentShardState CurrentShardStateToProto(Shard.CurrentShardState state)
        {
            var p = new Proto.Msg.CurrentShardState();
            p.ShardId = state.ShardId;
            p.EntityIds.AddRange(state.EntityIds);
            return p;
        }

        private static Shard.CurrentShardState CurrentShardStateFromBinary(byte[] b)
        {
            var p = Proto.Msg.CurrentShardState.Parser.ParseFrom(b);
            return new Shard.CurrentShardState(p.ShardId, p.EntityIds.ToImmutableHashSet());
        }

        //ShardState
        private static Proto.Msg.ShardState ShardStateToProto(ShardState state)
        {
            var p = new Proto.Msg.ShardState();
            p.ShardId = state.ShardId;
            p.EntityIds.AddRange(state.EntityIds);
            return p;
        }

        private static ShardState ShardStateFromProto(Proto.Msg.ShardState state)
        {
            return new ShardState(state.ShardId, state.EntityIds.ToImmutableHashSet());
        }

        private static ShardState ShardStateFromBinary(byte[] b)
        {
            var p = Proto.Msg.ShardState.Parser.ParseFrom(b);
            return new ShardState(p.ShardId, p.EntityIds.ToImmutableHashSet());
        }

        //CurrentShardRegionState
        private static Proto.Msg.CurrentShardRegionState CurrentShardRegionStateToProto(CurrentShardRegionState state)
        {
            var p = new Proto.Msg.CurrentShardRegionState();
            p.Shards.AddRange(state.Shards.Select(ShardStateToProto));
            p.Failed.AddRange(state.Failed);
            return p;
        }

        private static CurrentShardRegionState CurrentShardRegionStateFromBinary(byte[] b)
        {
            var p = Proto.Msg.CurrentShardRegionState.Parser.ParseFrom(b);
            return new CurrentShardRegionState(p.Shards.Select(ShardStateFromProto).ToImmutableHashSet(), p.Failed.ToImmutableHashSet());
        }

        private static AddressData AddressToProto(Address address)
        {
            var message = new AddressData();
            message.System = address.System;
            message.Hostname = address.Host;
            message.Port = (uint)(address.Port ?? 0);
            message.Protocol = address.Protocol;
            return message;
        }

        private static Address AddressFrom(AddressData addressProto)
        {
            return new Address(
                addressProto.Protocol,
                addressProto.System,
                addressProto.Hostname,
                addressProto.Port == 0 ? null : (int?)addressProto.Port);
        }

        private static string ShardIdMessageFromBinary(byte[] bytes)
        {
            return Proto.Msg.ShardIdMessage.Parser.ParseFrom(bytes).Shard;
        }

        private IActorRef ResolveActorRef(string path)
        {
            return system.Serialization.DeserializeActorRef(path);
        }
    }
}
