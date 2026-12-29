---
uid: cluster-sharding
title: Akka.Cluster.Sharding - Reliable, Automatic State Distribution with Akka.Cluster
---
# Akka.Cluster.Sharding

Cluster sharding is useful in cases when you want to contact with [cluster](xref:cluster-overview) actors using their logical id's, but don't want to care about their physical location inside the cluster or manage their creation. Moreover it's able to re-balance them, as nodes join/leave the cluster.

<!-- markdownlint-disable MD033 -->
<iframe width="560" height="315" src="https://www.youtube.com/embed/2apFt9v0Vjw?si=1CEHMstm6GSXizSu" title="YouTube video player" frameborder="0" allow="accelerometer; autoplay; clipboard-write; encrypted-media; gyroscope; picture-in-picture; web-share" referrerpolicy="strict-origin-when-cross-origin" allowfullscreen></iframe>
 <!-- markdownlint-enable MD033 -->

> [!IMPORTANT]
> Interested in upgrading an Akka.NET v1.4 Cluster.Sharding application to v1.5? [Please read our Akka.Cluster.Sharding v1.5 migration guide](xref:akkadotnet-v15-upgrade-advisories#akkaclustersharding-state-storage).

Cluster sharding can operate in 2 modes, configured via `akka.cluster.sharding.state-store-mode` [HOCON](xref:hocon) configuration:

1. `persistence` (the default) depends on Akka.Persistence. Shard placement is held by a [cluster singleton](xref:cluster-singleton) called the *coordinator*, which stores its state in an Akka.Persistence journal that every participating node can reach. This mode is deprecated: use `state-store-mode = ddata` for all new and existing applications.
2. `ddata` depends on [Akka.DistributedData](xref:distributed-data) module. It uses Conflict-free Replicated Data Types (CRDT) to ensure eventually consistent shard placement and global availability via node-to-node replication and automatic conflict resolution. In this mode event journals don't have to be configured.

Cluster sharding may be active only on nodes in `Up` status - so the ones fully recognized and acknowledged by every other node in a cluster.

## Quick Start

Actors managed by cluster sharding are called *entities*. Sharding spreads them across the nodes of the cluster, keeps one instance of each entity at a time, and routes messages to it through a `ShardRegion`, so you never need to know which node an entity lives on.

With Akka.Hosting, which is the recommended setup, `WithShardRegion<TKey>` starts the region when the `ActorSystem` starts and registers it in the `ActorRegistry`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ClusteringSamples.cs?name=sharding-region)]

[Cluster Sharding and Singletons With Akka.Hosting](xref:hosting-cluster-sharding) walks through the messages, the extractor and the entity behind that sample.

Without Akka.Hosting, call `ClusterSharding.StartAsync` yourself. You need a message extractor, which tells sharding which entity a message is for and which shard that entity lives in:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Clustering/ShardingSupervisionSamples.cs?name=sharding-hashcode-extractor)]

Then start the region and send messages through it:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Clustering/ShardingSupervisionSamples.cs?name=sharding-start-region)]

`StartAsync` returns the `IActorRef` of the `ShardRegion` for this entity type. Every node that hosts this entity type must start the region with the same `typeName` and an extractor that gives the same answers. Wait for the node to join the cluster before you start regions, or the start-up asks can time out.

> [!NOTE]
> Sharded entity actors live under the `/system` part of the actor hierarchy, not under `/user`. When an `ActorSystem` terminates, `/user` actors stop first, which gives sharding time to hand this node's entities over to the remaining nodes before its own actors stop.

The `entityPropsFactory` receives the entity id, so the entity can use it, for example as its `PersistenceId`.

To message entities from a node that shouldn't host any, start a `ShardRegionProxy` instead:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Clustering/ShardingSupervisionSamples.cs?name=sharding-start-proxy)]

## Shards

Entities are located and managed automatically. They can also be recreated on the other nodes, as new nodes join the cluster or old ones are leaving it. This process is called re-balancing and for performance reasons it never works over a single entity. Instead all entities are organized and managed in so called shards.

