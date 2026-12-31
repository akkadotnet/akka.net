# Akka.Reminders

Durable, re-entrant reminders system for Akka.Cluster.Sharding - designed for scheduling and delivering time-based messages to sharded entities with automatic persistence and recovery.

## Overview

Akka.Reminders provides a reliable way to schedule reminders (time-delayed messages) for your sharded actors. Unlike standard Akka.NET scheduling, reminders are:

- **Durable**: Persisted to storage and survive actor restarts
- **Re-entrant**: Automatically rescheduled after delivery
- **Cluster-aware**: Run as a cluster singleton with proper failover
- **Scalable**: Handle thousands of reminders with minimal overhead

## Features

- ✅ **Single and recurring reminders** - Schedule one-time or repeating time-based messages
- ✅ **SQL storage backends** - SQL Server, PostgreSQL, MySQL, and SQLite support
- ✅ **Automatic retries** - A timeout on the initial attempt gets a prompt retry. Later timeouts, nacks, and missing shard regions use capped exponential backoff.
- ✅ **Cluster singleton** - Reminder scheduler with automatic failover
- ✅ **Akka.Hosting integration** - First-class configuration API
- ✅ **Testable** - Uses `ITimeProvider` abstraction for deterministic testing
- ✅ **Automatic cleanup** - Periodic pruning of completed/cancelled reminders
- ✅ **Delivery tracking** - Monitor attempts, failures, and completion status

## Table of Contents

