//-----------------------------------------------------------------------
// <copyright file="ShardRegionHandOffSpec.cs" company="Akka.NET Project">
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
using Akka.Cluster.Tools.Singleton;
using Akka.Configuration;
using Akka.Coordination;
using Akka.Pattern;
using Akka.TestKit;
using FluentAssertions;
using Xunit;

namespace Akka.Cluster.Sharding.Tests
{
    /// <summary>
    /// Drives a single <see cref="ShardRegion"/> through a hand-off, with a probe in place of the coordinator, so
    /// that the time between the hand-off and the termination of the old shard is under the control of the test.
    /// </summary>
    public sealed class ShardRegionHandOffSpec : AkkaSpec
    {
        private const string ShardId = "1";

        private sealed record Envelope(string EntityId, string Message);

        private sealed class MessageExtractor : IMessageExtractor
        {
            public string? EntityId(object message) => (message as Envelope)?.EntityId;

            public object? EntityMessage(object message) => (message as Envelope)?.Message;

            public string? ShardId(object message) => message is Envelope ? ShardRegionHandOffSpec.ShardId : null;

            public string ShardId(string entityId, object? messageHint = null) => ShardRegionHandOffSpec.ShardId;
        }

        /// <summary>
        /// Reports the hand-off stop message to the probe and keeps running until the test sends "stop-now".
        /// </summary>
        private sealed class SlowStoppingEntity : ReceiveActor
        {
            public SlowStoppingEntity(IActorRef stopProbe, bool failOnStop = false)
            {
                Receive<string>(m => m == "hand-off-stop", _ =>
                {
                    stopProbe.Tell("stopping");
                    if (failOnStop)
                        throw new InvalidOperationException("The entity failed to stop");
                });
                Receive<string>(m => m == "stop-now", _ => Context.Stop(Self));
                Receive<string>(m => Sender.Tell("ack-" + m));

                // Keeps the entity busy until the test releases it. It has to block its thread for that,
                // because an entity that awaits stops at once.
                Receive<TestLatch>(released =>
                {
                    stopProbe.Tell("busy");
                    released.Ready(TimeSpan.FromSeconds(10));
                });
            }
        }

        /// <summary>
        /// Allocates every shard to the first region and rebalances the shard once, when the test asks for it.
        /// </summary>
        private sealed class RebalanceOnDemandStrategy : IShardAllocationStrategy
        {
            private int _rebalanceRequested;

            public void RequestRebalance() => Interlocked.Exchange(ref _rebalanceRequested, 1);

            public Task<IActorRef> AllocateShard(IActorRef requester, string shardId,
                IImmutableDictionary<IActorRef, IImmutableList<string>> currentShardAllocations)
                => Task.FromResult(currentShardAllocations.Keys.First());

            public Task<IImmutableSet<string>> Rebalance(
                IImmutableDictionary<IActorRef, IImmutableList<string>> currentShardAllocations,
                IImmutableSet<string> rebalanceInProgress)
                => Task.FromResult<IImmutableSet<string>>(Interlocked.Exchange(ref _rebalanceRequested, 0) == 1
                    ? ImmutableHashSet.Create(ShardRegionHandOffSpec.ShardId)
                    : ImmutableHashSet<string>.Empty);
        }

