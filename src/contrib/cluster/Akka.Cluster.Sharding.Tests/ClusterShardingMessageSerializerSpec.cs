//-----------------------------------------------------------------------
// <copyright file="ClusterShardingMessageSerializerSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Immutable;
using Akka.Actor;
using Akka.Actor.Dsl;
using Akka.Cluster.Configuration;
using Akka.Cluster.Sharding.Internal;
using Akka.Cluster.Sharding.Serialization;
using Akka.Cluster.Tools.Singleton;
using Akka.Configuration;
using Akka.Delivery;
using Akka.Serialization;
using Akka.TestKit;
using Akka.TestKit.TestActors;
using Akka.Util.Internal;
using FluentAssertions;
using Google.Protobuf;
using Xunit;

namespace Akka.Cluster.Sharding.Tests
{
    public class ClusterShardingMessageSerializerSpec : AkkaSpec
    {
        private IActorRef region1;
        private IActorRef region2;
        private IActorRef region3;
        private IActorRef regionProxy1;
        private IActorRef regionProxy2;

        private static Config SpecConfig =>
            ConfigurationFactory.ParseString("akka.actor.serialization-settings.allow-unregistered-types = on")
                .WithFallback(ClusterSingleton.DefaultConfig()).WithFallback(ClusterSharding.DefaultConfig()).WithFallback(ClusterConfigFactory.Default());

        public ClusterShardingMessageSerializerSpec() : base(SpecConfig)
        {
            region1 = Sys.ActorOf(Props.Empty, "region1");
            region2 = Sys.ActorOf(Props.Empty, "region2");
            region3 = Sys.ActorOf(Props.Empty, "region3");
            regionProxy1 = Sys.ActorOf(Props.Empty, "regionProxy1");
            regionProxy2 = Sys.ActorOf(Props.Empty, "regionProxy2");
        }

        private void CheckSerialization(object obj)
        {
            var serializer = Sys.Serialization.FindSerializerFor(obj);
            serializer.Should().BeOfType<ClusterShardingMessageSerializer>();
            var blob = serializer.ToBinary(obj);
            var reference = serializer.FromBinary(blob, serializer.Manifest(obj));
            reference.Should().BeEquivalentTo(obj);
        }

        [Fact]
        public void ClusterShardingMessageSerializer_must_be_able_to_serializable_ShardCoordinator_snapshot_State()
        {
            var shards = ImmutableDictionary
                .CreateBuilder<string, IActorRef>()
                .AddAndReturn("a", region1)
                .AddAndReturn("b", region2)
                .AddAndReturn("c", region2)
                .ToImmutableDictionary();

            var regions = ImmutableDictionary
                .CreateBuilder<IActorRef, IImmutableList<string>>()
                .AddAndReturn(region1, ImmutableArray.Create("a"))
                .AddAndReturn(region2, ImmutableArray.Create("b", "c"))
                .AddAndReturn(region3, ImmutableArray<string>.Empty)
                .ToImmutableDictionary();

            var state = new ShardCoordinator.CoordinatorState(
                shards: shards,
                regions: regions,
                regionProxies: ImmutableHashSet.Create(regionProxy1, regionProxy2),
                unallocatedShards: ImmutableHashSet.Create("d"));

            CheckSerialization(state);

            CheckSerialization(EventSourcedRememberEntitiesCoordinatorStore.MigrationMarker.Instance);
            CheckSerialization(new EventSourcedRememberEntitiesCoordinatorStore.State(ImmutableHashSet.Create("11", "12"), true));
        }

        [Fact]
        public void ClusterShardingMessageSerializer_must_be_able_to_serializable_ShardCoordinator_domain_events()
        {
            CheckSerialization(new ShardCoordinator.ShardRegionRegistered(region1));
            CheckSerialization(new ShardCoordinator.ShardRegionProxyRegistered(regionProxy1));
            CheckSerialization(new ShardCoordinator.ShardRegionTerminated(region1));
            CheckSerialization(new ShardCoordinator.ShardRegionProxyTerminated(regionProxy1));
            CheckSerialization(new ShardCoordinator.ShardHomeAllocated("a", region1));
            CheckSerialization(new ShardCoordinator.ShardHomeDeallocated("a"));
        }

        [Fact]
        public void ClusterShardingMessageSerializer_must_be_able_to_serializable_ShardCoordinator_remote_messages()
        {
            CheckSerialization(new ShardCoordinator.Register(region1));
            CheckSerialization(new ShardCoordinator.Register(region1, ImmutableHashSet.Create("a", "b")));
            CheckSerialization(new ShardCoordinator.RegisterProxy(regionProxy1));
            CheckSerialization(new ShardCoordinator.RegisterAck(region1));
            CheckSerialization(new ShardCoordinator.GetShardHome("a"));
            CheckSerialization(new ShardCoordinator.ShardHome("a", region1));
            CheckSerialization(new ShardCoordinator.HostShard("a"));
            CheckSerialization(new ShardCoordinator.ShardStarted("a"));
            CheckSerialization(new ShardCoordinator.BeginHandOff("a"));
            CheckSerialization(new ShardCoordinator.BeginHandOffAck("a"));
            CheckSerialization(new ShardCoordinator.HandOff("a"));
            CheckSerialization(new ShardCoordinator.ShardStopped("a"));
            CheckSerialization(new ShardCoordinator.GracefulShutdownRequest(region1));
            CheckSerialization(new ShardCoordinator.RegionStopped(region1));
        }

        [Fact]
        public void ClusterShardingMessageSerializer_must_be_able_to_serializable_PersistentShard_snapshot_state()
        {
            CheckSerialization(new EventSourcedRememberEntitiesShardStore.State(ImmutableHashSet.Create("e1", "e2", "e3")));
        }


