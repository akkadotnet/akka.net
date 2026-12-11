//-----------------------------------------------------------------------
// <copyright file="ReplicatorIncarnationSpec.cs" company="Akka.NET Project">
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
using Akka.DistributedData.Internal;
using Akka.TestKit;
using Akka.Util;
using FluentAssertions;
using Google.Protobuf;
using Xunit;
using Status = Akka.DistributedData.Internal.Status;

namespace Akka.DistributedData.Tests
{
    /// <summary>
    /// <para>
    /// The <see cref="Replicator"/> must tell two incarnations (UIDs) of one host:port apart.
    /// See https://github.com/akkadotnet/akka.net/issues/8991 and
    /// https://github.com/akkadotnet/akka.net/issues/8994.
    /// </para>
    /// <para>
    /// Before #8993, <c>ClusterEvent.DiffMemberEvents</c> published additions before removals, so
    /// when a node restarted on the same address a replicator could see <c>MemberUp(newUid)</c> and
    /// then <c>MemberRemoved(oldUid)</c>. The replicator must handle either order. These specs feed
    /// events straight to a replicator, the same way <see cref="ReplicatorKnownNodeSpec"/> does, so
    /// no second cluster or timing race is needed.
    /// </para>
    /// <para>
    /// The members are built with the internal <c>Member.Create</c> through reflection, because
    /// there is no public way to make a <see cref="Member"/> with a chosen UID, and Akka.Cluster
    /// does not expose its internals to this test assembly. The addresses point at a closed
    /// port; nothing is listening there.
    /// </para>
    /// </summary>
    public class ReplicatorIncarnationSpec : AkkaSpec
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

        // Nothing listens on port 1, so messages the replicator sends to this address go nowhere.
        private readonly Address _restartedAddress;

        public ReplicatorIncarnationSpec(ITestOutputHelper output) : base(SpecConfig, output)
        {
            _restartedAddress = new Address("akka.tcp", Sys.Name + "-peer", "127.0.0.1", 1);
        }

        private static Member CreateMember(UniqueAddress node, int upNumber, MemberStatus status) =>
            (Member)MemberCreate.Invoke(null, new object[] { node, upNumber, status, ImmutableHashSet<string>.Empty, AppVersion.Zero })!;

        private async Task<Member> JoinSelfAsync(ActorSystem? system = null)
        {
            var cluster = Cluster.Cluster.Get(system ?? Sys);
            cluster.Join(cluster.SelfAddress);
            await AwaitAssertAsync(() => cluster.SelfMember.Status.Should().Be(MemberStatus.Up));
            return cluster.SelfMember;
        }

        // Tests drive gossip and pruning with explicit ticks.
        private static ReplicatorSettings Settings(ActorSystem system) => ReplicatorSettings.Create(system)
            .WithGossipInterval(TimeSpan.FromHours(1))
            .WithPruning(TimeSpan.Zero, TimeSpan.FromMilliseconds(1));

        private IActorRef CreateReplicator() => Sys.ActorOf(Replicator.Props(Settings(Sys)));

        private ActorSystem CreatePeer() => ActorSystem.Create(Sys.Name, Sys.Settings.Config);

        private sealed class Forwarder : ReceiveActor
        {
            public Forwarder(IActorRef target)
            {
                ReceiveAny(target.Forward);
            }
        }

        private static Write WriteFrom(UniqueAddress node, string key) =>
            new(key, new DataEnvelope(GCounter.Empty.Increment(node)), node);

        [Fact(DisplayName = "Should_accept_write_from_new_incarnation_When_MemberRemoved_for_old_incarnation_follows_its_MemberUp")]
        public async Task Should_accept_write_from_new_incarnation_When_MemberRemoved_for_old_incarnation_follows_its_MemberUp()
        {
            await JoinSelfAsync();
            var oldNode = new UniqueAddress(_restartedAddress, 1);
            var newNode = new UniqueAddress(_restartedAddress, 2);
            var oldMember = CreateMember(oldNode, 1, MemberStatus.Up);
            var newMember = CreateMember(newNode, 2, MemberStatus.Up);

            var replicator = CreateReplicator();
            replicator.Tell(new ClusterEvent.MemberUp(oldMember));

            // The order DiffMemberEvents used before #8993: the new incarnation's status event
            // first, then the removal of the old one.
            replicator.Tell(new ClusterEvent.MemberUp(newMember));
            replicator.Tell(new ClusterEvent.MemberRemoved(oldMember.Copy(MemberStatus.Removed), MemberStatus.Down));

            var probe = CreateTestProbe();
            replicator.Tell(WriteFrom(newNode, "incarnation-up-then-removed"), probe.Ref);
            await probe.ExpectMsgAsync<WriteAck>(ReplyTimeout);

            // The removal must not have dropped the new incarnation from the replica set.
            replicator.Tell(GetReplicaCount.Instance, probe.Ref);
            (await probe.ExpectMsgAsync<ReplicaCount>(ReplyTimeout)).N.Should().Be(2);
        }