        private static Config SpecConfig =>
            ConfigurationFactory.ParseString(@"
                akka.loglevel = DEBUG
                akka.actor.provider = cluster
                akka.remote.dot-netty.tcp.port = 0
                akka.cluster.sharding.state-store-mode = ddata
                akka.cluster.sharding.distributed-data.durable.keys = []
                akka.cluster.sharding.verbose-debug-logging = on
                akka.cluster.sharding.retry-interval = 200ms")
                .WithFallback(TestLease.Configuration)
                .WithFallback(ClusterSharding.DefaultConfig())
                .WithFallback(ClusterSingleton.DefaultConfig());

        private readonly TestProbe _coordinator;
        private readonly TestProbe _worker;
        private readonly TestProbe _client;
        private readonly TestProbe _stopProbe;

        public ShardRegionHandOffSpec(ITestOutputHelper output) : base(SpecConfig, output)
        {
            _coordinator = CreateTestProbe();
            _worker = CreateTestProbe();
            _client = CreateTestProbe();
            _stopProbe = CreateTestProbe();
        }

        /// <summary>
        /// Starts a region that hosts the shard with one running entity.
        /// </summary>
        private async Task<(IActorRef Region, IActorRef Entity)> StartRegionAsync(
            CancellationToken cancellationToken,
            ClusterShardingSettings? settings = null,
            bool failOnStop = false)
        {
            var cluster = Cluster.Get(Sys);
            await cluster.JoinAsync(cluster.SelfAddress, cancellationToken);

            var stopProbe = _stopProbe.Ref;
            var region = Sys.ActorOf(ShardRegion.Props(
                "hand-off",
                _ => Props.Create(() => new SlowStoppingEntity(stopProbe, failOnStop))
                    .WithDispatcher("akka.io.pinned-dispatcher"),
                settings ?? ClusterShardingSettings.Create(Sys),
                _coordinator.Ref.Path.ToStringWithoutAddress(),
                new MessageExtractor(),
                "hand-off-stop",
                null));

            // the region forgets its coordinator when it learns about the cluster members, so wait for it to register
            await _coordinator.ExpectMsgAsync<ShardCoordinator.Register>(TimeSpan.FromSeconds(5), cancellationToken: cancellationToken);
            region.Tell(new ShardCoordinator.RegisterAck(_coordinator.Ref), _coordinator.Ref);

            region.Tell(new ShardCoordinator.HostShard(ShardId), _coordinator.Ref);
            await _coordinator.FishForMessageAsync(m => m is ShardCoordinator.ShardStarted, TimeSpan.FromSeconds(5),
                cancellationToken: cancellationToken);
            region.Tell(new Envelope("e", "first"), _client.Ref);
            await _client.ExpectMsgAsync("ack-first", TimeSpan.FromSeconds(5), cancellationToken: cancellationToken);
            return (region, _client.LastSender);
        }

        /// <summary>
        /// Starts a region that hosts the shard with one running entity, then hands the shard off. On return the old
        /// shard waits for its entity, which the test stops through the returned reference.
        /// </summary>
        private async Task<(IActorRef Region, IActorRef Entity)> StartRegionAndHandOffAsync(
            CancellationToken cancellationToken,
            ClusterShardingSettings? settings = null,
            bool failOnStop = false)
        {
            var (region, entity) = await StartRegionAsync(cancellationToken, settings, failOnStop);
            region.Tell(new ShardCoordinator.BeginHandOff(ShardId), _worker.Ref);
            await _worker.ExpectMsgAsync<ShardCoordinator.BeginHandOffAck>(cancellationToken: cancellationToken);
            region.Tell(new ShardCoordinator.HandOff(ShardId), _worker.Ref);
            await _stopProbe.ExpectMsgAsync("stopping", TimeSpan.FromSeconds(5), cancellationToken: cancellationToken);
            return (region, entity);
        }

        /// <summary>
        /// Completes when the region has processed everything the test sent to it so far.
        /// </summary>
        private async Task AwaitRegionAsync(IActorRef region, CancellationToken cancellationToken)
        {
            var probe = CreateTestProbe();
            region.Tell(GetShardRegionStatus.Instance, probe.Ref);
            await probe.ExpectMsgAsync<ShardRegionStatus>(cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Stops the coordinator that the region knows, and returns what the region sends to register again.
        /// </summary>
        private async Task<ShardCoordinator.Register> RegisterAgainAsync(IActorRef region, CancellationToken cancellationToken)
        {
            var previous = CreateTestProbe();
            region.Tell(new ShardCoordinator.RegisterAck(previous.Ref), previous.Ref);
            await AwaitRegionAsync(region, cancellationToken);
            while (_coordinator.HasMessages)
                await _coordinator.ReceiveOneAsync(TimeSpan.Zero, cancellationToken);
            Sys.Stop(previous.Ref);
            return (ShardCoordinator.Register)await _coordinator.FishForMessageAsync(
                m => m is ShardCoordinator.Register, TimeSpan.FromSeconds(5), cancellationToken: cancellationToken);
        }

        [Fact(DisplayName = "Should_DeliverMessage_When_SentWhileTheOldShardIsStillStopping")]
        public async Task Should_DeliverMessage_When_SentWhileTheOldShardIsStillStopping()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var (region, entity) = await StartRegionAndHandOffAsync(cancellationToken);

            // the coordinator still names this region, as it does after its rebalance worker timed out
            region.Tell(new ShardCoordinator.ShardHome(ShardId, region), _coordinator.Ref);
            region.Tell(new Envelope("e", "second"), _client.Ref);
            await AwaitRegionAsync(region, cancellationToken);

            entity.Tell("stop-now");
            await _worker.ExpectMsgAsync<ShardCoordinator.ShardStopped>(cancellationToken: cancellationToken);

            // like the coordinator, send HostShard before it names the region as the new home of the shard
            _coordinator.SetAutoPilot(new DelegateAutoPilot((sender, message) =>
            {
                if (message is ShardCoordinator.GetShardHome)
                {
                    sender.Tell(new ShardCoordinator.HostShard(ShardId), _coordinator.Ref);
                    sender.Tell(new ShardCoordinator.ShardHome(ShardId, region), _coordinator.Ref);
                }

                return AutoPilot.KeepRunning;
            }));

            await _client.ExpectMsgAsync("ack-second", TimeSpan.FromSeconds(5), cancellationToken: cancellationToken);
        }

        [Fact(DisplayName = "Should_AskForTheShardHome_When_TheCoordinatorWasToldThatTheShardStopped")]
        public async Task Should_AskForTheShardHome_When_TheCoordinatorWasToldThatTheShardStopped()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var (region, entity) = await StartRegionAndHandOffAsync(cancellationToken);
            region.Tell(new ShardCoordinator.ShardHome(ShardId, region), _coordinator.Ref);
            await AwaitRegionAsync(region, cancellationToken);

            // the region reports the stopped shard, so the coordinator is free to allocate it to another region
            entity.Tell("stop-now");
            await _coordinator.FishForMessageAsync(m => m is ShardCoordinator.ShardStopped, TimeSpan.FromSeconds(5),
                cancellationToken: cancellationToken);

            var otherRegion = CreateTestProbe();
            _coordinator.SetAutoPilot(new DelegateAutoPilot((sender, message) =>
            {
                if (message is ShardCoordinator.GetShardHome)
                    sender.Tell(new ShardCoordinator.ShardHome(ShardId, otherRegion.Ref), _coordinator.Ref);
                return AutoPilot.KeepRunning;
            }));

            region.Tell(new Envelope("e", "third"), _client.Ref);
            var forwarded = await otherRegion.ExpectMsgAsync<Envelope>(TimeSpan.FromSeconds(5), cancellationToken: cancellationToken);
            forwarded.Message.Should().Be("third");
        }

        [Fact(DisplayName = "Should_NotStartTheShardAgain_When_HostShardArrivedWhileTheOldShardWasStopping")]
        public async Task Should_NotStartTheShardAgain_When_HostShardArrivedWhileTheOldShardWasStopping()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var (region, entity) = await StartRegionAndHandOffAsync(cancellationToken);

            // a new coordinator sends HostShard for every shard it knows about, also for one that is handing off
            region.Tell(new ShardCoordinator.HostShard(ShardId), _coordinator.Ref);
            await _coordinator.FishForMessageAsync(m => m is ShardCoordinator.ShardStarted, TimeSpan.FromSeconds(5),
                cancellationToken: cancellationToken);
            region.Tell(new Envelope("e", "second"), _client.Ref);

            entity.Tell("stop-now");
            await _coordinator.FishForMessageAsync(m => m is ShardCoordinator.ShardStopped, TimeSpan.FromSeconds(5),
                cancellationToken: cancellationToken);
            await _coordinator.FishForMessageAsync(m => m is ShardCoordinator.GetShardHome, TimeSpan.FromSeconds(5),
                cancellationToken: cancellationToken);

            var otherRegion = CreateTestProbe();
            region.Tell(new ShardCoordinator.ShardHome(ShardId, otherRegion.Ref), _coordinator.Ref);
            var forwarded = await otherRegion.ExpectMsgAsync<Envelope>(TimeSpan.FromSeconds(5), cancellationToken: cancellationToken);
            forwarded.Message.Should().Be("second");
        }

