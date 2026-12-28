---
uid: hosting-cluster-sharding
title: Cluster Sharding and Singletons With Akka.Hosting
---

# Cluster Sharding and Singletons With Akka.Hosting

Most applications that adopt Akka.Cluster have a lot of independent, stateful things to manage: customers, devices, orders, game sessions. Each one should exist exactly once in the cluster, you want to reach it by its id, and you don't want to decide which node owns which. Cluster Sharding does all three. For the rarer case where exactly one actor should run in the whole cluster, there's Cluster Singleton, and for a small fixed set of workers spread across nodes, there's Sharded Daemon Process.

This page shows how to start each of them with Akka.Hosting and reach them through the `ActorRegistry`. It assumes you already have a working cluster node; if you don't, start with [Clustering with Akka.Hosting](clustering.md). Everything here comes from the same package:

```shell
dotnet add package Akka.Cluster.Hosting
```

## Which Tool Do I Need?

Use Cluster Sharding when you have many entities that each have an id, from a few hundred to millions. Use Cluster Singleton when exactly one instance of an actor must run in the cluster at any time, such as a scheduler or a coordinator. Use Sharded Daemon Process when a fixed number of workers, usually fewer than a few dozen, should stay alive and spread across nodes, such as one projection worker per event tag.

## Cluster Sharding

Sharding has three moving parts:

* `ShardRegion` == one per entity type per node. It's the `IActorRef` you send messages to, and it forwards each message to wherever its entity lives;
* `Shard` == a group of entities that moves between nodes as a unit. The cluster spreads shards evenly across the nodes that host the region; and
* Entity == your actor. Sharding creates it on demand the first time a message arrives for its id, and stops it after it has been idle for a while.

A message extractor connects them: it reads the entity id from each message and maps that id to a shard. For the concepts in more depth, including rebalancing and handoff, see [Akka.Cluster.Sharding](../clustering/cluster-sharding.md).

### Define Your Messages

Every message for an entity has to carry the entity's id. The simplest way to guarantee that is a shared interface:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=sharding-messages)]

These messages cross the network whenever the entity lives on another node, so they need to be serializable. See [Serialization](../serialization/serialization.md).

### Write a Message Extractor

Most applications inherit from `HashCodeMessageExtractor`, which hashes the entity id to pick a shard. With the shared interface, the whole extractor is one method:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=sharding-extractor)]

`maxNumberOfShards` is the one decision here that's hard to undo. Aim for about 10 shards per node at the largest cluster size you expect: if you'll run up to 40 nodes hosting this region at peak, use 400 shards, even if you run 5 most of the time. Every node must agree on this number, and changing it moves entities to different shards, so it can only change with a full cluster restart. Build in the headroom up front.

`EntityId` returns `null` for messages it doesn't recognize, and the region treats them as unhandled. You don't need to handle `ShardRegion.StartEntity` yourself; Akka.Cluster.Sharding does that for you, and the [AK2001](xref:AK2001) analyzer warns if you try.

### Write the Entity Actor

An entity is an ordinary actor that gets its id through its `Props`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=sharding-entity)]

This entity keeps its balance in memory, which is lost whenever the entity stops: after it passivates, when its shard moves to another node, or when its node crashes. Entities whose state matters should be persistent actors. See [Integrating Cluster Sharding with Persistent Actors](../clustering/cluster-sharding.md#integrating-cluster-sharding-with-persistent-actors).

### Start the Shard Region

`WithShardRegion<TKey>` starts the region when the `ActorSystem` starts and registers it in the `ActorRegistry` under `TKey`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=sharding-region)]

Two things to note:

* `typeName` names this entity type across the whole cluster. Every node that hosts or proxies the region must use the same name; and
* `TKey` is the key other code uses to find the region. Use a dedicated marker type for it rather than the entity actor type:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=sharding-marker)]

The entity actor type is the wrong key because you never message an entity directly; you message the region. A marker type also lets nodes that only proxy the region register the proxy under the same key, so code that talks to customers doesn't care which kind of node it runs on.

Put it together in `Program.cs` like any other Akka.Hosting setup:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=sharding-program)]

