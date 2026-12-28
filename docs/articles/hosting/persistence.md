---
uid: hosting-persistence
title: Configuring Akka.Persistence With Akka.Hosting
---

# Configuring Akka.Persistence With Akka.Hosting

A persistent actor is only as durable as the journal behind it. If you never tell Akka.Persistence where to store events, it uses an in-memory journal and writes snapshots to a local folder. Your application starts, your tests pass, and every event disappears the next time the process restarts.

Akka.Persistence.Hosting is how you connect persistent actors to real storage from `AddAkka`. You give the `AkkaConfigurationBuilder` an options object from your storage plugin, and Akka.Persistence.Hosting generates the plugin's HOCON for you. If you ask for them, it also registers event adapters and health checks for that specific journal.

## Do I Need Akka.Persistence.Hosting?

If you configure your `ActorSystem` with Akka.Hosting and you have persistent actors, yes. You'll rarely install it by hand, though. Storage plugins that support Akka.Hosting ship their own `.Hosting` package (Akka.Persistence.Sql.Hosting, for example) that depends on Akka.Persistence.Hosting and adds a plugin-specific options class. Akka.Persistence.Hosting supplies the parts those packages share:

* `WithJournal`, `WithSnapshot` and `WithJournalAndSnapshot`, which accept any plugin's `JournalOptions` and `SnapshotOptions`;
* a journal builder for registering event adapters and health checks;
* `WithInMemoryJournal` and `WithInMemorySnapshotStore` for tests; and
* `WithClusterShardingJournalMigrationAdapter`, for clusters that still have sharding state written by Akka.NET v1.4.

## Install

For production storage on a relational database:

```shell
dotnet add package Akka.Persistence.Sql.Hosting
```

That package brings in Akka.Persistence.Hosting, Akka.Persistence and Akka.Hosting. Your test project also needs the TestKit (Akka.Hosting.TestKit targets xUnit v3; use Akka.Hosting.TestKit.Xunit2 if you're still on xUnit 2):

```shell
dotnet add package Akka.Hosting.TestKit
```

## Choosing a Storage Plugin

Use [Akka.Persistence.Sql](https://github.com/akkadotnet/Akka.Persistence.Sql) for any relational database. It's a single plugin, tested against SQL Server, PostgreSQL, MySQL and SQLite, and it's the SQL plugin we recommend for new and existing applications. It behaves the same on every database: tag queries use a dedicated tag table with proper indexes instead of scanning a comma-delimited column, the replay anti-corruption layer is always available, and deletes work the same way everywhere.

The older Akka.Persistence.SqlServer, Akka.Persistence.PostgreSql and Akka.Persistence.Sqlite plugins are retired and no longer patched. To move off them, follow the Akka.Persistence.Sql [migration guide](https://github.com/akkadotnet/Akka.Persistence.Sql/blob/dev/docs/articles/migration.md).

For non-relational storage, check the plugin's README for its `.Hosting` package. The options model on this page works the same way for every plugin. See [Storage Plugins](../persistence/storage-plugins.md) for what a journal and a snapshot store each do.

## Configuring the Journal and Snapshot Store

Akka.Persistence.Sql has a one-line setup: `WithSqlPersistence(connectionString, providerName)` configures a journal and a snapshot store, makes both of them the default plugins, and creates their tables on first use. `providerName` is a linq2db provider constant such as `ProviderName.SqlServer2022` or `ProviderName.PostgreSQL`. The [Akka.Persistence.Sql README](https://github.com/akkadotnet/Akka.Persistence.Sql#the-easy-way-using-akkahosting) lists the other overloads.

Once you need event adapters, health checks or a second journal, work with the options objects directly. Every plugin's options class derives from one of two base classes in Akka.Persistence.Hosting, `JournalOptions` or `SnapshotOptions`. Here's an extension method that configures storage for a shopping cart service without caring which plugin supplies those options:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/PersistenceSamples.cs?name=cart-storage)]

`WithJournalAndSnapshot` is shorthand for `WithJournal(journalOptions, configureJournal)` followed by `WithSnapshot(snapshotOptions, configureSnapshot)`. Call those two separately when you only need a journal, or when the journal and snapshot store come from different plugins. Both lambdas are optional. The journal lambda registers event adapters and a health check against this journal only; the snapshot lambda registers a health check for the snapshot store.

Putting storage in its own `AkkaConfigurationBuilder` extension method is the same pattern you use for your actors. `Program.cs` stays short, and tests can reuse everything except the storage call:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/PersistenceSamples.cs?name=cart-host)]

