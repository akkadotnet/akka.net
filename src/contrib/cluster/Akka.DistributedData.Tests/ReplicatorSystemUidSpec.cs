//-----------------------------------------------------------------------
// <copyright file="ReplicatorSystemUidSpec.cs" company="Akka.NET Project">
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
using Gossip = Akka.DistributedData.Internal.Gossip;
using Status = Akka.DistributedData.Internal.Status;

namespace Akka.DistributedData.Tests
{
    /// <summary>
    /// The <see cref="Replicator"/> marks its gossip with the system uid of the incarnation it is meant
    /// for (<c>ToSystemUid</c>) and of the sender (<c>FromSystemUid</c>), and its reads with the sending
    /// node (<c>FromNode</c>), so that a process restarted on the same host:port, which has not joined the
    /// cluster yet, ignores them. These specs check what the replicator sends; replicas are stood in for
    /// by test probes, either directly or behind a forwarding actor in a second actor system.
    /// </summary>
    public class ReplicatorSystemUidSpec : AkkaSpec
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

        private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(5);

        public ReplicatorSystemUidSpec(ITestOutputHelper output) : base(SpecConfig, output)
        {
        }

        private UniqueAddress SelfUniqueAddress => Cluster.Cluster.Get(Sys).SelfUniqueAddress;

        private static Member CreateMember(UniqueAddress node, int upNumber, MemberStatus status) =>
            (Member)MemberCreate.Invoke(null, new object[] { node, upNumber, status, ImmutableHashSet<string>.Empty, AppVersion.Zero })!;

        private IActorRef CreateReplicator(string name, TimeSpan gossipInterval) =>
            Sys.ActorOf(Replicator.Props(ReplicatorSettings.Create(Sys).WithGossipInterval(gossipInterval)), name);

        // Same name as Sys, as in a real cluster: the DData wire format leaves the system name out of
        // addresses and fills in the receiver's own.
        private ActorSystem CreatePeer() => ActorSystem.Create(Sys.Name, Sys.Settings.Config);

        private sealed class Forwarder : ReceiveActor
        {
            public Forwarder(IActorRef target)
            {
                ReceiveAny(target.Forward);
            }
        }

        [Fact(DisplayName = "Should_AddressGossipStatusToMemberIncarnation_When_Gossiping")]
        public async Task Should_AddressGossipStatusToMemberIncarnation_When_Gossiping()
        {
            const string replicatorName = "uid-gossip-replicator";
            var peer = CreatePeer();
            try
            {
                // The replicator reaches replicas by actor path, so the peer stands in for one at that path.
                var replica = CreateTestProbe();
                peer.ActorOf(Props.Create(() => new Forwarder(replica.Ref)), replicatorName);
                var peerNode = Cluster.Cluster.Get(peer).SelfUniqueAddress;

                var replicator = CreateReplicator(replicatorName, TimeSpan.FromMilliseconds(200));
                replicator.Tell(new ClusterEvent.MemberUp(CreateMember(peerNode, 1, MemberStatus.Up)));

                var status = await replica.FishForMessageAsync<Status>(_ => true, ReplyTimeout);
                status.ToSystemUid.Should().Be(peerNode.Uid);
                status.FromSystemUid.Should().Be(SelfUniqueAddress.Uid);
            }
            finally
            {
                await ShutdownAsync(peer);
            }
        }

        [Fact(DisplayName = "Should_SendReadFromSelfNode_When_ReadingFromOtherReplicas")]
        public async Task Should_SendReadFromSelfNode_When_ReadingFromOtherReplicas()
        {
            const string replicatorName = "uid-read-replicator";
            var peer = CreatePeer();
            try
            {
                var replica = CreateTestProbe();
                peer.ActorOf(Props.Create(() => new Forwarder(replica.Ref)), replicatorName);
                var peerNode = Cluster.Cluster.Get(peer).SelfUniqueAddress;

                // a long gossip interval keeps gossip out of the way
                var replicator = CreateReplicator(replicatorName, TimeSpan.FromMinutes(1));
                replicator.Tell(new ClusterEvent.MemberUp(CreateMember(peerNode, 1, MemberStatus.Up)));

                replicator.Tell(Dsl.Get(new GCounterKey("uid-read"), new ReadAll(ReplyTimeout)), TestActor);

                var read = await replica.FishForMessageAsync<Read>(_ => true, ReplyTimeout);
                read.Key.Should().Be("uid-read");
                read.FromNode.Should().Be(SelfUniqueAddress);
            }
            finally
            {
                await ShutdownAsync(peer);
            }
        }