        [Fact(DisplayName = "Should_ignore_write_from_new_incarnation_When_only_old_incarnation_is_a_member")]
        public async Task Should_ignore_write_from_new_incarnation_When_only_old_incarnation_is_a_member()
        {
            await JoinSelfAsync();
            var oldNode = new UniqueAddress(_restartedAddress, 1);
            var newNode = new UniqueAddress(_restartedAddress, 2);

            var replicator = CreateReplicator();
            replicator.Tell(new ClusterEvent.MemberUp(CreateMember(oldNode, 1, MemberStatus.Up)));

            // Make sure the MemberUp has been handled before the Write below.
            var probe = CreateTestProbe();
            replicator.Tell(GetReplicaCount.Instance, probe.Ref);
            (await probe.ExpectMsgAsync<ReplicaCount>(ReplyTimeout)).N.Should().Be(2);

            // The restarted process has not joined yet, so its writes must be dropped.
            await EventFilter.Info(contains: "unknown node").ExpectOneAsync(async () =>
            {
                replicator.Tell(WriteFrom(newNode, "incarnation-not-joined"), probe.Ref);
                await Task.CompletedTask;
            });
            await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(500));

            // A write from the incarnation that is a member still goes through.
            replicator.Tell(WriteFrom(oldNode, "incarnation-not-joined"), probe.Ref);
            await probe.ExpectMsgAsync<WriteAck>(ReplyTimeout);
        }

        [Fact(DisplayName = "Should_AddressGossipStatus_When_SendingToAReplica")]
        public async Task Should_AddressGossipStatus_When_SendingToAReplica()
        {
            const string name = "gossip-incarnation";
            var peer = CreatePeer();
            try
            {
                var local = await JoinSelfAsync();
                var remote = await JoinSelfAsync(peer);
                var probe = CreateTestProbe();
                peer.ActorOf(Props.Create(() => new Forwarder(probe.Ref)), name);

                var replicator = Sys.ActorOf(Replicator.Props(Settings(Sys)), name);
                probe.Send(replicator, new ClusterEvent.MemberUp(remote));
                probe.Send(replicator, GossipTick.Instance);

                var status = await probe.ExpectMsgAsync<Status>(ReplyTimeout);
                status.ToSystemUid.Should().Be(remote.UniqueAddress.Uid);
                status.FromSystemUid.Should().Be(local.UniqueAddress.Uid);
            }
            finally
            {
                await ShutdownAsync(peer);
            }
        }

        [Fact(DisplayName = "Should_AddressGossipReplies_When_TheSenderProvidesItsIncarnation")]
        public async Task Should_AddressGossipReplies_When_TheSenderProvidesItsIncarnation()
        {
            var local = (await JoinSelfAsync()).UniqueAddress;
            const long peerUid = 4711;
            var replicator = CreateReplicator();
            var probe = CreateTestProbe();
            var key = new GCounterKey("gossip-reply");
            probe.Send(replicator, Dsl.Update(key, GCounter.Empty, WriteLocal.Instance, c => c.Increment(local)));
            await probe.ExpectMsgAsync<UpdateSuccess>(ReplyTimeout);

            var digests = ImmutableDictionary<string, ByteString>.Empty.Add("missing", ByteString.CopyFromUtf8("digest"));
            probe.Send(replicator, new Status(digests, 0, 1, local.Uid, peerUid));
            var gossip = await probe.ExpectMsgAsync<Gossip>(ReplyTimeout);
            gossip.ToSystemUid.Should().Be(peerUid);
            gossip.FromSystemUid.Should().Be(local.Uid);
            var status = await probe.ExpectMsgAsync<Status>(ReplyTimeout);
            status.ToSystemUid.Should().Be(peerUid);
            status.FromSystemUid.Should().Be(local.Uid);

            probe.Send(replicator, new Gossip(gossip.UpdatedData, sendBack: true, local.Uid, peerUid + 1));
            var returned = await probe.ExpectMsgAsync<Gossip>(ReplyTimeout);
            returned.SendBack.Should().BeFalse();
            returned.ToSystemUid.Should().Be(peerUid + 1);
            returned.FromSystemUid.Should().Be(local.Uid);

            // An incorrectly addressed status must produce no reply. The following legacy status must.
            probe.Send(replicator, new Status(digests, 0, 1, local.Uid + 1, peerUid));
            probe.Send(replicator, new Status(digests, 0, 1, null, null));
            (await probe.ExpectMsgAsync<Gossip>(ReplyTimeout)).ToSystemUid.Should().BeNull();
            (await probe.ExpectMsgAsync<Status>(ReplyTimeout)).ToSystemUid.Should().BeNull();
        }

        [Fact(DisplayName = "Should_FailReadAll_When_ThePeerDoesNotYetKnowTheReader")]
        public async Task Should_FailReadAll_When_ThePeerDoesNotYetKnowTheReader()
        {
            const string name = "read-incarnation";
            var peer = CreatePeer();
            try
            {
                // Independent memberships make each view deterministic while the reads use real remoting.
                var local = await JoinSelfAsync();
                var remote = await JoinSelfAsync(peer);
                var localReplica = Sys.ActorOf(Replicator.Props(Settings(Sys)), name);
                var remoteReplica = peer.ActorOf(Replicator.Props(Settings(peer)), name);
                var probe = CreateTestProbe();
                var key = new GCounterKey("remote-counter");
                probe.Send(remoteReplica, Dsl.Update(key, GCounter.Empty, WriteLocal.Instance,
                    c => c.Increment(remote.UniqueAddress, 3)));
                await probe.ExpectMsgAsync<UpdateSuccess>(ReplyTimeout);
                probe.Send(localReplica, new ClusterEvent.MemberUp(remote));

                var selection = Sys.ActorSelection(remoteReplica.Path.ToStringWithAddress(remote.Address));
                selection.Tell(new Read(key.Id), probe.Ref);
                (await probe.ExpectMsgAsync<ReadResult>(ReplyTimeout)).Envelope.Should().NotBeNull();

                var get = Dsl.Get(key, new ReadAll(TimeSpan.FromSeconds(1)));
                probe.Send(localReplica, get);
                await probe.ExpectMsgAsync<GetFailure>(ReplyTimeout);

                probe.Send(remoteReplica, new ClusterEvent.MemberUp(local));
                probe.Send(remoteReplica, GetReplicaCount.Instance);
                (await probe.ExpectMsgAsync<ReplicaCount>(ReplyTimeout)).N.Should().Be(2);
                probe.Send(localReplica, get);
                (await probe.ExpectMsgAsync<GetSuccess>(ReplyTimeout)).Get(key).Value.Should().Be(3UL);
            }
            finally
            {
                await ShutdownAsync(peer);
            }
        }

        [Fact(DisplayName = "Should_PruneNodeRemovedBeforeFirstClockTick_When_DisseminationHasCompleted")]
        public async Task Should_PruneNodeRemovedBeforeFirstClockTick_When_DisseminationHasCompleted()
        {
            var local = await JoinSelfAsync();
            var replicator = CreateReplicator();
            var probe = CreateTestProbe();
            var removed = new UniqueAddress(_restartedAddress, 4242);
            var key = new GCounterKey("pruning-clock");
            probe.Send(replicator, new ClusterEvent.MemberUp(local));
            probe.Send(replicator, new ClusterEvent.MemberRemoved(CreateMember(removed, 1, MemberStatus.Removed), MemberStatus.Down));
            probe.Send(replicator, Dsl.Update(key, GCounter.Empty, WriteLocal.Instance, c => c.Increment(removed, 3)));
            await probe.ExpectMsgAsync<UpdateSuccess>(ReplyTimeout);

            async Task<GCounter> GetAfterPruningTickAsync()
            {
                probe.Send(replicator, RemovedNodePruningTick.Instance);
                probe.Send(replicator, Dsl.Get(key, ReadLocal.Instance));
                return (await probe.ExpectMsgAsync<GetSuccess>(ReplyTimeout)).Get(key);
            }

            (await GetAfterPruningTickAsync()).NeedPruningFrom(removed).Should().BeTrue();
            await AwaitAssertAsync(async () =>
            {
                probe.Send(replicator, ClockTick.Instance);
                var counter = await GetAfterPruningTickAsync();
                counter.NeedPruningFrom(removed).Should().BeFalse();
                counter.Value.Should().Be(3UL);
            }, ReplyTimeout);
        }
    }
}
