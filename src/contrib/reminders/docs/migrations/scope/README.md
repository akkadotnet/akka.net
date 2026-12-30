# Scheduler scope migration

This upgrade adds `scope NOT NULL DEFAULT 'default'` (`Scope` on SQL Server)
and a scoped due-work index to the existing reminder table. Keep the original
due-work index for older schedulers. The occurrence key, region name,
completion status and wire format stay unchanged.

With `AutoInitialize` enabled, the SQL providers upgrade the table on first
use. Allow the storage account to alter the table and create indexes. On
large tables, plan for the cost of building the index.

With `AutoInitialize` disabled, apply the script for your provider before
starting any scheduler, including a single default scheduler. Adjust identifiers
for your configured schema and table. Check [retry policy](../retry-policy/README.md)
and [revision](../revision/README.md) as well.

- [PostgreSQL](postgresql.sql) and [SQL Server](sql-server.sql) check for existing objects.
- [SQLite](sqlite.sql) is a one-time migration. Check `PRAGMA table_info(scheduled_reminders)` first.
- [MySQL](mysql.sql) is a one-time migration. Check `SHOW COLUMNS FROM scheduled_reminders LIKE 'scope'` first.

## Ownership and compatibility

The database assigns `'default'` to existing rows and inserts that omit
`scope`. This value is reserved, regardless of the default singleton's
cluster role. New occurrences for a mapped region store its child role.

Mappings route incoming commands. Polling, retries, expiry and cleanup use
the scope stored on each occurrence. Neither starting a scheduler nor
updating an existing occurrence changes that scope.

For example, if you map `invoices` to `billing`, the default scheduler keeps
delivering existing `invoices` reminders. The `billing` scheduler delivers new
occurrences. Keep the previous owner and its region or proxy available until
its work drains. To retire it earlier, stop the affected schedulers and
explicitly migrate the relevant rows, including completed occurrences that
might be scheduled again. Use the same mapping on every node.

The additive schema accepts writes from older versions. An older scheduler
still scans the entire table for deliveries, retries, expiry and cleanup.
Do not activate child schedulers while such a scheduler can run against the
same table. If a coordinated switch is unavailable, leave the application
in single-scheduler mode. Older clients can address the upgraded default
singleton, which forwards mapped commands to the appropriate child.
