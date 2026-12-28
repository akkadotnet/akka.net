---
uid: hosting-clustering
title: Configuring Akka.Cluster With Akka.Hosting
---

# Configuring Akka.Cluster With Akka.Hosting

One process can only hold so many actors, and when it dies every actor in it dies too. Akka.Cluster turns a group of processes into a single peer-to-peer membership: every node knows who else is in the cluster, notices when a node stops responding, and agrees with the others on who is up and who is gone. Cluster Sharding, Cluster Singleton, Distributed Pub-Sub and Distributed Data all build on that membership.

This page covers starting a cluster node with `WithClustering`, how nodes find each other, the split brain resolver that's on by default, and the cluster tools you turn on from the same `AkkaConfigurationBuilder`. Sharding and singletons have their own page: [Cluster Sharding and Singletons with Akka.Hosting](cluster-sharding.md).

## Do I Need Akka.Cluster?

You need Akka.Cluster when any of these are true:

1. You run more than one instance of your application and want them to share work, with any instance able to fail without losing the others;
2. You want Cluster Sharding, Cluster Singleton, Distributed Pub-Sub or Distributed Data, which all require a cluster; or
3. Actors in one process need to find actors in another by role or by entity id, without anyone hard-coding addresses.

If two processes only need to send each other messages at known addresses, Akka.Remote alone is enough - see [Remoting with Akka.Hosting](remoting.md). For what a cluster is and how gossip and leader election work, read [Akka.Cluster Overview](../clustering/cluster-overview.md).

## Install

```shell
dotnet add package Akka.Cluster.Hosting
```

Akka.Cluster.Hosting brings in Akka.Cluster, Akka.Cluster.Sharding, Akka.Cluster.Tools, Akka.DistributedData, Akka.Remote.Hosting and Akka.Hosting, so it's the only package you need for everything on this page and on the sharding page.

## Turn On Clustering

Every cluster node needs Akka.Remote, so `WithClustering` always goes with `WithRemoting`. Here's a node that joins a cluster through three seed nodes:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=cluster-basic)]

A few things worth pointing out here:

* `WithClustering` switches the `ActorSystem` to the cluster actor provider, so you never write `akka.actor.provider = cluster`;
* `Roles` tags this node. Other nodes use roles to decide where shards, singletons and replicas run. See [Member Roles](../clustering/member-roles.md);
* `SeedNodes` are plain strings in the form `akka.tcp://<ActorSystem name>@<public hostname>:<port>`. The system name must match the name you pass to `AddAkka`, and the host and port must be the address other nodes can reach, which is the `publicHostname` and port from `WithRemoting` and never `0.0.0.0`; and
* Akka.Hosting parses every seed node address when the host starts, so a malformed address fails startup instead of failing silently later.

### How Seed Nodes Work

Seed nodes are a fixed list of addresses that every node contacts when it starts. Three rules make them work:

1. Every node, including the seed nodes themselves, should use the same list in the same order;
2. When no cluster exists yet, only the first seed node in the list may form a new one. If that node isn't running, no cluster forms, and the other nodes keep trying to join until it comes up. This rule is what stops two clusters from forming at the same time; and
3. Once a cluster exists, a new node only needs to reach any one seed node to join it.

Run at least three seed nodes so that losing one doesn't stop new nodes from joining. The weakness of seed nodes is that they're static: the list only works while those specific machines are part of the cluster.

## Form the Cluster With Akka.Management Instead of Seed Nodes

Static seed nodes break in two common situations. Some environments, such as Kubernetes or a platform-as-a-service host, don't give your processes stable addresses at all. And after a network partition, the split brain resolver can down the seed nodes themselves, because they aren't necessarily the oldest members after a few rolling deployments. When they restart they can't reach the old cluster through each other, and the first seed node forms a second cluster.

Akka.Management fixes both. Its Cluster Bootstrap component queries an Akka.Discovery plugin (Kubernetes API, Azure Table Storage, AWS, or a static list) for the nodes that actually exist right now, checks each one over HTTP, and then either joins the cluster they already belong to or forms a new one once enough contact points agree. We recommend it for every production cluster that runs in containers or in the cloud.

Two settings decide whether it works:

1. Leave `ClusterOptions.SeedNodes` empty. If seed nodes are set, Akka.Cluster uses them and Cluster Bootstrap never gets a chance to run; and
2. Set `requiredContactPoints` on `WithClusterBootstrap` to at least 2, and preferably the size of your smallest healthy cluster. With a value of 1, every node that starts alone can form its own cluster.

Akka.Management and the discovery plugins ship from their own repository with their own Akka.Hosting extension methods (`WithAkkaManagement`, `WithClusterBootstrap`, `WithKubernetesDiscovery` and others). [Automatic Cluster Formation with Akka.Management](../discovery/akka-management.md) has a complete configuration, and [Akka.Discovery Overview](../discovery/index.md) lists the plugins.

