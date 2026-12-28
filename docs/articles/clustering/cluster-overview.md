---
uid: cluster-overview
title: Akka.Cluster Overview
---

# Akka.Cluster Overview

Sooner or later one .NET process isn't enough. You need a second machine for capacity, a third so a crash doesn't take the application down, and some way for all of them to agree on who is alive. Akka.Remote lets one process message actors in another, but it doesn't tell you which processes exist, which ones just died, or where a given piece of work should live.

Akka.Cluster is the module that answers those questions. A cluster is a group of Akka.NET processes (nodes) that share one membership list and remove dead nodes from it on their own. Everything else in the clustering section - sharding, singletons, distributed pub-sub, distributed data, cluster-aware routers - is built on that membership list.

## Do I Need Akka.Cluster?

Use Akka.Cluster when any of these are true:

1. You need more than one process to handle the load, and the work involves state that has to live in exactly one place at a time (a user session, a device, an order);
2. You need the application to keep running when a node crashes or is redeployed;
3. You need work spread across machines and moved automatically when machines come and go; or
4. You need one cluster-wide coordinator, such as a scheduler or the single consumer of an external queue.

You don't need it for a stateless HTTP API that scales fine behind a load balancer, or for an application that runs comfortably in one process. If an outside application only needs to send messages into a cluster without joining it, look at [Cluster Client](xref:cluster-client).

Because Akka.Cluster runs on top of Akka.Remote, anything Akka.Remote can do still works inside a cluster. Actors message each other the same way whether the recipient is local or on another node, which is [location transparency](xref:location-transparency) in practice.

## Key Terms

Akka.Cluster has a small vocabulary that shows up in every log line and every other clustering page:

* Node: one `ActorSystem` that is a member of the cluster, identified by its address (`akka.tcp://MyCluster@host:port`) plus a unique id that changes every time the process restarts. Several nodes can run on one machine on different ports.
* Seed node: a node at a well-known address that new nodes contact to join. Only used when you form the cluster with static seed nodes.
* Gossip: the messages nodes exchange (once per second by default) to share the membership list and who can reach whom.
* Convergence: the state where every reachable `Up` or `Leaving` member has seen the latest gossip. The cluster can't move members between states without it.
* Leader: the member that moves nodes between states, such as `Joining` to `Up`. It isn't elected. Every node computes it the same way: the reachable `Up` or `Leaving` member with the lowest address.
* Role: a string tag such as `"backend"` or `"web"` that a node declares at startup. Sharding, singletons and routers use roles to decide where things run. Each role also has its own role leader, computed the same way as the leader. See [Member Roles](xref:member-roles).
* Reachability: whether the failure detector on one node currently hears heartbeats from another. A node can be a member and unreachable at the same time.
* Downing: the decision to remove an unreachable node from the cluster for good. In Akka.NET the [Split Brain Resolver](xref:split-brain-resolver) makes that decision by default.

## Setting Up a Cluster With Akka.Hosting

Install the Akka.Hosting packages for Akka.Cluster. They bring in Akka.Cluster, Akka.Remote and Akka.Hosting:

```shell
dotnet add package Akka.Cluster.Hosting
```

Every node needs two things: an Akka.Remote address that other nodes can reach, and the clustering configuration. Here's a node that joins through two static seed nodes:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Clustering/ClusterOverviewSample.cs?name=cluster-seed-nodes)]

A few things worth pointing out here:

* `WithRemoting` binds to `0.0.0.0:4053` but tells other nodes to reach it at `node1.internal:4053`. In containers the bind address and the public address are almost never the same, so set both.
* `WithClustering` switches the `ActorRefProvider` to the cluster provider. You don't set `akka.actor.provider` yourself.
* `"MyCluster"`, the name passed to `AddAkka`, is the `ActorSystem` name. Every node in a cluster must use the same name, and it's part of every seed node address. A node with a different name can't join.
* `SplitBrainResolver = SplitBrainResolverOption.Default` is what you get when you leave it out: the keep-majority strategy.

For the full set of `ClusterOptions` and how they map to HOCON, see [Akka.Cluster with Akka.Hosting](../hosting/clustering.md). For the settings with no typed option yet, see [Akka.Cluster Configuration](xref:cluster-configuration).

## How Nodes Find Each Other

A new node has to contact at least one existing member to join. You have two ways to tell it where to look.

### Akka.Management and Akka.Discovery