As you may have seen in the examples above shard resolution algorithm is one of the choices you have to make. Good uniform distribution is not an easy task - too small number shards may result in not even distribution of entities across all nodes, while too many of them may increase message routing latency and re-balancing overhead. As a rule of thumb, you may decide to have a number of shards ten times greater than expected maximum number of cluster nodes.

By default re-balancing process always happens from nodes with the highest number of shards, to the ones with the smallest one. This can be configured into by specifying custom implementation of the `IShardAllocationStrategy` interface in `ClusterSharding.Start` parameters.

## Shard Re-Balancing

In the shard re-balance process, the coordinator first notifies all `ShardRegion` actors that a handoff for a shard has started.
That means they will start buffering incoming messages for that shard, in the same way as if the shard location is unknown.
During the re-balance process, the coordinator will not answer any requests for the location of shards that are being rebalanced, i.e. local buffering will continue until the handoff is completed.
The `ShardRegion` responsible for the rebalanced shard will stop all entities in that shard by sending the specified `handoffStopMessage` (default `PoisonPill`) to them.
When all entities have been terminated the `ShardRegion` owning the entities will acknowledge the handoff as completed to the coordinator.
Thereafter the coordinator will reply to requests for the location of the shard, thereby allocating a new home for the shard, and then buffered messages in the `ShardRegion` actors are delivered to the new location; this means that the state of the entities are not transferred or migrated.
If the state of the entities are of importance it should be persistent (durable) with Persistence, so that it can be recovered at the new location.

The logic that decides which shards to re-balance is defined in a pluggable shard allocation strategy. The default implementation `LeastShardAllocationStrategy` allocates new shards to the `ShardRegion` (node) with least number of previously allocated shards.

## Intercepting Actor Shutdown During Shard Re-Balancing Handoff Using Custom Stop Message

The default `PoisonPill` handoff message is perfectly fine for most shard implementation where shard entity actor does not need to do additional processing before being stopped.
The default `PoisonPill` message, however, are handled automatically by the `ActorCell`, making it hard for the shard entity actor to intercept handoff stop events. For an actor to intercept such events, we will need to provide a custom type for cluster sharding to use.

To illustrate this, let us assume that we have an actor that needs to perform an asynchronous operation before it can safely shut itself down. We will use a custom handoff message called `Stop` that are declared as such:

[!code-csharp[Stop Message](../../../src/contrib/cluster/Akka.Cluster.Sharding.Tests.MultiNode/ClusterShardingGracefulShutdownOldestSpec.cs?name=StopMessage)]

We then tell the sharding system that we would like to use a custom handoff stop message by passing an instance of it into the cluster sharding `Start()` method:

[!code-csharp[Cluster Start](../../../src/contrib/cluster/Akka.Cluster.Sharding.Tests.MultiNode/ClusterShardingGracefulShutdownOldestSpec.cs?name=ClusterStart)]

We can then intercept this custom message type inside the entity actor message handler and perform our operation before the actor stops:

[!code-csharp[Delayed Stop](../../../src/contrib/cluster/Akka.Cluster.Sharding.Tests.MultiNode/ClusterShardingGracefulShutdownOldestSpec.cs?name=DelayedStop)]

## Reliable Delivery of Messages to Sharded Entity Actors

If you are interested in ensuring that all messages are guaranteed to be delivered to your entity actors even across restarts, re-balancing operations, or crashes then please see "[Reliable Delivery over Akka.Cluster.Sharding](xref:cluster-sharding-delivery)."

## Passivation

To reduce memory consumption, you may decide to stop entities after some period of inactivity using `Context.SetReceiveTimeout(timeout)`. To make cluster sharding aware of stopping entities, don't use `Context.Stop(Self)` on the entities, as this may result in losing messages. Instead send a [`Passivate`](xref:Akka.Cluster.Sharding.Passivate) message to current entity `Context.Parent` (which is shard itself in this case). This will inform shard to stop forwarding messages to target entity, and buffer them instead until it's terminated. Once that happens, if there are still some messages buffered, entity will be reincarnated and messages flushed to it automatically.

