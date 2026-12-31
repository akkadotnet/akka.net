//-----------------------------------------------------------------------
// <copyright file="ShardCoordinatorShardStoppedSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Tools.Singleton;
using Akka.Configuration;
using Akka.DistributedData;
using Akka.Persistence;
using Akka.Persistence.Journal;
using Akka.TestKit;
using FluentAssertions;
using Xunit;
using static Akka.Cluster.Sharding.ShardCoordinator;
using Get = Akka.DistributedData.Get;

namespace Akka.Cluster.Sharding.Tests;

/// <summary>
/// A region reports <see cref="ShardStopped"/> for a shard that the coordinator still has at that region, for example
/// because the rebalance worker timed out. The coordinator then has to find a new home for the shard.
/// </summary>
public sealed class ShardCoordinatorShardStoppedSpec : AkkaSpec
{
    private const string ShardId = "1";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private static Config SpecConfig =>
        ConfigurationFactory.ParseString($@"
            akka.loglevel = DEBUG
            akka.actor.provider = cluster
            akka.remote.dot-netty.tcp.port = 0
            akka.cluster.sharding.handoff-timeout = 2s
            akka.persistence.journal.rejecting.class = ""{typeof(RejectingJournal).AssemblyQualifiedName}""
            akka.cluster.sharding.journal-plugin-id = akka.persistence.journal.rejecting
            akka.cluster.sharding.snapshot-plugin-id = akka.persistence.snapshot-store.inmem")
            .WithFallback(ClusterSingleton.DefaultConfig())
            .WithFallback(ClusterSharding.DefaultConfig());

    /// <summary>
    /// Rejects the next deallocation of a shard when the test asks for it.
    /// </summary>
    private sealed class RejectingJournal : MemoryJournal
    {
        private static int _rejectDeallocation;

        public static void RejectNextDeallocation() => Interlocked.Exchange(ref _rejectDeallocation, 1);

        protected override async Task<IImmutableList<Exception>> WriteMessagesAsync(IEnumerable<AtomicWrite> messages, CancellationToken cancellationToken)
        {
            var writes = messages.ToList();
            var isDeallocation = writes.Count == 1
                && ((IEnumerable<IPersistentRepresentation>)writes[0].Payload).Single().Payload is ShardHomeDeallocated;
            if (isDeallocation && Interlocked.Exchange(ref _rejectDeallocation, 0) == 1)
                return ImmutableList.Create<Exception>(new NotSupportedException("Rejected by the test"));

            return await base.WriteMessagesAsync(writes, cancellationToken);
        }
    }

    /// <summary>
    /// Allocates every shard to the region that the test has chosen, as long as the coordinator offers it.
    /// </summary>
    private sealed class AllocateToTarget : IShardAllocationStrategy
    {
        public volatile IActorRef Target = ActorRefs.Nobody;
        public volatile Func<Task<IActorRef>>? Allocation;

        public Task<IActorRef> AllocateShard(IActorRef requester, string shardId,
            IImmutableDictionary<IActorRef, IImmutableList<string>> currentShardAllocations)
            => Allocation?.Invoke()
               ?? Task.FromResult(currentShardAllocations.ContainsKey(Target) ? Target : currentShardAllocations.Keys.First());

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

    [Fact(DisplayName = "Should report region removal and each failure to reallocate its shard")]
    public async Task Should_ReportRemovalAndFailure_When_ReallocationFails()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var coordinator = await StartDDataCoordinatorAsync(cancellationToken);
        var events = CreateTestProbe();
        Sys.EventStream.Subscribe(events.Ref, typeof(IClusterDiagnosticEvent));
        coordinator.Tell(new RegionStopped(_oldHome.Ref), _oldHome.Ref);
        await AcknowledgeUpdateAsync<ShardRegionTerminated>(cancellationToken);
        var removed = await events.ExpectMsgAsync<ShardRegionRemoved>(Timeout, cancellationToken: cancellationToken);
        removed.Region.Should().Be(_oldHome.Ref);
        removed.ShardIds.Should().ContainSingle().Which.Should().Be(ShardId);

        _strategy.Allocation = () => Task.FromCanceled<IActorRef>(new CancellationToken(true));
        coordinator.Tell(new GetShardHome(ShardId), _newHome.Ref);
        (await events.ExpectMsgAsync<ShardAllocationFailed>(Timeout, cancellationToken: cancellationToken))
            .Should().Be(new ShardAllocationFailed("Entity", ShardId));

        _strategy.Allocation = () => throw new InvalidOperationException("Allocation rejected");
        await EventFilter.Exception<InvalidOperationException>(message: "Allocation rejected").ExpectOneAsync(async () =>
        {
            coordinator.Tell(new GetShardHome(ShardId), _newHome.Ref);
            (await events.ExpectMsgAsync<ShardAllocationFailed>(Timeout, cancellationToken: cancellationToken))
                .Should().Be(new ShardAllocationFailed("Entity", ShardId));
        }, cancellationToken);
    }

    [Fact(DisplayName = "Should_NotNameTheOldHome_When_TheShardStoppedDuringAnotherStateUpdate")]
    public async Task Should_NotNameTheOldHome_When_TheShardStoppedDuringAnotherStateUpdate()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var events = CreateTestProbe();
        Sys.EventStream.Subscribe(events.Ref, typeof(ShardAllocated));
        var coordinator = await StartDDataCoordinatorAsync(cancellationToken);
        (await events.ExpectMsgAsync<ShardAllocated>(Timeout, cancellationToken: cancellationToken))
            .Should().Be(new ShardAllocated("Entity", ShardId, _oldHome.Ref));
        coordinator.Tell(new ShardStarted(ShardId), _oldHome.Ref);

        // the coordinator writes the home of another shard, and can't handle ShardStopped before that is done
        coordinator.Tell(new GetShardHome("2"), _newHome.Ref);
        var otherUpdate = await _replicator.ExpectMsgAsync<Update>(Timeout, cancellationToken: cancellationToken);
        coordinator.Tell(new ShardStopped(ShardId), _oldHome.Ref);
        coordinator.Tell(new GetShardHome(ShardId), _oldHome.Ref);
        await _oldHome.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(300), cancellationToken);