If your entities need services from the .NET dependency injection container, use the overload whose factory receives the `IDependencyResolver`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=sharding-region-di)]

`resolver.Props<CustomerActor>(customerId)` passes the entity id to the constructor and resolves the remaining parameters from the container. Keep scoped and transient services out of entity constructors; see [Dependency Injection](dependency-injection.md) for why and what to do instead.

The `WithShardRegion` overloads that take `ExtractEntityId` and `ExtractShardId` delegates are deprecated. Use an `IMessageExtractor`.

### Send Messages to Entities

Anything resolved from dependency injection can take an `IRequiredActor<CustomerRegion>` and send through it:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=sharding-service)]

The region creates the entity if it doesn't exist yet, wherever its shard lives, so the caller never knows or cares which node handled the message.

Give every `Ask` a timeout that allows for the slow paths: a shard that's moving pauses its traffic until the move finishes, and an entity that passivated has to start again. Inside a hosted service that runs at startup, call `await GetAsync()` instead of reading `ActorRef`, because the region may not be registered yet; see [Lifecycle and Shutdown](lifecycle.md). Inside a `WithActors` callback, call `WithShardRegion` first and read the region with `registry.Get<CustomerRegion>()` after it - actor startup callbacks run in the order you register them.

### Test Code That Uses a Region

Most of your sharding code can be tested without a cluster. The extractor is a plain class:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=sharding-extractor-test)]

Code that sends to the region only depends on the `CustomerRegion` key, so a test can register a `TestProbe` under that key and play the part of the region:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=sharding-testkit)]

The test never calls `WithClustering` or `WithShardRegion`, so it runs in milliseconds with no network. [Testing with Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md) covers the TestKit in full.

### Reach a Region From Nodes That Don't Host It

In a cluster with more than one role, often only some nodes host entities. The others, such as web nodes, can still send to entities through a shard region proxy:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=sharding-proxy)]

The proxy hosts no entities. It forwards every message to the region on nodes with `roleName`. It must use the same `typeName` and an extractor with the same `maxNumberOfShards` as the real region, or messages go to the wrong shards. Because it registers under the same `CustomerRegion` key, `CustomerService` works unchanged on both kinds of node. Don't call both `WithShardRegion` and `WithShardRegionProxy` with the same key on one node: the second registration throws at startup.

### ShardOptions

`ShardOptions` applies to one region. Any property you leave `null` keeps the `akka.cluster.sharding` default.

| Property | Default | What it does |
| --- | --- | --- |
| `Role` | all nodes | Only nodes with this role host entities. Must match the `roleName` of every proxy. |
| `StateStoreMode` | `Persistence` | Where the shard coordinator keeps shard allocation state. Set it to `DData`. |
| `RememberEntities` | `false` | Restarts every known entity after a rebalance or crash, and turns off idle passivation. |
| `RememberEntitiesStore` | `DData` | Where remembered entity ids are kept when `RememberEntities` is on. `Eventsourced` is faster and needs a journal. |
| `PassivateIdleEntityAfter` | 2 minutes | Stops entities that haven't received a message in this long. |
| `ShouldPassivateIdleEntities` | `true` | Set to `false` to never passivate idle entities. |
| `HandOffStopMessage` | `PoisonPill` | Sent to each entity when its shard moves or its node shuts down. Use your own message if an entity needs to finish work first. |
| `JournalOptions`, `JournalPluginId` | default journal | The journal used by the `Persistence` state store and the `Eventsourced` remember-entities store. |
| `SnapshotOptions`, `SnapshotPluginId` | default snapshot store | The snapshot store used with them. |
| `LeaseImplementation`, `LeaseRetryInterval` | none | A lease each shard must hold before starting its entities, for a stronger single-instance guarantee during partitions. |
| `ShardRegionQueryTimeout` | 3 seconds | Timeout for queries about region and shard state. |

Set `StateStoreMode = StateStoreMode.DData` on every region. The default, `Persistence`, stores allocation state in an Akka.Persistence journal, it's being phased out, and if you haven't configured a journal it uses Akka.Persistence's in-memory journal, which loses the allocation state every time the coordinator moves to another node.