        [Fact(DisplayName = "Should_KeepMessagesBuffered_When_TheStoppingShardReportsItsInitializationLate")]
        public async Task Should_KeepMessagesBuffered_When_TheStoppingShardReportsItsInitializationLate()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var (region, entity) = await StartRegionAndHandOffAsync(cancellationToken);
            var oldShard = await Sys.ActorSelection(region.Path / ShardId).ResolveOne(TimeSpan.FromSeconds(5), cancellationToken);

            region.Tell(new Envelope("e", "second"), _client.Ref);
            region.Tell(new ShardInitialized(ShardId), oldShard);
            await AwaitRegionAsync(region, cancellationToken);

            var otherRegion = CreateTestProbe();
            region.Tell(new ShardCoordinator.ShardHome(ShardId, otherRegion.Ref), _coordinator.Ref);
            var forwarded = await otherRegion.ExpectMsgAsync<Envelope>(TimeSpan.FromSeconds(5), cancellationToken: cancellationToken);
            forwarded.Message.Should().Be("second");
            entity.Tell("stop-now");
        }

        [Fact(DisplayName = "Should_NotStartTheShardAgain_When_ShardHomeWasSentBeforeTheShardStopped")]
        public async Task Should_NotStartTheShardAgain_When_ShardHomeWasSentBeforeTheShardStopped()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var (region, entity) = await StartRegionAndHandOffAsync(cancellationToken);
            region.Tell(new ShardCoordinator.ShardHome(ShardId, region), _coordinator.Ref);
            region.Tell(new Envelope("e", "second"), _client.Ref);