        [Fact(DisplayName = "Should_AddressRepliesToSenderIncarnation_When_ReceivingStatusOrGossip")]
        public async Task Should_AddressRepliesToSenderIncarnation_When_ReceivingStatusOrGossip()
        {
            const long otherUid = 4711;
            var key = new GCounterKey("uid-reply");
            var replicator = CreateReplicator("uid-reply-replicator", TimeSpan.FromMinutes(1));
            replicator.Tell(Dsl.Update(key, GCounter.Empty, WriteLocal.Instance, c => c.Increment(SelfUniqueAddress)), TestActor);
            await ExpectMsgAsync<UpdateSuccess>(ReplyTimeout);

            // The other side reports a key this replicator lacks and lacks the key this one has, so
            // the replicator answers with both a Gossip and a Status.
            var other = CreateTestProbe();
            var digests = ImmutableDictionary<string, ByteString>.Empty.Add("only-on-other", ByteString.CopyFromUtf8("digest"));
            replicator.Tell(new Status(digests, 0, 1, SelfUniqueAddress.Uid, otherUid), other.Ref);

            var gossip = await other.ExpectMsgAsync<Gossip>(ReplyTimeout);
            gossip.UpdatedData.Keys.Should().BeEquivalentTo(key.Id);
            gossip.ToSystemUid.Should().Be(otherUid);
            gossip.FromSystemUid.Should().Be(SelfUniqueAddress.Uid);

            var status = await other.ExpectMsgAsync<Status>(ReplyTimeout);
            status.Digests.Keys.Should().BeEquivalentTo("only-on-other");
            status.ToSystemUid.Should().Be(otherUid);
            status.FromSystemUid.Should().Be(SelfUniqueAddress.Uid);

            // Gossip asking for the data back is answered the same way.
            replicator.Tell(new Gossip(gossip.UpdatedData, sendBack: true, SelfUniqueAddress.Uid, otherUid + 1), other.Ref);
            var sentBack = await other.ExpectMsgAsync<Gossip>(ReplyTimeout);
            sentBack.SendBack.Should().BeFalse();
            sentBack.ToSystemUid.Should().Be(otherUid + 1);
            sentBack.FromSystemUid.Should().Be(SelfUniqueAddress.Uid);
        }

        [Fact(DisplayName = "Should_IgnoreGossip_When_AddressedToAnotherIncarnation")]
        public async Task Should_IgnoreGossip_When_AddressedToAnotherIncarnation()
        {
            var key = new GCounterKey("uid-ignore");
            var replicator = CreateReplicator("uid-ignore-replicator", TimeSpan.FromMinutes(1));
            replicator.Tell(Dsl.Update(key, GCounter.Empty, WriteLocal.Instance, c => c.Increment(SelfUniqueAddress)), TestActor);
            await ExpectMsgAsync<UpdateSuccess>(ReplyTimeout);

            var other = CreateTestProbe();
            var digests = ImmutableDictionary<string, ByteString>.Empty.Add("only-on-other", ByteString.CopyFromUtf8("digest"));
            await EventFilter.Info(contains: "intended for system uid").ExpectOneAsync(async () =>
            {
                replicator.Tell(new Status(digests, 0, 1, SelfUniqueAddress.Uid + 1, 4711), other.Ref);
                await Task.CompletedTask;
            });
            await other.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(500));

            // Without a destination uid (a sender that predates it) the status is still answered.
            replicator.Tell(new Status(digests, 0, 1, null, null), other.Ref);
            (await other.ExpectMsgAsync<Gossip>(ReplyTimeout)).ToSystemUid.Should().BeNull();
            (await other.ExpectMsgAsync<Status>(ReplyTimeout)).ToSystemUid.Should().BeNull();
        }
    }
}
