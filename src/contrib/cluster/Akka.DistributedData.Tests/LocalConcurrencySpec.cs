//-----------------------------------------------------------------------
// <copyright file="LocalConcurrencySpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Immutable;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster;
using Akka.Configuration;
using Akka.TestKit;
using Xunit;
using FluentAssertions;

namespace Akka.DistributedData.Tests
{
    [Collection("DistributedDataSpec")]
    public class LocalConcurrencySpec : Akka.TestKit.Xunit.TestKit
    {
        public sealed class Updater : ReceiveActor, IWithUnboundedStash
        {
            public static readonly ORSetKey<string> Key = new("key");
            public Updater()
            {
                var cluster = Cluster.Cluster.Get(Context.System);
                var replicator = DistributedData.Get(Context.System).Replicator;

                Receive<string>(s =>
                {
                    var update = Dsl.Update(Key, ORSet<string>.Empty, WriteLocal.Instance, old => old.Add(cluster.SelfUniqueAddress, s));
                    replicator.Tell(update);
                });
            }

            public IStash Stash { get; set; }
        }

        private readonly IActorRef _replicator;

        public LocalConcurrencySpec(ITestOutputHelper output)
            : base(ConfigurationFactory.ParseString(@"
              akka.actor.provider = ""Akka.Cluster.ClusterActorRefProvider, Akka.Cluster""
              akka.actor.ask-timeout = 500ms
              akka.remote.dot-netty.tcp.port = 0"),
            "LocalConcurrencySpec", output)
        {
            _replicator = DistributedData.Get(Sys).Replicator;
        }

        [Fact]
        public async Task GetKeysAsync_should_honor_the_configured_timeout_when_the_replicator_is_unavailable()
        {
            await _replicator.GracefulStop(RemainingOrDefault);

            await Assert.ThrowsAsync<AskTimeoutException>(() =>
                DistributedData.Get(Sys).GetKeysAsync().WaitAsync(RemainingOrDefault));
        }

        [Fact(DisplayName = "Should_ReportConsistencyFailure_When_ConsistencyTimeoutExceedsAskDefault")]
        public async Task Should_report_consistency_failure_when_consistency_timeout_exceeds_ask_default()
        {
            // The second cluster member has no replicator, so it cannot acknowledge these requests.
            var peer = ActorSystem.Create(Sys.Name, Sys.Settings.Config);
            try
            {
                var cluster = Cluster.Cluster.Get(Sys);
                cluster.Join(cluster.SelfAddress);
                Cluster.Cluster.Get(peer).Join(cluster.SelfAddress);

                var probe = CreateTestProbe();
                await AwaitAssertAsync(async () =>
                {
                    _replicator.Tell(Dsl.GetReplicaCount, probe.Ref);
                    var replicas = await probe.ExpectMsgAsync<ReplicaCount>(TimeSpan.FromSeconds(1));
                    Assert.Equal(2, replicas.N);
                }, TimeSpan.FromSeconds(10));

                var data = DistributedData.Get(Sys);
                var timeout = TimeSpan.FromSeconds(2);
                var write = new WriteMajority(timeout);
                await Task.WhenAll(
                    Assert.ThrowsAsync<TimeoutException>(() => data.GetAsync(new GSetKey<string>("read"), new ReadMajority(timeout))),
                    Assert.ThrowsAsync<TimeoutException>(() => data.UpdateAsync(new GSetKey<string>("update"), GSet.Create("value"), write)),
                    Assert.ThrowsAsync<TimeoutException>(() => data.DeleteAsync(new GSetKey<string>("delete"), write)));
            }
            finally
            {
                await ShutdownAsync(peer);
            }
        }

        [Fact]
        public async Task Updates_from_same_node_should_be_possible_to_do_from_two_actors()
        {
            var updater1 = ActorOf(Props.Create<Updater>(), "updater1");
            var updater2 = ActorOf(Props.Create<Updater>(), "updater2");

            var b = ImmutableHashSet.CreateBuilder<string>();
            for (var i = 1; i <= 100; i++)
            {
                var m1 = "a" + 1;
                var m2 = "b" + 1;
                updater1.Tell(m1);
                updater2.Tell(m2);

                b.Add(m1);
                b.Add(m2);
            }

            var expected = b.ToImmutable();
            await AwaitAssertAsync(async () =>
            {
                _replicator.Tell(Dsl.Get(Updater.Key, ReadLocal.Instance));
                var msg = await ExpectMsgAsync<GetSuccess>();
                var elements = msg.Get(Updater.Key).Elements;
                elements.Should().BeEquivalentTo(expected);
            });
        }
    }
}