## Hold Startup Until the Cluster Is Big Enough

A node that joins a cluster starts in the `Joining` state, and the cluster leader moves it to `Up`. Sharded entities, singletons and anything waiting on `Cluster.RegisterOnMemberUp` don't start until their node is `Up`. If you'd rather not run with one node when you expect three, tell the leader to wait:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=cluster-startup-gates)]

`MinimumNumberOfMembers` holds every member in `Joining` until that many nodes have joined. `MinimumNumberOfMembersPerRole` does the same per role, which helps when your web nodes are useless until at least two backend nodes exist. Both default to 1.

`ClusterReadyCheck = true` registers a readiness health check named `akka.cluster.join`, tagged `akka`, `ready` and `akka.cluster`. It reports `Unhealthy` until this node has joined, so a load balancer or Kubernetes readiness probe won't send traffic to a node that can't reach its cluster yet. You still have to map the health check endpoint - see [Cluster Readiness](health-checks.md#cluster-readiness).

Don't set either minimum higher than the number of nodes you actually deploy. If you ask for three and run two, no node ever reaches `Up`, nothing fails loudly, and every request to a sharded entity times out.

## Split Brain Resolver

### Why Is It On by Default?

A network partition splits a working cluster into groups of nodes that can talk among themselves but not to each other. Each group sees the other as unreachable, and without intervention each one keeps running as if it were the whole cluster. That's a split brain, and it costs you exactly the guarantees you adopted the cluster for:

1. Each side elects its own leader;
2. Each side starts its own copy of every cluster singleton;
3. Each side allocates its own copy of every shard and entity; and
4. Persistent actors on both sides write conflicting events to the same journal.

A split brain resolver (SBR) settles the partition by downing the nodes on the losing side. It runs on every side at once and uses rules that reach the same answer without any communication across the partition, because that communication is the thing that broke. Akka.Cluster enables the keep-majority strategy by default, so a node started with `WithClustering` already has one. You don't need to set `ClusterOptions.SplitBrainResolver` to get it.

With the defaults, a node that stops answering heartbeats is marked unreachable after about 3-5 seconds (heartbeats go out every second, with a 3 second acceptable pause). The SBR then waits for 20 seconds (`stable-after`) with no further membership or reachability changes before it acts, so in total it takes roughly 25 seconds for the cluster to start downing nodes. If the network keeps changing and the timer keeps resetting, `down-all-when-unstable` downs every node once the instability has lasted `stable-after` plus three quarters of it - 35 seconds by default. That setting favors consistency over availability: when there's no clear winner, everyone restarts.

### Picking a Strategy

Set `ClusterOptions.SplitBrainResolver` to one of these option classes:

| Option class | Strategy | Which side survives | Use it when |
| --- | --- | --- | --- |
| `KeepMajorityOption` | `keep-majority` (default) | The side with more than half of the nodes. On an even split, the side with the lowest address. | Most clusters, especially ones that scale up and down. |
| `StaticQuorumOption` | `static-quorum` | Any side with at least `QuorumSize` nodes. | The cluster size is fixed. Never run more than `QuorumSize * 2 - 1` nodes, or both sides can survive. |
| `KeepOldestOption` | `keep-oldest` | The side with the oldest node. `DownIfAlone` (default `true`) downs the oldest node instead if it's cut off from everyone. | Cluster singletons are central to your application, since they run on the oldest node. |
| `LeaseMajorityOption` | `lease-majority` | The side that acquires a distributed lease. The minority side waits 2 seconds before trying. | You run on Kubernetes or Azure and want an external referee. Works well for larger clusters. |

Every option has a `Role` property. When you set it, only members with that role count toward the decision, which is what you want when one role does the stateful work:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=cluster-sbr)]

Every node in the cluster must use the same SBR settings. The leader on each side of a partition makes the downing decision for its side, and leaders with different strategies reach different answers. The `down-all` strategy has no option class; set it with HOCON if you need it.

### Lease Majority

A lease is a distributed lock held in some external store. With `lease-majority`, the side that acquires the lease survives and the other side downs itself. The lease implementations ship as separate packages: `Akka.Coordination.KubernetesApi` (a Kubernetes custom resource) and `Akka.Coordination.Azure` (Azure Blob Storage). Each provides an option class that derives from `LeaseOptionBase` and its own `AkkaConfigurationBuilder` method that registers it:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=cluster-sbr-lease)]