With Akka.Persistence.Sql.Hosting, `journalOptions` is a `SqlJournalOptions` and `snapshotOptions` is a `SqlSnapshotOptions`. Set `ConnectionString` and `ProviderName` on both, usually from `IConfiguration` (see [Microsoft.Extensions.Configuration Integration](configuration.md)).

### Options Every Plugin Shares

| Property | What it controls | Default |
|---|---|---|
| `Identifier` | The plugin id. The journal is configured at `akka.persistence.journal.{Identifier}` and the snapshot store at `akka.persistence.snapshot-store.{Identifier}`. Must be a valid HOCON key, or the options class throws at startup. | Set by the plugin; `"sql"` for Akka.Persistence.Sql |
| `IsDefaultPlugin` | Whether persistent actors that don't set `JournalPluginId` / `SnapshotPluginId` use this plugin | Constructor argument; `true` for Akka.Persistence.Sql's no-argument constructors |
| `AutoInitialize` | Whether the plugin creates its tables when they don't exist | `false` on the base classes; Akka.Persistence.Sql sets it to `true` |
| `Serializer` | The serializer the plugin uses for payloads that have no specific serializer binding | `null`, which keeps the plugin's own default |

> [!WARNING]
> With `AutoInitialize` on, your application's database account needs permission to create tables. If your production account doesn't have DDL rights, turn it off and create the schema yourself. Akka.Persistence.Sql publishes DDL scripts for each supported database in its repository.

## What Happens if You Don't Configure Storage?

Nothing fails, and that's the problem. Akka.Persistence's reference configuration sets the default journal to `akka.persistence.journal.inmem` and the default snapshot store to `akka.persistence.snapshot-store.local`, which writes snapshot files to a `snapshots` directory under the process's working directory. While the process is up, persistent actors persist and recover normally.

After a restart the journal is empty. If the snapshot files survived, actors recover from their last snapshot with none of the events that came after it; in a container, the `snapshots` directory usually disappears along with everything else. If a persistent actor's state comes back empty or stale after a deploy, check what `akka.persistence.journal.plugin` resolves to in `ActorSystem.Settings.Config` before you look anywhere else.

## Event Adapters

An event adapter sits between a persistent actor and its journal and converts events on the way in, on the way out, or both. The most common reason to write one is schema evolution: you changed an event's shape, but the journal still holds every event written in the old one.

In this example, `ItemAdded` gained a `Quantity` property, and older builds of the application wrote `ItemAddedV1` without it:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/PersistenceSamples.cs?name=cart-messages)]

A read adapter upgrades each `ItemAddedV1` while it's being replayed, so the actor only ever handles `ItemAdded`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/PersistenceSamples.cs?name=cart-event-adapters)]

Adapters are registered on a journal builder and bound by event type. The `AddReadEventAdapter` call above tells this journal to pass every replayed `ItemAddedV1` through `ItemAddedUpcaster`. The journal builder has one registration method per adapter interface:

1. `AddReadEventAdapter<T>` for an `IReadEventAdapter`, applied during recovery and queries;
2. `AddWriteEventAdapter<T>` for an `IWriteEventAdapter`, applied before events are written; and
3. `AddEventAdapter<T>` for an `IEventAdapter`, which does both.

Two things to note. First, adapters belong to one journal. If you run more than one journal, register the adapters on each journal that stores those events. Second, keeping the registrations in an extension method on `AkkaPersistenceJournalBuilder` means production and tests apply the same bindings. The in-memory journal in the next section calls `AddShoppingCartEventAdapters` too.

For adapter designs beyond schema upgrades, such as tagging events for queries or separating your domain model from your storage model, see [Event Adapters](../persistence/event-adapters.md).

## Testing With the In-Memory Journal

`WithInMemoryJournal` and `WithInMemorySnapshotStore` stand in for real storage in tests. Each registers a plugin with the id `inmem` and makes it the default; both take `journalId` / `snapshotStoreId` and `isDefaultPlugin` arguments when you need something else. `WithInMemoryJournal` also has an overload that takes a journal builder, so event adapters and health checks work the same way they do against a real database.

Here's an Akka.Hosting.TestKit test that runs the production actor and adapter configuration against in-memory storage:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/PersistenceSamples.cs?name=in-memory-test)]

