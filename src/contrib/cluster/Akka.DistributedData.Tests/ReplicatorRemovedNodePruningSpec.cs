//-----------------------------------------------------------------------
// <copyright file="ReplicatorRemovedNodePruningSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Immutable;
using System.Reflection;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster;
using Akka.Configuration;
using Akka.TestKit;
using Akka.Util;
using FluentAssertions;
using Xunit;

namespace Akka.DistributedData.Tests
{
    /// <summary>
    /// Pruning of a removed node's data waits until the replicator's "all reachable" clock has advanced
    /// by max-pruning-dissemination since the node was removed. That clock starts at 0 and advances on
    /// every clock tick (one per gossip interval) by the time elapsed since the previous tick.
    /// </summary>
    public class ReplicatorRemovedNodePruningSpec : AkkaSpec
    {
        public static readonly Config SpecConfig = ConfigurationFactory.ParseString(@"
                akka.loglevel = INFO
                akka.actor.provider = cluster
                akka.remote.dot-netty.tcp.port = 0")
            .WithFallback(DistributedData.DefaultConfig());

        private static readonly MethodInfo MemberCreate = typeof(Member).GetMethod(
            "Create",
            BindingFlags.NonPublic | BindingFlags.Static,
            null,
            new[] { typeof(UniqueAddress), typeof(int), typeof(MemberStatus), typeof(ImmutableHashSet<string>), typeof(AppVersion) },
            null) ?? throw new InvalidOperationException("Member.Create(UniqueAddress, int, MemberStatus, ImmutableHashSet<string>, AppVersion) not found");

        private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(3);

        public ReplicatorRemovedNodePruningSpec(ITestOutputHelper output) : base(SpecConfig, output)
        {
        }

        private static Member CreateMember(UniqueAddress node, int upNumber, MemberStatus status) =>
            (Member)MemberCreate.Invoke(null, new object[] { node, upNumber, status, ImmutableHashSet<string>.Empty, AppVersion.Zero })!;

        [Fact(DisplayName = "Should_PruneNodeRemovedBeforeFirstClockTick_When_MaxPruningDisseminationHasElapsed")]
        public async Task Should_PruneNodeRemovedBeforeFirstClockTick_When_MaxPruningDisseminationHasElapsed()
        {
            // pruning is initiated by the leader, so this node must be one
            var cluster = Cluster.Cluster.Get(Sys);
            cluster.Join(cluster.SelfAddress);
            await AwaitAssertAsync(() => cluster.SelfMember.Status.Should().Be(MemberStatus.Up));

            var maxPruningDissemination = TimeSpan.FromSeconds(3);
            var settings = ReplicatorSettings.Create(Sys)
                .WithGossipInterval(TimeSpan.FromMilliseconds(200)) // also the clock tick interval
                .WithPruning(TimeSpan.FromMilliseconds(200), maxPruningDissemination);
            var replicator = Sys.ActorOf(Replicator.Props(settings));

            // Nothing listens on port 1; the node only exists in the data below.
            var removed = new UniqueAddress(new Address("akka.tcp", Sys.Name + "-peer", "127.0.0.1", 1), 4242);
            // Handled before the first clock tick, so the removal is recorded at clock time 0.
            replicator.Tell(new ClusterEvent.MemberRemoved(CreateMember(removed, 1, MemberStatus.Removed), MemberStatus.Down));

            var key = new GCounterKey("pruning-clock");
            var probe = CreateTestProbe();
            replicator.Tell(Dsl.Update(key, GCounter.Empty, WriteLocal.Instance, c => c.Increment(removed, 3)), probe.Ref);
            await probe.ExpectMsgAsync<UpdateSuccess>(ReplyTimeout);

            async Task<GCounter> GetCounterAsync()
            {
                replicator.Tell(Dsl.Get(key, ReadLocal.Instance), probe.Ref);
                return (await probe.ExpectMsgAsync<GetSuccess>(ReplyTimeout)).Get(key);
            }

            // well within max-pruning-dissemination, the removed node's data must still be there
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            (await GetCounterAsync()).NeedPruningFrom(removed).Should().BeTrue("pruning must wait for max-pruning-dissemination");

            // and once it has elapsed, the data is pruned into this node
            await AwaitAssertAsync(async () =>
            {
                var counter = await GetCounterAsync();
                counter.NeedPruningFrom(removed).Should().BeFalse();
                counter.Value.Should().Be(3UL);
            }, TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(200));
        }
    }
}