Pass the same options object to `LeaseImplementation` and to the lease package's registration method (`WithKubernetesLease` or `WithAzureLease`). `LeaseName` defaults to `<ActorSystem name>-akka-sbr`. If `LeaseImplementation` is null, `WithClustering` throws and the host fails to start. The trade-off: if the lease store is unreachable when a decision is needed, nobody can acquire the lease and every node goes down. See [Distributed Locks with Akka.Coordination](../utilities/lease.md).

### What Happens to a Downed Node?

A downed node leaves the cluster, runs `CoordinatedShutdown`, and terminates its `ActorSystem`. Akka.Hosting then stops the .NET host and sets the process exit code to 3 (-1 before v1.5.77), so the process exits on its own instead of running on with no actors. See [When the ActorSystem Terminates First](lifecycle.md#when-the-actorsystem-terminates-first).

That only helps if something restarts the process. Run every cluster node under a process supervisor (Kubernetes, a Windows service with recovery actions, systemd, or a container restart policy). With Akka.Management, a restarted node can't join until its side of the partition has healed.

For the full list of SBR settings, including `stable-after`, `down-all-when-unstable` and `down-self-when-quarantined-by-member`, see [Split Brain Resolver](../clustering/split-brain-resolver.md).

## Distributed Publish-Subscribe

Sometimes an actor needs to tell every interested actor on every node that something happened, without knowing who they are or where they run. The `EventStream` only reaches actors in the same process. Distributed Pub-Sub does the same job across the cluster through a mediator actor on each node:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=distributed-pubsub)]

`WithDistributedPubSub` starts the mediator when the `ActorSystem` starts and registers it in the `ActorRegistry` under the `DistributedPubSub` type, so any `WithActors` call after it can fetch it with `registry.Get<DistributedPubSub>()`, and any service can take an `IRequiredActor<DistributedPubSub>`. The `role` argument limits the mediator to nodes with that role; pass an empty string to run it everywhere.

Subscribers and publishers talk to the mediator with plain messages:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=distributed-pubsub-actor)]

Two things to note. Delivery is at-most-once: a message published before a new subscription has reached the publisher's node through gossip isn't delivered to that subscriber, and nothing is redelivered after a failure. And on a node outside the mediator's role, the mediator is dead letters, so everything you publish or subscribe there disappears. [Distributed Publish Subscribe in Cluster](../clustering/distributed-publish-subscribe.md) covers `Send`, topic groups and buffering.

## Distributed Data

Distributed Data keeps small pieces of state, such as counters, sets, flags and maps, replicated on every node. Reads and writes happen against the local replica without a network round trip, and conflict-free replicated data types (CRDTs) merge concurrent updates so every node converges on the same value. Use it for data that every node needs to read quickly and can tolerate being eventually consistent:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=distributed-data)]

`WithDistributedData` applies your `DDataOptions` and starts the replicator when the `ActorSystem` starts, rather than on first use. The replicator is an actor, and you update data by sending it messages:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=distributed-data-actor)]

`DDataOptions` controls the replicator:

| Property | Default | What it does |
| --- | --- | --- |
| `Name` | `ddataReplicator` | Actor name of the replicator. |
| `Role` | all nodes | Replicas only run on members with this role. |
| `RecreateOnFailure` | `false` | Restarts a failed replicator under a backoff supervisor. |
| `PreferOldest` | `false` | Sends updates and reads to the oldest nodes first, which pairs well with cluster singletons. |
| `VerboseDebugLogging` | `false` | Logs gossip details at Debug level. Expensive; don't leave it on in production. |
| `Durable.Keys` | none | Keys that survive a full cluster restart. A trailing `*` matches a prefix. |
| `Durable.Lmdb` | see below | Where durable keys are stored. |

Durable keys need the `Akka.DistributedData.LightningDB` package. Set `Durable.Lmdb.Directory` to a fixed path in production: the default directory name includes the node's remote port, so a node that uses port 0 gets a new directory, and loses its stored data, on every restart. [Distributed Data](../clustering/distributed-data.md) covers the data types, read and write consistency levels, and subscriptions.

## Reaching the Cluster From Outside With ClusterClient

A process that isn't a cluster member, such as a command-line tool or a service owned by another team, can still send messages to actors in the cluster through `ClusterClient`. The cluster runs a receptionist, and the client connects to any receptionist it can reach:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=cluster-client)]

On the cluster side, `WithClusterClientReceptionist` configures the receptionist (its `role` argument limits it to one role), and `RegisterService` makes an actor reachable by its path. On the client side, the process needs `WithRemoting` but not `WithClustering`, and `WithClusterClient<TKey>` creates the client and registers it under `TKey`. If you'd rather find receptionists through Akka.Discovery than list them, use `WithClusterClientDiscovery<TKey>`.

Don't use `ClusterClient` between members of the same cluster; Distributed Pub-Sub and Cluster Sharding do that job better. [Cluster Client](../clustering/cluster-client.md) covers events, failure handling and the discovery setup.