`ConfigureAkka` replaces `AddShoppingCartStorage` with the in-memory stores and keeps everything else. The test proves recovery works by stopping the actor and starting a new one with the same `PersistenceId`: the new incarnation gets its state back from the journal.

The same setup tests the read adapter. Write an `ItemAddedV1` the way an old build would have, then recover the current actor from it:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/PersistenceSamples.cs?name=event-adapter-test)]

The in-memory journal has 3 limits to know before you lean on it:

1. Events live in the journal actor's memory and disappear when the `ActorSystem` shuts down, so it can't tell you whether your actors survive a process restart;
2. It stores your event objects as they are and never serializes them. A missing serializer binding, or an event that doesn't round-trip, only shows up against a real plugin, so keep at least one integration test that runs against your actual database; and
3. Every write succeeds. To test how your actors behave when writes or recovery fail, derive your test from `PersistenceTestKit` in Akka.Hosting.TestKit, which lets you inject journal and snapshot store failures (see [Persistence Testing](../persistence/persistence-testing.md)).

For everything else about writing these tests, see [Testing with Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md).

## Using More Than One Journal

Most applications need exactly one journal. You need a second when some events belong in different storage: an audit trail kept in a separate database with its own retention rules, for example, or a gradual move from one plugin to another.

Give each journal its own `Identifier` and mark exactly one as the default. A persistent actor that uses the other journal sets `JournalPluginId` to that journal's full plugin id in its constructor:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/PersistenceSamples.cs?name=audit-actor)]

The registration below uses two in-memory journals so it runs as a test. With Akka.Persistence.Sql, the second journal is a `new SqlJournalOptions(isDefaultPlugin: false, identifier: "audit")` passed to `WithJournal`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/PersistenceSamples.cs?name=multiple-journals)]

Snapshot stores work the same way, with `SnapshotPluginId` on the actor.

> [!WARNING]
> If two journals are both registered with `IsDefaultPlugin = true`, the one registered last becomes the default and nothing warns you. Every actor that doesn't set `JournalPluginId` writes to it, which usually goes unnoticed until someone looks for those events in the other database.

## Health Checks

The journal and snapshot store builders each have a `WithHealthCheck()` method that registers a health check for that plugin with Microsoft.Extensions.Diagnostics.HealthChecks. The check asks the plugin for its status, which comes from the plugin's circuit breaker:

* `Healthy` while the breaker is closed; and
* `Degraded` while it's open or half-open, which means recent reads or writes have been failing or timing out.

By default a journal's breaker opens after 10 consecutive failures, with a 10 second call timeout, and tries again after 30 seconds. A snapshot store's breaker opens after 5 failures, with a 20 second call timeout, and tries again after 60 seconds.

| `WithHealthCheck` parameter | Default |
|---|---|
| `unHealthyStatus` | `HealthStatus.Degraded`. Reported when the plugin says it's unhealthy, and when the check itself throws or times out, for example because the plugin actor never answers. |
| `name` | The plugin id, such as `akka.persistence.journal.sql` |
| `tags` | `persistence` plus `journal` or `snapshot-store`. Akka.Hosting adds `akka` to every Akka.NET health check. |

The circuit breaker only sees operations your actors actually perform. A node whose persistent actors are idle reports `Healthy` even if the database went away an hour ago. Akka.Persistence.Sql adds a `WithConnectivityCheck()` method to both builders that runs a lightweight `SELECT 1` against the database every time health checks run. Register it next to `WithHealthCheck()` when you route traffic based on persistence health.

Don't attach persistence health checks to a liveness probe that restarts your process. Restarting the application doesn't fix the database, and restarting every node at once turns a database blip into a full outage. Use them for readiness and alerting instead.

You can verify the registration with the same TestKit:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/PersistenceSamples.cs?name=health-check-test)]

Akka.Hosting adds every health check you register to the `HealthCheckService`; your application still calls `AddHealthChecks()` and maps the endpoints. See [Health Checks](health-checks.md) for exposing them over HTTP and filtering by tag.

## Cluster Sharding and Persistence

