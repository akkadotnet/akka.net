#nullable enable

using System.Data.Common;
using System.Globalization;
using System.Text;
using Akka.Reminders.Sql.Shared;
using Microsoft.Data.Sqlite;
using static Akka.Reminders.Sql.Shared.SqlBatchParameters.Prefixed;

namespace Akka.Reminders.Sqlite.Internal;

internal sealed class SqliteDialect
{
    public static readonly SqliteDialect Instance = new();

    private const string InitialState = ", 0, NULL, 'Pending', NULL, NULL";
    private static readonly BatchSql Upserts = BatchSql.UpsertRows(true, InitialState);
    private static readonly BatchSql LegacyUpserts = BatchSql.UpsertRows(false, InitialState);
    private static readonly BatchSql ScopedUpserts = BatchSql.UpsertRows(true, InitialState + ", @Scope");
    private static readonly BatchSql LegacyScopedUpserts = BatchSql.UpsertRows(false, InitialState + ", @Scope");
    private static readonly BatchSql Predicates = BatchSql.Rows(static (sql, i) =>
    {
        sql.Append('(');
        AppendOccurrence(sql, i);
        sql.Append(')');
    }, " OR ");

    private static readonly BatchSql DeliveredCases = TimestampCases(Occurrence.Delivered);
    private static readonly BatchSql AckCases = TimestampCases(Occurrence.AckDeadline);
    private static readonly BatchSql Acknowledgements = BatchSql.Rows(static (sql, i) =>
        sql.Append($"({Occurrence.Region[i]}, {Occurrence.EntityId[i]}, {Occurrence.Key[i]}, {Occurrence.Due[i]}, {Occurrence.Acked[i]})"));

    private static void AppendOccurrence(StringBuilder sql, int i)
    {
        sql.Append($"shard_region_name = {Occurrence.Region[i]} AND entity_id = {Occurrence.EntityId[i]} ");
        sql.Append($"AND reminder_key = {Occurrence.Key[i]} AND due_time_utc = {Occurrence.Due[i]}");
    }

    private static BatchSql TimestampCases(BatchParameter parameter)
        => BatchSql.Rows((sql, i) =>
        {
            sql.Append("WHEN ");
            AppendOccurrence(sql, i);
            sql.Append($" THEN {parameter[i]}");
        }, "\n                ");

    private SqliteDialect() { }