## What Goes Wrong in Production

These are the cluster failures people hit most often:

1. The seed node address doesn't match the node. The `ActorSystem` name in the address differs from the name passed to `AddAkka`, or the host is the bind address (`0.0.0.0`) instead of the public hostname. The node logs association failures and never joins;
2. The first seed node is down on a cold start. No cluster forms and every node waits. Start the first seed node first, or switch to Akka.Management;
3. Nodes run different split brain resolver settings, often because one service was deployed with a different configuration. Partitions then resolve unpredictably;
4. Downed nodes never come back because nothing restarts the process. The cluster shrinks after every partition until it can't serve traffic;
5. `MinimumNumberOfMembers` is higher than the number of deployed nodes. No node reaches `Up`, and sharded entities and singletons never start; and
6. After a partition the split brain resolver downs the seed nodes, they restart, and they form a second cluster next to the first. Akka.Management prevents this.

## ClusterOptions Reference

Any property you leave `null` keeps the Akka.Cluster default.

| Property | Default | What it does |
| --- | --- | --- |
| `Roles` | none | The roles this node advertises (`akka.cluster.roles`). |
| `SeedNodes` | none | Seed node addresses (`akka.cluster.seed-nodes`). Leave empty when using Akka.Management. |
| `MinimumNumberOfMembers` | 1 | Members needed before anyone moves to `Up` (`akka.cluster.min-nr-of-members`). |
| `MinimumNumberOfMembersPerRole` | 1 per role | The same, per role (`akka.cluster.role.<role>.min-nr-of-members`). |
| `SplitBrainResolver` | keep-majority | The SBR strategy and its settings. |
| `FailureDetector` | 1s heartbeat, 3s acceptable pause | A `PhiAccrualFailureDetectorOptions` that tunes how quickly unreachable nodes are detected. |
| `AppVersion` | entry assembly version | The version rolling updates use to tell old nodes from new ones (`akka.cluster.app-version`). |
| `LogInfo` | `true` | Logs membership changes at Info level. |
| `LogInfoVerbose` | `false` | Logs much more detail at Info level. Turn it on while troubleshooting, then off again. |
| `ClusterReadyCheck` | `false` | Registers the `akka.cluster.join` readiness health check. |

## HOCON Reference

`WithClustering` writes HOCON under the covers. The samples on this page produce roughly this configuration:

```hocon
akka {
  actor.provider = cluster
  cluster {
    roles = ["backend"]
    seed-nodes = ["akka.tcp://OrderSystem@orders-1.internal:4053"]
    min-nr-of-members = 3
    role.backend.min-nr-of-members = 2
    split-brain-resolver {
      active-strategy = keep-majority
      keep-majority.role = "backend"
    }
  }
}
```

Settings that `ClusterOptions` doesn't expose, such as `akka.cluster.split-brain-resolver.stable-after` or `akka.cluster.split-brain-resolver.down-all-when-unstable`, can be added with `AddHocon` next to `WithClustering`. [Choosing a HoconAddMode](configuration-builder.md#choosing-a-hoconaddmode) explains `AddHocon` and how `HoconAddMode` decides which value wins.

## Further Reading

1. For the guided version of the Akka.Hosting setup these extension methods build on, see Bootcamp: ["Akka.Hosting, Routers, and Dependency Injection"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting/).
2. [Cluster Sharding and Singletons with Akka.Hosting](cluster-sharding.md)
3. [Remoting with Akka.Hosting](remoting.md)
4. [Lifecycle and Shutdown](lifecycle.md)
5. [Health Checks](health-checks.md)
6. [Akka.Cluster Overview](../clustering/cluster-overview.md)
7. [Split Brain Resolver](../clustering/split-brain-resolver.md)
8. [Automatic Cluster Formation with Akka.Management](../discovery/akka-management.md)
9. [Member Roles](../clustering/member-roles.md)
10. [Distributed Publish Subscribe in Cluster](../clustering/distributed-publish-subscribe.md)
11. [Distributed Data](../clustering/distributed-data.md)
12. [Cluster Client](../clustering/cluster-client.md)
13. ["Self-Healing Akka.NET Clusters"](https://petabridge.com/blog/akkadotnet-cluster-split-brain-resolver/)
14. ["Form Akka.NET Clusters Dynamically with Akka.Management and Akka.Discovery"](https://petabridge.com/blog/akka-management/)
15. ["Akka.NET + Kubernetes: Everything You Need to Know"](https://petabridge.com/blog/akkadotnet-guide-to-kubernetes/)
16. ["Run Local Akka.NET Clusters with Aspire"](https://petabridge.com/blog/akkadotnet-aspire/)