Without a cluster, [Modeling Actor Hierarchies and Child-per-Entity](xref:modeling-hierarchies#passivating-idle-children) shows the same handoff built with plain child actors.

### Automatic Passivation

The entities can be configured to be automatically passivated if they haven't received a message for a while using the `akka.cluster.sharding.passivate-idle-entity-after` setting, or by explicitly setting `ClusterShardingSettings.PassivateIdleEntityAfter` to a suitable time to keep the actor alive. Note that only messages sent through sharding are counted, so direct messages to the `ActorRef` of the actor or messages that it sends to itself are not counted as activity. Passivation can be disabled by setting `akka.cluster.sharding.passivate-idle-entity-after = off`. It is always disabled if [Remembering Entities](#remembering-entities) is enabled.

## Remembering Entities

By default, when a shard moves to another node, its entities aren't started there right away. Each one is recreated when the next message for it arrives. Set `akka.cluster.sharding.remember-entities = on` (`RememberEntities = true` in Akka.Hosting's `ShardOptions`) and the shard records every entity it starts and stops, then restarts all of them wherever the shard lands next. The cost is a write to the remember entities store for every entity start and stop.

To restart a remembered entity, the shard sends it a `ShardRegion.StartEntity` message that carries only the entity id. Sharding handles `StartEntity` for you, and analyzer rule [AK2001](xref:AK2001) warns if your extractor tries to. Your extractor does have to compute the shard id from the entity id alone. `HashCodeMessageExtractor`, used in the [Quick Start](#quick-start), does exactly that: the shard id is a hash of the entity id modulo `maxNumberOfShards`. That's also why `maxNumberOfShards` must never change during the lifetime of a cluster: changing it moves existing entity ids to different shards.

### Remember Entities Store

`remember-entities-store` decides where the shards record their remembered entities:

```hocon
akka.cluster.sharding{
  state-store-mode = ddata
  remember-entities-store = eventsourced or ddata
}
```

You don't need to configure this setting if you don't have `remember-entities=on`.

#### Remember Entities Event Sourced Mode

You can enable event sourced with:

```hocon
akka.cluster.sharding.remember-entities-store = eventsourced
```

This mode uses [persistence](../persistence/event-sourcing.md) to store the active shards and active entities for each shard.

By default, cluster sharding will use the journal and snapshot store plugin defined in `akka.persistence.journal.plugin` and
`akka.persistence.snapshot-store.plugin` respectively; to change this behavior, you can use these configuration:

```hocon
akka.cluster.sharding.journal-plugin-id = <plugin>
akka.cluster.sharding.snapshot-plugin-id = <plugin>
```

> [!IMPORTANT]
> It's considered a good practice to have Akka.Cluster.Sharding store its state in a separate journal and snapshot store - that way, in the event that you need to purge all sharding data, this can be easily isolated in its own table.

You can have Akka.Cluster.Sharding use its own separate journal and snapshot store via the following HOCON, for instance:

```hocon
akka.persistence {
    # default plugins
    journal {
        plugin = "akka.persistence.journal.mongodb"
        mongodb {
            # qualified type name of the MongoDb persistence journal actor
            class = "Akka.Persistence.MongoDb.Journal.MongoDbJournal, Akka.Persistence.MongoDb"

            # connection string used for database access
            connection-string = ""
            collection = "EventJournal"
            metadata-collection = "Metadata"
        }

        sharding {
            # qualified type name of the MongoDb persistence journal actor
            class = "Akka.Persistence.MongoDb.Journal.MongoDbJournal, Akka.Persistence.MongoDb"

            # connection string used for database access
            connection-string = ""

            # separate collections / tables for Akka.Cluster.Sharding
            collection = "EventJournalSharding"
            metadata-collection = "MetadataSharding"
        }
    }

    snapshot-store {
        plugin = "akka.persistence.snapshot-store.mongodb"
        mongodb {
            class = "Akka.Persistence.MongoDb.Snapshot.MongoDbSnapshotStore, Akka.Persistence.MongoDb"

            # connection string used for database access
            connection-string = ""

            collection = "SnapshotStore"
        }

        sharding {
            class = "Akka.Persistence.MongoDb.Snapshot.MongoDbSnapshotStore, Akka.Persistence.MongoDb"

            # connection string used for database access
            connection-string = ""

            collection = "SnapshotStoreSharding"
        }
    }
}

akka.cluster.sharding.journal-plugin-id = akka.persistence.journal.sharding
akka.cluster.sharding.snapshot-plugin-id = akka.persistence.snapshot-store.sharding
```

#### Remember Entities Distributed Data Mode

Use `remember-entities-store = eventsourced` when you can: it's faster and scales better than `ddata`. Use `ddata` when you can't use Akka.Persistence.

You can enable DData mode by setting these configuration:

```hocon
akka.cluster.sharding.remember-entities-store = ddata
```

To support restarting entities after a full cluster restart (non-rolling) the remember entities store is persisted to disk by distributed data. This can be disabled if not needed:

```hocon
akka.cluster.sharding.distributed-data.durable.keys = []
```

Possible reasons for disabling remember entity storage are:

* No requirement for remembering entities after a full cluster shutdown
* Running in an environment without access to disk between restarts e.g. Kubernetes without persistent volumes

For supporting remembered entities in an environment without disk storage but with access to a database, use persistence mode instead.

### Terminating Remembered Entities

With `akka.cluster.sharding.remember-entities = on`, stopping an entity through the normal Akka.NET channels (`Context.Stop(Self)`, `PoisonPill.Instance` and the like) doesn't stop it for good. The shard treats an entity that stops without sending `Passivate` first as a crash and starts it again after `akka.cluster.sharding.entity-restart-backoff` (10 seconds by default), or sooner if a message for it arrives. The only exceptions are stops decided by the shard's supervisor strategy - see [Supervising Entity Actors](#supervising-entity-actors).

To terminate a remembered entity, the sharded entity actor needs to send a [`Passivate` command](xref:Akka.Cluster.Sharding.Passivate) *to its parent actor* to signal to the sharding system that we no longer need to remember this particular entity.

```csharp
protected override bool ReceiveCommand(object message)
{
    switch (message)
    {
        case Increment _:
            Persist(new CounterChanged(1), UpdateState);
            return true;
        case Decrement _:
            Persist(new CounterChanged(-1), UpdateState);
            return true;
        case Get _:
            Sender.Tell(_count);
            return true;
        case ReceiveTimeout _:
            // send Passivate to parent (shard actor) to stop remembering this entity.
            // shard actor will send us back a `Stop.Instance` message
            // as our "shutdown" signal - at which point we can terminate normally.
            Context.Parent.Tell(new Passivate(Stop.Instance));
            return true;
        case Stop _:
            Context.Stop(Self);
            return true;
    }
    return false;
}
```

It is common to simply use `Context.Parent.Tell(new Passivate(PoisonPill.Instance));` to passivate and shutdown remembered-entity actors.

To recreate a remembered entity actor after it has been passivated all you have to do is message the `ShardRegion` actor with a message containing the entity's `EntityId` again just like how you instantiated the actor the first time.

## Supervising Entity Actors

Available since v1.5.45.

The `Shard` actor is the parent of every entity in it, so it supervises them like any other parent supervises its children. Most of the time the default is what you want: an entity that throws restarts with fresh state and carries on. It goes wrong when restarting can't help, such as an entity whose stored state is corrupt or one that fails on every message. That entity restarts forever, and if it's a remembered entity, stopping it doesn't help either, because the shard brings it back.

### What Does the Shard Do by Default?

`ClusterShardingSettings.SupervisorStrategy` is `null` by default, which means the shard uses a built-in `ShardSupervisionStrategy` with Akka.NET's default decider:

1. `ActorInitializationException` (thrown from the constructor or `PreStart`), `ActorKilledException` and `DeathPactException` stop the entity; and
2. Every other exception restarts it, with no limit on the number of restarts.

A stopped entity is removed from its shard, and the next message for its id starts a new instance. Remembered entities follow the rules in [How Remembered Entities Handle Stop Decisions](#how-remembered-entities-handle-stop-decisions).

### Setting a Supervisor Strategy

Pass your own strategy to `ClusterShardingSettings.WithSupervisorStrategy`. This one stops entities whose state is corrupt, restarts them for everything else, and stops any entity that fails 4 times within a minute:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Clustering/ShardingSupervisionSamples.cs?name=sharding-supervisor-strategy)]

The decider falls back to `SupervisorStrategy.DefaultDecider`, so constructor and `PreStart` failures still stop the entity instead of restarting it in a loop. `maxNrOfRetries: 3` allows 3 restarts inside the `withinTimeRange` window, so the 4th failure in a minute stops the entity.

Always build your strategy on `ShardSupervisionStrategy`, by constructing it or by inheriting from it. Unlike a plain `OneForOneStrategy`, it tells the shard when it stops an entity, and that's what lets a remembered entity be forgotten. A plain `OneForOneStrategy` still stops the entity, but the shard can't tell that apart from an entity stopping on its own, so it restarts a remembered entity after `entity-restart-backoff` and the crash loop continues. For the same reason, don't call `WithMaxNrOfRetries` on a `ShardSupervisionStrategy`: it returns a plain `OneForOneStrategy`. Pass the limits to the constructor instead.

### Setting a Supervisor Strategy With Akka.Hosting

`WithShardRegion` uses the default strategy, which is what most entities need. In the rare case you need your own, start the region from a `WithActors` delegate and register it yourself:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Clustering/ShardingSupervisionSamples.cs?name=sharding-supervisor-hosting)]