- [Installation](#installation)
- [Supported Storage Backends](#supported-storage-backends)
  - [Managing the schema with EF Core migrations](#managing-the-schema-with-ef-core-migrations)
- [Quick Start](#quick-start)
- [Configuration](#configuration)
  - [One scheduler per role](#one-scheduler-per-role)
  - [SQL Server Storage](#sql-server-storage)
  - [PostgreSQL Storage](#postgresql-storage)
  - [MySQL Storage](#mysql-storage)
  - [SQLite Storage](#sqlite-storage)
  - [In-Memory Storage](#in-memory-storage)
  - [Reminder Settings](#reminder-settings)
- [Usage Examples](#usage-examples)
- [API Reference](#api-reference)
- [Testing](#testing)
- [Native AOT](#native-aot)
- [Architecture](#architecture)
- [Design Documents](#design-documents)

## Installation

**Core Package:**
```bash
dotnet add package Akka.Reminders
```

**SQL Server Storage:**
```bash
dotnet add package Akka.Reminders.SqlServer
```

**PostgreSQL Storage:**
```bash
dotnet add package Akka.Reminders.PostgreSql
```

**MySQL Storage**
```bash
dotnet add package Akka.Reminders.MySql
```

**SQLite Storage:**
```bash
dotnet add package Akka.Reminders.Sqlite
```

## Supported Storage Backends

| Storage Backend | Package | Auto-Initialize | Creation script (SQL) |
|----------------|---------|-----------------|---------------|
| In-Memory | `Akka.Reminders` | N/A | Built-in (development/testing only) |
| SQL Server | `Akka.Reminders.SqlServer` | Yes | [SQL Server Schema](https://github.com/akkadotnet/akka.net/blob/dev/src/contrib/reminders/Akka.Reminders.SqlServer/Scripts/SqlServer-Create.sql) |
| PostgreSQL | `Akka.Reminders.PostgreSql` | Yes | [PostgreSQL Schema](https://github.com/akkadotnet/akka.net/blob/dev/src/contrib/reminders/Akka.Reminders.PostgreSql/Scripts/PostgreSql-Create.sql) |
| MySQL | `Akka.Reminders.MySql` | Yes | [MySQL Schema](https://github.com/akkadotnet/akka.net/blob/dev/src/contrib/reminders/Akka.Reminders.MySql/Scripts/MySql-Create.sql) |
| SQLite | `Akka.Reminders.Sqlite` | Yes | [SQLite Schema](https://github.com/akkadotnet/akka.net/blob/dev/src/contrib/reminders/Akka.Reminders.Sqlite/Scripts/Sqlite-Create.sql) |

`Akka.Reminders.Sql` is retired. Replace it with the package for your database from the table above.
For Akka.Hosting, import that package's `.Hosting` namespace and use `WithSqlServerStorage`,
`WithPostgreSqlStorage`, `WithMySqlStorage`, or `WithSqliteStorage`. Keep your existing connection string, schema, and table name.

### Managing the schema with EF Core migrations

Each SQL provider includes its creation script under `Scripts/` in the NuGet package.
The links above show the current source. Use the script from the package version you deploy.

1. For a new table, copy the SQL into your migration project. Match the schema and table names to your storage settings and preserve the column types, keys and indexes.
2. With no pending model changes, scaffold a migration with `dotnet ef migrations add CreateReminderStorage`. In `Up`, call `migrationBuilder.Sql(creationSql)` with the script text. You can use a C# raw string literal or an embedded resource. No EF entity is required.
3. Apply the migration before starting the scheduler. Set `autoInitialize: false` on the storage provider so your migrations manage the schema.

For example, after applying the SQL Server script with its default names, configure storage with
`WithSqlServerStorage(connectionString, autoInitialize: false)`.

All SQL providers require the [retry policy](../docs/migrations/retry-policy/README.md),
[scope](../docs/migrations/scope/README.md) and [revision](../docs/migrations/revision/README.md)
columns, even with a single scheduler and distributed writes disabled.
With `AutoInitialize = true`, the provider adds missing columns on first use.
With `AutoInitialize = false`, apply any missing migrations before deploying.
The provider checks the table on first use and reports missing columns.
Creation scripts are for new tables only.

### SQL revision checks

PostgreSQL, MySQL, SQL Server and SQLite track a revision for each reminder
occurrence, including when the singleton handles every write. New occurrences
start at `1`. Replacing an occurrence or retrying it increments the revision,
even if only the payload changed.

The scheduler reads the revision with each pending or awaiting-ack occurrence.
It checks the expected state and revision in the same SQL update that claims,
expires or retries the occurrence. If a pending occurrence changed, storage
rolls back the batch, including any recurring successors. The scheduler then
reads the current rows before delivery. An acknowledgement retry that lost
a race with an ack, cancellation or replacement is skipped.

Existing rows start at `0` and retain the legacy retry checks until their
first replacement or retry. See the [revision migration guide](../docs/migrations/revision/README.md)
for rolling upgrade considerations.

## Quick Start

### Basic Setup with In-Memory Storage

```csharp
using Akka.Hosting;
using Akka.Reminders;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddAkka("MySystem", (configBuilder, provider) =>
{
    configBuilder
        .WithClustering()
        .WithShardRegion<MyEntity>(
            "my-entities",
            (system, registry, resolver) => entityId =>
                Props.Create(() => new MyEntityActor(entityId)),
            new MyMessageExtractor(),
            new ShardOptions())
        .WithReminders("reminder-host", reminders => reminders
            .WithStorage(_ => new InMemoryReminderStorage()));
});
```

### Production Setup with SQL Server

```csharp
using Akka.Hosting;
using Akka.Reminders;
using Akka.Reminders.SqlServer.Hosting;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddAkka("MySystem", (configBuilder, provider) =>
{
    configBuilder
        .WithClustering()
        .WithShardRegion<MyEntity>(
            "my-entities",
            (system, registry, resolver) => entityId =>
                Props.Create(() => new MyEntityActor(entityId)),
            new MyMessageExtractor(),
            new ShardOptions())
        .WithReminders("reminder-host", reminders => reminders
            .WithSqlServerStorage(
                connectionString: builder.Configuration.GetConnectionString("Reminders"),
                schemaName: "dbo",
                tableName: "akka_reminders",
                autoInitialize: true));
});
```

The nodes that host the scheduler (`reminder-host` above) must reach every shard region they deliver to.
Either host the region on those nodes or start a proxy for it there with `WithShardRegionProxy`.

### Using Reminders in Actors

```csharp
public class MyEntityActor : ReceiveActor
{
    private readonly IReminderClient _reminders;

    public MyEntityActor(string entityId)
    {
        var extension = Context.System.ReminderClient();
        _reminders = extension.CreateClient("my-entities", entityId);

        ReceiveAsync<ScheduleReminder>(async msg =>
        {
            // Schedule a one-time reminder that expires if it is more than 30 seconds late.
            var result = await _reminders.ScheduleSingleReminderAsync(
                new ReminderKey("my-reminder"),
                DateTimeOffset.UtcNow.AddMinutes(5),
                new DoSomething(),
                maxDeliveryWindow: TimeSpan.FromSeconds(30));

            if (result.ResponseCode == ReminderScheduleResponseCode.Success)
            {
                // Reminder scheduled successfully
            }
        });

        ReceiveAsync<ScheduleRecurring>(async msg =>
        {
            // Schedule a recurring reminder that fires every hour
            await _reminders.ScheduleRecurringReminderAsync(
                new ReminderKey("hourly-check"),
                DateTimeOffset.UtcNow.AddHours(1),
                TimeSpan.FromHours(1),
                new PerformHealthCheck());
        });

        ReceiveAsync<ReminderEnvelope<DoSomething>>(async envelope =>
        {
            if (envelope.Deadline.IsExpired())
            {
                await _reminders.AckAsync(envelope);
                return;
            }

            // Handle the reminder when it fires
            Console.WriteLine("Reminder received!");

            // Acknowledge receipt so the scheduler marks it delivered.
            // If AckAsync fails or times out, the reminder will be retried.
            await _reminders.AckAsync(envelope);
        });
    }
}
```

## Configuration

### One scheduler per role

Use `WithScheduler` to give a set of shard regions its own cluster singleton.
The role selects eligible hosts and identifies that scheduler in storage.
The outer `WithReminders` role handles every region without an explicit mapping.

```csharp
using Akka.Reminders;
using Akka.Reminders.PostgreSql.Hosting;

builder.WithReminders("reminder-host", reminders => reminders
    .WithPostgreSqlStorage(connectionString)
    .WithScheduler(role: "billing-node", shardRegions: ["invoices", "payments"])
    .WithScheduler(role: "notify-node", shardRegions: ["emails", "sms"]));
```

Configure the same roles and regions on every node. Each child role must be
unique, be a valid actor name without wildcards, and fit in 255 characters.
The child role `default` is reserved. Each region can appear only once.
Names are case-sensitive.

A proxy-only node can omit storage credentials.

```csharp
builder.WithReminders("reminder-host", reminders => reminders
    .WithScheduler(role: "billing-node", shardRegions: ["invoices", "payments"])
    .WithScheduler(role: "notify-node", shardRegions: ["emails", "sms"]));
```

The settings and factories in one `WithReminders` call apply to every role
hosted on that node. All eligible hosts for a role must reach the same reminder
data and have a shard region or proxy for each target they serve.
Only eligible nodes instantiate storage and the resolver, once per hosted role.
Custom storage must return a fresh `IScopedReminderStorage` per invocation.
For tests, `WithInMemoryStorage()` gives each scheduler its own volatile store.

Clients keep addressing the entity. Scheduling, cancellation, queries and
acknowledgements (including `AckAsync(envelope)`) follow the entity's region.
By default, if a mapped singleton is unavailable, its calls retain the normal proxy
buffering and timeout behavior. Other singletons continue independently.

SQL schedulers can share one table. Existing rows and inserts that omit
`scope` get `'default'`. New occurrences for mapped regions store the child role.
Changing a mapping or replacing an occurrence preserves its stored scope.
Keep the previous scheduler and its region proxies running until its work
drains, or migrate the affected rows before retiring it.

**Upgrade safety.** Older schedulers scan every row, including rows with a
scope. Running one alongside the new child schedulers can cause duplicate
delivery. The [scope migration guide](https://github.com/akkadotnet/akka.net/blob/dev/src/contrib/reminders/docs/migrations/scope/README.md)
covers automatic initialization, manual SQL and compatibility.

### Distributed writes (opt-in)

Use `WithDistributedWrites` when callers need to schedule or cancel reminders
during a singleton handoff. It works with the default scheduler alone or with
`WithScheduler` mappings. PostgreSQL, MySQL and SQL Server support this option.
SQLite and in-memory storage reject it at startup. Custom providers must
implement `IDistributedReminderStorage`.

```csharp
builder.WithReminders("reminder-host", reminders => reminders
    .WithPostgreSqlStorage(connectionString)
    .WithDistributedWrites(refreshInterval: TimeSpan.FromSeconds(5)));
```

**Enable `WithDistributedWrites` on every node that can host a scheduler
singleton**, including standby nodes for each role. If a node takes over
without this setting, it reads storage at startup but ignores due-time hints
and skips periodic polling. While idle, it can miss reminders scheduled
after that initial read.

On nodes that only call the scheduler, enable it to write locally or omit
it to keep using the singleton proxies without database access. All writers
and scheduler hosts must share the same durable database, table, serializers,
scheduling settings and region mappings.

The existing client sends schedules, replacements and cancellations to one
local actor per actor system. It processes one write at a time across all
roles and replies as soon as storage returns. The writer has no delivery
queue or shard resolver. The singleton checks region reachability at delivery
time, so a successful local write does not validate the target region.

After a successful schedule or replacement, the writer sends the due time
to the owning singleton as a best-effort hint. An earlier due time moves
the next fetch forward without an extra storage query. Cancellations send
no hint. If a timer fires for a cancelled reminder, the singleton checks
storage and finds no work for that reminder.

Each fetch refreshes the singleton's pending count and next due time. When
the next fetch is more than five seconds away (the default interval), the
same timer wakes the singleton to refresh its overview, even when idle. If a hint
is lost, a near-term reminder may arrive late or miss a short delivery
window. Shorter intervals increase database traffic. Queries,
acknowledgements, retries and delivery still require the singleton.

Upgrade all direct writers before enabling this option. Older writers can
replace a row without changing its revision.

A cancellation or replacement after the delivery transaction commits cannot
recall an in-flight message. Keep handlers idempotent. Upgrade scheduler hosts
before enabling local writes on other nodes so they can check for concurrent
changes, handle notifications and poll for missed changes.

### SQL Server Storage

SQL Server allows up to 255 UTF-16 code units per column and 446 in total across
`ShardRegionName`, `EntityId`, and `ReminderKey`.
The schedule call throws `ArgumentException` with the measured lengths before any write if a key exceeds these limits.
SQL Server's table-creation warning about the declared maximum key size is expected.
These limits match the table that `SqlServer-Create.sql` creates; the check does not read your table's actual column sizes.

`using Akka.Reminders.SqlServer.Hosting;`
`using Akka.Reminders.SqlServer.Configuration;`

The `WithSqlServerStorage` extension method configures SQL Server as the reminder storage backend:

```csharp
.WithReminders("reminder-host", reminders => reminders
    .WithSqlServerStorage(
        connectionString: "Server=localhost;Database=Reminders;User Id=sa;Password=YourPassword;",
        schemaName: "dbo",
        tableName: "akka_reminders",
        autoInitialize: true))
```

**Parameters:**
- `connectionString`: SQL Server connection string
- `schemaName`: Database schema name (default: "reminders")
- `tableName`: Table name for reminders (default: "scheduled_reminders")
- `autoInitialize`: Auto-create schema/table if missing (default: true)

**Advanced Configuration:**

```csharp
.WithReminders("reminder-host", reminders => reminders
    .WithSqlServerStorage(new SqlServerReminderStorageSettings
    {
        ConnectionString = "Server=localhost;...",
        SchemaName = "custom_schema",
        TableName = "my_reminders",
        CommandTimeout = TimeSpan.FromSeconds(60),
        AutoInitialize = false // Manual schema management
    }))
```

**Connection Factory (Azure AD access tokens):**

When a connection needs settings a connection string can't carry, such as an Azure AD access token, pass a connection factory instead of a connection string:

```csharp
.WithReminders("reminder-host", reminders => reminders
    .WithSqlServerStorage(
        connectionFactory: async ct => new SqlConnection(connectionString)
        {
            AccessToken = await tokenProvider.GetTokenAsync(ct)
        },
        autoInitialize: true))
```

The factory must return a new, unopened connection. The storage opens and disposes it, and calls the factory once per operation (schema auto-initialization included), so each call can return a fresh token. The overload takes the same optional `schemaName`, `tableName` and `autoInitialize` parameters. You can also set `SqlServerReminderStorageSettings.ConnectionFactory`; set exactly one of `ConnectionString` or `ConnectionFactory`, or `Validate()` throws. No process-wide `SqlAuthenticationProvider` is needed.

**Manual Schema Setup:**

For production environments, you may prefer to manually create the database schema. Use the provided SQL script:

📄 [SQL Server Schema Script](https://github.com/akkadotnet/akka.net/blob/dev/src/contrib/reminders/Akka.Reminders.SqlServer/Scripts/SqlServer-Create.sql)

### PostgreSQL Storage

`ShardRegionName`, `EntityId`, and `ReminderKey` each allow up to 255 characters, measured
as Unicode code points. The primary-key index also limits the three fields to 2,670 UTF-8 bytes
combined, which fits three full-length fields of ASCII, most accented text, or common CJK characters.
The schedule call throws `ArgumentException` with the measured lengths before any write if a key exceeds either limit.
These limits match the table that `PostgreSql-Create.sql` creates; the check does not read your table's actual column sizes.

`using Akka.Reminders.PostgreSql.Hosting;`
`using Akka.Reminders.PostgreSql.Configuration;`

The `WithPostgreSqlStorage` extension method configures PostgreSQL as the reminder storage backend:

```csharp
.WithReminders("reminder-host", reminders => reminders
    .WithPostgreSqlStorage(
        connectionString: "Host=localhost;Database=reminders;Username=postgres;Password=postgres",
        schemaName: "public",
        tableName: "akka_reminders",
        autoInitialize: true))
```

**Parameters:**
- `connectionString`: PostgreSQL connection string
- `schemaName`: Database schema name (default: "reminders")
- `tableName`: Table name for reminders (default: "scheduled_reminders")
- `autoInitialize`: Auto-create schema/table if missing (default: true)

> Backward compatibility: default schema remains `reminders` unless you explicitly override it.

**Advanced Configuration:**

```csharp
.WithReminders("reminder-host", reminders => reminders
    .WithPostgreSqlStorage(new PostgreSqlReminderStorageSettings
    {
        ConnectionString = "Host=localhost;...",
        SchemaName = "custom_schema",
        TableName = "my_reminders",
        CommandTimeout = TimeSpan.FromSeconds(60),
        AutoInitialize = false // Manual schema management
    }))
```

**Manual Schema Setup:**

For production environments, you may prefer to manually create the database schema. Use the provided SQL script:

📄 [PostgreSQL Schema Script](https://github.com/akkadotnet/akka.net/blob/dev/src/contrib/reminders/Akka.Reminders.PostgreSql/Scripts/PostgreSql-Create.sql)

**HOCON Configuration:**

```hocon
akka.reminders.postgresql {
  connection-string = "Host=localhost;Database=reminders;Username=postgres;Password=postgres"
  schema-name = "public"
  table-name = "scheduled_reminders"
  auto-initialize = true
  command-timeout = 30s
}
```

```csharp
.WithReminders("reminder-host", reminders => reminders
    .WithPostgreSqlStorageFromConfig())
```

### MySQL Storage

Import `Akka.Reminders.MySql.Hosting` and pass a MySqlConnector connection string that selects an existing database.
The provider uses MySQL 8.0.19 or later with InnoDB. It creates the `scheduled_reminders` table on first use by default.

```csharp
.WithReminders("reminder-host", reminders => reminders
    .WithMySqlStorage(connectionString, tableName: "scheduled_reminders", autoInitialize: false))
```

You can also pass `MySqlReminderStorageSettings` from `Akka.Reminders.MySql.Configuration` or load HOCON
with `.WithMySqlStorageFromConfig()`. The following example shows the defaults and reads credentials from the environment.

```hocon
akka.reminders.mysql {
  connection-string = ${MYSQL_CONNECTION_STRING}
  table-name = "scheduled_reminders"
  auto-initialize = true
  command-timeout = 30s
}
```

The legacy Akka.Persistence.MySql setting `connection-timeout` is accepted as a fallback for `command-timeout`.
Set the connection opening timeout in the MySqlConnector connection string. The Reminders provider needs no
journal, snapshot, or metadata tables.

The provider sets `UseAffectedRows=false` for its connections so that replaying a completed reminder
counts as a match even when the stored values are unchanged. A missing occurrence still fails the batch.
Failure reasons are limited to 65,535 UTF-8 bytes. Longer reasons are truncated at a complete Unicode
code point so the retry can still be saved.

For PlanetScale with safe migrations, apply the [MySQL schema](https://github.com/akkadotnet/akka.net/blob/dev/src/contrib/reminders/Akka.Reminders.MySql/Scripts/MySql-Create.sql)
on a development branch and deploy it before starting the scheduler. Set `auto-initialize = false` to skip all DDL.
The table uses no foreign keys, triggers, or stored procedures. Use a writable endpoint and keep the reminders
table in an unsharded keyspace so a scheduler batch can commit atomically across entities.

The region, entity ID and reminder key each allow 255 Unicode code points. The binary collation preserves
case, accents and trailing spaces. An auto-incrementing `BIGINT` primary key keeps InnoDB secondary indexes small.
A unique index on the region, entity ID, reminder key and original due time identifies each occurrence.
That index requires InnoDB's 3,072-byte index limit (default 16 KiB pages).
UTC instants are stored as .NET ticks to preserve occurrence identity down to 100 nanoseconds.

### SQLite Storage

`using Akka.Reminders.Sqlite.Hosting;`

The `WithSqliteStorage` extension method configures SQLite as the reminder storage backend:

```csharp
.WithReminders("reminder-host", reminders => reminders
    .WithSqliteStorage(
        connectionString: "Data Source=reminders.db;Mode=ReadWriteCreate;Cache=Shared",
        tableName: "akka_reminders",
        autoInitialize: true))
```

**Parameters:**
- `connectionString`: SQLite connection string
- `tableName`: Table name for reminders (default: "scheduled_reminders")
- `autoInitialize`: Auto-create table if missing (default: true)

**Manual Schema Setup:**

📄 [SQLite Schema Script](https://github.com/akkadotnet/akka.net/blob/dev/src/contrib/reminders/Akka.Reminders.Sqlite/Scripts/Sqlite-Create.sql)

### In-Memory Storage

For development and testing, use the built-in in-memory storage:

```csharp
// Explicit convenience method (recommended)
.WithReminders("reminder-host", reminders => reminders
    .WithInMemoryStorage())

// Or manually instantiate
.WithReminders("reminder-host", reminders => reminders
    .WithStorage(_ => new InMemoryReminderStorage()))
```

> ⚠️ **Warning:** In-memory storage is not durable and should only be used for development/testing.
>
> 💡 **Tip:** For unit tests, consider using `WithLocalReminders()` instead for instant startup without cluster bootstrap delays. See the [Testing](#testing) section for details.

### Reminder Settings

Configure reminder behavior and performance characteristics:

```csharp
.WithReminders("reminder-host", reminders => reminders
    .WithSqlServerStorage(connectionString: "...")
    .WithSettings(new ReminderSettings
    {
        // Maximum time drift allowed before immediate delivery
        MaxSlippage = TimeSpan.FromSeconds(5),

        // Timeout for storage operations
        StorageTimeout = TimeSpan.FromSeconds(5),

        // How frequently to prune completed/cancelled reminders
        PruneInterval = TimeSpan.FromHours(12),

        // Age threshold for pruning reminders
        PruneOlderThan = TimeSpan.FromDays(30),

        // Maximum delivery attempts before marking as permanently failed
        // Applies to both infrastructure failures and ack timeouts
        MaxDeliveryAttempts = 10,

        // Default window an occurrence stays actionable after its due time.
        // null (default) = no deadline: retries continue until MaxDeliveryAttempts.
        // Strongly recommended to set this so stale reminders expire instead of replaying.
        DefaultMaxDeliveryWindow = TimeSpan.FromHours(24),

        // Maximum reminders fetched per batch (limits query size under load)
        MaxBatchSize = 1000,

        // Maximum reminders delivered before writes are attempted.
        // Lower values reduce duplicate blast radius during write outages.
        DeliveryCommitChunkSize = 100,

        // Base delay for exponential backoff on nacks, missing shard regions, and later ack timeouts
        // Retries are also bounded by each occurrence's delivery deadline.
        RetryBackoffBase = TimeSpan.FromSeconds(60),

        // Cap on exponential backoff to prevent absurdly long intervals
        MaxRetryBackoff = TimeSpan.FromMinutes(10),

        // How long to wait for a recipient ack before retrying delivery.
        // This also controls the Deadline on delivered ReminderEnvelope<T> messages —
        // when another retry is possible, the envelope deadline equals the ack timeout
        // so recipients know when this attempt can time out.
        AckTimeout = TimeSpan.FromSeconds(10),

        // Fixed delay when the initial attempt times out, including timeouts found at startup
        AckTimeoutRedeliveryDelay = TimeSpan.FromSeconds(2)
    }))
```

> ⚠️ **Warning:** By default a reminder has **no delivery deadline** — it is retried until `MaxDeliveryAttempts` is exhausted, no matter how far past its due time it drifts. After a restart, upgrade, or prolonged outage this can cause a large backlog of stale reminders to fire at once. Set `DefaultMaxDeliveryWindow` (or pass `maxDeliveryWindow` per call) to how long a reminder stays actionable after its due time — for example 24 hours — so overdue occurrences expire instead of replaying.

## Usage Examples

### Health Check Pattern

```csharp
public class HealthCheckActor : ReceiveActor
{
    private readonly IReminderClient _reminders;

    public HealthCheckActor(string entityId)
    {
        _reminders = Context.System.ReminderClient()
            .CreateClient("health-checks", entityId);

        ReceiveAsync<Initialize>(async _ =>
        {
            // Schedule health check every 5 minutes
            await _reminders.ScheduleRecurringReminderAsync(
                new ReminderKey("health-check"),
                DateTimeOffset.UtcNow.AddMinutes(5),
                TimeSpan.FromMinutes(5),
                new PerformHealthCheck());
        });

        ReceiveAsync<ReminderEnvelope<PerformHealthCheck>>(async envelope =>
        {
            if (envelope.Deadline.IsExpired())
            {
                await _reminders.AckAsync(envelope);
                return;
            }

            var isHealthy = await CheckHealth();
            if (!isHealthy)
            {
                Self.Tell(new Restart());
            }

            await _reminders.AckAsync(envelope);
        });
    }
}
```

### Delayed Order Processing

```csharp
public class OrderActor : ReceiveActor
{
    private readonly IReminderClient _reminders;

    public OrderActor(string orderId)
    {
        _reminders = Context.System.ReminderClient()
            .CreateClient("orders", orderId);

        ReceiveAsync<PlaceOrder>(async order =>
        {
            await ProcessOrder(order);

            // Schedule payment check in 24 hours
            await _reminders.ScheduleSingleReminderAsync(
                new ReminderKey("payment-check"),
                DateTimeOffset.UtcNow.AddHours(24),
                new CheckPayment());
        });

        ReceiveAsync<ReminderEnvelope<CheckPayment>>(async envelope =>
        {
            if (envelope.Deadline.IsExpired())
            {
                await _reminders.AckAsync(envelope);
                return;
            }

            if (!await PaymentReceived())
            {
                Self.Tell(new CancelOrder());
            }

            await _reminders.AckAsync(envelope);
        });
    }
}
```

## API Reference

### IReminderClient

The `IReminderClient` interface provides the primary API for scheduling and managing reminders:

```csharp
// Get client instance for an entity
var extension = Context.System.ReminderClient();
var client = extension.CreateClient("shard-region-name", "entity-id");
```

#### Schedule Single Reminder
```csharp
Task<ReminderScheduled> ScheduleSingleReminderAsync(
    ReminderKey key,
    DateTimeOffset when,
    object message,
    TimeSpan? maxDeliveryWindow = null,
    CancellationToken cancellationToken = default)
```

Schedules a one-time reminder that fires at the specified time. When `maxDeliveryWindow` is provided,
the occurrence expires after `when + maxDeliveryWindow` and will not be retried beyond that deadline.

#### Schedule Recurring Reminder
```csharp
Task<ReminderScheduled> ScheduleRecurringReminderAsync(
    ReminderKey key,
    DateTimeOffset firstOccurrence,
    TimeSpan interval,
    object message,
    TimeSpan? maxDeliveryWindow = null,
    CancellationToken cancellationToken = default)
```

Schedules a recurring reminder that fires repeatedly at the specified interval. Recurring reminders are
latest-only: each occurrence expires when a later occurrence is delivered or the next one becomes due, or sooner if `maxDeliveryWindow`
produces an earlier deadline.

#### Cancel Reminder
```csharp
Task<ReminderCancelled> CancelReminderAsync(
    ReminderKey key,
    CancellationToken cancellationToken = default)
```

Cancels a specific reminder by key.

#### Cancel All Reminders
```csharp
Task<RemindersCancelled> CancelAllRemindersAsync(
    CancellationToken cancellationToken = default)
```

Cancels all reminders for the current entity.

#### List Reminders
```csharp
Task<FetchedReminders> ListRemindersAsync(
    CancellationToken cancellationToken = default)
```

Lists all active reminders for the current entity.

#### Acknowledge Reminder
```csharp
Task<ReminderAckResponse> AckAsync(
    ReminderEnvelope envelope,
    CancellationToken cancellationToken = default)
```

Acknowledges receipt of a delivered reminder. Call it after processing the `ReminderEnvelope<T>`.
If the acknowledgement did not reach storage, the scheduler can retry after `AckTimeout` plus the
applicable retry delay, subject to the attempt limit and occurrence deadline.

#### Reject Reminder

```csharp
var nack = await client.NackAsync(envelope, "Downstream service was unavailable");
if (nack.ResponseCode == ReminderNackResponseCode.RetryScheduled)
{
    Log.Info("Retry {0} is scheduled for {1}", nack.AttemptCount, nack.NextAttemptAtUtc);
}
```

`NackAsync` uses the current retry budget, deadline, and exponential backoff.
It returns `Failed` or `Expired` when the occurrence cannot retry.

#### Get Occurrence Status

```csharp
var status = await client.GetOccurrenceStatusAsync(
    envelope.Key,
    envelope.DueTimeUtc);
```

The status query returns terminal rows until normal pruning removes them.
Status queries require no additional columns beyond the standard reminder schema.

For 0.7 recurring reminders, custom storage providers must implement `IConditionalReminderMutationStorage` and
honor the insert-only successors and active-only completions in `ReminderMutationBatch` atomically. Existing
`IReminderStorage` providers continue to support one-off reminders. Providers should also implement
`IConditionalReminderRetryStorage`, so a retry cannot overwrite an acknowledgement or cancellation that commits
while the retry is being written. See [the storage contract](https://github.com/akkadotnet/akka.net/blob/dev/src/contrib/reminders/docs/design/failure-modes.md#custom-storage-providers).

The new delivery-control messages use new serializer manifests. Upgrade the
reminder scheduler before a consumer calls this API. A 0.6 scheduler cannot
read the 0.7 negative acknowledgement or status messages.
Custom providers must implement the new `IReminderStorage` query operations.

`MaxDeliveryAttempts` applies to one occurrence. A recurring reminder creates a
new occurrence with a new retry budget. A failed occurrence does not disable the recurring reminder.

### SQL write cancellation

The SQL providers throw `OperationCanceledException` when cancellation interrupts a write.
A batch of acknowledgements can commit in separate transactions. If cancellation occurs after
the first result, `AcknowledgeRemindersAsync` returns one result per input in order. It keeps
confirmed results and reports `Error` for the remaining rows. A cancelled commit can still
have reached the database. Check the occurrence status before retrying an uncertain write.

### Acknowledgement Protocol

Reminders are wrapped in `ReminderEnvelope<T>` before delivery. The envelope carries the original payload alongside the `ReminderEntity`, `ReminderKey`, occurrence `DueTimeUtc`, and a non-null `Deadline` value object.

The `Deadline` tells the recipient how long the current delivery is relevant:

- **When another timeout retry is possible** (attempts remain and the applicable delay fits within the occurrence deadline), the envelope deadline equals `now + AckTimeout`.
- **When this is the final attempt** (max attempts reached, or backoff would exceed the occurrence deadline): the deadline equals the occurrence-level delivery deadline.
- **When there is no occurrence deadline and no more retries**: the deadline is `ReminderDeadline.Infinite`.

Use `envelope.Deadline.TimeRemaining()` to know how long you have, or `envelope.Deadline.IsExpired()` to check whether a new delivery has likely already replaced this one.

**Receiving and acknowledging a reminder:**

```csharp
ReceiveAsync<ReminderEnvelope<DoSomething>>(async envelope =>
{
    // Drop stale work before doing side effects.
    if (envelope.Deadline.IsExpired())
    {
        await _reminders.AckAsync(envelope);
        return;
    }

    // Process the reminder payload first (idempotently).
    // Use DueTimeUtc as your occurrence identity for dedupe.
    await DoWork(envelope.Message);

    // Then acknowledge. If this fails, the reminder is retried.
    var ack = await _reminders.AckAsync(envelope);
    if (ack.ResponseCode != ReminderAckResponseCode.Success)
    {
        // Log the failure. The scheduler can retry after the ack deadline and redelivery delay.
        Log.Warning("Ack failed: {0}", ack.Message);
    }
});
```

**What happens on each outcome:**

| Outcome | Scheduler behavior |
|---------|-------------------|
| `AckAsync` succeeds | Current occurrence marked Delivered |
| `NackAsync` succeeds | Current attempt fails and the normal retry policy runs immediately |
| A delivery remains unacknowledged | After `AckTimeout` (10s by default), the scheduler applies the timeout retry delay, within the attempt limit and occurrence deadline |
| Retry attempts exhausted (`MaxDeliveryAttempts`) | Reminder marked Failed |
| Reminder exceeds its deadline | Reminder marked Expired and will not be retried |
| Ack received for a stale or superseded occurrence | Scheduler returns `NotFound`; the ack is a harmless no-op |

The timeout retry delay is `AckTimeoutRedeliveryDelay` (2s by default) when the initial attempt
times out. A timeout on any later attempt uses `RetryBackoffBase` and `MaxRetryBackoff`. The backoff
uses the occurrence's prior failed attempt count, including nacks and missing shard regions.

Because duplicates are possible whenever an ack is lost or times out, **consumers must be idempotent**.
For recurring reminders, dedupe by `(ReminderEntity, ReminderKey, DueTimeUtc)`.

### One-off reminders that must keep retrying

Opt in per reminder when delivery failures must not exhaust the attempt budget:

```csharp
var scheduled = await client.ScheduleSingleReminderAsync(
    new ReminderKey("pending-work"),
    dueAt,
    new ProcessPendingWork(workId),
    retryPolicy: ReminderRetryPolicy.UntilAcknowledged,
    ct: cancellationToken);

if (scheduled.ResponseCode != ReminderScheduleResponseCode.Success)
{
    // Acceptance is unknown on timeout/storage error; retry scheduling according to application policy.
    throw new InvalidOperationException(scheduled.Message);
}
```

The existing overload retains `MaxDeliveryAttempts`. `UntilAcknowledged` is supported for one-off
reminders and uses the same retry delays. After repeated timeouts reach the cap, each new attempt
is due after the previous attempt's `AckTimeout` plus `MaxRetryBackoff`. The policy survives
scheduler restarts and singleton handoff. Consumers must remain idempotent.

**Delivery windows still apply.** Passing `maxDeliveryWindow: null` inherits
`DefaultMaxDeliveryWindow`. For indefinite retries, leave both unset. Explicit cancellation or
replacement also ends the old registration. Recurring reminders retain their existing per-occurrence
budget and latest-only deadlines.

The original `DueTimeUtc` remains fixed, while `When` moves to the next retry time. An old occurrence
does not block newer deliveries while waiting for an acknowledgement. Attempt counts saturate at
`Int32.MaxValue`; backoff remains capped. Permanently broken work can therefore remain active
indefinitely and consume retry capacity until repaired or cancelled.

Pruning only deletes completed rows, using their completion time. Active `Pending` and `AwaitingAck`
rows survive pruning regardless of their original due time. Completion includes intentional
cancellation and expiry as well as acknowledgement. The default completed-row retention is 12 days.

#### Upgrade before enabling the policy

Upgrade every node that can host the reminder scheduler, and nodes receiving schedule responses or
reminder listings, before using this policy. Default-policy messages keep their existing manifests
and wire layouts. Opted-in schedules, responses, and listings use `sr2`, `rsd2`, and `rfe2` respectively;
older readers reject these manifests. An older scheduler must not take over while opted-in rows
exist: it does not understand their policy and can exhaust their attempts.

Built-in SQL providers add an integer retry-policy column, defaulting existing rows to zero
(`UseConfiguredAttemptLimit`). With `AutoInitialize = true`, the provider adds it automatically.
With initialization disabled, apply the [retry policy migration](../docs/migrations/retry-policy/README.md)
before starting any SQL provider, even if all reminders use the configured attempt limit.

Custom storage providers must preserve `ScheduledReminder.RetryPolicy` through scheduling, mutation
commits and every occurrence read, respect retry times even inside read-ahead slippage, and implement `IReminderRetryPolicyStorage`. Unsupported providers
reject the policy before scheduling. Forwarding providers must preserve the field and capability.
Custom clients can implement `IReminderRetryPolicyClient`; the extension overload rejects unsupported
clients instead of silently falling back to a bounded budget. Existing client and storage interfaces
retain their required members.

### Response Codes

**ReminderScheduleResponseCode:**
- `Success`: Reminder scheduled successfully
- `ShardRegionNotFound`: The scheduler's node neither hosts the target shard region nor has a proxy for it
- `Error`: Unexpected error occurred
- `InvalidKey`: The storage provider rejected the key length. The client throws `ArgumentException` for this reply.

**ReminderCancelResponseCode:**
- `Success`: Reminder(s) cancelled successfully
- `NotFound`: Reminder not found
- `Error`: Unexpected error occurred

### Reminder States

Reminders progress through the following states:
- **Pending**: Scheduled but not yet delivered
- **AwaitingAck**: Delivered via `Tell`; waiting for recipient to call `AckAsync`
- **Delivered**: Recipient acknowledged the occurrence
- **Failed**: Permanently failed after `MaxDeliveryAttempts` exhausted
- **Expired**: Deadline passed before the occurrence could be successfully acknowledged
- **Cancelled**: Manually cancelled by user

## Testing

### Local Reminders for Fast Testing

`WithLocalReminders()` runs the scheduler as a regular actor, without a cluster. It delivers through `TestShardRegionResolver` by default, which, despite its name, is also meant for single-node, non-sharded applications.

In an application, start your actors first and look them up in the resolver. Configure durable storage with `WithStorage` too, since the default is in-memory:

```csharp
builder
    .WithActors((system, registry) =>
        registry.Register<BillingActor>(system.ActorOf(Props.Create<BillingActor>(), "billing")))
    .WithLocalReminders(reminders => reminders
        .WithResolver(system => new TestShardRegionResolver(new Dictionary<string, IActorRef>
        {
            ["billing-shard"] = ActorRegistry.For(system).Get<BillingActor>()
        })));
```

For unit and integration tests, use `WithLocalReminders()` to avoid the 30+ second ClusterSingleton bootstrap delay:

```csharp
using Akka.Hosting;
using Akka.Reminders;
using Akka.Reminders.Sharding;

public class ReminderTests : Akka.Hosting.TestKit.TestKit
{
    private readonly TestShardRegionResolver _resolver = new();

    protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
    {
        // Configure local reminders - starts instantly without cluster
        builder.WithLocalReminders(reminders => reminders
            .WithInMemoryStorage()
            .WithResolver(_ => _resolver)
            .WithSettings(new ReminderSettings
            {
                MaxSlippage = TimeSpan.FromMilliseconds(100),
                MaxDeliveryAttempts = 3
            }));
    }

    [Fact]
    public async Task Reminder_ShouldDeliver_ToRegisteredShardRegion()
    {
        // Arrange
        var targetActor = CreateTestProbe("billing-actor");
        _resolver.RegisterShardRegion("billing-shard", targetActor);

        var client = Sys.ReminderClient().CreateClient("billing-shard", "customer-123");

        // Act - Schedule reminder
        await client.ScheduleSingleReminderAsync(
            new ReminderKey("retry-payment"),
            DateTimeOffset.UtcNow.AddMilliseconds(200),
            new PaymentRetry());

        // Assert - Reminder delivered wrapped in ReminderEnvelope
        var reminderEnvelope = await targetActor.ExpectMsgAsync<ReminderEnvelope<PaymentRetry>>(TimeSpan.FromSeconds(2));
        Assert.Equal("customer-123", reminderEnvelope.Entity.EntityId);
    }
}
```

**Key Differences:**

| Feature | `WithReminders()` (Clustered) | `WithLocalReminders()` (Local) |
|---------|-------------------------------|----------------------------------|
| **Startup Time** | 30+ seconds (ClusterSingleton bootstrap) | Instant (regular actor) |
| **Clustering** | Required | Not required |
| **Shard Resolver** | Uses real ClusterSharding | Manual registration via `TestShardRegionResolver` |
| **Storage** | Configurable (SQL, in-memory) | Defaults to in-memory |
| **Use Case** | Clustered, sharded deployments | Single-node, non-sharded applications and tests |

**Why Use Local Reminders?**

- ✅ **No Cluster Bootstrap Delay**: Tests start instantly
- ✅ **Simple Setup**: Register test probes as shard regions
- ✅ **Full Functionality**: All reminder features work in local mode
- ✅ **Better Test Isolation**: No shared cluster state between tests

### Time-Based Testing with TestScheduler

Akka.Reminders uses the `ITimeProvider` abstraction (mapped to `IScheduler`) for time operations, making it fully testable with `TestScheduler`:

```csharp
[Fact]
public async Task Reminder_should_fire_at_scheduled_time()
{
    // Arrange
    var testScheduler = new TestScheduler();
    var system = ActorSystem.Create("test", config);

    // Schedule reminder
    var reminderTime = testScheduler.Now.AddMinutes(5);
    await client.ScheduleSingleReminderAsync(
        new ReminderKey("test"),
        reminderTime,
        new TestMessage());

    // Act - Advance time
    testScheduler.Advance(TimeSpan.FromMinutes(5));

    // Assert - Reminder fires (wrapped in ReminderEnvelope)
    testProbe.ExpectMsg<ReminderEnvelope<TestMessage>>();
}
```

## Native AOT

Local mode (`WithLocalReminders`) works under .NET Native AOT. All five packages are marked `IsAotCompatible` and produce no trim or AOT warnings of their own. The repository's AOT canary ([src/aot/Akka.Reminders.AOT.App](https://github.com/akkadotnet/akka.net/tree/dev/src/contrib/reminders/src/aot/Akka.Reminders.AOT.App)) has an independent `Native AOT canary (linux-x64)` CI job: it publishes with `PublishAot`, schedules, delivers and acks reminders with in-memory and SQLite storage, and restarts to deliver a reminder restored from the SQLite file.

Clustered mode (`WithReminders`, which runs the scheduler as a cluster singleton and delivers through Cluster.Sharding) is **not supported** under Native AOT yet, because Akka.Cluster itself is not AOT-ready in Akka.NET 1.6.

Start with the [Akka.NET v1.6 getting started guide](https://github.com/akkadotnet/akka.net/blob/1.6.0-beta3/GETTING_STARTED_V1.6.md), also linked from Akka.NET's 1.6 release notes. Its [Native AOT](https://github.com/akkadotnet/akka.net/blob/1.6.0-beta3/GETTING_STARTED_V1.6.md#native-aot-and-trimming) and [source-generated serializer](https://github.com/akkadotnet/akka.net/blob/1.6.0-beta3/GETTING_STARTED_V1.6.md#source-generated-serializer-akkaserializationv2) sections explain the runtime and serialization setup.

### Register your message types

The scheduler delivers each reminder as a `ReminderEnvelope<T>`, where `T` is the runtime type of the message. On the JIT it builds that type by reflection. Native AOT cannot, so register every message type you schedule:

```csharp
builder
    .WithCustomSerializer("billing", [typeof(PaymentRetry)], system => new BillingSerializer(system))
    .WithLocalReminders(reminders => reminders
        .WithReminderMessage<PaymentRetry>()
        .WithStorage(system => new SqliteReminderStorage(
            SqliteReminderStorageSettings.Create("Data Source=reminders.db"), system))
        .WithResolver(_ => resolver));
```

- Register the exact runtime type. A registration for a base type does not cover subclasses.
- This also covers reminders restored from storage after a restart, which no code in the new process ever scheduled.
- If a type is not registered, `ScheduleSingleReminderAsync` and `ScheduleRecurringReminderAsync` return `ReminderScheduleResponseCode.Error` with a message that names the type and the `WithReminderMessage<T>()` call, and nothing is stored. A stored reminder whose type is not registered logs an error at delivery and follows the normal ack-timeout retry path.
- On the JIT, registration is optional and changes nothing: unregistered types still go through reflection.
- Outside Akka.Hosting, call `ReminderMessageTypes.Register<PaymentRetry>()` at startup. Registration is process-wide and safe to repeat.

### Use an AOT-compatible payload serializer

Akka.NET turns its `Akka.DynamicTypeLoading` feature switch off for AOT publishes. **Reflection-based serializers do not work under Native AOT**, including Akka.NET's default Newtonsoft.Json fallback, which is unavailable with the switch off. SQL storage serializes each reminder's payload through Akka.NET serialization; in-memory storage does not serialize payloads.

For durable storage, use one of these options:

- Akka.NET 1.6's source-generated serializer in `Akka.Serialization.V2`, which generates MessagePack serialization code at compile time.
- An AOT-compatible built-in Akka.NET serializer, where it supports your payload type.
- An AOT-compatible custom serializer, registered with `WithCustomSerializer` as in the example above. For example, a `SerializerWithStringManifest` implementation can map stable manifest strings to generated Protobuf parsers explicitly.

Using `SerializerWithStringManifest` or Protobuf alone is not sufficient: the implementation must avoid runtime type discovery and code generation. Resolve manifests explicitly instead of relying on `Type.GetType` to reconstruct a payload type.

`WithReminderMessage<T>()` only registers the `ReminderEnvelope<T>` factory. It does not register a payload serializer or change the serializer ID, manifest, or bytes of existing stored reminders.

**Check existing stored reminders before switching to Native AOT.** The 1.5-to-1.6 read compatibility applies to the ordinary JIT runtime with dynamic type loading enabled. Old rows written through the JSON fallback are not automatically readable under AOT. Provide an AOT-compatible reader for their existing serializer IDs, manifests, and payload format, or migrate them before switching the store to Native AOT. Registering a different serializer for future writes does not migrate old rows.

To test this behavior on the JIT before you publish, turn the switch off in your project file:

```xml
<ItemGroup>
  <RuntimeHostConfigurationOption Include="Akka.DynamicTypeLoading" Value="false" Trim="true" />
</ItemGroup>
```

### Environment notes

- **SQL Server**: `Microsoft.Data.SqlClient` needs `<InvariantGlobalization>false</InvariantGlobalization>` under Native AOT.
- **Expected warnings**: an AOT publish reports about 70 trim/AOT warnings from Akka.Remote, Akka.Cluster, Akka.DistributedData and Akka.Persistence. They appear because this package references Akka.Cluster.Hosting; local mode does not reach that code. [src/aot/Akka.Reminders.AOT.App/aot-warnings.baseline.txt](https://github.com/akkadotnet/akka.net/blob/dev/src/contrib/reminders/src/aot/Akka.Reminders.AOT.App/aot-warnings.baseline.txt) lists them.

## Architecture

### Components

- **ReminderScheduler**: Cluster singleton actor that manages reminder scheduling and delivery
- **ReminderClient**: Client API for scheduling and managing reminders
- **ReminderClientExtension**: ActorSystem extension for accessing the reminder system
- **IReminderStorage**: Pluggable storage abstraction for persistence backends
- **IShardRegionResolver**: Resolves shard region names to actor references

### Message Flow

1. Entity actor requests reminder via `IReminderClient`
2. The client routes the request to the singleton proxy or, with distributed writes, to the local writer
3. Reminder persisted to storage backend
4. Scheduler tracks next due reminder time
5. When due, the scheduler persists the occurrence's delivery state (and any next recurring occurrence) before sending
6. Message wrapped in `ReminderEnvelope<T>` and delivered to the target shard region via `Tell`
7. Recipient calls `IReminderClient.AckAsync(envelope)` to confirm receipt for that specific `DueTimeUtc`
8. If the ack times out, delivery retries after `AckTimeoutRedeliveryDelay` on the initial attempt and capped exponential backoff on later attempts, while the budget and occurrence deadline allow
9. Recurring reminders are latest-only; older occurrences expire when a later occurrence is delivered or the next one becomes due
10. Completed/cancelled/expired reminders are pruned periodically based on PruneInterval setting

### Reliability Features

- **At-least-once delivery with acknowledgement**: Reminders are wrapped in `ReminderEnvelope<T>` and delivered via `Tell`. Recipients call `IReminderClient.AckAsync(envelope)` to confirm receipt. Unacknowledged reminders retry until they expire or exhaust attempts. Consumers must be idempotent.
- **Durable persistence**: Reminders survive actor restarts and cluster failures
- **Deadline-bounded retries**: All retry paths respect the occurrence's absolute delivery deadline.
- **Cluster singleton**: Single scheduler instance with automatic failover
- **Occurrence identity**: Reminders track delivery attempts, deadlines, and due-time identity per occurrence
- **Periodic pruning**: Automatic cleanup of old completed/cancelled reminders
- **Write circuit breaker**: Automatically pauses batch delivery when database writes fail, probing with a single reminder until writes recover. Prevents duplicate delivery storms during database outages.
- **Bounded first-failure blast radius**: Interleaved deliver/persist chunking caps duplicate deliveries on the first failed tick to `DeliveryCommitChunkSize`.

For a detailed analysis of failure modes and design trade-offs, see [Failure Modes and Design Decisions](https://github.com/akkadotnet/akka.net/blob/dev/src/contrib/reminders/docs/design/failure-modes.md).

## Design Documents

- [Failure Modes and Design Decisions](https://github.com/akkadotnet/akka.net/blob/dev/src/contrib/reminders/docs/design/failure-modes.md) - Delivery semantics, threat model, circuit breaker design, and accepted trade-offs

## Building from Source

```bash
# Restore tools
dotnet tool restore

# Build
dotnet build

# Run tests
dotnet test

# Pack NuGet package
dotnet pack -c Release
```

## Contributing

Contributions are welcome! Please ensure:
- All tests pass
- Code follows existing style
- New features include tests
- Public APIs are documented

## License

Apache 2.0 License - see LICENSE file for details.
