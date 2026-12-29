---
uid: persistence-architecture
title: Akka.Persistence Overview
---
# Akka.Persistence Overview

An actor's state lives in memory. When the process restarts for a deployment, crashes, or Cluster.Sharding moves an entity to another node, that state is gone. Akka.Persistence lets an actor get it back: the actor records every change to its state as an event in a database called the journal, and when it starts again it replays those events to rebuild the state it had.

The journal only ever holds changes, appended in order. It never holds the actor's current state. Snapshots are the one exception: an optional copy of the state at a point in time, so recovery can start from the snapshot instead of replaying the entire history.

## Do You Need Akka.Persistence?

Use Akka.Persistence when an actor is the source of truth for its own state and that state has to outlive the actor. The common cases are:

1. Entities run by [Cluster.Sharding](xref:cluster-sharding), which get passivated, rebalanced and restarted on other nodes as the cluster changes;
2. Long-running processes such as orders, payments or approval workflows, where losing a step that already happened is a bug;
3. Domains where the history matters as much as the current value, such as audit trails or "how did this account end up here?"; and
4. CQRS read models, which [Persistence Query](xref:persistence-query) builds by streaming events back out of the journal.

You don't need it when the actor's state is a copy of data that lives somewhere else. If a database row is the source of truth, load the row when the actor starts and write changes back to it. Adding a journal on top of that gives you two sources of truth that can disagree. You also don't need it for state you can afford to lose, like a cache or a rate limiter's current window.

## How It Works

Akka.Persistence has four moving parts:

| Part | What it does |
| --- | --- |
| Persistent actor | An actor with a stable `PersistenceId` that writes events with `Persist` and rebuilds its state from them on start. Use `ReceivePersistentActor`; `UntypedPersistentActor` and `PersistentActor` are the switch-statement and `Receive`-override variants. |
| Journal | Append-only event storage, keyed by `PersistenceId` and a per-actor sequence number that starts at 1 and increases by 1 for every event. |
| Snapshot store | Stores optional point-in-time copies of an actor's state so recovery replays fewer events. See [Snapshots](xref:snapshots). |
| Persistence Query | Reads events back out of the journal as Akka.Streams sources, by `PersistenceId` or by tag. See [Persistence Query](xref:persistence-query). |

Here's the life of a persistent actor:

1. The actor starts and waits for a recovery permit. At most `max-concurrent-recoveries` actors (50 by default) recover at the same time, so a node restart doesn't flood the database;
2. It asks the snapshot store for the newest snapshot and, if there is one, receives it as a `SnapshotOffer`;
3. It replays every event written after that snapshot through its recovery handlers, in sequence-number order;
4. It receives `RecoveryCompleted`. Any commands that arrived during steps 1-3 were [stashed](xref:receive-actor-api#stash), and now it processes them; and
5. For each command it validates, calls `Persist`, and updates its state in the persist callback once the journal confirms the write.

[Event Sourcing](xref:persistent-actors) covers writing the actor itself. The rest of this page is about wiring up storage.

## Setting Up Persistence With Akka.Hosting

Persistence plugins connect to Akka.Hosting through the `Akka.Persistence.Hosting` package. Each plugin's own Hosting package ships `JournalOptions` and `SnapshotOptions` subclasses for its database, and you hand those to `WithJournal` and `WithSnapshot` on the `AkkaConfigurationBuilder`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/Architecture/PersistenceArchitectureDocSpecs.cs?name=persistence-hosting-plugin)]

A few things to note. `WithHealthCheck()` registers a .NET health check for the journal and the snapshot store, reported as `Degraded` when the plugin is unhealthy (see [Health Checks](../hosting/health-checks.md)). `WithJournalAndSnapshot(journalOptions, snapshotOptions)` does both calls at once. Plugins also ship one-line convenience methods that build the options objects for you.

`ShoppingCartManager` is the parent of the persistent actors. It creates one `ShoppingCartActor` (from [Event Sourcing](xref:persistent-actors)) per cart ID and forwards each command to it:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/EventSourcing/EventSourcingCart.cs?name=es-cart-parent)]

That's enough for a single process. In a cluster, replace it with a shard region via `WithShardRegion`, which also guarantees that only one copy of each cart runs at a time. See [Cluster.Sharding With Akka.Hosting](../hosting/cluster-sharding.md).

### Use Akka.Persistence.Sql for Relational Databases

Akka.Persistence.Sql is the recommended plugin for SQL Server, PostgreSQL, MySQL and SQLite. It replaces the older Akka.Persistence.SqlServer, Akka.Persistence.PostgreSql and Akka.Persistence.Sqlite plugins, which are deprecated. Install its Hosting package:

```shell
dotnet add package Akka.Persistence.Sql.Hosting
```

Then call `WithSqlPersistence(connectionString, providerName)` on the builder in place of the separate `WithJournal` and `WithSnapshot` calls. The provider name tells the plugin which SQL dialect to use. The [Akka.Persistence.Sql repository](https://github.com/akkadotnet/Akka.Persistence.Sql) documents the provider names, the schema options, and the migration path from the deprecated plugins. [Akka.Persistence With Akka.Hosting](../hosting/persistence.md) covers the Hosting API in detail, including event adapters and multiple journals.

For other databases, see [Storage Plugins](xref:storage-plugins).

### Use In-Memory Storage for Tests

`WithInMemoryJournal()` and `WithInMemorySnapshotStore()` replace the real plugins with in-memory ones. Here they are in an Akka.Hosting.TestKit test that persists an item through a service that reaches the actor with `IRequiredActor<T>`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/Architecture/PersistenceArchitectureDocSpecs.cs?name=persistence-hosting-testkit)]

