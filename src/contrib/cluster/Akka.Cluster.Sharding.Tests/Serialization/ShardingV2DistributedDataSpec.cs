// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>

#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.DistributedData;
using Akka.TestKit;
using Akka.TestKit.TestActors;
using Xunit;

namespace Akka.Cluster.Sharding.Tests;

public sealed class ShardingV2DistributedDataSpec : AkkaSpec
{
    private const string TypeName = "v2-echo";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private static readonly Config Config = ConfigurationFactory.ParseString("""
        akka.actor.provider = cluster
        akka.actor.serialization-v2 = on
        akka.remote.dot-netty.tcp.hostname = "127.0.0.1"
        akka.remote.dot-netty.tcp.port = 0
        akka.cluster.sharding.state-store-mode = ddata
        akka.cluster.sharding.retry-interval = 200 ms
        akka.cluster.sharding.distributed-data.gossip-interval = 200 ms
        akka.cluster.coordinated-shutdown.run-by-clr-shutdown-hook = off
        """).WithFallback(ClusterSharding.DefaultConfig());

    public ShardingV2DistributedDataSpec(ITestOutputHelper output) : base(Config, output)
    {
    }

    [Fact(DisplayName = "Should_ReplicateV2CoordinatorState_When_ShardingUsesDistributedData")]
    public async Task Should_ReplicateV2CoordinatorState_When_ShardingUsesDistributedData()
    {
        var other = ActorSystem.Create(Sys.Name, Config);
        InitializeLogger(other);
        try
        {
            using var cancellation = new CancellationTokenSource(Timeout);
            var firstCluster = Cluster.Get(Sys);
            var secondCluster = Cluster.Get(other);
            await firstCluster.JoinAsync(firstCluster.SelfAddress, cancellation.Token);
            await secondCluster.JoinAsync(firstCluster.SelfAddress, cancellation.Token);

            var region = Start(Sys);
            Start(other);
            var extractor = Extractor();
            var envelope = new ShardingEnvelope("entity-a", "hello");
            var shardId = extractor.ShardId(envelope.EntityId, envelope);
            region.Tell(envelope, TestActor);
            await ExpectMsgAsync("hello", Timeout);

            // Read locally from the other node's sharding replicator. The coordinator runs on the
            // first node, so the second node gets this key only through DData's wire messages.
            var replica = other.ActorSelection("/system/sharding/replicator");
            var key = new LWWRegisterKey<ShardCoordinator.CoordinatorState>(TypeName + "CoordinatorState");
            var observed = CreateTestProbe(other);
            await AwaitAssertAsync(async () =>
            {
                replica.Tell(Dsl.Get(key, Dsl.ReadLocal), observed.Ref);
                var state = (await observed.ExpectMsgAsync<GetSuccess>(TimeSpan.FromSeconds(2))).Get(key).Value;
                Assert.Equal(2, state.Regions.Count);
                Assert.Contains(shardId!, state.Shards.Keys);
                Assert.Equal(53, ((ExtendedActorSystem)other).Serialization.FindSerializerFor(state).Identifier);
            }, Timeout);
            Assert.Equal(53, Sys.Serialization.FindSerializerForType(typeof(ShardCoordinator.CoordinatorState)).Identifier);
        }
        finally
        {
            await other.Terminate().WaitAsync(Timeout);
        }
    }

    private static HashCodeMessageExtractor Extractor() => HashCodeMessageExtractor.Create(10, _ => null);

    private static IActorRef Start(ActorSystem system) => ClusterSharding.Get(system).Start(TypeName,
        SimpleEchoActor.Props(), ClusterShardingSettings.Create(system), Extractor());
}