`ShardOptions.DistributedData` is obsolete since v1.5.27 and has no effect. Configure the replicator that sharding uses with `WithShardingDistributedData`, shown below.

### Remember Entities

By default an entity only exists while it's receiving messages: it starts on the first message and passivates when it goes idle. Some entities need to run all the time, such as one that holds a device connection or runs its own timers. For those, turn on remember entities:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=sharding-remember-entities)]

Every entity start and stop is now recorded, and when a shard starts on a new node it starts every remembered entity right away. With `RememberEntitiesStore.Eventsourced`, those records go to the default journal, so configure a real one - see [Persistence with Akka.Hosting](persistence.md). An entity that should stop for good has to passivate itself; otherwise it comes back after every rebalance. See [Terminating Remembered Entities](../clustering/cluster-sharding.md#terminating-remembered-entities).

If you use `RememberEntitiesStore.DData` instead, the entity ids are durable Distributed Data keys stored with LMDB. You need the `Akka.DistributedData.LightningDB` package and a fixed storage directory:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=sharding-ddata)]

### Passivation

Idle passivation is what keeps a region with millions of possible entities from holding millions of actors in memory. Entities stop after 2 minutes without a message by default. Raise the limit for entities that are expensive to start, lower it for entities that are cheap to recover:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=sharding-passivation)]

## Cluster Singleton

Some work must happen in exactly one place: a scheduler that starts a nightly batch, a coordinator that hands out work, a single writer to an external system that can't handle concurrent writers. A cluster singleton runs one instance of an actor on the oldest node in the cluster (or the oldest node with a given role) and moves it to the next oldest node when that one leaves.

Here's a singleton that starts a settlement batch every 5 minutes:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=singleton-actor)]

`WithSingleton<TKey>` starts the singleton manager on this node and, by default, a proxy that registers under `TKey`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=singleton)]

The manager runs at `/user/settlement-scheduler` on every node with the `backend` role, but only the manager on the oldest of those nodes starts the actor. The proxy runs at `/user/settlement-scheduler-proxy` and always forwards to wherever the singleton currently lives. Send messages through the registry key, which is the proxy, never to the manager. Pass `createProxyToo: false` if you don't want the proxy; nothing is registered in that case.

Nodes without the role reach the singleton through a proxy of their own:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=singleton-proxy)]

`ClusterSingleton.Get(system).Init(...)` is deprecated since v1.5.32 and will be removed in v1.6. `WithSingleton` and `WithSingletonProxy` replace it.

`ClusterSingletonOptions` configures both the manager and the proxy:

| Property | Default | What it does |
| --- | --- | --- |
| `Role` | all nodes | The singleton only runs on nodes with this role. On a proxy, it tells the proxy where to look. |
| `BufferSize` | 1000 | Messages the proxy holds while it doesn't know where the singleton is (0 to 10000). The oldest are dropped when it's full; 0 turns buffering off. |
| `TerminationMessage` | `PoisonPill` | Sent to the singleton during a handover. Use your own message if it needs to finish work first. |
| `LeaseImplementation`, `LeaseRetryInterval` | none | A lease the singleton must hold before it starts. |
| `SingletonIdentificationInterval` | 1 second | How often the proxy looks for the singleton. |
| `LogSingletonIdentificationFailure`, `SingletonIdentificationFailurePeriod` | `true`, 30 seconds | Log a warning when the proxy hasn't found the singleton within this period. |

A singleton is a single point of failure by design. When its node leaves gracefully, the handover takes a few seconds and the proxy buffers messages meanwhile. When its node crashes, nothing takes over until the split brain resolver downs the crashed node, roughly 25 seconds with the defaults, and the proxy drops messages once its buffer fills. Its in-memory state starts over on the new node, so persist anything you can't afford to lose. And without a split brain resolver, a partition gives you one singleton per side. See [Cluster Singleton](../clustering/cluster-singleton.md).

## Sharded Daemon Process

A sharded daemon process keeps a fixed number of workers alive, each with an id from 0 to N-1, and spreads them across the cluster the same way sharding spreads shards. The typical use is splitting a stream of work N ways, such as one projection worker per event tag:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=sharded-daemon-actor)]

