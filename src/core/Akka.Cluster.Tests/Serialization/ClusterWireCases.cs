// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System.Collections.Immutable;
using System.Linq;
using Akka.Actor;
using Akka.Cluster.Routing;
using Akka.Cluster.Serialization;
using Akka.Routing;
using Akka.Util;

namespace Akka.Cluster.Tests.Serialization;

internal static class ClusterWireCases
{
    public static readonly UniqueAddress First = new(new Address("akka.tcp", "cluster", "node1", 2552), (1L << 40) + 17);
    public static readonly UniqueAddress Second = new(new Address("akka.tcp", "cluster", "node2", 2553), long.MaxValue - 1);
    public static readonly UniqueAddress Removed = new(Second.Address, long.MaxValue - 2);

    // Every member status, several distinct roles (one member has none; one role each, because the legacy writer lists a member's roles in hash order) and every reachability status, so the snapshots pin them all.
    public static Gossip CreateGossip()
    {
        var statuses = new[] { MemberStatus.Joining, MemberStatus.Up, MemberStatus.WeaklyUp, MemberStatus.Leaving, MemberStatus.Exiting, MemberStatus.Down };
        var nodes = statuses.Select((_, index) => index == 0 ? First : index == 1 ? Second
            : new UniqueAddress(new Address("akka.tcp", "cluster", "node" + (index + 1), 2552 + index), (1L << 40) + index)).ToArray();
        var members = statuses.Select((status, index) => Member.Create(nodes[index], 7 + index, status,
            index == 0 ? ImmutableHashSet<string>.Empty : ImmutableHashSet.Create(index % 2 == 0 ? "backend" : "role" + index), AppVersion.Create("1.2." + index % 3)));
        var records = ImmutableList.Create(
            new Reachability.Record(nodes[0], nodes[1], Reachability.ReachabilityStatus.Reachable, 11),
            new Reachability.Record(nodes[0], nodes[2], Reachability.ReachabilityStatus.Unreachable, 13),
            new Reachability.Record(nodes[1], nodes[3], Reachability.ReachabilityStatus.Terminated, 17));
        return new Gossip(ImmutableSortedSet.CreateRange(Member.Ordering, members),
            new GossipOverview(ImmutableHashSet.Create(nodes[0], nodes[1]), new Reachability(records,
                ImmutableDictionary<UniqueAddress, long>.Empty.Add(nodes[0], 23).Add(nodes[1], 29).Add(nodes[2], 31))),
            VectorClock.Create(ImmutableSortedDictionary<VectorClock.Node, long>.Empty
                .Add(VectorClock.Node.FromHash("hash-a"), long.MaxValue).Add(VectorClock.Node.FromHash("hash-b"), 3)),
            ImmutableDictionary<UniqueAddress, long>.Empty.Add(Removed, 123456789).Add(new UniqueAddress(Second.Address, 92), 5678));
    }

    public static (object Message, string Manifest, string Name)[] Create(bool legacyHeartbeat = false) =>
    [
        (new InternalClusterAction.Join(First, ImmutableHashSet.Create("backend"), AppVersion.Create("1.2.3")), ClusterMessageSerializer.JoinManifest, "Join"),
        (new InternalClusterAction.Join(First, ImmutableHashSet<string>.Empty, AppVersion.Zero), ClusterMessageSerializer.JoinManifest, "JoinEmpty"),
        (new InternalClusterAction.Welcome(First, CreateGossip()), ClusterMessageSerializer.WelcomeManifest, "Welcome"),
        (new InternalClusterAction.Welcome(First, Gossip.Empty), ClusterMessageSerializer.WelcomeManifest, "WelcomeEmpty"),
        (new ClusterUserAction.Leave(First.Address), ClusterMessageSerializer.LeaveManifest, "Leave"),
        (new ClusterUserAction.Down(First.Address), ClusterMessageSerializer.DownManifest, "Down"),
        (new InternalClusterAction.InitJoin(), ClusterMessageSerializer.InitJoinManifest, "InitJoin"),
        (new InternalClusterAction.InitJoinAck(First.Address), ClusterMessageSerializer.InitJoinAckManifest, "InitJoinAck"),
        (new InternalClusterAction.InitJoinNack(First.Address), ClusterMessageSerializer.InitJoinNackManifest, "InitJoinNack"),
        (new ClusterHeartbeatSender.Heartbeat(First.Address, legacyHeartbeat ? -1 : 17, legacyHeartbeat ? -1 : 1234),
            legacyHeartbeat ? ClusterMessageSerializer.HeartBeatManifestPre1419 : ClusterMessageSerializer.HeartBeatManifest, "Heartbeat"),
        (new ClusterHeartbeatSender.HeartbeatRsp(First, legacyHeartbeat ? -1 : 17, legacyHeartbeat ? -1 : 1234),
            legacyHeartbeat ? ClusterMessageSerializer.HeartBeatRspManifestPre1419 : ClusterMessageSerializer.HeartBeatRspManifest, "HeartbeatRsp"),
        (new InternalClusterAction.ExitingConfirmed(First), ClusterMessageSerializer.ExitingConfirmedManifest, "ExitingConfirmed"),
        (new GossipStatus(First, CreateGossip().Version), ClusterMessageSerializer.GossipStatusManifest, "GossipStatus"),
        (new GossipEnvelope(First, Second, CreateGossip()), ClusterMessageSerializer.GossipEnvelopeManifest, "GossipEnvelope"),
        (new ClusterRouterPool(new RoundRobinPool(4), new ClusterRouterPoolSettings(13, 5, true, "backend")), ClusterMessageSerializer.ClusterRouterPoolManifest, "RouterPool")
    ];
}
