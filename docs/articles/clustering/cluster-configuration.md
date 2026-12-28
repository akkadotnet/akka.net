---
uid: cluster-configuration
title: Akka.Cluster Configuration
---

# Akka.Cluster Configuration

Akka.Cluster has dozens of settings, and most applications change fewer than ten of them. This page covers the ones you're likely to change: what each does, what it defaults to, and what goes wrong when it's set wrong. For every setting with its comments, see the [Akka.Cluster configuration reference](xref:akka-cluster-configuration).

## Configuring With Akka.Hosting

Akka.Hosting's `ClusterOptions` covers the settings most applications need. Anything it doesn't expose goes in HOCON next to `WithClustering`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Clustering/ClusterConfigurationSamples.cs?name=cluster-config-hosting)]

A few things worth pointing out here:

* `WithClustering` sets `akka.actor.provider = cluster` for you, and every cluster node also needs `WithRemoting`;
* `MinimumNumberOfMembersPerRole` holds every member in `Joining` until 3 nodes with the `crawler` role have joined. See [Minimum Cluster Sizes](#minimum-cluster-sizes); and
* `AddHocon` with `HoconAddMode.Prepend` puts the extra settings in front of the defaults, so they win. Make it the last call so nothing added later overrides it. [Choosing a HoconAddMode](xref:hosting-configuration-builder#choosing-a-hoconaddmode) explains the modes.

[Configuring Akka.Cluster With Akka.Hosting](xref:hosting-clustering) covers seed nodes, the split brain resolver and every `ClusterOptions` property.

## Settings You'll Change Most Often

All of these live under `akka.cluster`. The `ClusterOptions` column names the Akka.Hosting property that sets each one; the rest need HOCON.

| Setting | Default | `ClusterOptions` | What it does |
| --- | --- | --- | --- |
| `seed-nodes` | none | `SeedNodes` | Addresses this node contacts to join. Leave empty when you use Akka.Management. |
| `roles` | none | `Roles` | Roles this node advertises, used to place shards, singletons and routees. |
| `min-nr-of-members` | 1 | `MinimumNumberOfMembers` | Members that must join before the leader moves anyone to `Up`. |
| `role.<role>.min-nr-of-members` | 1 | `MinimumNumberOfMembersPerRole` | The same, counted per role. |
| `app-version` | entry assembly version | `AppVersion` | Version used to tell old nodes from new ones during rolling updates. |
| `log-info` | `on` | `LogInfo` | Logs membership changes at Info level. |
| `log-info-verbose` | `off` | `LogInfoVerbose` | Logs much more cluster detail at Info level. |
| `downing-provider-class` | split brain resolver, `keep-majority` | `SplitBrainResolver` | Decides which nodes to down after a partition. See [Split Brain Resolver](xref:split-brain-resolver). |
| `failure-detector.heartbeat-interval` | 1s | `FailureDetector` | How often nodes send heartbeats to the nodes that monitor them. |
| `failure-detector.acceptable-heartbeat-pause` | 3s | `FailureDetector` | How long a pause in heartbeats is tolerated before a node is marked unreachable. |
| `seed-node-timeout` | 5s | none | How long to wait for a seed node to answer a join request. |
| `retry-unsuccessful-join-after` | 10s | none | How long to wait before retrying a join that failed. |
| `shutdown-after-unsuccessful-join-seed-nodes` | `off` | none | Gives up joining and runs `CoordinatedShutdown` after this long. |
| `allow-weakly-up-members` | 7s | none | How long a joining node waits before it becomes `WeaklyUp` while the cluster can't converge. |
| `run-coordinated-shutdown-when-down` | `on` | none | Runs `CoordinatedShutdown` when this node is downed or removed for any reason other than leaving. |
| `prune-gossip-tombstones-after` | 24h | none | How long gossip remembers removed members. See [Removed Member Tombstones](#removed-member-tombstones). |

## Joining the Cluster

A starting node sends a join request to its seed nodes and waits `seed-node-timeout` (5 seconds) for an answer. If no cluster exists yet, only the first seed node in the list may form one, by joining itself. Failed joins retry every `retry-unsuccessful-join-after` (10 seconds), forever by default.

Retrying forever is right when the seed node list is fixed: the node joins as soon as a seed node comes up. It's wrong when the seed nodes are assembled at start-up, for example from environment variables, and can go stale while the node waits. Set `shutdown-after-unsuccessful-join-seed-nodes` to a duration and the node gives up and runs `CoordinatedShutdown`, which terminates the `ActorSystem`. With Akka.Hosting, the host stops too, so your process supervisor or orchestrator can restart it with fresh seed nodes.

## Minimum Cluster Sizes

A joining node starts in the `Joining` state, and the cluster leader moves it to `Up`. Sharded entities, singletons and anything waiting on `Cluster.RegisterOnMemberUp` only start once their node is `Up`. If your application can't do useful work with one node, tell the leader to wait:

```hocon
akka.cluster {
  # nobody moves to Up until 3 members have joined...
  min-nr-of-members = 3

  # ...and at least 2 of them have the "crawler" role
  role.crawler.min-nr-of-members = 2
}
```

The per-role setting applies only to members with that role, which helps when your web nodes are useless until enough backend nodes exist.

Don't set either minimum higher than the number of nodes you deploy. If you ask for 3 and run 2, no node ever reaches `Up`, nothing fails loudly, and every request to a sharded entity or singleton times out.

## Cluster Info Logging

Akka.Cluster logs every membership change at Info level. Turn that off with:

```hocon
akka.cluster.log-info = off
```

For troubleshooting, turn on verbose logging, which adds much more detail at Info level. Turn it off again afterwards:

```hocon
akka.cluster.log-info-verbose = on
```

## Removed Member Tombstones

When the cluster removes a member, every node has to forget it. Gossip is eventually consistent, though, so a node that was partitioned or simply behind can still hold an older gossip that lists the removed member. Without anything to stop it, merging that stale gossip would put the removed member back.

A tombstone is the record that stops it. When the leader removes a member, it adds a tombstone to the gossip, keyed by the member's unique address: host, port and the UID of that `ActorSystem` incarnation, stamped with the time of removal. Every node that merges gossip honors the tombstones, so stale gossip can't bring a removed member back. Two things follow from the key:

1. A node that restarts on the same host and port gets a new UID, so its predecessor's tombstone never blocks it from joining; and
2. Each removed incarnation gets its own tombstone, so a cluster that replaces many nodes a day, through autoscaling or frequent deployments, carries one tombstone per removed node until it's pruned.

`akka.cluster.prune-gossip-tombstones-after` controls how long tombstones are kept:

```hocon
akka.cluster.prune-gossip-tombstones-after = 24h # the default
```

The leader drops tombstones older than this, and only while the cluster has converged. The value must be greater than zero, or the `ActorSystem` fails to start with a `ConfigurationException`. Raise it if a node can be cut off from the rest of the cluster for longer than 24 hours and then reconnect with its old gossip; once a tombstone is pruned, that node's stale gossip can re-add the removed member. Lower it only if you need smaller gossip messages and your partitions always heal quickly.

Tombstones are available since v1.5.72, and older nodes ignore them. During a rolling upgrade from an earlier version, members removed while older nodes are still in the cluster aren't guaranteed to keep their tombstones. Protection is complete once every node runs v1.5.72 or later.

## HOCON Reference

`WithClustering` and `WithRemoting` write HOCON under the covers. The Akka.Hosting sample at the top of this page produces roughly this configuration:

```hocon
akka {
  actor.provider = cluster
  remote.dot-netty.tcp {
    hostname = "0.0.0.0"
    public-hostname = "crawler-1.internal"
    port = 4053
  }
  cluster {
    seed-nodes = [
      "akka.tcp://CrawlerSystem@crawler-1.internal:4053",
      "akka.tcp://CrawlerSystem@crawler-2.internal:4053"
    ]
    roles = ["crawler", "logger"]
    role.crawler.min-nr-of-members = 3
    shutdown-after-unsuccessful-join-seed-nodes = 120s
    prune-gossip-tombstones-after = 72h
  }
}
```

## Further Reading

1. For the guided version of the Akka.Hosting setup these options plug into, see Bootcamp: ["Akka.Hosting, Routers, and Dependency Injection"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting/).
2. [Configuring Akka.Cluster With Akka.Hosting](xref:hosting-clustering)
3. [Akka.Cluster configuration reference](xref:akka-cluster-configuration)
4. [Akka.Cluster Overview](xref:cluster-overview)
5. [Using the Cluster `ActorSystem` Extension Object](xref:cluster-extension)
6. [Split Brain Resolver](xref:split-brain-resolver)
7. ["Self-Healing Akka.NET Clusters"](https://petabridge.com/blog/akkadotnet-cluster-split-brain-resolver/)