Use Akka.Management with an Akka.Discovery plugin when your nodes don't have fixed addresses: Kubernetes, containers, cloud auto-scaling groups, or anything where IPs change on every deploy. Each node asks a discovery source (the Kubernetes API, Azure Table Storage, AWS, or static configuration) for its peers, they probe each other over HTTP, and they agree on who forms the cluster. There are no seed nodes to run and no seed list to keep in sync.

This is the recommended way to form clusters in production. See [Automatic Cluster Formation with Akka.Management](xref:akka-management) for the setup and [Akka.Discovery](xref:akka-discovery) for the plugins. The `cluster-bootstrap` sample in "[Akka.NET Code Samples](https://github.com/petabridge/akkadotnet-code-samples/tree/master/src/clustering/cluster-bootstrap)" runs a three-node cluster this way.

### Seed Nodes

Seed nodes are the static alternative: a fixed list of addresses, set through `ClusterOptions.SeedNodes` as in the sample above. They work well when your nodes have stable hostnames or IPs, such as virtual machines or on-premises servers.

Follow these 4 rules. Each one prevents a real failure:

1. Use the identical list, in the identical order, on every node, including the seed nodes themselves. The first entry has a special job (see the next rule), and nodes that disagree about who's first can form two clusters;
2. The first seed node in the list must be running the first time the cluster forms. It waits `seed-node-timeout` (5 seconds by default) for the other seeds, then joins itself to start the cluster. The other seed nodes only join a cluster that already exists, which is what stops two separate clusters from forming at startup;
3. Run two or three seed nodes. Once the cluster is up, any running seed node is enough for new nodes to join, but if every seed node is down, no new node can join; and
4. Don't use port `0` on a node that is also a seed node. Its address has to match the list.

Seed node joins retry indefinitely by default. Set `akka.cluster.shutdown-after-unsuccessful-join-seed-nodes` if you want a node to give up and shut down instead, so your orchestrator can restart it.

## Cluster Gossip

Gossip is how a cluster agrees on its membership without a central server. Every second, each node sends its view of the membership list to another node, and the receiver merges it with its own. Changes - a node joining, leaving, or becoming unreachable - spread to the whole cluster within a few gossip rounds.

Here's how that works when two nodes join through seed node A:

![Akka.Cluster gossip propagation](/images/akka-cluster-gossip.png)

1. B contacts seed node A and asks to join;
2. A adds B to the membership list and gossips it back to B;
3. C contacts A and asks to join;
4. A adds C and gossips to C;
5. Through gossip, B learns about C and C learns about B; and
6. B and C connect to each other directly.

Once every member has seen the new membership list, the cluster has converged, and the leader moves B and C from `Joining` to `Up`. Every node can now host cluster work.

You won't handle gossip messages in application code. To react to membership changes, subscribe to cluster events through the [Cluster extension](xref:cluster-extension).

## Member Lifecycle

Every node moves through the same states, and the leader drives most of the transitions:

1. `Joining`: the node asked to join. Nothing runs on it yet;
2. `WeaklyUp`: the node has been `Joining` for 7 seconds (`allow-weakly-up-members`) while the cluster couldn't converge, usually because another member is unreachable. Its actors can send and receive messages, but cluster singletons and sharding won't place anything on it;
3. `Up`: the leader saw convergence and promoted the node. This is the normal running state;
4. `Leaving` and `Exiting`: the node is shutting down gracefully, and its shards and singletons are handing over to other nodes;
5. `Down`: the node was removed by a downing decision and can't come back. A downed `ActorSystem` shuts down; and
6. `Removed`: the node is gone from the membership list.

Graceful shutdown is automatic with Akka.Hosting. When the host stops, Akka.Hosting runs [CoordinatedShutdown](xref:coordinated-shutdown), which makes the node leave the cluster, hand off its work, and exit before the process ends.

## What Happens When a Node Fails?

A node that crashes, freezes, or loses its network doesn't leave gracefully. Here's what happens next, with the default settings:

1. Every node sends heartbeats once per second to up to 9 of its peers. When the heartbeats from a node stop for longer than the failure detector tolerates (3 seconds of acceptable pause, about 5 seconds in practice), its peers mark it unreachable;
2. While any member is unreachable, the cluster can't converge. The leader can't promote new nodes to `Up` (they become `WeaklyUp` instead) and can't remove anyone;
3. The [Split Brain Resolver](xref:split-brain-resolver) waits until membership has been stable for `stable-after` (20 seconds), then downs the unreachable side using the keep-majority strategy; and
4. The downed node is removed, convergence returns, and singletons and shards that lived on it start on other nodes.

