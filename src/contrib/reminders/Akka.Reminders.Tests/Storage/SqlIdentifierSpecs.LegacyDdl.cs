namespace Akka.Reminders.Tests.Storage;

public sealed partial class SqlIdentifierSpecs
{
    // The original auto-initialization SQL establishes the catalog names used by existing databases.
    private static string LegacyPostgreSqlDdl(string schemaName, string tableName)
    {
        var fullTableName = $"\"{schemaName}\".\"{tableName}\"";

        return $"""
            CREATE SCHEMA IF NOT EXISTS "{schemaName}";

            CREATE TABLE IF NOT EXISTS {fullTableName} (
                shard_region_name VARCHAR(255) NOT NULL,
                entity_id VARCHAR(255) NOT NULL,
                reminder_key VARCHAR(255) NOT NULL,
                when_utc TIMESTAMP WITH TIME ZONE NOT NULL,
                due_time_utc TIMESTAMP WITH TIME ZONE NOT NULL,
                repeat_interval_ticks BIGINT NULL,
                serializer_id INTEGER NOT NULL,
                manifest VARCHAR(500) NULL,
                payload BYTEA NOT NULL,
                attempt_count INTEGER NOT NULL DEFAULT 0,
                retry_policy INTEGER NOT NULL DEFAULT 0,
                last_failure_reason TEXT NULL,
                max_delivery_window_ticks BIGINT NULL,
                delivery_deadline_utc TIMESTAMP WITH TIME ZONE NULL,
                is_completed BOOLEAN NOT NULL DEFAULT FALSE,
                completed_at_utc TIMESTAMP WITH TIME ZONE NULL,
                completion_status VARCHAR(20) NOT NULL DEFAULT 'Pending',
                delivered_at_utc TIMESTAMP WITH TIME ZONE NULL,
                ack_deadline_utc TIMESTAMP WITH TIME ZONE NULL,

                CONSTRAINT pk_{tableName} PRIMARY KEY (shard_region_name, entity_id, reminder_key, due_time_utc)
            );

            ALTER TABLE {fullTableName} ADD COLUMN IF NOT EXISTS retry_policy INTEGER NOT NULL DEFAULT 0;

            CREATE INDEX IF NOT EXISTS ix_{tableName}_due_reminders
            ON {fullTableName} (when_utc, shard_region_name, entity_id)
            WHERE is_completed = FALSE AND completion_status = 'Pending';

            CREATE INDEX IF NOT EXISTS ix_{tableName}_cleanup
            ON {fullTableName} (completed_at_utc)
            WHERE is_completed = TRUE;

            CREATE INDEX IF NOT EXISTS ix_{tableName}_awaiting_ack
            ON {fullTableName} (ack_deadline_utc)
            WHERE completion_status = 'AwaitingAck' AND is_completed = FALSE;
            """;
    }

    private static string LegacySqlServerDdl(string schemaName, string tableName)
    {
        var fullTableName = $"[{schemaName}].[{tableName}]";

        return $"""
            IF NOT EXISTS (SELECT * FROM sys.schemas WHERE name = '{schemaName}')
            BEGIN
                EXEC('CREATE SCHEMA [{schemaName}]')
            END

            IF NOT EXISTS (SELECT * FROM sys.tables t
                          JOIN sys.schemas s ON t.schema_id = s.schema_id
                          WHERE s.name = '{schemaName}' AND t.name = '{tableName}')
            BEGIN
                CREATE TABLE {fullTableName} (
                    ShardRegionName NVARCHAR(255) NOT NULL,
                    EntityId NVARCHAR(255) NOT NULL,
                    ReminderKey NVARCHAR(255) NOT NULL,
                    WhenUtc DATETIME2 NOT NULL,
                    DueTimeUtc DATETIME2 NOT NULL,
                    RepeatIntervalTicks BIGINT NULL,
                    SerializerId INT NOT NULL,
                    Manifest NVARCHAR(500) NULL,
                    Payload VARBINARY(MAX) NOT NULL,
                    AttemptCount INT NOT NULL DEFAULT 0,
                    RetryPolicy INT NOT NULL DEFAULT 0,
                    LastFailureReason NVARCHAR(MAX) NULL,
                    MaxDeliveryWindowTicks BIGINT NULL,
                    DeliveryDeadlineUtc DATETIME2 NULL,
                    IsCompleted BIT NOT NULL DEFAULT 0,
                    CompletedAtUtc DATETIME2 NULL,
                    CompletionStatus VARCHAR(20) NOT NULL DEFAULT 'Pending',
                    DeliveredAtUtc DATETIME2 NULL,
                    AckDeadlineUtc DATETIME2 NULL,

                    CONSTRAINT PK_{tableName} PRIMARY KEY (ShardRegionName, EntityId, ReminderKey, DueTimeUtc)
                );

                CREATE INDEX IX_{tableName}_DueReminders
                ON {fullTableName} (WhenUtc, ShardRegionName, EntityId)
                WHERE IsCompleted = 0 AND CompletionStatus = 'Pending';

                CREATE INDEX IX_{tableName}_Cleanup
                ON {fullTableName} (CompletedAtUtc)
                WHERE IsCompleted = 1;

                CREATE INDEX IX_{tableName}_AwaitingAck
                ON {fullTableName} (AckDeadlineUtc)
                WHERE CompletionStatus = 'AwaitingAck' AND IsCompleted = 0;
            END

            IF COL_LENGTH('{schemaName}.{tableName}', 'RetryPolicy') IS NULL
                ALTER TABLE {fullTableName} ADD RetryPolicy INT NOT NULL DEFAULT 0;
            """;
    }

    private static string LegacySqliteDdl(string tableName)
    {
        var fullTableName = $"\"{tableName}\"";

        return $"""
            CREATE TABLE IF NOT EXISTS {fullTableName} (
                shard_region_name TEXT NOT NULL,
                entity_id TEXT NOT NULL,
                reminder_key TEXT NOT NULL,
                when_utc TEXT NOT NULL,
                due_time_utc TEXT NOT NULL,
                repeat_interval_ticks INTEGER NULL,
                serializer_id INTEGER NOT NULL,
                manifest TEXT NULL,
                payload BLOB NOT NULL,
                attempt_count INTEGER NOT NULL DEFAULT 0,
                retry_policy INTEGER NOT NULL DEFAULT 0,
                last_failure_reason TEXT NULL,
                max_delivery_window_ticks INTEGER NULL,
                delivery_deadline_utc TEXT NULL,
                is_completed INTEGER NOT NULL DEFAULT 0,
                completed_at_utc TEXT NULL,
                completion_status TEXT NOT NULL DEFAULT 'Pending',
                delivered_at_utc TEXT NULL,
                ack_deadline_utc TEXT NULL,

                PRIMARY KEY (shard_region_name, entity_id, reminder_key, due_time_utc)
            );

            CREATE INDEX IF NOT EXISTS ix_{tableName}_due_reminders
            ON {fullTableName} (when_utc, shard_region_name, entity_id)
            WHERE is_completed = 0 AND completion_status = 'Pending';

            CREATE INDEX IF NOT EXISTS ix_{tableName}_cleanup
            ON {fullTableName} (completed_at_utc)
            WHERE is_completed = 1;

            CREATE INDEX IF NOT EXISTS ix_{tableName}_awaiting_ack
            ON {fullTableName} (ack_deadline_utc)
            WHERE completion_status = 'AwaitingAck' AND is_completed = 0;
            """;
    }
}
