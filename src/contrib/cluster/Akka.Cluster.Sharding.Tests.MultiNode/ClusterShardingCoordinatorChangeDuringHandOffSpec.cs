//-----------------------------------------------------------------------
// <copyright file="ClusterShardingCoordinatorChangeDuringHandOffSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.MultiNode.TestAdapter;
using Akka.Remote.TestKit;
using FluentAssertions;

namespace Akka.Cluster.Sharding.Tests
{
    public class ClusterShardingCoordinatorChangeDuringHandOffSpecConfig : MultiNodeClusterShardingConfig
    {
        public RoleName First { get; }
        public RoleName Second { get; }
        public RoleName Third { get; }

        public ClusterShardingCoordinatorChangeDuringHandOffSpecConfig()
            : base(StateStoreMode.DData, loglevel: "DEBUG")
        {
            First = Role("first");
            Second = Role("second");
            Third = Role("third");
        }
    }

    /// <summary>
    /// The node of the coordinator leaves the cluster while a shard on another node is handing off. The new
    /// coordinator recovers the old location of the shard, and tells the region to host it again.
    /// </summary>
    public class ClusterShardingCoordinatorChangeDuringHandOffSpec
        : MultiNodeClusterShardingSpec<ClusterShardingCoordinatorChangeDuringHandOffSpecConfig>
    {
        private const string ShardId = "shard";
        private const int MessageCount = 10;

        [Serializable]
        private sealed record Ping(int Number);

        [Serializable]
        private sealed record Pong(int Number, Address Address);

        private sealed class MessageExtractor : IMessageExtractor
        {
            public string? EntityId(object message) => message is Ping ? "entity" : null;

            public object EntityMessage(object message) => message;

            public string? ShardId(object message)
                => message is Ping ? ClusterShardingCoordinatorChangeDuringHandOffSpec.ShardId : null;

            public string ShardId(string entityId, object? messageHint = null)
                => ClusterShardingCoordinatorChangeDuringHandOffSpec.ShardId;
        }

        /// <summary>
        /// Needs time to stop, like an entity that still has to save its state: it runs until the test sends "stop-now".
        /// </summary>
        private sealed class SlowStoppingEntity : ReceiveActor
        {
            public SlowStoppingEntity(IActorRef probe)
            {
                var address = Cluster.Get(Context.System).SelfAddress;
                Receive<Ping>(p => Sender.Tell(new Pong(p.Number, address)));
                Receive<string>(m => m == "hand-off-stop", _ => probe.Tell("stopping"));
                Receive<string>(m => m == "stop-now", _ => Context.Stop(Self));
            }
        }

        /// <summary>
        /// Allocates every shard to one node and rebalances the shard once, when the test asks for it.
        /// </summary>
        private sealed class RebalanceOnDemandStrategy : IShardAllocationStrategy
        {
            private readonly Address _target;
            private int _rebalanceRequested;

            public RebalanceOnDemandStrategy(Address target) => _target = target;

            public void RequestRebalance() => Interlocked.Exchange(ref _rebalanceRequested, 1);

            public Task<IActorRef> AllocateShard(IActorRef requester, string shardId,
                IImmutableDictionary<IActorRef, IImmutableList<string>> currentShardAllocations)
                => Task.FromResult(currentShardAllocations.Keys.First(r => r.Path.Address.Equals(_target)));

            public Task<IImmutableSet<string>> Rebalance(
                IImmutableDictionary<IActorRef, IImmutableList<string>> currentShardAllocations,
                IImmutableSet<string> rebalanceInProgress)
                => Task.FromResult<IImmutableSet<string>>(Interlocked.Exchange(ref _rebalanceRequested, 0) == 1
                    ? ImmutableHashSet.Create(ClusterShardingCoordinatorChangeDuringHandOffSpec.ShardId)
                    : ImmutableHashSet<string>.Empty);
        }

        public ClusterShardingCoordinatorChangeDuringHandOffSpec()
            : base(new ClusterShardingCoordinatorChangeDuringHandOffSpecConfig(),
                typeof(ClusterShardingCoordinatorChangeDuringHandOffSpec))
        {
        }

        [MultiNodeFact]
        public async Task Should_deliver_messages_when_the_coordinator_leaves_while_a_shard_is_handing_off()
        {
            var second = (await NodeAsync(Config.Second)).Address;
            var third = (await NodeAsync(Config.Third)).Address;

            // the first coordinator starts the shard on the second node, the next one moves it to the third
            var strategy = new RebalanceOnDemandStrategy(IsNode(Config.First) ? second : third);
            IActorRef region = ActorRefs.Nobody;
            void Start() => region = StartSharding(Sys, "entity", new MessageExtractor(),
                Props.Create(() => new SlowStoppingEntity(TestActor)), allocationStrategy: strategy,
                handOffStopMessage: "hand-off-stop");

            await JoinAsync(Config.First, Config.First, Start);
            await JoinAsync(Config.Second, Config.First, Start);
            await JoinAsync(Config.Third, Config.First, Start);
            await AwaitRegionsAsync(region, 3);
            await EnterBarrierAsync("regions-registered");

            await RunOnAsync(async () =>
            {
                region.Tell(new Ping(0));
                (await ExpectMsgAsync<Pong>(TimeSpan.FromSeconds(20))).Should().Be(new Pong(0, second));
            }, Config.Third);
            await EnterBarrierAsync("shard-started");

            RunOn(() => strategy.RequestRebalance(), Config.First);
            IActorRef entity = ActorRefs.Nobody;
            await RunOnAsync(async () =>
            {
                await ExpectMsgAsync("stopping", TimeSpan.FromSeconds(30));
                entity = LastSender;
            }, Config.Second);
            await EnterBarrierAsync("handing-off");

            RunOn(() => Cluster.Leave(Cluster.SelfAddress), Config.First);
            await RunOnAsync(() => AwaitRegionsAsync(region, 2), Config.Second, Config.Third);
            await EnterBarrierAsync("coordinator-changed");

            await RunOnAsync(async () =>
            {
                foreach (var number in Enumerable.Range(1, MessageCount))
                    region.Tell(new Ping(number));
                await ExpectNoMsgAsync(TimeSpan.FromSeconds(2));
            }, Config.Third);
            await EnterBarrierAsync("messages-sent");

            RunOn(() => entity.Tell("stop-now"), Config.Second);
            await RunOnAsync(async () =>
            {
                foreach (var number in Enumerable.Range(1, MessageCount))
                    (await ExpectMsgAsync<Pong>(TimeSpan.FromSeconds(20))).Should().Be(new Pong(number, third));
            }, Config.Third);
            await EnterBarrierAsync("messages-delivered");
        }

        /// <summary>
        /// Completes when the current coordinator knows the expected number of regions.
        /// </summary>
        private Task AwaitRegionsAsync(IActorRef region, int count)
        {
            return AwaitAssertAsync(async () =>
            {
                var probe = CreateTestProbe();
                region.Tell(GetCurrentRegions.Instance, probe.Ref);
                (await probe.ExpectMsgAsync<CurrentRegions>(TimeSpan.FromSeconds(1))).Regions.Count.Should().Be(count);
            }, TimeSpan.FromSeconds(40));
        }
    }
}
