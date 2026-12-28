---
uid: reminders-storage
title: Akka.Reminders Storage - SQL Server, PostgreSQL, MySQL and SQLite
---

# Choosing and Configuring Reminder Storage

Reminders only survive restarts if they live somewhere other than memory. Akka.Reminders stores them in one SQL table that you own: one row per reminder occurrence, indexed by due time so the scheduler can find the next batch of due work quickly.

That table is not an Akka.Persistence journal. A journal is append-only, while reminder rows are updated as they move from pending to delivered and pruned once they're done. That's why Akka.Reminders has its own storage providers instead of reusing your persistence plugin.

## Which Backend Should You Use?

Use the database you already operate. All four SQL providers support the same features:

| Backend | Package | Use it when | Default location |
|---|---|---|---|
| SQL Server | `Akka.Reminders.SqlServer` | You run SQL Server or Azure SQL | Schema `reminders`, table `scheduled_reminders` |
| PostgreSQL | `Akka.Reminders.PostgreSql` | You run PostgreSQL | Schema `reminders`, table `scheduled_reminders` |
| MySQL | `Akka.Reminders.MySql` | You run MySQL 8.0.19 or later | Table `scheduled_reminders` in the connection string's database |
| SQLite | `Akka.Reminders.Sqlite` | One process owns the reminders, such as a desktop app or a single-node service | Table `scheduled_reminders` |
| In-memory | `Akka.Reminders` | Tests and local experiments | Process memory |

`Akka.Reminders.MySql` ships starting with v1.5.77; the other providers are available since v1.5.75.

Give each cluster its own reminders table. The scheduler fetches every due row in its table, so two clusters sharing one table would each try to deliver the other's reminders and fail with missing shard regions.

> [!WARNING]
> If you call `WithReminders` without a storage method, the scheduler uses in-memory storage. Everything is lost when the scheduler's node restarts or the singleton moves. Always configure a SQL provider outside of tests.

Every provider shares these settings:

| Setting | Default | Meaning |
|---|---|---|
| `ConnectionString` | none, required | The ADO.NET connection string |
| `TableName` | `scheduled_reminders` | The reminders table |
| `SchemaName` | `reminders` | SQL Server and PostgreSQL only |
| `AutoInitialize` | `true` | Create the schema, table and indexes on first use |
| `CommandTimeout` | 30 seconds | Timeout for each SQL command |

## SQL Server

`WithSqlServerStorage` lives in the `Akka.Reminders.SqlServer.Hosting` namespace:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/ReminderStorageSamples.cs?name=sqlserver-storage)]

To set everything, including the command timeout, pass a `SqlServerReminderStorageSettings`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/ReminderStorageSamples.cs?name=sqlserver-settings)]

When a connection needs something a connection string can't carry, such as an Azure AD access token, pass a connection factory instead:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/ReminderStorageSamples.cs?name=sqlserver-connection-factory)]

The factory must return a new, unopened connection. The provider opens and disposes it, and calls the factory once per storage operation, so each call can fetch a fresh token. Set exactly one of `ConnectionString` or `ConnectionFactory` on the settings object, or the provider throws `ArgumentException` at startup.

SQL Server limits the shard region name, entity ID and reminder key to 255 UTF-16 code units each and 446 code units combined. When the provider creates the table, SQL Server warns that the declared key could exceed the maximum index key size. That warning is expected: the provider rejects any key over the 446-unit limit with an `ArgumentException` before it writes anything.

## PostgreSQL

`WithPostgreSqlStorage` lives in the `Akka.Reminders.PostgreSql.Hosting` namespace:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/ReminderStorageSamples.cs?name=postgresql-storage)]

PostgreSQL limits the shard region name, entity ID and reminder key to 255 characters each, measured in Unicode code points, and to 2,670 UTF-8 bytes combined. Three full-length ASCII keys fit.

The PostgreSQL provider can also read its settings from HOCON. See [HOCON Reference](#hocon-reference) for the keys:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/ReminderStorageSamples.cs?name=postgresql-hocon)]

## MySQL

`WithMySqlStorage` lives in the `Akka.Reminders.MySql.Hosting` namespace:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/ReminderStorageSamples.cs?name=mysql-storage)]

The MySQL provider has 4 requirements:

1. MySQL 8.0.19 or later, with the InnoDB engine and its default 16 KiB pages;
2. A MySqlConnector connection string that selects an existing database. The provider creates the table, not the database;
3. A writable endpoint. The provider sets `UseAffectedRows=false` on its own connections, so you don't need to; and
4. On PlanetScale or another sharded MySQL service, a reminders table that isn't split across shards, so one scheduler batch can commit atomically across entities. Apply the schema through your normal deploy request and set `autoInitialize: false`.

The table uses no foreign keys, triggers or stored procedures. The shard region name, entity ID and reminder key are limited to 255 Unicode code points each, compared with a binary collation, so case, accents and trailing spaces all count. `WithMySqlStorageFromConfig()` reads the `akka.reminders.mysql` HOCON section.

## SQLite

`WithSqliteStorage` lives in the `Akka.Reminders.Sqlite.Hosting` namespace:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/ReminderStorageSamples.cs?name=sqlite-storage)]

Use SQLite when one process owns the reminders file. That usually means `WithLocalReminders` on a single node, not a cluster where the scheduler singleton can move to another machine. The `With*Storage` helpers extend the `WithReminders` builder, so in local mode you create the storage yourself:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/ReminderStorageSamples.cs?name=sqlite-local-storage)]

SQLite has no key length limits.