The service under test is ordinary application code. Akka.Hosting injects `IRequiredActor<ShoppingCartManager>`, and `GetAsync` waits until the actor has been registered at startup before it returns it:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/Architecture/PersistenceArchitectureDocSpecs.cs?name=persistence-hosting-required-actor)]

See [Testing With Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md) for the test harness and [Persistence Testing](xref:persistence-testing) for injecting journal failures.

## Defaults

These are the values you get when you don't configure anything. The first two are the ones that hurt in production.

| Setting | Default | What it means |
| --- | --- | --- |
| `akka.persistence.journal.plugin` | `akka.persistence.journal.inmem` | Events live in memory and are gone when the process exits. Nothing warns you about this. |
| `akka.persistence.snapshot-store.plugin` | `akka.persistence.snapshot-store.local` | Snapshots are files in a `snapshots` directory on the local disk, which a container or a second node won't see. |
| `akka.persistence.max-concurrent-recoveries` | `50` | Recoveries in progress at once, per `ActorSystem`. The rest wait for a permit. |
| `journal-plugin-fallback.recovery-event-timeout` | `30s` | Recovery fails if the snapshot or the next replayed event takes longer than this. |
| `journal-plugin-fallback.circuit-breaker` | 10 failures, 10s call timeout, 30s reset | After 10 consecutive failed or timed-out journal calls, the journal fails fast for 30 seconds. |
| `snapshot-store-plugin-fallback.circuit-breaker` | 5 failures, 20s call timeout, 60s reset | The same protection for the snapshot store. |
| `snapshot-store-plugin-fallback.snapshot-is-optional` | `false` | A snapshot that fails to load fails recovery. Set it to `true` to fall back to replaying all events. |

The `*-plugin-fallback` settings live under `akka.persistence` and apply to every plugin that doesn't override them in its own configuration block.

## What Goes Wrong in Production?

1. The journal was never configured. The application runs, tests pass, and then a restart wipes every entity's state because events were going to the in-memory journal. Configure a real plugin in every environment that isn't a unit test.
2. Two live actors share a `PersistenceId`. Both write sequence number 42, and replay now has two different versions of the same event. `PersistenceId` must be unique per entity across the whole cluster, which is what [Cluster.Sharding](xref:cluster-sharding) guarantees. The [replay filter](xref:persistent-actors#replay-filter) detects and repairs some of the damage, but it doesn't prevent it.
3. Cluster.Sharding loses track of its shards. Sharding's `state-store-mode` defaults to `persistence`, so the shard coordinator writes to the default journal and snapshot store. If those are the in-memory defaults, the coordinator's state disappears when it moves to another node.
4. The database goes down. Writes fail, each failing persistent actor stops (it can't know whether its event was saved), and the journal's [circuit breaker](xref:circuit-breaker) opens. Restart the actors with a back-off, as described in [Event Sourcing](xref:persistent-actors#failures), so they don't all hit the database the moment it comes back.
5. Events are hard to change. Events stay in the journal for years, so the serialized format is a long-term contract. Bind your events to a schema-based serializer instead of relying on the default JSON serialization, and use [Event Adapters](xref:event-adapters) to upgrade old events during replay. See [Serialization](xref:serialization).

## Legacy APIs

`AtLeastOnceDeliveryActor` and `AtLeastOnceDeliveryReceiveActor` are legacy. Use [Akka.Delivery](xref:reliable-delivery) for new code; [At-Least-Once Delivery](xref:at-least-once-delivery) explains when the old actors still apply. `PersistentView` was removed: use [Persistence Query](xref:persistence-query) instead.

## Further Reading

1. Bootcamp: ["Akka.Hosting, Routers, and Dependency Injection"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting/), for the guided introduction to configuring Akka.NET with Akka.Hosting.
2. [Event Sourcing](xref:persistent-actors), for writing persistent actors.
3. [Akka.Persistence With Akka.Hosting](../hosting/persistence.md), for the full Hosting API.
4. [Snapshots](xref:snapshots), [Event Adapters](xref:event-adapters), and [Persistence Query](xref:persistence-query).
5. [Persistence Testing](xref:persistence-testing) and [Testing With Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md).
6. Sample: ["Akka.NET Cluster.Sharding with Akka.Persistence.Sql and Razor Pages"](https://github.com/petabridge/akkadotnet-code-samples/tree/master/src/clustering/sharding-sqlserver), a sharded, persistent entity on SQL Server with Akka.Hosting.
7. Sample: ["Akka.NET Event-Sourcing and CQRS with Akka.Persistence"](https://github.com/petabridge/akkadotnet-code-samples/tree/master/src/cqrs/cqrs-sqlserver), which projects journal events into Entity Framework Core read models.
8. Petabridge: ["Retiring Akka.Persistence.SqlServer, Postgres, Sqlite"](https://petabridge.com/blog/retiring-akka-persistence-sql-common/), on moving to Akka.Persistence.Sql.
9. Petabridge: ["Migrating from CRUD to CQRS and Event-Sourcing with Akka.Persistence"](https://petabridge.com/blog/crud-to-cqrs-akka-persistence/).
