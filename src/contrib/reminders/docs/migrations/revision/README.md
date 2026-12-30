# Upgrade SQL reminder revision tracking

Each occurrence has a revision on PostgreSQL, MySQL, SQL Server and SQLite.
This protects singleton scheduling as well as distributed writes. The primary
key, indexes, scheduler scope and payload stay unchanged.

## Apply the migration

With `AutoInitialize` enabled, the provider adds the column on first use.
If you manage the schema, apply the script for your database before
starting any scheduler. Adjust the identifiers for your reminder table.
Check [retry policy](../retry-policy/README.md) and [scope](../scope/README.md) as well.

- [PostgreSQL](postgresql.sql)
- [MySQL](mysql.sql) — check for the column before running the script.
- [SQL Server](sql-server.sql)
- [SQLite](sqlite.sql) — check for the column before running the script.

The column is `BIGINT NOT NULL DEFAULT 0` (`INTEGER` on SQLite). An upgrade
leaves existing occurrences at zero. New providers explicitly insert `1` and
increment the stored value on every replacement or retry. Inserting a
recurring successor leaves any existing occurrence untouched.

## Rolling upgrades

The revision column is required even when the singleton handles all writes.
Rows migrated from previous versions can still be updated by an older writer.
At revision zero the provider checks the scheduled time and attempt count
for pending retries or the acknowledgement deadline for delivered ones.
It also verifies that the revision is still zero. After the first replacement
or retry, the provider compares the expected state and revision.

An older writer can update a positive revision without incrementing it.
During a rolling upgrade keep writes routed through the singleton until
every direct writer and eligible singleton host has been upgraded. Enable
`WithDistributedWrites` on every eligible singleton host and on each node
that writes directly. Proxy-only clients can omit the option. Distributed
writes require the column and a shared PostgreSQL, MySQL or SQL Server
database. SQLite supports revision checks for singleton scheduling only.