        _replicator.Reply(new UpdateSuccess(otherUpdate.Key, otherUpdate.Request));
        await AcknowledgeUpdateAsync<ShardHomeDeallocated>(cancellationToken);
        await AcknowledgeUpdateAsync<ShardHomeAllocated>(cancellationToken);
        var home = await _oldHome.ExpectMsgAsync<ShardHome>(Timeout, cancellationToken: cancellationToken);
        home.Ref.Should().Be(_newHome.Ref);
    }

    [Fact(DisplayName = "Should_KeepTheHome_When_ShardStoppedWasSentBeforeTheRegionReceivedHostShard")]
    public async Task Should_KeepTheHome_When_ShardStoppedWasSentBeforeTheRegionReceivedHostShard()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var coordinator = await StartDDataCoordinatorAsync(cancellationToken);

        // the region answers HostShard first, so this is about an earlier incarnation of the shard
        coordinator.Tell(new ShardStopped(ShardId), _oldHome.Ref);
        await _replicator.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(300), cancellationToken);

        coordinator.Tell(new ShardStarted(ShardId), _oldHome.Ref);
        coordinator.Tell(new ShardStopped(ShardId), _oldHome.Ref);
        await AcknowledgeUpdateAsync<ShardHomeDeallocated>(cancellationToken);
    }

    [Fact(DisplayName = "Should_AnswerRequestsForTheShardHome_When_TheJournalRejectedTheDeallocation")]
    public async Task Should_AnswerRequestsForTheShardHome_When_TheJournalRejectedTheDeallocation()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var coordinator = Sys.ActorOf(PersistentShardCoordinator.Props("Entity", ClusterShardingSettings.Create(Sys), _strategy));
        foreach (var region in new[] { _oldHome, _newHome })
        {
            // the coordinator ignores registrations until it has recovered
            await AwaitAssertAsync(async () =>
            {
                coordinator.Tell(new Register(region.Ref), region.Ref);
                await region.ExpectMsgAsync<RegisterAck>(TimeSpan.FromMilliseconds(500), cancellationToken: cancellationToken);
            }, TimeSpan.FromSeconds(10), cancellationToken: cancellationToken);
        }

        _strategy.Target = _oldHome.Ref;
        coordinator.Tell(new GetShardHome(ShardId), _oldHome.Ref);
        await _oldHome.FishForMessageAsync(m => m is ShardHome, Timeout, cancellationToken: cancellationToken);
        coordinator.Tell(new ShardStarted(ShardId), _oldHome.Ref);
        _strategy.Target = _newHome.Ref;

        RejectingJournal.RejectNextDeallocation();
        coordinator.Tell(new ShardStopped(ShardId), _oldHome.Ref);
        coordinator.Tell(new GetShardHome(ShardId), _oldHome.Ref);
        var home = await _oldHome.ExpectMsgAsync<ShardHome>(Timeout, cancellationToken: cancellationToken);
        home.Ref.Should().Be(_oldHome.Ref, "the shard was not deallocated");

        // the region reports the stopped shard again, and this time the journal stores the event
        coordinator.Tell(new ShardStopped(ShardId), _oldHome.Ref);
        await _newHome.FishForMessageAsync(m => m is HostShard, Timeout, cancellationToken: cancellationToken);
    }

    [Fact(DisplayName = "Should_KeepOrStopTheShard_When_ARegionRegistersWithShardsThatItRuns")]
    public async Task Should_KeepOrStopTheShard_When_ARegionRegistersWithShardsThatItRuns()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var coordinator = await StartDDataCoordinatorAsync(cancellationToken);
        coordinator.Tell(new ShardStarted(ShardId), _oldHome.Ref);

        // the coordinator doesn't know this region, which already runs a shard of the old home and two without a home
        var region = CreateTestProbe();
        coordinator.Tell(new Register(region.Ref, ImmutableHashSet.Create(ShardId, "2", "3")), region.Ref);
        await AcknowledgeUpdateAsync<ShardRegionRegistered>(cancellationToken);
        await AcknowledgeUpdateAsync<ShardHomeAllocated>(cancellationToken);
        await AcknowledgeUpdateAsync<ShardHomeAllocated>(cancellationToken);

        var received = new List<object>();
        for (var i = 0; i < 5; i++)
            received.Add(await region.ExpectMsgAsync<object>(Timeout, cancellationToken: cancellationToken));
        received.Should().BeEquivalentTo(new object[]
        {
            new RegisterAck(coordinator), new BeginHandOff(ShardId), new HandOff(ShardId), new HostShard("2"), new HostShard("3")
        }, options => options.RespectingRuntimeTypes());
        received.FindIndex(m => m is BeginHandOff).Should().BeLessThan(received.FindIndex(m => m is HandOff));

        // the stopped copy doesn't change the home of the shard
        coordinator.Tell(new ShardStopped(ShardId), region.Ref);
        foreach (var (shard, home) in new[] { (ShardId, _oldHome.Ref), ("2", region.Ref), ("3", region.Ref) })
        {
            coordinator.Tell(new GetShardHome(shard), _newHome.Ref);
            (await _newHome.ExpectMsgAsync<ShardHome>(Timeout, cancellationToken: cancellationToken)).Should().Be(new ShardHome(shard, home));
        }
    }

    [Fact(DisplayName = "Should_StopTheSecondCopy_When_ThePersistedStateDoesNotKnowThatTheShardRunsOnAnotherNode")]
    public async Task Should_StopTheSecondCopy_When_ThePersistedStateDoesNotKnowThatTheShardRunsOnAnotherNode()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var cluster = Cluster.Get(Sys);
        await cluster.JoinAsync(cluster.SelfAddress, cancellationToken);
        var otherNode = ActorSystem.Create(Sys.Name, Sys.Settings.Config);
        try
        {
            InitializeLogger(otherNode);
            var otherCluster = Cluster.Get(otherNode);
            await otherCluster.JoinAsync(cluster.SelfAddress, cancellationToken);
            var remoteHome = CreateTestProbe(otherNode);
            var coordinator = Sys.ActorOf(PersistentShardCoordinator.Props("Entity", ClusterShardingSettings.Create(Sys), _strategy), "coordinator");
            var remoteCoordinator = await otherNode.ActorSelection(new RootActorPath(cluster.SelfAddress) / "user" / "coordinator")
                .ResolveOne(Timeout, cancellationToken);

            // the shard runs at the other node, but another region registers first and gets it (#9427)
            await RegisterAsync(coordinator, _newHome, ImmutableHashSet<string>.Empty);
            _strategy.Target = _newHome.Ref;
            coordinator.Tell(new GetShardHome(ShardId), _newHome.Ref);
            await _newHome.FishForMessageAsync(m => m is ShardHome, Timeout, cancellationToken: cancellationToken);

            await RegisterAsync(remoteCoordinator, remoteHome, ImmutableHashSet.Create(ShardId, "2", "3"));
            await remoteHome.FishForMessageAsync(m => m is BeginHandOff { Shard: ShardId }, Timeout, cancellationToken: cancellationToken);
            await remoteHome.FishForMessageAsync(m => m is HandOff { Shard: ShardId }, Timeout, cancellationToken: cancellationToken);
            remoteHome.LastSender.Should().Be(remoteCoordinator);
            foreach (var (shard, home) in new[] { (ShardId, _newHome.Ref.Path.Name), ("2", remoteHome.Ref.Path.Name), ("3", remoteHome.Ref.Path.Name) })
            {
                coordinator.Tell(new GetShardHome(shard), _newHome.Ref);
                var answer = (ShardHome)await _newHome.FishForMessageAsync(m => m is ShardHome, Timeout, cancellationToken: cancellationToken);
                answer.Shard.Should().Be(shard);
                answer.Ref.Path.Name.Should().Be(home);
                answer.Ref.Path.Address.HasLocalScope.Should().Be(shard == ShardId);
            }
        }
        finally
        {
            await ShutdownAsync(otherNode);
        }

        // the coordinator ignores registrations until it has recovered and knows the node of the region
        Task RegisterAsync(IActorRef coordinator, TestProbe region, IImmutableSet<string> shards) => AwaitAssertAsync(async () =>
        {
            coordinator.Tell(new Register(region.Ref, shards), region.Ref);
            await region.ExpectMsgAsync<RegisterAck>(TimeSpan.FromMilliseconds(500), cancellationToken: cancellationToken);
        }, TimeSpan.FromSeconds(10), cancellationToken: cancellationToken);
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