            entity.Tell("stop-now");
            await _coordinator.FishForMessageAsync(m => m is ShardCoordinator.ShardStopped, TimeSpan.FromSeconds(5),
                cancellationToken: cancellationToken);

            // the coordinator answered an earlier request before it knew that the shard had stopped
            region.Tell(new ShardCoordinator.ShardHome(ShardId, region), _coordinator.Ref);

            // it may also have missed that, so the region reports it again
            await _coordinator.FishForMessageAsync(m => m is ShardCoordinator.ShardStopped, TimeSpan.FromSeconds(5),
                cancellationToken: cancellationToken);

            var otherRegion = CreateTestProbe();
            await EventFilter.Exception<IllegalStateException>().ExpectAsync(0, async () =>
            {
                region.Tell(new ShardCoordinator.ShardHome(ShardId, otherRegion.Ref), _coordinator.Ref);
                var forwarded = await otherRegion.ExpectMsgAsync<Envelope>(TimeSpan.FromSeconds(5), cancellationToken: cancellationToken);
                forwarded.Message.Should().Be("second");
            }, cancellationToken);
        }

        [Fact(DisplayName = "Should_StartTheShardAgain_When_TheCoordinatorKeepsNamingTheRegion")]
        public async Task Should_StartTheShardAgain_When_TheCoordinatorKeepsNamingTheRegion()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var settings = ClusterShardingSettings.Create(Sys);
            settings = settings.WithTuningParameters(settings.TuningParameters.WithShardStartTimeout(TimeSpan.FromSeconds(1)));
            var (region, entity) = await StartRegionAndHandOffAsync(cancellationToken, settings);

            // a coordinator of an older version, which ignores the ShardStopped of a region
            _coordinator.SetAutoPilot(new DelegateAutoPilot((sender, message) =>
            {
                if (message is ShardCoordinator.GetShardHome)
                    sender.Tell(new ShardCoordinator.ShardHome(ShardId, region), _coordinator.Ref);
                return AutoPilot.KeepRunning;
            }));
            region.Tell(new Envelope("e", "second"), _client.Ref);
            entity.Tell("stop-now");

            await _client.ExpectMsgAsync("ack-second", TimeSpan.FromSeconds(10), cancellationToken: cancellationToken);
        }

        [Fact(DisplayName = "Should_ReportItsShards_When_ItRegistersWithANewCoordinator")]
        public async Task Should_ReportItsShards_When_ItRegistersWithANewCoordinator()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var (region, entity) = await StartRegionAsync(cancellationToken);
            (await RegisterAgainAsync(region, cancellationToken)).Shards.Should().BeEquivalentTo(new[] { ShardId });

            // the new coordinator has another home for the shard
            region.Tell(new ShardCoordinator.BeginHandOff(ShardId), _coordinator.Ref);
            region.Tell(new ShardCoordinator.HandOff(ShardId), _coordinator.Ref);
            await _stopProbe.ExpectMsgAsync("stopping", TimeSpan.FromSeconds(5), cancellationToken: cancellationToken);
            (await RegisterAgainAsync(region, cancellationToken)).Shards.Should().BeEmpty("the shard is stopping");

            await WatchAsync(entity);
            entity.Tell("stop-now");
            await ExpectTerminatedAsync(entity, TimeSpan.FromSeconds(5), cancellationToken: cancellationToken);
        }

        [Fact(DisplayName = "Should_ReportAStoppedShard_When_ItWouldStartTheShardAgain")]
        public async Task Should_ReportAStoppedShard_When_ItWouldStartTheShardAgain()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var (region, _) = await StartRegionAsync(cancellationToken);

            // like a shard that lost its lease
            var shard = await Sys.ActorSelection(region.Path / ShardId).ResolveOne(TimeSpan.FromSeconds(5), cancellationToken);
            await WatchAsync(shard);
            Sys.Stop(shard);
            await ExpectTerminatedAsync(shard, TimeSpan.FromSeconds(5), cancellationToken: cancellationToken);
            await AwaitRegionAsync(region, cancellationToken);
            (await RegisterAgainAsync(region, cancellationToken)).Shards.Should().BeEquivalentTo(new[] { ShardId });

            region.Tell(new ShardCoordinator.BeginHandOff(ShardId), _coordinator.Ref);
            (await RegisterAgainAsync(region, cancellationToken)).Shards.Should().BeEmpty("the region is no longer the home");
        }

        [Fact(DisplayName = "Should_AnswerEveryHandOff_When_ItWasRequestedAgainWhileTheShardWasStopping")]
        public async Task Should_AnswerEveryHandOff_When_ItWasRequestedAgainWhileTheShardWasStopping()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var (region, entity) = await StartRegionAndHandOffAsync(cancellationToken);

            // the first hand-off timed out, or its coordinator has left the cluster
            var nextWorker = CreateTestProbe();
            region.Tell(new ShardCoordinator.BeginHandOff(ShardId), nextWorker.Ref);
            await nextWorker.ExpectMsgAsync<ShardCoordinator.BeginHandOffAck>(cancellationToken: cancellationToken);
            region.Tell(new ShardCoordinator.HandOff(ShardId), nextWorker.Ref);
            await nextWorker.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(300), cancellationToken);

            entity.Tell("stop-now");
            await _worker.ExpectMsgAsync<ShardCoordinator.ShardStopped>(TimeSpan.FromSeconds(5), cancellationToken: cancellationToken);
            await nextWorker.ExpectMsgAsync<ShardCoordinator.ShardStopped>(TimeSpan.FromSeconds(5), cancellationToken: cancellationToken);
        }

        [Theory(DisplayName = "Should_AnswerHandOffOncePerWorker_When_LeaseReleaseIsPending")]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Should_AnswerHandOffOncePerWorker_When_LeaseReleaseIsPending(bool released)
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var timeout = TimeSpan.FromSeconds(5);
            var settings = ClusterShardingSettings.Create(Sys)
                .WithLeaseSettings(new LeaseUsageSettings("test-lease", TimeSpan.FromSeconds(1)));
            var lease = (TestLease)LeaseProvider.Get(Sys).GetLease(
                $"{Sys.Name}-shard-hand-off-{ShardId}", "test-lease", Cluster.Get(Sys).SelfAddress.HostPort());
            lease.InitialPromise.SetResult(true);
            var (region, entity) = await StartRegionAndHandOffAsync(cancellationToken, settings);
            var retry = CreateTestProbe();
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lease.SetNextReleaseResult(release.Task);
            try
            {
                entity.Tell("stop-now");
                // PostStop is blocked until we complete the release. Both workers must get an answer before then.
                await lease.Probe.FishForMessageAsync(m => m is TestLease.ReleaseReq, timeout, cancellationToken: cancellationToken);
                await _worker.ExpectMsgAsync(new ShardCoordinator.ShardStopped(ShardId), timeout, cancellationToken: cancellationToken);
                region.Tell(new ShardCoordinator.HandOff(ShardId), retry.Ref);
                await retry.ExpectMsgAsync(new ShardCoordinator.ShardStopped(ShardId), timeout, cancellationToken: cancellationToken);
            }
            finally
            {
                release.TrySetResult(released);
            }

            // The backup to the coordinator proves that the region has processed Terminated.
            await _coordinator.FishForMessageAsync(m => m is ShardCoordinator.ShardStopped, timeout, cancellationToken: cancellationToken);
            await _worker.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(200), cancellationToken);
            await retry.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(200), cancellationToken);
        }

        [Fact(DisplayName = "Should_AnswerHandOff_When_TheShardWasAlreadyStopping")]
        public async Task Should_AnswerHandOff_When_TheShardWasAlreadyStopping()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var (region, entity) = await StartRegionAsync(cancellationToken);
            var shard = await Sys.ActorSelection(region.Path / ShardId).ResolveOne(TimeSpan.FromSeconds(5), cancellationToken);
            var released = new TestLatch();
            entity.Tell(released);
            await _stopProbe.ExpectMsgAsync("busy", TimeSpan.FromSeconds(5), cancellationToken: cancellationToken);

            // the shard waits for its entity to stop, and doesn't handle any messages meanwhile
            shard.Tell(new Shard.LeaseLost(new InvalidOperationException("Lost by the test")));
            region.Tell(new ShardCoordinator.HandOff(ShardId), _worker.Ref);
            await AwaitRegionAsync(region, cancellationToken);
            await _worker.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(300), cancellationToken);

            released.Open();
            await _worker.ExpectMsgAsync<ShardCoordinator.ShardStopped>(TimeSpan.FromSeconds(5), cancellationToken: cancellationToken);
        }

        [Fact(DisplayName = "Should_CompleteTheHandOff_When_TheShardRestartsWhileItIsStopping")]
        public async Task Should_CompleteTheHandOff_When_TheShardRestartsWhileItIsStopping()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var settings = ClusterShardingSettings.Create(Sys)
                .WithSupervisorStrategy(new OneForOneStrategy(_ => Directive.Escalate));
            var (region, _) = await StartRegionAndHandOffAsync(cancellationToken, settings, failOnStop: true);
            region.Tell(new Envelope("e", "second"), _client.Ref);

            await _worker.ExpectMsgAsync<ShardCoordinator.ShardStopped>(TimeSpan.FromSeconds(5), cancellationToken: cancellationToken);
            await _coordinator.FishForMessageAsync(m => m is ShardCoordinator.ShardStopped, TimeSpan.FromSeconds(5),
                cancellationToken: cancellationToken);

            var otherRegion = CreateTestProbe();
            region.Tell(new ShardCoordinator.ShardHome(ShardId, otherRegion.Ref), _coordinator.Ref);
            var forwarded = await otherRegion.ExpectMsgAsync<Envelope>(TimeSpan.FromSeconds(5), cancellationToken: cancellationToken);
            forwarded.Message.Should().Be("second");
        }

        [Fact(DisplayName = "Should_DeliverMessage_When_TheEntityStopsAfterTheHandOffTimeout")]
        public async Task Should_DeliverMessage_When_TheEntityStopsAfterTheHandOffTimeout()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var cluster = Cluster.Get(Sys);
            await cluster.JoinAsync(cluster.SelfAddress, cancellationToken);

            // the coordinator gives up on the hand-off after 200 ms, the entity is stopped forcefully after 1 second
            var settings = ClusterShardingSettings.Create(Sys);
            settings = settings.WithTuningParameters(settings.TuningParameters
                .WithHandOffTimeout(TimeSpan.FromMilliseconds(200))
                .WithRebalanceInterval(TimeSpan.FromMilliseconds(200)));
            var strategy = new RebalanceOnDemandStrategy();
            var stopProbe = _stopProbe.Ref;
            var region = await ClusterSharding.Get(Sys).StartAsync(
                "hand-off-timeout",
                Props.Create(() => new SlowStoppingEntity(stopProbe, false)),
                settings,
                new MessageExtractor(),
                strategy,
                "hand-off-stop").WaitAsync(cancellationToken);

            region.Tell(new Envelope("e", "first"), _client.Ref);
            await _client.ExpectMsgAsync("ack-first", TimeSpan.FromSeconds(10), cancellationToken: cancellationToken);

            strategy.RequestRebalance();
            await _stopProbe.ExpectMsgAsync("stopping", TimeSpan.FromSeconds(5), cancellationToken: cancellationToken);
            region.Tell(new Envelope("e", "second"), _client.Ref);

            await _client.ExpectMsgAsync("ack-second", TimeSpan.FromSeconds(10), cancellationToken: cancellationToken);
        }
    }
}