Akka.Cluster.Sharding's coordinator still defaults to `StateStoreMode.Persistence`, which keeps shard allocation state in the default journal. Set `ShardOptions.StateStoreMode` to `StateStoreMode.DData` on every region, as [ShardOptions](cluster-sharding.md#shardoptions) recommends, and sharding doesn't need a journal at all. If you keep `StateStoreMode.Persistence`, or set `ShardOptions.RememberEntitiesStore` to `RememberEntitiesStore.Eventsourced`, pass the same `JournalOptions` and `SnapshotOptions` you registered on this page through `ShardOptions.JournalOptions` and `ShardOptions.SnapshotOptions`. See [Cluster Sharding](../clustering/cluster-sharding.md).

Clusters whose sharding state was written to Akka.Persistence by Akka.NET v1.4 also need `WithClusterShardingJournalMigrationAdapter(journalOptions)`, so v1.5 can read the old coordinator events. The [v1.5 upgrade advisories](../../community/whats-new/akkadotnet-v1.5-upgrade-advisories.md) explain when it applies.

## Writing Options for a Custom Plugin

If you maintain a journal plugin, ship a `JournalOptions` subclass so your users can configure it with `WithJournal` like any other plugin. Here's the options class for a hypothetical key-value journal:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/PersistenceSamples.cs?name=custom-journal-options)]

A few things worth pointing out here:

1. `Identifier` sets the plugin id. Give it a default in the constructor and let users override it for multi-journal setups;
2. `InternalDefaultConfig` is your plugin's full reference configuration, written without the `akka.persistence.journal.{id}` prefix. Akka.Persistence.Hosting moves it under the user's identifier and adds it as a fallback; and
3. `Build` writes the user's settings. Append your keys before calling `base.Build(sb)`, which wraps everything in the plugin's HOCON block and sets `akka.persistence.journal.plugin` when `IsDefaultPlugin` is true.

A snapshot store plugin does the same with `SnapshotOptions`. For writing the plugin itself, see [Writing a Custom Akka.Persistence Provider](../persistence/custom-persistence-provider.md).

## Deprecated APIs

* `WithJournal(string journalId, Action<AkkaPersistenceJournalBuilder>)` is obsolete. Use `WithJournal(journalOptions, configureBuilder)`.
* `JournalOptions.Adapters` is obsolete. Register adapters in the `configureBuilder` callback instead.

Both are scheduled for removal in Akka.NET v1.6.

## HOCON Reference

You don't need to write any of this. It's here so you can recognize it in logs, or map an existing `.conf` file onto the builder calls above. For the shopping cart with Akka.Persistence.Sql, the builder produces configuration shaped like this, plus the plugin's own settings:

```hocon
akka.persistence {
  journal {
    plugin = "akka.persistence.journal.sql"
    sql {
      connection-string = "..."
      auto-initialize = true
      event-adapters {
        item-added-upcaster = "MyApp.ItemAddedUpcaster, MyApp"
      }
      event-adapter-bindings {
        "MyApp.ItemAddedV1, MyApp" = [item-added-upcaster]
      }
    }
  }
  snapshot-store {
    plugin = "akka.persistence.snapshot-store.sql"
    sql {
      connection-string = "..."
      auto-initialize = true
    }
  }
}
```

If you're moving an application off HOCON, keep loading the old file with `AddHoconFile(path, HoconAddMode.Append)` so it only acts as a fallback, then replace one section at a time with builder calls. See [The AkkaConfigurationBuilder API](configuration-builder.md).

## Further Reading

1. For the guided version of the extension-method pattern used throughout this page, see Bootcamp: ["Akka.Hosting, Routers, and Dependency Injection"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting/).
2. Bootcamp: ["Integration Testing with Akka.Hosting.TestKit"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting-testkit/)
3. [Event Sourcing](../persistence/event-sourcing.md)
4. [Snapshots](../persistence/snapshots.md)
5. [Event Adapters](../persistence/event-adapters.md)
6. [Testing with Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md)
7. [Health Checks](health-checks.md)
8. ["Retiring Akka.Persistence.SqlServer, Postgres, Sqlite"](https://petabridge.com/blog/retiring-akka-persistence-sql-common/)
9. ["You Don't Need to Use Akka.HealthChecks Anymore"](https://petabridge.com/blog/you-dont-need-akka-healthchecks-anymore/)
10. ["Akka.Persistence.Sql Upgrade and Migration Guide"](https://www.youtube.com/watch?v=gSmqUrVHPq8) (video)
11. [Akka.Persistence.Sql](https://github.com/akkadotnet/Akka.Persistence.Sql) on GitHub