        [Fact]
        public void ClusterShardingMessageSerializer_must_be_able_to_serializable_PersistentShard_domain_events()
        {
            CheckSerialization(new EventSourcedRememberEntitiesShardStore.EntitiesStarted(ImmutableHashSet.Create("e1", "e2")));
            CheckSerialization(new EventSourcedRememberEntitiesShardStore.EntitiesStopped(ImmutableHashSet.Create("e1", "e2")));
        }

        [Fact]
        public void ClusterShardingMessageSerializer_must_be_able_to_deserialize_old_entity_started_event_into_entities_started()
        {
            var message1 = new Serialization.Proto.Msg.EntityStarted();
            message1.EntityId = "e1";
            var blob = message1.ToByteArray();

            var serializer = Sys.Serialization.FindSerializerForType(typeof(EventSourcedRememberEntitiesShardStore.EntitiesStarted));
            serializer.Should().BeOfType<ClusterShardingMessageSerializer>();

            var reference = serializer.FromBinary(blob, "CB");
            reference.Should().Be(new EventSourcedRememberEntitiesShardStore.EntitiesStarted(ImmutableHashSet.Create("e1")));


            var message2 = new Serialization.Proto.Msg.EntityStopped();
            message1.EntityId = "e1";
            blob = message1.ToByteArray();

            reference = serializer.FromBinary(blob, "CD");
            reference.Should().Be(new EventSourcedRememberEntitiesShardStore.EntitiesStopped(ImmutableHashSet.Create("e1")));
        }

        [Fact]
        public void ClusterShardingMessageSerializer_must_be_able_to_serializable_GetShardStats()
        {
            CheckSerialization(Shard.GetShardStats.Instance);
        }

        [Fact]
        public void ClusterShardingMessageSerializer_must_be_able_to_serializable_ShardStats()
        {
            CheckSerialization(new Shard.ShardStats("a", 23));
        }

        [Fact]
        public void ClusterShardingMessageSerializer_must_be_able_to_serializable_GetShardRegionStats()
        {
            CheckSerialization(GetShardRegionStats.Instance);
        }

        [Fact]
        public void ClusterShardingMessageSerializer_must_be_able_to_serializable_ShardRegionStats()
        {
            CheckSerialization(new ShardRegionStats(ImmutableDictionary<string, int>.Empty, ImmutableHashSet<string>.Empty));
            CheckSerialization(new ShardRegionStats(ImmutableDictionary<string, int>.Empty.Add("a", 23), ImmutableHashSet.Create("b")));
        }

        [Fact]
        public void ClusterShardingMessageSerializer_must_be_able_to_serialize_StartEntity()
        {
            CheckSerialization(new ShardRegion.StartEntity("42"));
            CheckSerialization(new ShardRegion.StartEntityAck("13", "37"));
        }

        [Fact]
        public void ClusterShardingMessageSerializer_must_be_able_to_serialize_GetCurrentRegions()
        {
            CheckSerialization(GetCurrentRegions.Instance);
            CheckSerialization(new CurrentRegions(ImmutableHashSet.Create(new Address("akka", "sys", "a", 2552), new Address("akka", "sys", "b", 2552))));
        }

        [Fact]
        public void ClusterShardingMessageSerializer_must_serialize_ClusterShardingStats()
        {
            CheckSerialization(new GetClusterShardingStats(TimeSpan.FromSeconds(3)));

            CheckSerialization(new ClusterShardingStats(ImmutableDictionary<Address, ShardRegionStats>.Empty
                .Add(new Address("akka.tcp", "sys", "a", 2552), new ShardRegionStats(ImmutableDictionary<string, int>.Empty.Add("a", 23), ImmutableHashSet.Create("b")))
                .Add(new Address("akka.tcp", "sys", "b", 2552), new ShardRegionStats(ImmutableDictionary<string, int>.Empty.Add("a", 23), ImmutableHashSet.Create("b")))
                ));
        }

        [Fact]
        public void ClusterShardingMessageSerializer_must_serialize_ShardQuery()
        {
            CheckSerialization(Shard.GetCurrentShardState.Instance);
            CheckSerialization(new Shard.CurrentShardState("12", ImmutableHashSet.Create("a", "b")));
        }

        [Fact]
        public void ClusterShardingMessageSerializer_must_serialize_ShardRegionQuery()
        {
            CheckSerialization(GetShardRegionState.Instance);
            CheckSerialization(new ShardState("12", ImmutableHashSet.Create("a", "b")));
            CheckSerialization(new CurrentShardRegionState(
                ImmutableHashSet.Create(new ShardState("12", ImmutableHashSet.Create("a", "b")), new ShardState("13", ImmutableHashSet.Create("c", "d"))),
                ImmutableHashSet.Create("14", "15")
                ));
        }

        [Fact]
        public void ClusterShardingMessageSerializer_must_serialize_ShardingEnvelope()
        {
            DeliverySerialization.Register<string>(Sys);
            DeliverySerialization.Register<TestJob>(Sys);

            var producer = Sys.ActorOf(BlackHoleActor.Props, "fakeProducer");
            CheckSerialization(new ShardingEnvelope("entity-1", 11));
            CheckSerialization(new ShardingEnvelope("entity-1", new ConsumerController.SequencedMessage<string>("p1", 11, "msg-1", true, false, producer)));
            CheckSerialization(new ShardingEnvelope("entity-1", new ConsumerController.SequencedMessage<TestJob>("p1", 11, new TestJob("foo1"), true, false, producer)));
        }

        private record TestJob(string Job);
    }
}