    internal static string QuoteIdentifier(string name) => $"\"{name.Replace("\"", "\"\"")}\"";

    public string GetCreateTableSql(string tableName)
    {
        var fullTableName = QuoteIdentifier(tableName);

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
                scope TEXT NOT NULL DEFAULT 'default',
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

            CREATE INDEX IF NOT EXISTS {QuoteIdentifier($"ix_{tableName}_due_reminders")}
            ON {fullTableName} (when_utc, shard_region_name, entity_id)
            WHERE is_completed = 0 AND completion_status = 'Pending';

            CREATE INDEX IF NOT EXISTS {QuoteIdentifier($"ix_{tableName}_cleanup")}
            ON {fullTableName} (completed_at_utc)
            WHERE is_completed = 1;

            CREATE INDEX IF NOT EXISTS {QuoteIdentifier($"ix_{tableName}_awaiting_ack")}
            ON {fullTableName} (ack_deadline_utc)
            WHERE completion_status = 'AwaitingAck' AND is_completed = 0;
            """;
    }

    public string GetBatchUpsertRemindersSql(string tableName, int count, bool insertIfAbsent = false, bool includeRetryPolicy = true, bool scoped = false)
    {
        var fullTableName = QuoteIdentifier(tableName);
        var retryPolicyColumn = includeRetryPolicy ? "retry_policy, " : "";
        var values = scoped
            ? (includeRetryPolicy ? ScopedUpserts : LegacyScopedUpserts).Get(count)
            : (includeRetryPolicy ? Upserts : LegacyUpserts).Get(count);

        var onConflict = insertIfAbsent ? "DO NOTHING" : $"""
            DO UPDATE SET
                when_utc = excluded.when_utc,
                repeat_interval_ticks = excluded.repeat_interval_ticks,
                serializer_id = excluded.serializer_id,
                manifest = excluded.manifest,
                payload = excluded.payload,
                attempt_count = excluded.attempt_count,
                {(includeRetryPolicy ? "retry_policy = excluded.retry_policy," : "")}
                last_failure_reason = excluded.last_failure_reason,
                max_delivery_window_ticks = excluded.max_delivery_window_ticks,
                delivery_deadline_utc = excluded.delivery_deadline_utc,
                is_completed = 0,
                completed_at_utc = NULL,
                completion_status = 'Pending',
                delivered_at_utc = NULL,
                ack_deadline_utc = NULL
            """;

        return $"""
            INSERT INTO {fullTableName}
                (shard_region_name, entity_id, reminder_key, when_utc, due_time_utc, repeat_interval_ticks,
                 serializer_id, manifest, payload, attempt_count, {retryPolicyColumn}last_failure_reason,
                 max_delivery_window_ticks, delivery_deadline_utc,
                 is_completed, completed_at_utc, completion_status, delivered_at_utc, ack_deadline_utc{(scoped ? ", scope" : "")})
            VALUES
                {values}
            ON CONFLICT (shard_region_name, entity_id, reminder_key, due_time_utc)
            {onConflict};
            """;
    }

    public string GetSelectDueRemindersSql(string tableName, int maxCount, bool includeRetryPolicy = true, SqlSchedulerScope? scope = null)
    {
        if (maxCount < 1)
            throw new ArgumentOutOfRangeException(nameof(maxCount), "maxCount must be greater than or equal to 1.");

        var fullTableName = QuoteIdentifier(tableName);
        var retryPolicyColumn = includeRetryPolicy ? "retry_policy, " : "";

        return $"""
            SELECT shard_region_name, entity_id, reminder_key, when_utc, due_time_utc, repeat_interval_ticks,
                   serializer_id, manifest, payload, attempt_count, {retryPolicyColumn}last_failure_reason,
                   max_delivery_window_ticks, delivery_deadline_utc
            FROM {fullTableName}
            WHERE {scope?.Predicate}is_completed = 0
              AND completion_status = 'Pending'
              AND when_utc <= @UntilDeadline
              AND (delivery_deadline_utc IS NULL OR delivery_deadline_utc > @Now OR repeat_interval_ticks IS NOT NULL)
            ORDER BY when_utc ASC
            LIMIT {maxCount};
            """;
    }

    public string GetBatchConditionalRetriesSql(string tableName, int count)
    {
        var fullTableName = QuoteIdentifier(tableName);
        var values = BatchSql.RetryRows.Get(count);

        return $"""
            WITH v(region, entity, reminder, due, expected_when, expected_attempt, expected_ack, retry_at, retry_attempt, reason, status, completed_at) AS (VALUES {values})
            UPDATE {fullTableName} AS t
            SET when_utc = v.retry_at,
                attempt_count = v.retry_attempt,
                last_failure_reason = v.reason,
                completion_status = v.status,
                is_completed = CASE WHEN v.status = 'Pending' THEN 0 ELSE 1 END,
                completed_at_utc = v.completed_at,
                delivered_at_utc = NULL,
                ack_deadline_utc = NULL
            FROM v
            WHERE t.shard_region_name = v.region AND t.entity_id = v.entity
              AND t.reminder_key = v.reminder AND t.due_time_utc = v.due
              AND t.is_completed = 0
              AND ((t.completion_status = 'AwaitingAck' AND t.ack_deadline_utc = v.expected_ack)
                   OR (t.completion_status = 'Pending' AND v.expected_ack IS NULL
                       AND t.when_utc = v.expected_when AND t.attempt_count = v.expected_attempt));
            """;
    }

    public string GetBatchMarkCompletedSql(string tableName, int count, bool activeOnly = false)
    {
        var fullTableName = QuoteIdentifier(tableName);

        var predicates = Predicates.Get(count);

        return $"""
            UPDATE {fullTableName}
            SET is_completed = 1,
                completed_at_utc = @CompletedAtUtc,
                completion_status = @CompletionStatus,
                delivered_at_utc = NULL,
                ack_deadline_utc = NULL
            WHERE ({predicates}){(activeOnly ? " AND completion_status IN ('Pending', 'AwaitingAck')" : "")};
            """;
    }

    public string GetExpireRemindersSql(string tableName, SqlSchedulerScope? scope = null)
    {
        var fullTableName = QuoteIdentifier(tableName);

        return $"""
            UPDATE {fullTableName}
            SET is_completed = 1,
                completed_at_utc = @Now,
                completion_status = 'Expired',
                delivered_at_utc = NULL,
                ack_deadline_utc = NULL
            WHERE {scope?.Predicate}is_completed = 0
              AND delivery_deadline_utc IS NOT NULL
              AND delivery_deadline_utc <= @Now
              AND (completion_status <> 'Pending' OR repeat_interval_ticks IS NULL);
            """;
    }

    public string GetCleanupSql(string tableName, SqlSchedulerScope? scope = null)
    {
        var fullTableName = QuoteIdentifier(tableName);

        return $"""
            DELETE FROM {fullTableName}
            WHERE {scope?.Predicate}is_completed = 1
              AND completed_at_utc < @OlderThan;
            """;
    }

    public string GetOverviewAggregateSql(string tableName, SqlSchedulerScope? scope = null)
    {
        var fullTableName = QuoteIdentifier(tableName);

        return $"""
            SELECT COUNT(*) AS total_count, MIN(when_utc) AS next_when_utc
            FROM {fullTableName}
            WHERE {scope?.Predicate}is_completed = 0
              AND completion_status = 'Pending'
              AND (delivery_deadline_utc IS NULL OR delivery_deadline_utc > @Now OR repeat_interval_ticks IS NOT NULL);
            """;
    }

    public string GetNextReminderTimeSql(string tableName, SqlSchedulerScope? scope = null)
    {
        var fullTableName = QuoteIdentifier(tableName);

        return $"""
            SELECT when_utc
            FROM {fullTableName}
            WHERE {scope?.Predicate}is_completed = 0
              AND completion_status = 'Pending'
              AND (delivery_deadline_utc IS NULL OR delivery_deadline_utc > @Now OR repeat_interval_ticks IS NOT NULL)
            ORDER BY when_utc ASC
            LIMIT 1 OFFSET @Skip;
            """;
    }

    public string GetCancelReminderSql(string tableName)
    {
        var fullTableName = QuoteIdentifier(tableName);

        return $"""
            UPDATE {fullTableName}
            SET is_completed = 1,
                completed_at_utc = @CompletedAtUtc,
                completion_status = 'Cancelled',
                delivered_at_utc = NULL,
                ack_deadline_utc = NULL
            WHERE shard_region_name = @ShardRegionName
              AND entity_id = @EntityId
              AND reminder_key = @ReminderKey
              AND is_completed = 0;
            """;
    }

    public string GetCancelAllRemindersSql(string tableName)
    {
        var fullTableName = QuoteIdentifier(tableName);

        return $"""
            UPDATE {fullTableName}
            SET is_completed = 1,
                completed_at_utc = @CompletedAtUtc,
                completion_status = 'Cancelled',
                delivered_at_utc = NULL,
                ack_deadline_utc = NULL
            WHERE shard_region_name = @ShardRegionName
              AND entity_id = @EntityId
              AND is_completed = 0;
            """;
    }

    public string GetFetchRemindersSql(string tableName, bool includeRetryPolicy = true, bool paged = true)
    {
        var fullTableName = QuoteIdentifier(tableName);
        var retryPolicyColumn = includeRetryPolicy ? "retry_policy, " : "";

        return $"""
            SELECT shard_region_name, entity_id, reminder_key, when_utc, due_time_utc, repeat_interval_ticks,
                   serializer_id, manifest, payload, attempt_count, {retryPolicyColumn}last_failure_reason,
                   max_delivery_window_ticks, delivery_deadline_utc
            FROM {fullTableName}
            WHERE shard_region_name = @ShardRegionName
              AND entity_id = @EntityId
              AND is_completed = 0
              AND (delivery_deadline_utc IS NULL
                   OR delivery_deadline_utc > @Now
                   OR (repeat_interval_ticks IS NOT NULL AND completion_status = 'Pending'))
            ORDER BY when_utc, reminder_key, due_time_utc{(paged ? " LIMIT @Limit" : "")};
            """;
    }

    public string GetBatchMarkAsAwaitingAckSql(string tableName, int count)
    {
        var fullTableName = QuoteIdentifier(tableName);
        var predicates = Predicates.Get(count);
        var deliveredCases = DeliveredCases.Get(count);
        var ackCases = AckCases.Get(count);

        return $"""
            UPDATE {fullTableName}
            SET completion_status = 'AwaitingAck',
                delivered_at_utc = CASE
                    {deliveredCases}
                    ELSE delivered_at_utc
                END,
                ack_deadline_utc = CASE
                    {ackCases}
                    ELSE ack_deadline_utc
                END
            WHERE is_completed = 0
              AND completion_status = 'Pending'
              AND ({predicates});
            """;
    }

    public string GetTimedOutAckRemindersSql(string tableName, int maxCount, bool includeRetryPolicy = true, SqlSchedulerScope? scope = null)
    {
        if (maxCount < 1)
            throw new ArgumentOutOfRangeException(nameof(maxCount), "maxCount must be greater than or equal to 1.");

        var fullTableName = QuoteIdentifier(tableName);
        var retryPolicyColumn = includeRetryPolicy ? "retry_policy, " : "";

        return $"""
            SELECT shard_region_name, entity_id, reminder_key, when_utc, due_time_utc, repeat_interval_ticks,
                   serializer_id, manifest, payload, attempt_count, {retryPolicyColumn}last_failure_reason,
                   max_delivery_window_ticks, delivery_deadline_utc, ack_deadline_utc
            FROM {fullTableName}
            WHERE {scope?.Predicate}completion_status = 'AwaitingAck'
              AND is_completed = 0
              AND ack_deadline_utc <= @Now
            ORDER BY ack_deadline_utc ASC
            LIMIT {maxCount};
            """;
    }

    public string GetAcknowledgeReminderSql(string tableName)
    {
        var fullTableName = QuoteIdentifier(tableName);

        return $"""
            UPDATE {fullTableName}
            SET is_completed = 1,
                completed_at_utc = @AckedAtUtc,
                completion_status = 'Delivered',
                delivered_at_utc = NULL,
                ack_deadline_utc = NULL
            WHERE shard_region_name = @ShardRegionName
              AND entity_id = @EntityId
              AND reminder_key = @ReminderKey
              AND due_time_utc = @DueTimeUtc
              AND completion_status = 'AwaitingAck'
              AND is_completed = 0
              AND (delivery_deadline_utc IS NULL OR delivery_deadline_utc > @AckedAtUtc);
            """;
    }

    public string GetBatchAcknowledgeRemindersSql(string tableName, int count)
    {
        var fullTableName = QuoteIdentifier(tableName);
        var values = Acknowledgements.Get(count);

        return $"""
            WITH v(region, entity, reminder, due, acked) AS (VALUES {values})
            UPDATE {fullTableName} AS t
            SET is_completed = 1,
                completed_at_utc = v.acked,
                completion_status = 'Delivered',
                delivered_at_utc = NULL,
                ack_deadline_utc = NULL
            FROM v
            WHERE t.shard_region_name = v.region AND t.entity_id = v.entity
              AND t.reminder_key = v.reminder AND t.due_time_utc = v.due
              AND t.completion_status = 'AwaitingAck' AND t.is_completed = 0
              AND (t.delivery_deadline_utc IS NULL OR t.delivery_deadline_utc > v.acked);
            """;
    }

    public DbConnection CreateConnection(string connectionString)
    {
        return new SqliteConnection(connectionString);
    }

    internal static bool Matched(int affected, int expected) => affected == expected;

    public void AddParameter(DbCommand command, string name, object value)
    {
        var sqliteCommand = (SqliteCommand)command;

        if (value == null)
        {
            sqliteCommand.Parameters.AddWithValue(name, DBNull.Value);
            return;
        }

        switch (value)
        {
            case DateTimeOffset dto:
                sqliteCommand.Parameters.AddWithValue(name, dto.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
                break;
            case DateTime dt:
                sqliteCommand.Parameters.AddWithValue(name, dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                break;
            case bool b:
                sqliteCommand.Parameters.AddWithValue(name, b ? 1 : 0);
                break;
            default:
                sqliteCommand.Parameters.AddWithValue(name, value);
                break;
        }
    }
}
