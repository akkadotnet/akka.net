//-----------------------------------------------------------------------
// <copyright file="ReplicatorRecreatedSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Immutable;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Sharding.Internal;
using Akka.Cluster.Tools.Singleton;
using Akka.Configuration;
using Akka.DistributedData;
using Akka.TestKit;
using FluentAssertions;
using FluentAssertions.Extensions;
using Xunit;
using static Akka.Cluster.Sharding.ShardCoordinator;
using Get = Akka.DistributedData.Get;

namespace Akka.Cluster.Sharding.Tests;

/// <summary>
/// A request that a replicator had not answered when it stopped is lost. The actors that wait for the answer have to
/// send it again once the <see cref="ClusterShardingGuardian"/> has replaced the replicator, and only then: a replicator
/// that is merely slow still answers.
/// </summary>
public class ReplicatorRecreatedSpec : AkkaSpec
{
    private static readonly ClusterShardingGuardian.ReplicatorRecreated Recreated = new(string.Empty);

    private static Config SpecConfig =>
        ConfigurationFactory.ParseString(@"
            akka.loglevel = DEBUG
            akka.actor.provider = cluster
            akka.remote.dot-netty.tcp.port = 0
            akka.cluster.sharding.state-store-mode = ddata
            akka.cluster.sharding.waiting-for-state-timeout = 200ms
            akka.cluster.sharding.updating-state-timeout = 200ms")
            .WithFallback(ClusterSingleton.DefaultConfig())
            .WithFallback(ClusterSharding.DefaultConfig());

    private sealed class AllocateToRequester : IShardAllocationStrategy
    {
        public Task<IActorRef> AllocateShard(IActorRef requester, string shardId,
            IImmutableDictionary<IActorRef, IImmutableList<string>> currentShardAllocations)
            => Task.FromResult(requester);

        public Task<IImmutableSet<string>> Rebalance(
            IImmutableDictionary<IActorRef, IImmutableList<string>> currentShardAllocations,
            IImmutableSet<string> rebalanceInProgress)
            => Task.FromResult<IImmutableSet<string>>(ImmutableHashSet<string>.Empty);
    }

    public ReplicatorRecreatedSpec(ITestOutputHelper output) : base(SpecConfig, output)
    {
    }

    private IActorRef RegionOnDepartedNode(int port)
        => ((ExtendedActorSystem)Sys).Provider.ResolveActorRef($"akka.tcp://{Sys.Name}@departed:{port}/system/sharding/Entity");

    private IActorRef StartCoordinator(TestProbe replicator)
        => Sys.ActorOf(DDataShardCoordinator.Props(
            "Entity",
            ClusterShardingSettings.Create(Sys),
            new AllocateToRequester(),
            replicator.Ref,
            majorityMinCap: 0,
            rememberEntitiesStoreProvider: null!));

    [Fact(DisplayName = "Should_RequestInitialStateAgain_When_ReplicatorWasRecreated")]
    public async Task Should_RequestInitialStateAgain_When_ReplicatorWasRecreated()
    {
        var replicator = CreateTestProbe();
        var coordinator = StartCoordinator(replicator);
        var lost = await replicator.ExpectMsgAsync<Get>(3.Seconds());

        // slow is not lost, and other roles have their own replicator
        Sys.EventStream.Publish(new ClusterShardingGuardian.ReplicatorRecreated("other-role"));
        await replicator.ExpectNoMsgAsync(1.Seconds());

        Sys.EventStream.Publish(Recreated);
        var again = await replicator.ExpectMsgAsync<Get>(3.Seconds());
        again.Key.Should().Be(lost.Key);
        replicator.Reply(new NotFound(again.Key, again.Request));

        var region = CreateTestProbe();
        coordinator.Tell(new Register(region.Ref), region.Ref);
        var update = await replicator.ExpectMsgAsync<Update>(3.Seconds());
        replicator.Reply(new UpdateSuccess(update.Key, update.Request));
        await region.ExpectMsgAsync<RegisterAck>(3.Seconds());

        // nothing in flight any more
        Sys.EventStream.Publish(Recreated);
        await replicator.ExpectNoMsgAsync(500.Milliseconds());
    }

    [Fact(DisplayName = "Should_SendStateUpdateAgain_When_ReplicatorWasRecreated")]
    public async Task Should_SendStateUpdateAgain_When_ReplicatorWasRecreated()
    {
        var replicator = CreateTestProbe();
        var coordinator = StartCoordinator(replicator);
        var get = await replicator.ExpectMsgAsync<Get>(3.Seconds());
        replicator.Reply(new NotFound(get.Key, get.Request));

        var region = CreateTestProbe();
        coordinator.Tell(new Register(region.Ref), region.Ref);
        var lost = await replicator.ExpectMsgAsync<Update>(3.Seconds());
        await replicator.ExpectNoMsgAsync(1.Seconds());

        Sys.EventStream.Publish(Recreated);
        var again = await replicator.ExpectMsgAsync<Update>(3.Seconds());
        again.Request.Should().Be(lost.Request);
        replicator.Reply(new UpdateSuccess(again.Key, again.Request));
        await region.ExpectMsgAsync<RegisterAck>(3.Seconds());
    }

    [Fact(DisplayName = "Should_RemoveAllDepartedRegions_When_ReplicatorWasRecreatedOnceDuringStartup")]
    public async Task Should_RemoveAllDepartedRegions_When_ReplicatorWasRecreatedOnceDuringStartup()
    {
        var departed1 = RegionOnDepartedNode(1);
        var departed2 = RegionOnDepartedNode(2);
        var departedProxy = RegionOnDepartedNode(3);
        var state = CoordinatorState.Empty
            .Updated(new ShardRegionRegistered(departed1))
            .Updated(new ShardRegionRegistered(departed2))
            .Updated(new ShardRegionProxyRegistered(departedProxy));

        var replicator = CreateTestProbe();
        var coordinator = StartCoordinator(replicator);
        var get = await replicator.ExpectMsgAsync<Get>(3.Seconds());
        var self = Cluster.Get(Sys).SelfUniqueAddress;
        replicator.Reply(new GetSuccess(get.Key, get.Request, new LWWRegister<CoordinatorState>(self, state)));

        var region = CreateTestProbe();
        coordinator.Tell(new Register(region.Ref), region.Ref);

        // one write at a time, so one replacement is enough to send everything that was lost again
        var lost = await replicator.ExpectMsgAsync<Update>(3.Seconds());
        await replicator.ExpectNoMsgAsync(500.Milliseconds());
        Sys.EventStream.Publish(Recreated);

        Update? last = null;
        for (var i = 0; i < 4; i++)
        {
            last = await replicator.ExpectMsgAsync<Update>(3.Seconds());
            if (i == 0)
                last.Request.Should().Be(lost.Request);
            replicator.Reply(new UpdateSuccess(last.Key, last.Request));
        }

        last!.Request.Should().BeOfType<ShardRegionRegistered>();
        await region.ExpectMsgAsync<RegisterAck>(3.Seconds());

        // what the last write leaves in the replicator has none of the departed regions
        var written = ((LWWRegister<CoordinatorState>)last.Modify(null!)).Value;
        written.Regions.Keys.Should().BeEquivalentTo(new[] { region.Ref });
        written.RegionProxies.Should().BeEmpty();
    }

    [Fact(DisplayName = "Should_IgnoreLateReplies_When_RememberedShardsWereAlreadyLoaded")]
    public async Task Should_IgnoreLateReplies_When_RememberedShardsWereAlreadyLoaded()
    {
        var replicator = CreateTestProbe();
        var store = Sys.ActorOf(DDataRememberEntitiesCoordinatorStore.Props(
            "Entity", ClusterShardingSettings.Create(Sys), replicator.Ref, majorityMinCap: 0));
        var get = await replicator.ExpectMsgAsync<Get>(3.Seconds());
        store.Tell(RememberEntitiesCoordinatorStore.GetShards.Instance, TestActor);
        replicator.Reply(new GetSuccess(get.Key, get.Request, GSet.Create("shard-1")));
        await ExpectMsgAsync<RememberEntitiesCoordinatorStore.RememberedShards>(3.Seconds());

        // a failure doesn't start another read
        store.Tell(new GetFailure(get.Key, get.Request), replicator.Ref);
        await replicator.ExpectNoMsgAsync(500.Milliseconds());

        // and a result isn't kept for the next request
        store.Tell(new GetSuccess(get.Key, get.Request, GSet.Create("shard-1")), replicator.Ref);
        store.Tell(new NotFound(get.Key, get.Request), replicator.Ref);
        store.Tell(RememberEntitiesCoordinatorStore.GetShards.Instance, TestActor);
        await ExpectNoMsgAsync(500.Milliseconds());
    }

    [Fact(DisplayName = "Should_LoadRememberedShardsAgain_When_ReplicatorWasRecreated")]
    public async Task Should_LoadRememberedShardsAgain_When_ReplicatorWasRecreated()
    {
        var replicator = CreateTestProbe();
        var store = Sys.ActorOf(DDataRememberEntitiesCoordinatorStore.Props(
            "Entity", ClusterShardingSettings.Create(Sys), replicator.Ref, majorityMinCap: 0));
        await replicator.ExpectMsgAsync<Get>(3.Seconds());
        store.Tell(RememberEntitiesCoordinatorStore.GetShards.Instance, TestActor);

        Sys.EventStream.Publish(Recreated);
        var again = await replicator.ExpectMsgAsync<Get>(3.Seconds());
        replicator.Reply(new GetSuccess(again.Key, again.Request, GSet.Create("shard-1")));
        (await ExpectMsgAsync<RememberEntitiesCoordinatorStore.RememberedShards>(3.Seconds()))
            .Entities.Should().BeEquivalentTo("shard-1");

        // already loaded
        Sys.EventStream.Publish(Recreated);
        await replicator.ExpectNoMsgAsync(500.Milliseconds());
    }
}
