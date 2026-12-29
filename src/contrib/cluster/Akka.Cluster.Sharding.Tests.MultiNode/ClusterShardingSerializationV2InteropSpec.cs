// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>

#nullable enable
using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.TestKit;
using Akka.Configuration;
using Akka.DistributedData;
using Akka.MultiNode.TestAdapter;
using Akka.Remote.TestKit;
using Akka.TestKit.TestActors;
using FluentAssertions;

namespace Akka.Cluster.Sharding.Tests;

public sealed class ClusterShardingSerializationV2InteropConfig : MultiNodeConfig
{
    public RoleName Legacy { get; }
    public RoleName V2 { get; }

    public ClusterShardingSerializationV2InteropConfig()
    {
        Legacy = Role("legacy");
        V2 = Role("v2");
        CommonConfig = ConfigurationFactory.ParseString("""
            akka.cluster.sharding.state-store-mode = ddata
            akka.cluster.sharding.distributed-data.gossip-interval = 200ms
            """).WithFallback(ClusterSharding.DefaultConfig()).WithFallback(MultiNodeClusterSpec.ClusterConfig());
        NodeConfig(new[] { Legacy }, new[] { ConfigurationFactory.ParseString("akka.actor.serialization-v2 = off") });
        NodeConfig(new[] { V2 }, new[] { ConfigurationFactory.ParseString("akka.actor.serialization-v2 = on") });
    }
}

public sealed class ClusterShardingSerializationV2InteropSpec : MultiNodeClusterSpec
{
    private const string TypeName = "interop-echo";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private readonly ClusterShardingSerializationV2InteropConfig _config;

    public ClusterShardingSerializationV2InteropSpec() : this(new ClusterShardingSerializationV2InteropConfig())
    {
    }

    private ClusterShardingSerializationV2InteropSpec(ClusterShardingSerializationV2InteropConfig config)
        : base(config, typeof(ClusterShardingSerializationV2InteropSpec))
    {
        _config = config;
    }

    [MultiNodeFact(DisplayName = "Should_RouteAndReplicateAcrossNodes_When_ShardingWritersDiffer")]
    public async Task Should_RouteAndReplicateAcrossNodes_When_ShardingWritersDiffer()
    {
        var v2Writer = Myself.Equals(_config.V2);
        var writerId = v2Writer ? 53 : 13;
        Sys.Serialization.FindSerializerForType(typeof(ShardCoordinator.CoordinatorState)).Identifier.Should().Be(writerId);
        Sys.Serialization.FindSerializerForType(typeof(ShardingEnvelope)).Identifier.Should().Be(writerId);

        // The V2 node joins first and hosts the coordinator. Its updates replicate to the legacy writer.
        await AwaitClusterUpAsync(_config.V2, _config.Legacy);
        ClusterSharding.Get(Sys).Start(TypeName, SimpleEchoActor.Props(), ClusterShardingSettings.Create(Sys),
            HashCodeMessageExtractor.Create(10, _ => null));
        await EnterBarrierAsync("regions-started");

        var other = v2Writer ? _config.Legacy : _config.V2;
        var remoteRegion = Sys.ActorSelection(new RootActorPath(GetAddress(other)) / "system" / "sharding" / TypeName);
        (await remoteRegion.ResolveOne(Timeout)).Tell(new ShardingEnvelope(Myself.Name, Myself.Name), TestActor);
        await ExpectMsgAsync(Myself.Name, Timeout);
        await EnterBarrierAsync("envelopes-delivered");

        if (!v2Writer)
        {
            var key = new LWWRegisterKey<ShardCoordinator.CoordinatorState>(TypeName + "CoordinatorState");
            var replicator = Sys.ActorSelection("/system/sharding/replicator");
            var probe = CreateTestProbe();
            await AwaitAssertAsync(async () =>
            {
                replicator.Tell(Dsl.Get(key, Dsl.ReadLocal), probe.Ref);
                var state = (await probe.ExpectMsgAsync<GetSuccess>(TimeSpan.FromSeconds(2))).Get(key).Value;
                state.Regions.Count.Should().Be(2);
                state.Shards.Should().NotBeEmpty();
            }, Timeout);
        }
        await EnterBarrierAsync("state-replicated");
    }
}
