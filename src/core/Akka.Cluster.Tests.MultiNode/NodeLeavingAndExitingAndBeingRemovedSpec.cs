//-----------------------------------------------------------------------
// <copyright file="NodeLeavingAndExitingAndBeingRemovedSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.TestKit;
using Akka.Configuration;
using Akka.MultiNode.TestAdapter;
using Akka.Remote;
using Akka.Remote.Artery;
using Akka.Remote.TestKit;
using FluentAssertions;
using FluentAssertions.Extensions;

namespace Akka.Cluster.Tests.MultiNode
{
    public class NodeLeavingAndExitingAndBeingRemovedSpecConfig : MultiNodeConfig
    {
        public RoleName First { get; set; }
        public RoleName Second { get; set; }
        public RoleName Third { get; set; }

        public NodeLeavingAndExitingAndBeingRemovedSpecConfig()
        {
            First = Role("first");
            Second = Role("second");
            Third = Role("third");

            CommonConfig = ConfigurationFactory.ParseString("""
                akka.loggers = ["Akka.TestKit.TestEventListener, Akka.TestKit"]
                akka.remote.artery.advanced.outbound-restart-backoff = 200ms
                """)
                .WithFallback(DebugConfig(false))
                .WithFallback(MultiNodeClusterSpec.ClusterConfigWithFailureDetectorPuppet());
            // Exercise cluster-driven cleanup even when the departing transport sends no shutdown notice.
            NodeConfig(new[] { Second }, new[] { ConfigurationFactory.ParseString("akka.remote.artery.advanced.flush-wait-on-shutdown = 0s") });
        }
    }

    public class NodeLeavingAndExitingAndBeingRemovedSpec : MultiNodeClusterSpec
    {
        private readonly NodeLeavingAndExitingAndBeingRemovedSpecConfig _config;

        public NodeLeavingAndExitingAndBeingRemovedSpec() : this(new NodeLeavingAndExitingAndBeingRemovedSpecConfig())
        {
        }

        protected NodeLeavingAndExitingAndBeingRemovedSpec(NodeLeavingAndExitingAndBeingRemovedSpecConfig config) : base(config, typeof(NodeLeavingAndExitingAndBeingRemovedSpec))
        {
            _config = config;
        }

        [MultiNodeFact]
        public async Task NodeLeavingAndExitingAndBeingRemovedSpecs()
        {
            await Node_that_is_leaving_non_singleton_cluster_eventually_set_to_removed_and_removed_from_membership_ring_and_seen_table();
        }

        public async Task Node_that_is_leaving_non_singleton_cluster_eventually_set_to_removed_and_removed_from_membership_ring_and_seen_table()
        {
            using var timeout = new CancellationTokenSource(60.Seconds());
            var cancellation = timeout.Token;
            await AwaitClusterUpAsync(cancellation, _config.First, _config.Second, _config.Third);

            var secondAddress = (await NodeAsync(_config.Second, cancellation)).Address;
            var secondUid = ClusterView.Members.Single(m => m.Address == secondAddress).UniqueAddress.Uid;
            var artery = RARP.For(Sys).Provider.Transport as ArteryRemoting;
            if (artery is not null)
            {
                await RunOnAsync(() =>
                {
                    // Keep the Watch unacknowledged while leaving cluster gossip and TCP available.
                    artery.DropOutboundControlMessage = message => message is Remote.Artery.Ack;
                    Sys.ActorOf(Props.Empty, "watched-during-leave");
                    return Task.CompletedTask;
                }, _config.Second);
                await EnterBarrierAsync(cancellation, "watch-target-started");

                await RunOnAsync(async () =>
                {
                    var watched = await Sys.ActorSelection($"{secondAddress}/user/watched-during-leave")
                        .ResolveOne(5.Seconds(), cancellation);
                    var watcher = CreateTestProbe();
                    await watcher.WatchAsync(watched).WaitAsync(5.Seconds(), cancellation);
                    var association = artery.Registry.AssociationFor(secondAddress);
                    await AwaitAssertAsync(() => association.SystemMessageDeliveryState.Buffer.Count.Should().BeGreaterThan(0,
                        "the departing member has not acknowledged the remote Watch"),
                        5.Seconds(), cancellationToken: cancellation);
                }, _config.First, _config.Third);
                await EnterBarrierAsync(cancellation, "watch-pending");
            }

            await RunOnAsync(() =>
            {
                Cluster.Leave(secondAddress);
                return Task.CompletedTask;
            }, _config.First);
            await EnterBarrierAsync(cancellation, "second-left");

            await RunOnAsync(async () =>
            {
                await AwaitConditionAsync(() => Task.FromResult(Cluster.IsTerminated), 30.Seconds(), cancellation);
                // The multi-node harness keeps the ActorSystem alive for its final barrier.
                // Stop remoting now so the survivors really dial a departed peer.
                if (artery is not null)
                    await artery.Shutdown().WaitAsync(5.Seconds(), cancellation);
            }, _config.Second);
            await EnterBarrierAsync(cancellation, "second-shutdown");

            await RunOnAsync(async () =>
            {
                // Removal is driven by ExitingCompleted. The puppet never marks the peer unavailable.
                await AwaitAssertAsync(() =>
                {
                    ClusterView.Members.Select(c => c.Address).Should().NotContain(secondAddress);
                    ClusterView.UnreachableMembers.Select(c => c.Address).Should().NotContain(secondAddress);
                }, 30.Seconds(), cancellationToken: cancellation);

                if (artery is not null)
                    await AssertAssociationClosedAsync(artery.Registry.AssociationFor(secondAddress), secondUid, cancellation);
            }, _config.First, _config.Third);

            await EnterBarrierAsync(cancellation, "finished");
        }

        private async Task AssertAssociationClosedAsync(Association association, long uid, CancellationToken cancellation)
        {
            var closed = await AwaitConditionNoThrowAsync(() => association.IsClosed(uid), 10.Seconds(),
                cancellationToken: cancellation);
            var address = Regex.Escape(association.RemoteAddress.ToString());
            var failures = new Regex($@"^(Artery \w+ outbound connection to \[{address}\] failed|Still unable to reconnect Artery \w+ outbound connection to \[{address}\])");
            var before = RestartFaults();

            await EventFilter.Warning(failures).ExpectAsync(0, 1.Seconds(),
                () => Task.Delay(3.Seconds(), cancellation), cancellation);

            closed.Should().BeTrue($"the association to {association.RemoteAddress} must close uid {uid}");
            RestartFaults().Should().Be(before, "the departed UID must not trigger further reconnects");
            association.IsQuarantined(uid).Should().BeFalse("the member left gracefully");

            (int Ordinary, int Large, int Control) RestartFaults() =>
                (association.OutboundRestartFaultCount(ArteryStreamId.Ordinary),
                    association.OutboundRestartFaultCount(ArteryStreamId.Large),
                    association.OutboundRestartFaultCount(ArteryStreamId.Control));
        }
    }
}
