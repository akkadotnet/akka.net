//-----------------------------------------------------------------------
// <copyright file="DDataShardCoordinatorLostReplicatorRequestSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Immutable;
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

namespace Akka.Cluster.Sharding.Tests
{
    /// <summary>
    /// The sharding DData replicator can be stopped and recreated by the <see cref="ClusterShardingGuardian"/>
    /// (#8480). A request that was in flight when it stopped, or that reached its path before it was recreated, is
    /// never answered - not even with a <see cref="GetFailure"/> or <see cref="UpdateTimeout"/> - so the
    /// <see cref="DDataShardCoordinator"/> has to time out and resend it on its own instead of waiting forever.
    /// </summary>
    public class DDataShardCoordinatorLostReplicatorRequestSpec : AkkaSpec
    {
        // the coordinator's own timer fires after the consistency timeout plus at least 1 s
        private static readonly TimeSpan ResendTimeout = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan ExpectTimeout = TimeSpan.FromSeconds(3);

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

        public DDataShardCoordinatorLostReplicatorRequestSpec(ITestOutputHelper output) : base(SpecConfig, output)
        {
        }

        private IActorRef StartCoordinator(TestProbe replicator)
            => Sys.ActorOf(DDataShardCoordinator.Props(
                "Entity",
                ClusterShardingSettings.Create(Sys),
                new AllocateToRequester(),
                replicator.Ref,
                majorityMinCap: 0,
                rememberEntitiesStoreProvider: null!));

        [Fact(DisplayName = "Should_ResendGetOfInitialState_When_ReplicatorNeverAnswers")]
        public async Task Should_ResendGetOfInitialState_When_ReplicatorNeverAnswers()
        {
            var replicator = CreateTestProbe();
            StartCoordinator(replicator);

            // the replicator "dies" with the first request in flight
            var lost = await replicator.ExpectMsgAsync<Get>(ExpectTimeout);

            var resent = await replicator.ExpectMsgAsync<Get>(ResendTimeout);
            resent.Key.Should().Be(lost.Key);
            replicator.Reply(new NotFound(resent.Key, resent.Request));

            // the coordinator is active now and registers a region
            var region = CreateTestProbe();
            replicator.LastSender.Tell(new Register(region.Ref), region.Ref);
            var update = await replicator.ExpectMsgAsync<Update>(ExpectTimeout);
            replicator.Reply(new UpdateSuccess(update.Key, update.Request));
            await region.ExpectMsgAsync<RegisterAck>(ExpectTimeout);
        }

        [Fact(DisplayName = "Should_ResendStateUpdate_When_ReplicatorNeverAnswers")]
        public async Task Should_ResendStateUpdate_When_ReplicatorNeverAnswers()
        {
            var replicator = CreateTestProbe();
            var coordinator = StartCoordinator(replicator);

            var get = await replicator.ExpectMsgAsync<Get>(ExpectTimeout);
            replicator.Reply(new NotFound(get.Key, get.Request));

            var region = CreateTestProbe();
            coordinator.Tell(new Register(region.Ref), region.Ref);

            // the replicator "dies" with the update in flight; the coordinator stashes everything meanwhile
            var lost = await replicator.ExpectMsgAsync<Update>(ExpectTimeout);
            lost.Request.Should().BeOfType<ShardRegionRegistered>();

            var resent = await replicator.ExpectMsgAsync<Update>(ResendTimeout);
            resent.Request.Should().Be(lost.Request);
            replicator.Reply(new UpdateSuccess(resent.Key, resent.Request));

            await region.ExpectMsgAsync<RegisterAck>(ExpectTimeout);
        }
    }
}
