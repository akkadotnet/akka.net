# Enabling retry-until-acknowledged on an existing database

The per-reminder `ReminderRetryPolicy.UntilAcknowledged` option uses a stored integer policy:
`0` means `UseConfiguredAttemptLimit` and `1` means `UntilAcknowledged`. Existing reminders keep
bounded delivery when the column is added.

All SQL schedulers require the retry policy column. With `AutoInitialize = true`,
the provider adds it on first use. With `AutoInitialize = false`, apply missing
migrations before starting the upgraded application. Check [scope](../scope/README.md)
and [revision](../revision/README.md) as well.

## Procedure for manually managed databases

1. Check the target table for `retry_policy` (`RetryPolicy` on SQL Server).
   Skip this migration if the column already exists. MySQL includes it in all released schemas.
2. Back up the database and follow your normal procedure for schema changes.
3. Select the script for the configured provider and review the target names.

   | Provider | Script | Default target | Custom configuration |
   | --- | --- | --- | --- |
   | SQL Server | [sql-server.sql](sql-server.sql) | `[reminders].[scheduled_reminders]` | Set `@SchemaName` and `@TableName` at the top. |
   | PostgreSQL | [postgresql.sql](postgresql.sql) | `"reminders"."scheduled_reminders"` | Replace the quoted schema and table identifiers. |
   | MySQL | [mysql.sql](mysql.sql) | `scheduled_reminders` | Replace the quoted table identifier. |
   | SQLite | [sqlite.sql](sqlite.sql) | `"scheduled_reminders"` | Replace the quoted table identifier and use the configured database file. |

4. For SQLite, check `PRAGMA table_info(scheduled_reminders)`. For MySQL, check
   `SHOW COLUMNS FROM scheduled_reminders LIKE 'retry_policy'`. Use your configured table name.
   Only run these scripts if the column is absent. The SQL Server and PostgreSQL
   scripts can be repeated safely.
5. Execute the matching script with your usual migration tool. The column defaults to
   `0`, preserving bounded delivery for existing reminders and inserts that omit the policy.
6. Start the upgraded providers. Upgrade all scheduler hosts and nodes that read
   opted-in responses or listings before enabling `UntilAcknowledged`.

## Compatibility and rollback

Older scheduler versions ignore the policy column and can exhaust delivery attempts for opted-in
reminders. **Do not let an older scheduler take over while opted-in reminders exist.** Opted-in wire
messages also require upgraded readers. Keep all potential scheduler hosts and policy-message readers
upgraded before enabling the feature; adding the column alone is insufficient.

If rollback to an older scheduler is required, first resolve the active opted-in reminders according
to application policy. Leaving the additive column in place preserves database compatibility, but it
does not make the older scheduler honor retry-until-acknowledged semantics.
