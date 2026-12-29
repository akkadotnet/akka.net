//-----------------------------------------------------------------------
// <copyright file="ShardCoordinatorShardStoppedSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Tools.Singleton;
using Akka.Configuration;
using Akka.DistributedData;
using Akka.TestKit;
using FluentAssertions;
using Xunit;
using static Akka.Cluster.Sharding.ShardCoordinator;
using Get = Akka.DistributedData.Get;

namespace Akka.Cluster.Sharding.Tests;

/// <summary>
/// Checks allocation and retry after a graceful shutdown hand-off times out.
/// </summary>
public sealed class ShardCoordinatorShardStoppedSpec : AkkaSpec
{
    private const string ShardId = "1";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private static Config SpecConfig =>
        ConfigurationFactory.ParseString(@"
            akka.loglevel = DEBUG
            akka.actor.provider = cluster
            akka.remote.dot-netty.tcp.port = 0
            akka.cluster.sharding.handoff-timeout = 2s")
            .WithFallback(ClusterSingleton.DefaultConfig())
            .WithFallback(ClusterSharding.DefaultConfig());

    /// <summary>
    /// Allocates every shard to the region that the test has chosen, as long as the coordinator offers it.
    /// </summary>
    private sealed class AllocateToTarget : IShardAllocationStrategy
    {
        public volatile IActorRef Target = ActorRefs.Nobody;

        public Task<IActorRef> AllocateShard(IActorRef requester, string shardId,
            IImmutableDictionary<IActorRef, IImmutableList<string>> currentShardAllocations)
            => Task.FromResult(currentShardAllocations.ContainsKey(Target) ? Target : currentShardAllocations.Keys.First());

        public Task<IImmutableSet<string>> Rebalance(
            IImmutableDictionary<IActorRef, IImmutableList<string>> currentShardAllocations,
            IImmutableSet<string> rebalanceInProgress)
            => Task.FromResult<IImmutableSet<string>>(ImmutableHashSet<string>.Empty);
    }

    private readonly AllocateToTarget _strategy = new();
    private readonly TestProbe _replicator;
    private readonly TestProbe _oldHome;
    private readonly TestProbe _newHome;

    public ShardCoordinatorShardStoppedSpec(ITestOutputHelper output) : base(SpecConfig, output)
    {
        _replicator = CreateTestProbe();
        _oldHome = CreateTestProbe();
        _newHome = CreateTestProbe();
    }

    private async Task AcknowledgeUpdateAsync<TEvent>(CancellationToken cancellationToken) where TEvent : IDomainEvent
    {
        var update = await _replicator.ExpectMsgAsync<Update>(Timeout, cancellationToken: cancellationToken);
        update.Request.Should().BeOfType<TEvent>();
        _replicator.Reply(new UpdateSuccess(update.Key, update.Request));
    }

    /// <summary>
    /// Starts a DData coordinator with two regions, and allocates the shard to the first one. The region has not
    /// answered HostShard yet.
    /// </summary>
    private async Task<IActorRef> StartDDataCoordinatorAsync(CancellationToken cancellationToken)
    {
        var coordinator = Sys.ActorOf(DDataShardCoordinator.Props("Entity", ClusterShardingSettings.Create(Sys), _strategy,
            _replicator.Ref, majorityMinCap: 0, rememberEntitiesStoreProvider: null!));
        var get = await _replicator.ExpectMsgAsync<Get>(Timeout, cancellationToken: cancellationToken);
        _replicator.Reply(new NotFound(get.Key, get.Request));

        foreach (var region in new[] { _oldHome, _newHome })
        {
            coordinator.Tell(new Register(region.Ref), region.Ref);
            await AcknowledgeUpdateAsync<ShardRegionRegistered>(cancellationToken);
            await region.ExpectMsgAsync<RegisterAck>(Timeout, cancellationToken: cancellationToken);
        }

        _strategy.Target = _oldHome.Ref;
        coordinator.Tell(new GetShardHome(ShardId), _oldHome.Ref);
        await AcknowledgeUpdateAsync<ShardHomeAllocated>(cancellationToken);
        await _oldHome.ExpectMsgAsync<HostShard>(Timeout, cancellationToken: cancellationToken);
        await _oldHome.ExpectMsgAsync<ShardHome>(Timeout, cancellationToken: cancellationToken);
        _strategy.Target = _newHome.Ref;
        return coordinator;
    }

    /// <summary>
    /// The old home asks to shut down. On return it has got <see cref="HandOff"/> for its shard, and has not answered yet.
    /// </summary>
    private async Task RequestShutdownAsync(IActorRef coordinator, CancellationToken cancellationToken)
    {
        coordinator.Tell(new GracefulShutdownRequest(_oldHome.Ref), _oldHome.Ref);
        foreach (var region in new[] { _oldHome, _newHome })
        {
            await region.ExpectMsgAsync<BeginHandOff>(Timeout, cancellationToken: cancellationToken);
            region.Reply(new BeginHandOffAck(ShardId));
        }

        await _oldHome.ExpectMsgAsync<HandOff>(Timeout, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Starts a coordinator whose old home is shutting down, and didn't stop its shard before the hand-off timeout.
    /// </summary>
    private async Task<IActorRef> StartWithTimedOutShutdownAsync(CancellationToken cancellationToken)
    {
        var coordinator = await StartDDataCoordinatorAsync(cancellationToken);
        coordinator.Tell(new ShardStarted(ShardId), _oldHome.Ref);
        await EventFilter.Warning(contains: "deallocation didn't complete")
            .ExpectOneAsync(Timeout, () => RequestShutdownAsync(coordinator, cancellationToken), cancellationToken);
        return coordinator;
    }

    [Fact(DisplayName = "Should_NotAllocateToTheRegionThatShutsDown_When_ItsHandOffTimedOut")]
    public async Task Should_NotAllocateToTheRegionThatShutsDown_When_ItsHandOffTimedOut()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var coordinator = await StartWithTimedOutShutdownAsync(cancellationToken);

        _strategy.Target = _oldHome.Ref;
        coordinator.Tell(new GetShardHome("2"), _newHome.Ref);
        await AcknowledgeUpdateAsync<ShardHomeAllocated>(cancellationToken);
        var home = (ShardHome)await _newHome.FishForMessageAsync(m => m is ShardHome, Timeout, cancellationToken: cancellationToken);
        home.Ref.Should().Be(_newHome.Ref, "the old home is still shutting down");
    }

    [Fact(DisplayName = "Should_HandOffTheShardAgain_When_TheRegionRepeatsItsShutdownRequest")]
    public async Task Should_HandOffTheShardAgain_When_TheRegionRepeatsItsShutdownRequest()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var coordinator = await StartWithTimedOutShutdownAsync(cancellationToken);

        await RequestShutdownAsync(coordinator, cancellationToken);
        _oldHome.Reply(new ShardStopped(ShardId));
        await AcknowledgeUpdateAsync<ShardHomeDeallocated>(cancellationToken);
    }
}
