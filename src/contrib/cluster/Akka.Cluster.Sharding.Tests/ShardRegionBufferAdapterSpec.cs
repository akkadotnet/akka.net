//-----------------------------------------------------------------------
// <copyright file="ShardRegionBufferAdapterSpec.cs" company="Akka.NET Project">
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
using Akka.Event;
using Akka.TestKit;
using FluentAssertions;
using Xunit;
using static Akka.Cluster.Sharding.ShardCoordinator;

namespace Akka.Cluster.Sharding.Tests
{
    /// <summary>
    /// The <see cref="ShardRegion"/> stores <see cref="IShardingBufferMessageAdapter.Apply"/>-adapted messages
    /// in its buffer (e.g. while the home of a shard is unknown), so every message that leaves that buffer -
    /// delivered to a local shard, forwarded to another region, or dropped - must be passed through
    /// <see cref="IShardingBufferMessageAdapter.UnApply"/> first.
    /// </summary>
    public class ShardRegionBufferAdapterSpec : AkkaSpec
    {
        private static readonly TimeSpan ExpectTimeout = TimeSpan.FromSeconds(10);

        private static Config SpecConfig =>
            ConfigurationFactory.ParseString(@"
                akka.loglevel = DEBUG
                akka.actor.provider = cluster
                akka.remote.dot-netty.tcp.port = 0
                akka.cluster.sharding.state-store-mode = ddata
                akka.cluster.sharding.distributed-data.durable.keys = []")
                .WithFallback(ClusterSingleton.DefaultConfig())
                .WithFallback(ClusterSharding.DefaultConfig());

        /// <summary>
        /// Deliberately not an <see cref="IWrappedMessage"/>: nothing but <see cref="WrappingAdapter.UnApply"/>
        /// can recover the original message.
        /// </summary>
        private sealed class AdapterEnvelope
        {
            public AdapterEnvelope(object message) => Message = message;
            public object Message { get; }
        }

        private sealed class WrappingAdapter : IShardingBufferMessageAdapter
        {
            public object Apply(object message, IActorContext context) => new AdapterEnvelope(message);

            public object UnApply(object message, IActorContext context)
                => message is AdapterEnvelope e ? e.Message : message;
        }

        private sealed class EchoActor : ReceiveActor
        {
            public EchoActor() => ReceiveAny(m => Sender.Tell(m));
        }

        private sealed class Extractor : IMessageExtractor
        {
            public string? EntityId(object message) => message is int i ? i.ToString() : null;
            public object EntityMessage(object message) => message;
            public string? ShardId(object message) => message is int i ? (i % 10).ToString() : null;
            public string ShardId(string entityId, object? messageHint = null) => (int.Parse(entityId) % 10).ToString();
        }

        private sealed class AllocateToStrategy : IShardAllocationStrategy
        {
            private readonly IActorRef _region;

            public AllocateToStrategy(IActorRef region) => _region = region;

            public Task<IActorRef> AllocateShard(IActorRef requester, string shardId,
                IImmutableDictionary<IActorRef, IImmutableList<string>> currentShardAllocations)
                => Task.FromResult(_region);

            public Task<IImmutableSet<string>> Rebalance(
                IImmutableDictionary<IActorRef, IImmutableList<string>> currentShardAllocations,
                IImmutableSet<string> rebalanceInProgress)
                => Task.FromResult<IImmutableSet<string>>(ImmutableHashSet<string>.Empty);
        }

        public ShardRegionBufferAdapterSpec(ITestOutputHelper output) : base(SpecConfig, output)
        {
            ClusterSharding.Get(Sys).SetShardingBufferMessageAdapter(new WrappingAdapter());
        }

        private async Task JoinClusterAsync()
        {
            var cluster = Cluster.Get(Sys);
            await cluster.JoinAsync(cluster.SelfAddress).WaitAsync(ExpectTimeout);
        }

        [Fact(DisplayName = "Should_DeliverUnadaptedMessageToLocalShard_When_RegionBufferedItWhileLocatingTheShard")]
        public async Task Should_DeliverUnadaptedMessageToLocalShard_When_RegionBufferedItWhileLocatingTheShard()
        {
            await JoinClusterAsync();
            var region = await ClusterSharding.Get(Sys).StartAsync(
                "Entity", Props.Create<EchoActor>(), ClusterShardingSettings.Create(Sys), new Extractor());

            // first message to shard 1: the region does not know the shard home yet, so it is buffered
            region.Tell(1);
            await ExpectMsgAsync(1, ExpectTimeout);
        }

        [Fact(DisplayName = "Should_ForwardUnadaptedMessageToOtherRegion_When_RegionBufferedItWhileLocatingTheShard")]
        public async Task Should_ForwardUnadaptedMessageToOtherRegion_When_RegionBufferedItWhileLocatingTheShard()
        {
            await JoinClusterAsync();

            // another region, played by a probe, that every shard is allocated to
            var otherRegion = CreateTestProbe();
            var region = await ClusterSharding.Get(Sys).StartAsync(
                "Entity", Props.Create<EchoActor>(), ClusterShardingSettings.Create(Sys), new Extractor(),
                new AllocateToStrategy(otherRegion.Ref), PoisonPill.Instance);

            // the coordinator drops registrations until it has loaded its state, so retry until acknowledged
            await AwaitAssertAsync(async () =>
            {
                var coordinator = await Sys
                    .ActorSelection("/system/sharding/EntityCoordinator/singleton/coordinator")
                    .ResolveOne(TimeSpan.FromSeconds(1));
                coordinator.Tell(new Register(otherRegion.Ref), otherRegion.Ref);
                await otherRegion.ExpectMsgAsync<RegisterAck>(TimeSpan.FromSeconds(1));
            }, ExpectTimeout);

            region.Tell(1, TestActor);

            // a late RegisterAck from a retried registration may still arrive first
            await otherRegion.FishForMessageAsync(m => m is HostShard, ExpectTimeout);
            otherRegion.Reply(new ShardStarted("1"));
            await otherRegion.ExpectMsgAsync(1, ExpectTimeout);
            otherRegion.LastSender.Should().Be(TestActor, "the region forwards the original sender");

            // the probe is a local "region": stop it, or the coordinator defers its termination at shutdown
            // until the probe terminates
            await WatchAsync(otherRegion.Ref);
            Sys.Stop(otherRegion.Ref);
            await ExpectTerminatedAsync(otherRegion.Ref, ExpectTimeout);
        }

        [Fact(DisplayName = "Should_DropUnadaptedMessage_When_RegionDropsItsBufferAtHandOff")]
        public async Task Should_DropUnadaptedMessage_When_RegionDropsItsBufferAtHandOff()
        {
            // not joining the cluster: the region never finds a coordinator and buffers every message
            var region = await ClusterSharding.Get(Sys).StartAsync(
                "Entity", Props.Create<EchoActor>(), ClusterShardingSettings.Create(Sys), new Extractor());

            // the region sends Dropped to dead letters, which publishes it wrapped in a DeadLetter
            var deadLetters = CreateTestProbe();
            Sys.EventStream.Subscribe(deadLetters.Ref, typeof(DeadLetter));

            region.Tell(1, TestActor);

            // the hand-off drops the messages buffered for the shard to avoid re-ordering them
            var handOffProbe = CreateTestProbe();
            region.Tell(new HandOff("1"), handOffProbe.Ref);
            await handOffProbe.ExpectMsgAsync<ShardStopped>(ExpectTimeout);

            var deadLetter = await deadLetters.FishForMessageAsync<DeadLetter>(
                d => d.Message is Dropped dropped && dropped.Reason.Contains("shard handoff"), ExpectTimeout);
            var drop = (Dropped)deadLetter.Message;
            drop.Message.Should().Be(1);
            drop.Sender.Should().Be(TestActor);
        }
    }
}