In total, expect roughly 25 seconds between a node crashing and the cluster acting on it. Cluster singletons and shards wait an extra margin (20 seconds by default) before restarting elsewhere, to make sure the old copies have stopped.

Three failure modes come up in production:

* A downed node doesn't recover in place. Its `ActorSystem` terminates, and with Akka.Hosting the host stops with exit code 3 (-1 before v1.5.77). Run your nodes under something that restarts them: Kubernetes, a Windows Service with recovery options, or systemd;
* A node that restarts on the same host and port gets a new unique id. When it tries to join, the cluster downs the old incarnation and then lets the new one in. A node that restarts on a different port (for example, `port = 0`) leaves the old incarnation unreachable until the Split Brain Resolver downs it; and
* If you turn the downing provider off, nothing removes a crashed node. It stays unreachable forever, the cluster can't converge, and new nodes never get past `WeaklyUp`. Don't turn it off.

The old `auto-down-unreachable-after` setting is obsolete and ignored whenever a downing provider is configured, which it is by default. Use the [Split Brain Resolver](xref:split-brain-resolver) instead.

## What to Build on Akka.Cluster

The membership list is the foundation. Most applications use one or more of these modules on top of it:

* [Cluster Sharding](xref:cluster-sharding): spreads many stateful entities (users, devices, orders) across the cluster and moves them when nodes join or leave. This is the module most clustered applications are built around;
* [Cluster Singleton](xref:cluster-singleton): runs exactly one instance of an actor somewhere in the cluster;
* [Sharded Daemon Process](xref:sharded-daemon-process): keeps a fixed number of worker actors running, spread across the cluster;
* [Distributed Publish-Subscribe](xref:distributed-publish-subscribe): topic-based messaging between actors on any node;
* [Distributed Data](xref:distributed-data): replicated, eventually consistent data structures (CRDTs);
* [Cluster-aware routers](xref:cluster-routing): routers whose routees follow cluster membership; and
* [Cluster Client](xref:cluster-client): lets processes outside the cluster send messages in.

Messages between nodes are delivered at most once. If losing a message during a node failure isn't acceptable, see [Reliable Delivery](xref:reliable-delivery).

## HOCON Reference

Akka.Hosting generates this configuration for you. If you configure Akka.NET with HOCON instead, the equivalent of the sample above is:

```hocon
akka {
  actor.provider = cluster
  remote.dot-netty.tcp {
    hostname = "0.0.0.0"
    port = 4053
    public-hostname = "node1.internal"
  }
  cluster {
    seed-nodes = [
      "akka.tcp://MyCluster@node1.internal:4053",
      "akka.tcp://MyCluster@node2.internal:4053"
    ]
    roles = ["backend"]
  }
}
```

The defaults for every Akka.Cluster setting live in the module's `Cluster.conf` reference file. [Akka.Cluster Configuration](xref:cluster-configuration) covers the ones you're most likely to change.

## Further Reading

1. For the guided version of configuring Akka.NET applications with Akka.Hosting, see Bootcamp: "[Akka.Hosting, Routers, and Dependency Injection](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting/)".
2. [Akka.Cluster with Akka.Hosting](../hosting/clustering.md)
3. [Automatic Cluster Formation with Akka.Management](xref:akka-management)
4. [Split Brain Resolver](xref:split-brain-resolver)
5. [Akka.Cluster Configuration](xref:cluster-configuration)
6. [Member Roles](xref:member-roles)
7. [Accessing the Cluster ActorSystem Extension](xref:cluster-extension)
8. "[Form Akka.NET Clusters Dynamically with Akka.Management and Akka.Discovery](https://petabridge.com/blog/akka-management/)"
9. "[Self-Healing Akka.NET Clusters](https://petabridge.com/blog/akkadotnet-cluster-split-brain-resolver/)"
10. "[The Proper Care and Feeding of Akka.NET Clusters: Understanding Reachability vs. Membership](https://petabridge.com/blog/proper-care-of-akkadotnet-clusters/)"
11. "[Akka.NET + Kubernetes: Everything You Need to Know](https://petabridge.com/blog/akkadotnet-guide-to-kubernetes/)"
