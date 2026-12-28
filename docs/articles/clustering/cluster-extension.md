---
uid: cluster-extension
title: Accessing the Cluster `ActorSystem` Extension
---

# Using the Cluster `ActorSystem` Extension Object

Most code never talks to Akka.Cluster directly. Cluster Sharding, Cluster Singleton, Distributed Pub-Sub and cluster-aware routers all track membership for you. You need the `Cluster` extension when your own code has to know who's in the cluster: to react when a node joins or becomes unreachable, to wait until this node is `Up` before starting work, or to leave the cluster from your own shutdown code.

`Cluster` is an `ActorSystem` extension, so there's exactly one instance per `ActorSystem`, and it gives you direct access to membership information and [cluster gossip](xref:cluster-overview#cluster-gossip).

## Getting a Reference to the `Cluster`

Call `Cluster.Get` with the `ActorSystem`. Inside an actor, that's `Cluster.Get(Context.System)`. Outside of actors with Akka.Hosting, take the `ActorSystem` from dependency injection and pass it to `Cluster.Get`. The `ActorSystem` has to be configured as a cluster node, with `WithClustering` in Akka.Hosting or `akka.actor.provider = cluster` in HOCON; otherwise `Cluster.Get` throws a `ConfigurationException`.

The samples on this page show both.

## Is the Node Ready When `Cluster.Get` Returns?

No. `Cluster.Get` returns as soon as the extension object exists, before the cluster's internal actors have started and long before this node has joined a cluster. It never blocks a thread waiting for start-up, and Akka.Cluster no longer uses `akka.actor.creation-timeout` at all. Available since v1.5.72.

That's safe for normal use because every public `Cluster` API is message-based. `Subscribe`, `Join`, `Leave` and `Down` calls made right after `Cluster.Get` are queued until the cluster core is ready, then processed in the order you made them. Two things aren't safe:

1. Treating the return of `Cluster.Get` as a sign that the cluster has started, for example by starting work that needs other nodes right after it; and
2. Resolving the cluster's internal actors, such as `/system/cluster/core/daemon`, right after `Cluster.Get`. They may not exist yet.

To wait until this node is actually a member, use one of these:

1. `JoinAsync` or `JoinSeedNodesAsync`, if your code joins the cluster itself. Both complete when this node reaches `Up`;
2. `RegisterOnMemberUp`, which runs a callback once this node is `Up`, or right away if it already is; or
3. A subscription to `ClusterEvent.MemberUp`, filtered to `Cluster.SelfMember`.

Here's a hosted service that waits for `Up` before it starts importing orders:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Clustering/ClusterExtensionSamples.cs?name=cluster-wait-for-member-up)]

`RegisterOnMemberUp` takes a callback rather than returning a `Task`, so the helper wraps it in a `TaskCompletionSource` and honors the host's stopping token. If the node never reaches `Up`, because the seed nodes are wrong or `min-nr-of-members` is higher than the number of nodes you run, `ExecuteAsync` waits until the host stops. For load balancers and Kubernetes readiness probes, turn on `ClusterOptions.ClusterReadyCheck` instead; see [Cluster Readiness](xref:hosting-health-checks#cluster-readiness).

## Subscribing to Cluster Events

The `Cluster` publishes a stream of `ClusterEvent` messages as members join, leave and change reachability. An actor subscribes to the event types it cares about:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Clustering/ClusterExtensionSamples.cs?name=cluster-listener)]

A few things worth pointing out here:

* `Subscribe` takes the event types to deliver. Every type must implement `ClusterEvent.IClusterDomainEvent`, and you get every event that implements a type you list, so `IMemberEvent` brings in `MemberJoined`, `MemberLeft` and the rest;
* `InitialStateAsEvents` replays the current membership as individual events (`MemberUp` for every member that's already up, and so on) before the live events start. That's why the listener handles current and future members with the same code;
* `Unsubscribe(Self)` drops every subscription. `Unsubscribe(Self, typeof(ClusterEvent.IMemberEvent))` drops just one event type; and
* Subscribing in `PreStart` and unsubscribing in `PostStop` keeps the subscription tied to the actor's lifetime, including across restarts.

With Akka.Hosting, start the listener from `WithActors`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Clustering/ClusterExtensionSamples.cs?name=cluster-listener-hosting)]

### Cluster Event Types

These are the events you can subscribe to:

* `ClusterEvent.IMemberEvent`: membership changes. `MemberJoined`, `MemberWeaklyUp`, `MemberUp`, `MemberLeft`, `MemberExited`, `MemberDowned` and `MemberRemoved` all implement it. Cluster-aware routers use these to adjust their routees;
* `ClusterEvent.IReachabilityEvent`: `UnreachableMember` when the failure detector stops hearing from a node, and `ReachableMember` when it hears from that node again. An unreachable member is still a member. It only leaves when it's downed, usually by the [split brain resolver](xref:split-brain-resolver);
* `ClusterEvent.LeaderChanged` and `ClusterEvent.RoleLeaderChanged`: the cluster leader, or the leader for one role, changed;
* `ClusterEvent.ClusterShuttingDown`: the `Cluster` extension on this node is shutting down; and
* `ClusterEvent.IClusterDomainEvent`: all of the above.

## Getting the Current Cluster State

You can get the full state of the cluster at two points:

1. Right after subscribing; and
2. Whenever you ask for it.

`InitialStateAsSnapshot` delivers the current state as one `ClusterEvent.CurrentClusterState` message instead of a series of events. `SendCurrentClusterState` asks for another one at any time:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Clustering/ClusterExtensionSamples.cs?name=cluster-state-snapshot)]

`CurrentClusterState` lists the members with their roles and status, the unreachable members, and the leader. `Subscribe(Self, typeof(...))` without a mode uses `InitialStateAsSnapshot`. Either way, live events start after the initial state, so handle the event types you subscribed to as well.

Outside of actors, `Cluster.State` and `Cluster.SelfMember` return this node's latest view without a subscription. They're updated asynchronously from cluster events, so read them for reporting, not for decisions that have to be exact.

## Leaving the Cluster

You usually don't need to leave the cluster yourself. `CoordinatedShutdown` leaves for you, after handing off this node's shards and singletons, and Akka.Hosting runs `CoordinatedShutdown` when the host stops. See [Lifecycle and Shutdown](xref:hosting-lifecycle).

If your own code does need to take the node out of the cluster, use `LeaveAsync`. Its task completes when this node has been removed from the cluster. Every call sends `Leave` again, and all calls complete together when the node is removed, so retrying after a timeout is safe:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Clustering/ClusterExtensionSamples.cs?name=cluster-leave-retry)]

The cancellation token only stops you waiting; it doesn't cancel the leave. Calling `Leave` or `LeaveAsync` after the `Cluster` extension has shut down sends the `Leave` command to dead letters, so expect a `ClusterUserAction.Leave` dead letter if your shutdown code calls it late.

## Observing Local Cluster Decisions

Membership events tell you what happened. Diagnostic events tell you why: which node decided to down another, which strategy it used, or why a shard moved. Subscribe a reader to `Akka.Cluster.IClusterDiagnosticEvent` on the local `EventStream` of each node:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Clustering/ClusterExtensionSamples.cs?name=cluster-diagnostic-reader)]

You can also subscribe to individual event types. These events have no replay. A partition can produce different decisions on each side, and the resolver may down its own node immediately after publishing.

* `SplitBrainDecision` reports the final outcome on the deciding node when it downs any members, including lease reversal, unstable reachability and quarantine. `Strategy` is the configured `active-strategy` name, such as `keep-majority`. Use `Downed` and `Kept` for the selected member incarnations.
* `MembershipChangeRequested` reports a local Down or Leave request, including its source and the requesting node's view of reachability. Pass a reason with `cluster.Down(address, reason)` or `cluster.Leave(address, reason)`. Use membership events to confirm the outcome.
* `Akka.Cluster.Sharding.ShardHandOff` reports start, completion or timeout on the coordinator node. Match phases by `RoundId`. A completed hand-off releases the old home. The coordinator chooses the destination later.
* `Akka.Cluster.Sharding.ShardRegionRemoved` reports the region and its remaining shard IDs when the coordinator removes it.
* `Akka.Cluster.Sharding.ShardAllocated` reports the committed home. Match it to a hand-off or region removal by type name and shard ID. `ShardAllocationFailed` reports a failed allocation attempt.

## Further Reading

1. For the guided version of the Akka.Hosting setup used on this page, see Bootcamp: ["Akka.Hosting, Routers, and Dependency Injection"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting/).
2. [Akka.Cluster Overview](xref:cluster-overview)
3. [Configuring Akka.Cluster With Akka.Hosting](xref:hosting-clustering)
4. [Akka.Cluster Configuration](xref:cluster-configuration)
5. [Lifecycle and Shutdown](xref:hosting-lifecycle)
6. [Split Brain Resolver](xref:split-brain-resolver)
7. ["The Proper Care and Feeding of Akka.NET Clusters: Understanding Reachability vs. Membership"](https://petabridge.com/blog/proper-care-of-akkadotnet-clusters/)