The region is registered under `OrderRegion`, so the rest of your code finds it with `IRequiredActor<OrderRegion>` exactly as it would a region started with `WithShardRegion`. `ShardOptions` doesn't apply to a region you start yourself: set options such as remember entities and the state store mode on `ClusterShardingSettings`, as the sample does, or in HOCON under `akka.cluster.sharding`, which `ClusterShardingSettings.Create(system)` reads.

### How Remembered Entities Handle Stop Decisions

Remembered entities honor the shard's supervisor strategy. When the strategy stops a remembered entity, either because the decider returned `Directive.Stop` or because the entity went over its restart limit, the shard:

1. Stops the entity and logs an error: `Remembered entity <id> was stopped: <reason>`, where the reason is the restart limit or the `Directive.Stop` decision;
2. Removes the entity from the remember entities store, the same as if it had passivated;
3. Buffers any messages for the entity that arrive while it's stopping. If there are any once the removal is written, the shard starts a new instance and delivers them, so a burst of transient failures doesn't drop traffic; and
4. Otherwise leaves the entity stopped. It isn't restarted after a rebalance or a full cluster restart, only when a new message for its id arrives.

Compare that with a remembered entity that stops itself without sending `Passivate`, which the shard restarts after `entity-restart-backoff` (see [Terminating Remembered Entities](#terminating-remembered-entities)).

The default strategy restarts without limit, so a remembered entity that throws on every message never reaches step 1. In production that shows up as the same entity id logging the same exception over and over. Set a restart limit with `ShardSupervisionStrategy` if your remembered entities can get into a state that a restart won't fix.

## Retrieving Sharding State

You can inspect current sharding stats by using following messages:

* On `GetShardRegionState` shard region will reply with `ShardRegionState` containing data about shards living in the current actor system and what entities are alive on each one of them.
* On `GetClusterShardingStats` shard region will reply with `ClusterShardingStats` having information about shards living in the whole cluster and how many entities alive in each one of them.

### Querying for the Location of Specific Entities

It's possible to query a `ShardRegion` or a `ShardRegionProxy` using a `GetEntityLocation` query:

[!code-csharp[ShardRegionQueriesSpecs.cs](../../../src/contrib/cluster/Akka.Cluster.Sharding.Tests/ShardRegionQueriesSpecs.cs?name=GetEntityLocationQuery)]

A `GetEntityLocation` query will always return an `EntityLocation` response - even if the query could not be executed.

## Integrating Cluster Sharding with Persistent Actors

One of the most common scenarios, where cluster sharding is used, is to combine them with event-sourced persistent actors from [Akka.Persistence](xref:persistence-architecture) module.

Entity actors are instantiated automatically by Akka.Cluster.Sharding - but in order for persistent actors to recover and persist their state correctly they must be given a globally unique `PersistentId`. This can be most easily accomplished using the `entityPropsFactory` overload on the `Sharding.Start` call used to create a new `ShardRegion`:

```csharp
// register actor type as a sharded entity
var region = ClusterSharding.Get(system).Start(
    typeName: "aggregate",
    entityPropsFactory: s => Props.Create(() => new Aggregate(s)),
    settings: ClusterShardingSettings.Create(system),
    messageExtractor: new MessageExtractor());

```

Given these values we can build consistent, unique `PersistenceId`s on the fly using the `entityId` (the expectation is that `entityId` are globally unique) as in the following example:

```csharp
public class Aggregate : PersistentActor
{
    public override string PersistenceId { get; }

    // Passed in via entityPropsFactory via the ShardRegion
    public Aggregate(string persistentId)
    {
        PersistenceId = persistentId;
    }

    // rest of class
}
```

## Cleaning Up Akka.Persistence Shard State

In the normal operation of an Akka.NET cluster, the sharding system automatically terminates and re-balances Akka.Cluster.Sharding regions gracefully whenever an `ActorSystem` terminates.

However, in the event that an `ActorSystem` is aborted as a result of a process / hardware failure it's possible that when using `akka.cluster.sharding.state-store-mode=persistence` leftover sharding data can still be present inside the Akka.Persistence journal and snapshot store - which will prevent the Akka.Cluster.Sharding system from recovering and starting up correctly the next time it's launched.

This is a *rare*, but not impossible occurrence. In the event that this happens you'll need to purge the old Akka.Cluster.Sharding data before restarting the sharding system. You can purge this data automatically by [using the Akka.Cluster.Sharding.RepairTool](https://github.com/petabridge/Akka.Cluster.Sharding.RepairTool) produced by [Petabridge](https://petabridge.com/).

## Tutorial

In this tutorial, we will be making a very simple non-persisted shopping cart implementation using cluster sharding.
All the code used in this tutorial can be found in the [GitHub repository](https://github.com/akkadotnet/akka.net/tree/dev/src/examples/Cluster/ClusterSharding/ShoppingCart)

For a distributed data backed persistent example, please see [this example project](https://github.com/akkadotnet/akka.net/tree/dev/src/examples/Cluster/ClusterSharding/ClusterSharding.Node)
instead.

### Setting Up the Roles

In a sharded cluster, it is common for the shards to be assigned their own specialized [role](xref:member-roles) inside the
cluster to distribute their actors in. In this tutorial we will have a single frontend node that will
feed three backend nodes with purchasing data. Usually, these nodes will be separated into different
specialized projects but in this example, we will roll them into a single project and control their
roles using an environment variable.

[!code-csharp[Program.cs](../../../src/examples/Cluster/ClusterSharding/ShoppingCart/Program.cs?name=RoleSetup "Setting up node roles")]

### Starting Up Cluster Sharding

Cluster sharding can be added by using the `Akka.Cluster.Sharding` NuGet package, it already contains
references to the other required packages. Note that the `ClusterSharding.Get()` call is very important
as it contains all the initialization code needed by cluster sharding to start. Note that all nodes that
participates or interacts with the sharded cluster will need to initialize ClusterSharding.

[!code-csharp[Program.cs](../../../src/examples/Cluster/ClusterSharding/ShoppingCart/Program.cs?name=StartSharding "Start Akka.Cluster.Sharding")]

### Starting the Sharding Coordinator Actors

There are two types of sharding coordinator actors:

* **Regular coordinator**: coordinates messages and instantiates sharded actors in their correct shard.
* **Proxy coordinator**: only coordinates messages to the proper sharded actors. This coordinator actor is
  used on nodes that needs to talk to the shard region but does not host any of the sharded actors.

Note that you only need one of these coordinator actors to be able to communicate with the actors
inside the shard region, you don't need a proxy if you already created a regular coordinator.
We will use the proxy coordinator for the front end and the normal coordinator on the backend nodes.

[!code-csharp[Program.cs](../../../src/examples/Cluster/ClusterSharding/ShoppingCart/Program.cs?name=StartShardRegion "Start sharding region")]

### Sending Messages To the Sharded Actors

Finally we can start sending messages from the front end node to the sharded actors in the back end
through the proxy coordinator actor.

[!code-csharp[Program.cs](../../../src/examples/Cluster/ClusterSharding/ShoppingCart/Program.cs?name=StartSendingMessage "Start sending messages")]

Note that the message need to contain the entity and shard id information so that cluster sharding
will know where to send the message to the correct shard and actor. You can do this by directly
embedding the ids inside all of your shard messages, or you can wrap them inside an envelope.
Cluster sharding will extract the information it needs by using a message extractor. We will discuss
this later in the tutorial.

### Sharded Actor

Sharded actors are usually persisted using `Akka.Persistence` so that it can be restored after it is
terminated, but a regular `ReceiveActor` would also work. In this example, we will be using a regular
`ReceiveActor` for brevity. For a distributed data backed cluster sharding example, please see
[this example](https://github.com/akkadotnet/akka.net/tree/dev/src/examples/Cluster/ClusterSharding/ClusterSharding.Node)
in the GitHub repository.

[!code-csharp[Customers.cs](../../../src/examples/Cluster/ClusterSharding/ShoppingCart/Customers.cs?name=ActorClass "Actor class")]

### Message Envelope and Message Extractor

The shard coordinator would need to know which shard and entity it needs to send the messages to,
we do that by embedding the entity and shard id information in the message itself, or inside the
envelope we send the message in. The shard coordinator will then use the message extractor to extract
the shard and entity id from the envelope.

To be recognized as a message extractor, the class needs to implement the `IMessageExtractor` interface.
In this example, we will use the built-in `HashCodeMessageExtractor`; this extractor will derive the
shard id by applying murmur hash algorithm on the entity id so we don't need to create our own.

[!code-csharp[MessageExtractor.cs](../../../src/examples/Cluster/ClusterSharding/ShoppingCart/MessageExtractor.cs?name=ExtractorClass "Message envelope and extractor class")]

### Migrating to Different Sharding State Storage Modes

`state-store-mode=persistence` is deprecated, so a cluster that uses it should move to `state-store-mode=ddata`, which is also faster and more resilient.

Migrating between storage modes requires a full restart of the whole cluster, not a rolling update, because every node has to agree on where shard state lives. You can see a demonstration of how to perform this upgrade in our ["Akka NET v1.5 New Features and Upgrade Guide" video beginning at 12:53](https://youtu.be/-UPestlIw4k?t=773).

<!-- markdownlint-disable MD033 -->
<iframe width="560" height="315" src="https://www.youtube.com/embed/-UPestlIw4k" title="YouTube video player" frameborder="0" allow="accelerometer; autoplay; clipboard-write; encrypted-media; gyroscope; picture-in-picture; web-share" allowfullscreen></iframe>
<!-- markdownlint-enable MD033 -->

## Further Reading

1. For the guided version of the Akka.Hosting setup that `WithShardRegion` builds on, see Bootcamp: ["Akka.Hosting, Routers, and Dependency Injection"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting/).
2. [Cluster Sharding and Singletons With Akka.Hosting](xref:hosting-cluster-sharding)
3. [Reliable Delivery over Akka.Cluster.Sharding](xref:cluster-sharding-delivery)
4. [Supervision](xref:supervision)
5. ["Akka.Cluster.Sharding: Distribute and Rebalance .NET Entities"](https://petabridge.com/blog/distributing-state-with-cluster-sharding/)