`WithShardedDaemonProcess<TKey>` starts the workers and registers a router under `TKey`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=sharded-daemon)]

Messages sent to the registered router go to the workers round-robin. Wrap a message in `Akka.Routing.Broadcast` to send it to every worker. Nodes without the role can send through a proxy:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=sharded-daemon-proxy)]

`ClusterDaemonOptions` has four properties: `Role`, `KeepAliveInterval` (how often each node pings the workers to keep them alive; 10 seconds by default), `ShardingSettings` and `HandoffStopMessage`. Sharded Daemon Process is still marked as may-change, and it isn't designed for large numbers of workers. See [Sharded Daemon Process](../clustering/cluster-sharded-daemon-process.md).

## What Goes Wrong in Production

These are the sharding and singleton failures people hit most often:

1. `maxNumberOfShards` or the extractor logic changes in a rolling deployment. Old and new nodes disagree on which shard owns an entity, and the same entity can run in two places. Change either one only with a full cluster restart;
2. `StateStoreMode` is left at its default with no journal configured, so allocation state lives in an in-memory journal and is lost whenever the coordinator moves. Set `StateStoreMode.DData`;
3. No running node has the region's `Role`, or a proxy's `roleName` doesn't match it. The region buffers messages (up to 100,000) waiting for a home that never appears, and every `Ask` times out;
4. Entity state lives only in memory, and users see data disappear after deployments and rebalances. Use persistent entities for state that matters;
5. A hosted service reads `IRequiredActor<T>.ActorRef` in its constructor before the region is registered and gets a `MissingActorRegistryEntryException`. Use `GetAsync`; and
6. Nodes are killed without a graceful shutdown. Akka.Hosting runs `CoordinatedShutdown` when the host stops, which hands shards and singletons off to other nodes first. A process killed outright skips that, and its entities are unavailable until the split brain resolver downs it. Give the host enough shutdown time; see [How Long Shutdown Takes](lifecycle.md#how-long-shutdown-takes).

## HOCON Reference

`ShardOptions` is per region. The same settings under `akka.cluster.sharding` apply to every region as the fallback:

```hocon
akka.cluster.sharding {
  role = "backend"
  state-store-mode = ddata
  remember-entities = on
  remember-entities-store = eventsourced
  passivate-idle-entity-after = 10m
}
```

Add HOCON alongside these methods with `AddHocon`; see [Adding HOCON With AddHocon and AddHoconFile](configuration-builder.md#adding-hocon-with-addhocon-and-addhoconfile).

## Further Reading

1. For the guided version of the `ActorRegistry` and `IRequiredActor<T>` patterns this page uses, see Bootcamp: ["Akka.Hosting, Routers, and Dependency Injection"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting/), followed by ["Integration Testing with Akka.Hosting.TestKit"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting-testkit/).
2. [Clustering with Akka.Hosting](clustering.md)
3. [Dependency Injection](dependency-injection.md)
4. [Persistence with Akka.Hosting](persistence.md)
5. [Testing with Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md)
6. [Akka.Cluster.Sharding](../clustering/cluster-sharding.md)
7. [Reliable Delivery over Akka.Cluster.Sharding](../clustering/cluster-sharding-delivery.md)
8. [Cluster Singleton](../clustering/cluster-singleton.md)
9. [Sharded Daemon Process](../clustering/cluster-sharded-daemon-process.md)
10. [Split Brain Resolver](../clustering/split-brain-resolver.md)
11. ["Akka.Cluster.Sharding: Distribute and Rebalance .NET Entities"](https://petabridge.com/blog/distributing-state-with-cluster-sharding/)
12. ["Distributing State Reliably with Akka.Cluster.Sharding"](https://www.youtube.com/watch?v=2apFt9v0Vjw) (video)
13. ["Consistent Hash Distributions Explained"](https://www.youtube.com/watch?v=byL_Cs0dGO0) (video)
14. ["Self-Healing Akka.NET Clusters"](https://petabridge.com/blog/akkadotnet-cluster-split-brain-resolver/)
