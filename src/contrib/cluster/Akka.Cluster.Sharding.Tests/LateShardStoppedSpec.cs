//-----------------------------------------------------------------------
// <copyright file="LateShardStoppedSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Tools.Singleton;
using Akka.Configuration;
using Akka.TestKit;
using FluentAssertions;
using Xunit;
using static Akka.Cluster.Sharding.ShardCoordinator;

namespace Akka.Cluster.Sharding.Tests
{
    /// <summary>
    /// The coordinator's late-deallocation safety net (#7500): when the owning region reports that a shard
    /// finished handing off after its <see cref="RebalanceWorker"/> had already timed out, the coordinator
    /// still has the shard allocated to that region and may have told regions (the owner included) that the
    /// shard lives there again. The re-allocation must therefore go through a regular hand-off round, so that
    /// every region forgets the old home before the shard is started elsewhere; otherwise the owner keeps
    /// routing the shard to itself and the shard runs on two nodes.
    /// </summary>
    public abstract class LateShardStoppedSpec : AkkaSpec
    {
        private static readonly TimeSpan ExpectTimeout = TimeSpan.FromSeconds(10);

        private static Config BaseConfig =>
            ConfigurationFactory.ParseString(@"
                akka.loglevel = DEBUG
                akka.actor.provider = cluster
                akka.remote.dot-netty.tcp.port = 0
                akka.cluster.sharding.distributed-data.durable.keys = []
                akka.cluster.sharding.rebalance-interval = 200ms
                akka.cluster.sharding.handoff-timeout = 1s")
                .WithFallback(ClusterSingleton.DefaultConfig())
                .WithFallback(ClusterSharding.DefaultConfig());

        private sealed class EchoEntity : ReceiveActor
        {
            public EchoEntity() => ReceiveAny(m => Sender.Tell(m));
        }

        private sealed class SingleShardExtractor : IMessageExtractor
        {
            public string? EntityId(object message) => message is string ? "e1" : null;
            public object EntityMessage(object message) => message;
            public string? ShardId(object message) => message is string ? "S" : null;
            public string ShardId(string entityId, object? messageHint = null) => "S";
        }

        /// <summary>
        /// Allocates to <see cref="AllocateTo"/> (or the requester) and rebalances <see cref="RebalanceOnce"/> once.
        /// </summary>
        private sealed class ControlledStrategy : IShardAllocationStrategy
        {
            private IActorRef? _allocateTo;
            private string? _rebalanceOnce;

            public IActorRef? AllocateTo
            {
                get => Volatile.Read(ref _allocateTo);
                set => Volatile.Write(ref _allocateTo, value);
            }

            public string? RebalanceOnce
            {
                set => Volatile.Write(ref _rebalanceOnce, value);
            }

            public Task<IActorRef> AllocateShard(IActorRef requester, string shardId,
                IImmutableDictionary<IActorRef, IImmutableList<string>> currentShardAllocations)
                => Task.FromResult(AllocateTo ?? requester);

            public Task<IImmutableSet<string>> Rebalance(
                IImmutableDictionary<IActorRef, IImmutableList<string>> currentShardAllocations,
                IImmutableSet<string> rebalanceInProgress)
            {
                var shard = Interlocked.Exchange(ref _rebalanceOnce, null);
                IImmutableSet<string> result = shard is null
                    ? ImmutableHashSet<string>.Empty
                    : ImmutableHashSet.Create(shard);
                return Task.FromResult(result);
            }
        }

        protected LateShardStoppedSpec(Config stateStoreConfig, ITestOutputHelper output)
            : base(stateStoreConfig.WithFallback(BaseConfig), output)
        {
        }

        /// <summary>
        /// Starts the real region A with shard S allocated to it, and registers region B, played by a probe.
        /// </summary>
        private async Task<(ControlledStrategy Strategy, IActorRef RegionA, IActorRef Coordinator, TestProbe RegionB)>
            StartRegionsAsync()
        {
            var cluster = Cluster.Get(Sys);
            await cluster.JoinAsync(cluster.SelfAddress).WaitAsync(ExpectTimeout);

            var strategy = new ControlledStrategy();
            var regionA = await ClusterSharding.Get(Sys).StartAsync(
                "Entity", Props.Create<EchoEntity>(), ClusterShardingSettings.Create(Sys), new SingleShardExtractor(),
                strategy, PoisonPill.Instance);

            // shard S is allocated to the real region A (the requester)
            regionA.Tell("hello");
            await ExpectMsgAsync("hello", ExpectTimeout);

            IActorRef coordinator = null!;
            await AwaitAssertAsync(async () =>
            {
                coordinator = await Sys.ActorSelection("/system/sharding/EntityCoordinator/singleton/coordinator")
                    .ResolveOne(TimeSpan.FromSeconds(1));
            }, ExpectTimeout);

            var regionB = CreateTestProbe();
            coordinator.Tell(new Register(regionB.Ref), regionB.Ref);
            await regionB.ExpectMsgAsync<RegisterAck>(ExpectTimeout);

            return (strategy, regionA, coordinator, regionB);
        }

        /// <summary>
        /// The probe is a local "region": stop it, or the coordinator defers its termination at shutdown until
        /// the probe terminates.
        /// </summary>
        private async Task StopProbeRegionAsync(ControlledStrategy strategy, TestProbe region)
        {
            strategy.AllocateTo = null;
            await WatchAsync(region.Ref);
            Sys.Stop(region.Ref);
            await ExpectTerminatedAsync(region.Ref, ExpectTimeout);
        }

        [Fact(DisplayName = "Should_HandOffShardFromAllRegionsBeforeReallocating_When_ShardStopsAfterItsRebalanceTimedOut")]
        public async Task Should_HandOffShardFromAllRegionsBeforeReallocating_When_ShardStopsAfterItsRebalanceTimedOut()
        {
            var (strategy, regionA, coordinator, regionB) = await StartRegionsAsync();

            // re-allocations go to B; rebalance S away from A once
            strategy.AllocateTo = regionB.Ref;
            strategy.RebalanceOnce = "S";

            var begin = await regionB.ExpectMsgAsync<BeginHandOff>(ExpectTimeout);
            begin.Shard.Should().Be("S");
            var worker = regionB.LastSender;

            // the worker sends all its BeginHandOff messages from its constructor; once it answers Identify
            // A's BeginHandOff is ahead of the next message in A's mailbox
            worker.Tell(new Identify(null), TestActor);
            await ExpectMsgAsync<ActorIdentity>(ExpectTimeout);

            // B never acks, so the worker times out without handing S off. A has forgotten S's home, so this
            // message makes A ask the coordinator, which defers the request until the rebalance is over and
            // then answers that S is still at A: A routes S to itself again.
            var duringProbe = CreateTestProbe();
            regionA.Tell("during", duringProbe.Ref);
            await duringProbe.ExpectMsgAsync("during", ExpectTimeout);

            var asker = CreateTestProbe();
            coordinator.Tell(new GetShardHome("S"), asker.Ref);
            (await asker.ExpectMsgAsync<ShardHome>(ExpectTimeout)).Ref.Should().Be(regionA,
                "the timed-out rebalance leaves S allocated to A");

            // Play the part of a hand-off that outlives its worker (in production: entities that take longer
            // than handoff-timeout to stop): A stops its shard only now and, because no RebalanceWorker is
            // waiting for it any more, sends the backup ShardStopped to the coordinator.
            var handOffProbe = CreateTestProbe();
            regionA.Tell(new HandOff("S"), handOffProbe.Ref);
            await handOffProbe.ExpectMsgAsync<ShardStopped>(ExpectTimeout);

            // The coordinator must not move S to B before every region has forgotten that S lives at A.
            var first = await regionB.ExpectMsgAsync<object>(ExpectTimeout);
            first.Should().BeOfType<BeginHandOff>(
                "the late deallocation has to run a hand-off round before S is allocated to another region");
            ((BeginHandOff)first).Shard.Should().Be("S");
            regionB.Reply(new BeginHandOffAck("S"));

            var host = await regionB.ExpectMsgAsync<HostShard>(ExpectTimeout);
            host.Shard.Should().Be("S");
            regionB.Reply(new ShardStarted("S"));

            coordinator.Tell(new GetShardHome("S"), asker.Ref);
            (await asker.ExpectMsgAsync<ShardHome>(ExpectTimeout)).Ref.Should().Be(regionB.Ref);

            // A forwards S's traffic to B instead of starting S again
            regionA.Tell("after");
            await regionB.ExpectMsgAsync("after", ExpectTimeout);
            await ExpectNoMsgAsync(TimeSpan.FromMilliseconds(300));

            var state = await regionA.Ask<CurrentShardRegionState>(GetShardRegionState.Instance, ExpectTimeout);
            state.Shards.Should().NotContain(s => s.ShardId == "S",
                "S is allocated to region B, so region A must not host it");

            await StopProbeRegionAsync(strategy, regionB);
        }

        [Fact(DisplayName = "Should_KeepShardWhereItIs_When_OwnerReportsShardStoppedWithoutTimedOutHandOff")]
        public async Task Should_KeepShardWhereItIs_When_OwnerReportsShardStoppedWithoutTimedOutHandOff()
        {
            var (strategy, regionA, coordinator, regionB) = await StartRegionsAsync();
            strategy.AllocateTo = regionB.Ref;

            // A region sends ShardStopped after every hand-off of a shard, and after a successful one it can
            // arrive once the shard has been allocated to that same region again. Without a timed-out hand-off
            // of S there is nothing to clean up, so S must be neither handed off nor re-allocated.
            await EventFilter.Info(contains: "late deallocation").ExpectAsync(0, async () =>
            {
                coordinator.Tell(new ShardStopped("S"), regionA);
                coordinator.Tell(new Identify("flush"), TestActor);
                await ExpectMsgAsync<ActorIdentity>(ExpectTimeout);
            });
            await regionB.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(500));

            var asker = CreateTestProbe();
            coordinator.Tell(new GetShardHome("S"), asker.Ref);
            (await asker.ExpectMsgAsync<ShardHome>(ExpectTimeout)).Ref.Should().Be(regionA);

            regionA.Tell("still-here");
            await ExpectMsgAsync("still-here", ExpectTimeout);

            await StopProbeRegionAsync(strategy, regionB);
        }
    }

    public sealed class DDataLateShardStoppedSpec : LateShardStoppedSpec
    {
        public DDataLateShardStoppedSpec(ITestOutputHelper output)
            : base(ConfigurationFactory.ParseString("akka.cluster.sharding.state-store-mode = ddata"), output)
        {
        }
    }

    public sealed class PersistentLateShardStoppedSpec : LateShardStoppedSpec
    {
        public PersistentLateShardStoppedSpec(ITestOutputHelper output)
            : base(ConfigurationFactory.ParseString(@"
                akka.cluster.sharding.state-store-mode = persistence
                akka.cluster.sharding.journal-plugin-id = ""akka.persistence.journal.inmem""
                "), output)
        {
        }
    }
}
