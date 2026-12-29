//-----------------------------------------------------------------------
// <copyright file="NodeLeavingAndExitingAndBeingRemovedSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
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
using Akka.Remote.Transport;
using FluentAssertions;
using FluentAssertions.Execution;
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

            // Which role leaves depends on the nodes' addresses, so every node gets the leaver's settings.
            // flush-wait-on-shutdown = 0s exercises cluster-driven cleanup even when the departing transport
            // sends no shutdown notice. handshake-timeout is far beyond the spec's 10 s waits, so only the
            // cluster's close can end the stream toward the member that never handshaked.
            CommonConfig = ConfigurationFactory.ParseString("""
                akka.loggers = ["Akka.TestKit.TestEventListener, Akka.TestKit"]
                akka.remote.artery.advanced.handshake-timeout = 120s
                akka.remote.artery.advanced.outbound-restart-backoff = 200ms
                akka.remote.artery.advanced.flush-wait-on-shutdown = 0s
                akka.cluster.quarantine-removed-node-after = 1s
                """)
                .WithFallback(DebugConfig(false))
                .WithFallback(MultiNodeClusterSpec.ClusterConfigWithFailureDetectorPuppet());

            // Over Artery the spec cuts one link with the test conductor's blackhole.
            TestTransport = true;
        }
    }

    public class NodeLeavingAndExitingAndBeingRemovedSpec : MultiNodeClusterSpec
    {
        private static readonly TimeSpan StabilityWindow = 4.Seconds();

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
            var artery = RARP.For(Sys).Provider.Transport as ArteryRemoting;

            // The leader removes an Exiting member only when that member confirms it has exited.
            // The observer must never hear from the leaver, so neither of them can be the leader.
            var leader = RoleOfLeader(Roles);
            var leaver = Roles.First(r => r != leader);
            var observer = Roles.Last(r => r != leader);
            var leaverAddress = GetAddress(leaver);

            if (artery is not null)
            {
                // Cut the link before anyone joins, so the observer never completes a handshake with the
                // leaver. A blackhole drops all traffic on that link at the node it is set on, except an
                // incoming HandshakeReq, so it is set on both ends. The puppet failure detector keeps the
                // cut from making anyone unreachable.
                await RunOnAsync(async () =>
                {
                    await TestConductor.BlackholeAsync(observer, leaver, ThrottleTransportAdapter.Direction.Both, cancellation);
                    await TestConductor.BlackholeAsync(leaver, observer, ThrottleTransportAdapter.Direction.Both, cancellation);
                }, _config.First);
                await EnterBarrierAsync(cancellation, "link-cut");
            }

            // The observer joins through the leader.
            await AwaitClusterUpAsync(cancellation, leader, leaver, observer);

            var leaverUid = ClusterView.Members.Single(m => m.Address == leaverAddress).UniqueAddress.Uid;
            if (artery is not null)
            {
                await RunOnAsync(() =>
                {
                    // Keep the Watch unacknowledged while leaving cluster gossip and TCP available.
                    artery.DropOutboundControlMessage = message => message is Remote.Artery.Ack;
                    Sys.ActorOf(Props.Empty, "watched-during-leave");
                    return Task.CompletedTask;
                }, leaver);
                await EnterBarrierAsync(cancellation, "watch-target-started");

                await RunOnAsync(async () =>
                {
                    var watched = await Sys.ActorSelection($"{leaverAddress}/user/watched-during-leave")
                        .ResolveOne(5.Seconds(), cancellation);
                    var watcher = CreateTestProbe();
                    await watcher.WatchAsync(watched).WaitAsync(5.Seconds(), cancellation);
                    var association = artery.Registry.AssociationFor(leaverAddress);
                    await AwaitAssertAsync(() => association.SystemMessageDeliveryState.Buffer.Count.Should().BeGreaterThan(0,
                        "the departing member has not acknowledged the remote Watch"),
                        5.Seconds(), cancellationToken: cancellation);
                }, leader);

                await RunOnAsync(async () =>
                {
                    // The cut link cannot resolve the target, so the observer watches a reference built locally.
                    var watched = RARP.For(Sys).Provider.ResolveActorRef($"{leaverAddress}/user/watched-during-leave");
                    var watcher = CreateTestProbe();
                    await watcher.WatchAsync(watched).WaitAsync(5.Seconds(), cancellation);
                    await AwaitNeverHandshakedWithPendingWorkAsync(artery, leaverAddress, cancellation);
                }, observer);
                await EnterBarrierAsync(cancellation, "watch-pending");
            }

            await RunOnAsync(async () =>
            {
                var events = CreateTestProbe();
                Sys.EventStream.Subscribe(events.Ref, typeof(MembershipChangeRequested));
                Cluster.Leave(leaverAddress);
                var request = await events.ExpectMsgAsync<MembershipChangeRequested>(3.Seconds(), cancellationToken: cancellation);
                request.Operation.Should().Be(MembershipOperation.Leave);
                request.RequestedBy.Should().Be(Cluster.SelfUniqueAddress);
                request.Target.Should().Be(leaverAddress);
            }, leader);
            await EnterBarrierAsync(cancellation, "leaver-left");

            await RunOnAsync(async () =>
            {
                await AwaitConditionAsync(() => Task.FromResult(Cluster.IsTerminated), 30.Seconds(), cancellation);
                // The multi-node harness keeps the ActorSystem alive for its final barrier.
                // Stop remoting now so the survivors really dial a departed peer.
                if (artery is not null)
                    await artery.Shutdown().WaitAsync(5.Seconds(), cancellation);
            }, leaver);
            await EnterBarrierAsync(cancellation, "leaver-shutdown");

            await RunOnAsync(async () =>
            {
                // Removal is driven by ExitingCompleted. The puppet never marks the peer unavailable.
                await AwaitAssertAsync(() =>
                {
                    ClusterView.Members.Select(c => c.Address).Should().NotContain(leaverAddress);
                    ClusterView.UnreachableMembers.Select(c => c.Address).Should().NotContain(leaverAddress);
                }, 30.Seconds(), cancellationToken: cancellation);

                if (artery is not null)
                    await AssertAssociationClosedAsync(artery.Registry.AssociationFor(leaverAddress), leaverUid, cancellation);
            }, leader, observer);

            // A handshake is never undone, so this shows the observer reached the end state without one.
            if (artery is not null)
                RunOn(() => AssertNeverHandshaked(artery, leaverAddress), observer);

            await EnterBarrierAsync(cancellation, "finished");
        }

        /// <summary>
        /// Fails unless this node has an association to <paramref name="address"/> that never completed a
        /// handshake and still has work to deliver or a stream trying to reach it. Without that state the
        /// spec does not test what it is for.
        /// </summary>
        private async Task AwaitNeverHandshakedWithPendingWorkAsync(ArteryRemoting artery, Address address, CancellationToken cancellation)
        {
            await AwaitAssertAsync(() =>
            {
                var association = AssertNeverHandshaked(artery, address);
                (HasPendingWork(association) || IsAnyOutboundMaterialized(association)).Should().BeTrue(
                    $"precondition: {Myself} must have work queued for {address} or a stream trying to reach it");
            }, 10.Seconds(), cancellationToken: cancellation);
        }

        private Association AssertNeverHandshaked(ArteryRemoting artery, Address address)
        {
            var association = artery.Registry.AllAssociations.FirstOrDefault(a => a.RemoteAddress.Equals(address));
            association.Should().NotBeNull($"precondition: {Myself} must have an association to {address}");
            association!.CurrentState.UniqueRemoteAddress.Should().BeNull(
                $"precondition: {Myself} must never complete a handshake with {address}; the cut link did not hold");
            return association;
        }

        private async Task AssertAssociationClosedAsync(Association association, long uid, CancellationToken cancellation)
        {
            var address = association.RemoteAddress;

            // The cluster closes the removed member's uid quarantine-removed-node-after the removal. Wait for
            // that first, so a failure below is about what the close did, not about when it ran.
            await AwaitAssertAsync(() => association.IsClosed(uid).Should().BeTrue(
                $"the cluster must close uid {uid} of the removed member {address}"),
                10.Seconds(), cancellationToken: cancellation);

            await AwaitAssertAsync(() => AssertNothingPending(association), 10.Seconds(),
                cancellationToken: cancellation);

            // Then nothing may start again. The event filter holds the window open and counts the warnings a
            // lost connection or a failed stream logs.
            var escaped = Regex.Escape(address.ToString());
            var failures = new Regex($@"^Artery \w+ outbound (connection|stream) to \[{escaped}\]");
            var before = RestartFaults();

            await EventFilter.Warning(failures).ExpectAsync(0, StabilityWindow, () => Task.CompletedTask, cancellation);

            RestartFaults().Should().Be(before, $"nothing may reconnect to the departed uid {uid} at {address}");
            AssertNothingPending(association);
            association.IsQuarantined(uid).Should().BeFalse("the member left gracefully");

            (int Ordinary, int Large, int Control) RestartFaults() =>
                (association.OutboundRestartFaultCount(ArteryStreamId.Ordinary),
                    association.OutboundRestartFaultCount(ArteryStreamId.Large),
                    association.OutboundRestartFaultCount(ArteryStreamId.Control));
        }

        private static void AssertNothingPending(Association association)
        {
            var address = association.RemoteAddress;
            using var scope = new AssertionScope();
            for (var lane = 0; lane < association.OutboundLanes; lane++)
            {
                association.LaneQueueCount(lane).Should().Be(0, $"nothing may stay queued for {address} on ordinary lane {lane}");
            }

            association.ControlQueueCount.Should().Be(0, $"nothing may stay queued for {address} on the control stream");
            association.LargeQueueCount.Should().Be(0, $"nothing may stay queued for {address} on the large stream");
            association.SystemMessageDeliveryState.Buffer.Count.Should().Be(0, $"no system message may wait for {address} to acknowledge it");
            association.IsOutboundMaterialized.Should().BeFalse($"no ordinary stream may run to {address}");
            association.IsControlOutboundMaterialized.Should().BeFalse($"no control stream may run to {address}");
            association.IsLargeOutboundMaterialized.Should().BeFalse($"no large stream may run to {address}");
        }

        private static bool HasPendingWork(Association association) =>
            Enumerable.Range(0, association.OutboundLanes).Any(lane => association.LaneQueueCount(lane) > 0)
            || association.ControlQueueCount > 0
            || association.LargeQueueCount > 0
            || association.SystemMessageDeliveryState.Buffer.Count > 0;

        private static bool IsAnyOutboundMaterialized(Association association) =>
            association.IsOutboundMaterialized || association.IsControlOutboundMaterialized || association.IsLargeOutboundMaterialized;
    }
}