## In-Memory Storage

In-memory storage keeps reminders in the scheduler's process and serializes nothing:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/ReminderStorageSamples.cs?name=in-memory-storage)]

Use it in tests (see <xref:reminders-testing>). Because it skips serialization, it won't catch a payload type that can't be serialized. Run at least one test against SQLite if you want that covered.

## Creating the Schema

Each SQL provider can create its own schema. With `autoInitialize` left at `true`, the provider creates the schema (SQL Server and PostgreSQL), the table and its indexes the first time it's used. On an older table it also adds the `retry_policy` column described below. That's convenient for development, but it means your application's database account needs DDL rights.

For production, we recommend applying the schema as part of your normal database migrations and setting `autoInitialize: false`. Then the application can run under an account that can read and write rows but can't change the schema.

Each provider package ships its creation script under `Scripts/` in the NuGet package. Use the script from the package version you deploy. The current scripts are:

* [SqlServer-Create.sql](https://github.com/akkadotnet/akka.net/blob/v1.5/src/contrib/reminders/Akka.Reminders.SqlServer/Scripts/SqlServer-Create.sql);
* [PostgreSql-Create.sql](https://github.com/akkadotnet/akka.net/blob/v1.5/src/contrib/reminders/Akka.Reminders.PostgreSql/Scripts/PostgreSql-Create.sql);
* [MySql-Create.sql](https://github.com/akkadotnet/akka.net/blob/v1.5/src/contrib/reminders/Akka.Reminders.MySql/Scripts/MySql-Create.sql); and
* [Sqlite-Create.sql](https://github.com/akkadotnet/akka.net/blob/v1.5/src/contrib/reminders/Akka.Reminders.Sqlite/Scripts/Sqlite-Create.sql).

The scripts are idempotent. If you change the schema or table name, change it in the script and in the storage settings, and keep the column types, keys and indexes as they are. The creation scripts don't upgrade an existing table; see [Upgrading a Table for Retry Policies](#upgrading-a-table-for-retry-policies).

### Using EF Core Migrations

If EF Core already manages your database, add the reminders table as a raw-SQL migration. You don't need an EF entity for it:

1. With no pending model changes, scaffold an empty migration:

   ```shell
   dotnet ef migrations add CreateReminderStorage
   ```

2. Copy the creation script for your provider into the migration project, as a C# raw string literal or an embedded resource, and call `migrationBuilder.Sql(...)` with its text in `Up`;
3. Apply the migration before the reminder scheduler starts; and
4. Configure the provider with `autoInitialize: false`, for example `WithSqlServerStorage(connectionString, autoInitialize: false)`, so EF Core owns the schema.

## Upgrading a Table for Retry Policies

v1.5.76 added a `retry_policy` column for `ReminderRetryPolicy.UntilAcknowledged` (see <xref:reminders-delivery>). Tables created by v1.5.75 or by `Aaron.Akka.Reminders` don't have it.

With `autoInitialize: true`, the provider adds the column itself. With `autoInitialize: false`, the old table keeps working for ordinary reminders, the provider logs a warning with a link to the upgrade steps, and any schedule call that asks for `UntilAcknowledged` returns `Error` until the column exists. It never quietly downgrades the request to the attempt-limited policy.

To add the column by hand:

1. Upgrade every node that can host the scheduler, and every node that receives schedule responses or reminder listings;
2. Back up the database, then stop every scheduler host and storage provider instance that uses it;
3. Run the matching script from the [retry-policy migration folder](https://github.com/akkadotnet/akka.net/tree/v1.5/src/contrib/reminders/docs/migrations/retry-policy). For SQLite, check that the column is missing first, because SQLite has no `ADD COLUMN IF NOT EXISTS`; and
4. Restart every scheduler host. Each provider instance caches what it found in the schema, so an instance that saw the old table keeps treating it as old until it's recreated.

The scripts add a non-null integer column with a default of 0, which keeps existing reminders on the attempt-limited policy. MySQL tables already include the column.

## HOCON Reference

Akka.Reminders itself has no HOCON settings. The PostgreSQL and MySQL providers can read their storage settings from HOCON through `WithPostgreSqlStorageFromConfig()` and `WithMySqlStorageFromConfig()`. Both methods also accept a different configuration path and a connection string that overrides the HOCON value.

These are the PostgreSQL keys and their defaults, apart from the connection string:

```hocon
akka.reminders.postgresql {
  connection-string = "Host=localhost;Database=app;Username=app;Password=..."
  schema-name = "reminders"
  table-name = "scheduled_reminders"
  auto-initialize = true
  command-timeout = 30s
}
```

The MySQL section has no `schema-name`. It also accepts the Akka.Persistence.MySql key `connection-timeout` as a fallback for `command-timeout`; set the connection opening timeout in the connection string instead:

```hocon
akka.reminders.mysql {
  connection-string = ${MYSQL_CONNECTION_STRING}
  table-name = "scheduled_reminders"
  auto-initialize = true
  command-timeout = 30s
}
```

## Further Reading

1. <xref:reminders-getting-started> - the full Akka.Hosting setup.
2. <xref:reminders-operations> - what happens when the database is slow or unavailable.
3. [Persistence with Akka.Hosting](../hosting/persistence.md) - for your journal and snapshot store, which are separate from reminder storage.
4. [Enabling retry-until-acknowledged on an existing database](https://github.com/akkadotnet/akka.net/blob/v1.5/src/contrib/reminders/docs/migrations/retry-policy/README.md) - the full upgrade procedure.
