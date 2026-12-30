# Scheduler scope migration

This upgrade adds a nullable `scope` column (`Scope` on SQL Server) and a
due-work index to the existing reminder table. The occurrence key, region
name, completion status and wire format stay unchanged. There is no backfill.

With `AutoInitialize` enabled, the SQL providers upgrade the table on first
use. Allow the storage account to alter the table and create indexes. On
large tables, plan for the cost of building the index.

With `AutoInitialize` disabled, the single scheduler can still use an older
table. `WithScheduler` requires the new column. Apply the script for your
provider before starting scoped schedulers. Adjust identifiers for your
configured schema and table.

- [PostgreSQL](postgresql.sql) and [SQL Server](sql-server.sql) check for existing objects.
- [SQLite](sqlite.sql) is a one-time migration. Check `PRAGMA table_info(scheduled_reminders)` first.
- [MySQL](mysql.sql) is a one-time migration. Check `SHOW COLUMNS FROM scheduled_reminders LIKE 'scope'` first.

## Ownership and compatibility

A new occurrence for a mapped region stores the child role. Unmapped
occurrences and existing rows keep a null scope. A null row is processed
by the child assigned to its region, or by the default scheduler if the
region is unmapped. Updates preserve ownership. A non-null row requires
both the matching role and region. Drain or migrate these rows before
renaming a role, moving a mapped region, or removing its scheduler.

The additive schema accepts writes from older versions. An older scheduler
still scans the entire table for deliveries, retries, expiry and cleanup.
Do not activate child schedulers while such a scheduler can run against the
same table. If a coordinated switch is unavailable, leave the application
in single-scheduler mode. Older clients can address the upgraded default
singleton, which forwards mapped commands to the appropriate child.
