#nullable enable

using System.Data.Common;
using System.Text;
using Microsoft.Extensions.ObjectPool;
using MySqlConnector;
using static Akka.Reminders.MySql.Internal.BatchParameters;

namespace Akka.Reminders.MySql.Internal;

internal sealed class MySqlDialect
{
    // A cache belongs to one table and one statement shape. Caching every possible
    // row count for all seven shapes would retain over 100 MiB per storage instance.
    private sealed class BatchSql(Func<StringBuilder, int, string> build)
    {
        // Share only scratch buffers across tables. SQL contains placeholders, never payloads.
        private static readonly ObjectPool<StringBuilder> Builders =
            new DefaultObjectPoolProvider { MaximumRetained = 2 }.CreateStringBuilderPool(1024, 110_000);

        private readonly string?[] _common = new string?[12];

        public string Get(int count)
        {
            // Small batches, scheduler defaults (100, 256), and full provider chunks (120, 300).
            var slot = count switch
            {
                >= 1 and <= 8 => count - 1,
                100 => 8,
                120 => 9,
                256 => 10,
                300 => 11,
                _ => -1
            };
            if (slot < 0)
                return Build(count);

            ref var entry = ref _common[slot];
            var sql = Volatile.Read(ref entry);
            if (sql is not null)
                return sql;

            sql = Build(count);
            return Interlocked.CompareExchange(ref entry, sql, null) ?? sql;
        }

        private string Build(int count)
        {
            var builder = Builders.Get();
            try
            {
                return build(builder, count);
            }
            finally
            {
                Builders.Return(builder);
            }
        }
    }

    private readonly string _rowAlias;
    private readonly BatchSql _upserts;
    private readonly BatchSql _inserts;
    private readonly BatchSql _retries;
    private readonly BatchSql _completions;
    private readonly BatchSql _activeCompletions;
    private readonly BatchSql _awaitingAck;
    private readonly BatchSql _acknowledgements;

    internal MySqlDialect(string tableName)
    {
        Table = $"`{tableName.Replace("`", "``")}`";
        // MySQL requires the new-row alias to differ from the target table.
        _rowAlias = tableName.Equals("incoming", StringComparison.OrdinalIgnoreCase) ? "incoming_row" : "incoming";
        _upserts = new BatchSql((sql, count) => BuildBatchUpsertRemindersSql(sql, count, insertIfAbsent: false));
        _inserts = new BatchSql((sql, count) => BuildBatchUpsertRemindersSql(sql, count, insertIfAbsent: true));
        _retries = new BatchSql(BuildBatchConditionalRetriesSql);
        _completions = new BatchSql((sql, count) => BuildBatchMarkCompletedSql(sql, count, activeOnly: false));
        _activeCompletions = new BatchSql((sql, count) => BuildBatchMarkCompletedSql(sql, count, activeOnly: true));
        _awaitingAck = new BatchSql(BuildBatchMarkAsAwaitingAckSql);
        _acknowledgements = new BatchSql(BuildBatchAcknowledgeRemindersSql);
    }

    internal string Table { get; }

    public string GetCreateTableSql()
    {
        return $"""
            CREATE TABLE IF NOT EXISTS {Table} (
                shard_region_name VARCHAR(255) NOT NULL,
                entity_id VARCHAR(255) NOT NULL,
                reminder_key VARCHAR(255) NOT NULL,
                when_utc BIGINT NOT NULL,
                due_time_utc BIGINT NOT NULL,
                repeat_interval_ticks BIGINT NULL,
                serializer_id INTEGER NOT NULL,
                manifest VARCHAR(500) NULL,
                payload LONGBLOB NOT NULL,
                attempt_count INTEGER NOT NULL DEFAULT 0,
                retry_policy INTEGER NOT NULL DEFAULT 0,
                last_failure_reason TEXT NULL,
                max_delivery_window_ticks BIGINT NULL,
                delivery_deadline_utc BIGINT NULL,
                is_completed BOOLEAN NOT NULL DEFAULT FALSE,
                completed_at_utc BIGINT NULL,
                completion_status VARCHAR(20) NOT NULL DEFAULT 'Pending',
                delivered_at_utc BIGINT NULL,
                ack_deadline_utc BIGINT NULL,
                id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
                UNIQUE KEY occurrence (shard_region_name, entity_id, reminder_key, due_time_utc),
                INDEX ix_due (is_completed, completion_status, when_utc),
                INDEX ix_cleanup (is_completed, completed_at_utc),
                INDEX ix_awaiting_ack (is_completed, completion_status, ack_deadline_utc)
            ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_bin;
            """;
    }

    public string GetBatchUpsertRemindersSql(int count, bool insertIfAbsent = false)
        => (insertIfAbsent ? _inserts : _upserts).Get(count);

    private string BuildBatchUpsertRemindersSql(StringBuilder sql, int count, bool insertIfAbsent)
    {
        // Approximate character counts for the fixed SQL and each parameterized row.
        sql.EnsureCapacity(1120 + count * 310);
        sql.AppendLine($"""
            INSERT INTO {Table}
                (shard_region_name, entity_id, reminder_key, when_utc, due_time_utc, repeat_interval_ticks,
                 serializer_id, manifest, payload, attempt_count, retry_policy, last_failure_reason,
                 max_delivery_window_ticks, delivery_deadline_utc,
                 is_completed, completed_at_utc, completion_status, delivered_at_utc, ack_deadline_utc)
            VALUES
            """);
        for (var i = 0; i < count; i++)
        {
            if (i > 0)
                sql.AppendLine(",");

            sql.Append($"""
                (@{Occurrence.Region[i]}, @{Occurrence.EntityId[i]}, @{Occurrence.Key[i]}, @{Upsert.WhenUtc[i]},
                 @{Occurrence.Due[i]}, @{Upsert.RepeatIntervalTicks[i]}, @{Upsert.SerializerId[i]}, @{Upsert.Manifest[i]},
                 @{Upsert.Payload[i]}, @{Upsert.AttemptCount[i]}, @{Upsert.RetryPolicy[i]}, @{Upsert.LastFailureReason[i]},
                 @{Upsert.MaxDeliveryWindowTicks[i]}, @{Upsert.DeliveryDeadlineUtc[i]}, FALSE, NULL, 'Pending', NULL, NULL)
                """);
        }

        sql.AppendLine();
        if (insertIfAbsent)
            return sql.Append("ON DUPLICATE KEY UPDATE when_utc = when_utc;").ToString();

        return sql.Append($"""
            AS {_rowAlias} ON DUPLICATE KEY UPDATE
                when_utc = {_rowAlias}.when_utc,
                repeat_interval_ticks = {_rowAlias}.repeat_interval_ticks,
                serializer_id = {_rowAlias}.serializer_id,
                manifest = {_rowAlias}.manifest,
                payload = {_rowAlias}.payload,
                attempt_count = {_rowAlias}.attempt_count,
                retry_policy = {_rowAlias}.retry_policy,
                last_failure_reason = {_rowAlias}.last_failure_reason,
                max_delivery_window_ticks = {_rowAlias}.max_delivery_window_ticks,
                delivery_deadline_utc = {_rowAlias}.delivery_deadline_utc,
                is_completed = FALSE,
                completed_at_utc = NULL,
                completion_status = 'Pending',
                delivered_at_utc = NULL,
                ack_deadline_utc = NULL;
            """).ToString();
    }

    public string GetSelectDueRemindersSql(int maxCount)
    {
        if (maxCount < 1)
            throw new ArgumentOutOfRangeException(nameof(maxCount), "maxCount must be greater than or equal to 1.");

        return $"""
            SELECT shard_region_name, entity_id, reminder_key, when_utc, due_time_utc, repeat_interval_ticks,
                   serializer_id, manifest, payload, attempt_count, retry_policy, last_failure_reason,
                   max_delivery_window_ticks, delivery_deadline_utc
            FROM {Table}
            WHERE is_completed = FALSE
              AND completion_status = 'Pending'
              AND when_utc <= @UntilDeadline
              AND (delivery_deadline_utc IS NULL OR delivery_deadline_utc > @Now OR repeat_interval_ticks IS NOT NULL)
            ORDER BY when_utc ASC
            LIMIT {maxCount};
            """;
    }

    public string GetBatchConditionalRetriesSql(int count)
        => _retries.Get(count);

    private string BuildBatchConditionalRetriesSql(StringBuilder sql, int count)
    {
        JoinOccurrences(sql, count, Retry.ExpectedWhen, Retry.ExpectedAttempt, Retry.ExpectedAck,
            Retry.When, Retry.Attempt, Retry.Reason, Retry.Status, Retry.Completed);
        return sql.Append("""
            SET when_utc = v.`when`,
                attempt_count = v.attempt,
                last_failure_reason = v.reason,
                completion_status = v.status,
                is_completed = v.status <> 'Pending',
                completed_at_utc = v.completed,
                delivered_at_utc = NULL,
                ack_deadline_utc = NULL
            WHERE t.is_completed = FALSE
              AND ((t.completion_status = 'AwaitingAck' AND t.ack_deadline_utc = v.expectedAck)
                   OR (t.completion_status = 'Pending' AND v.expectedAck IS NULL
                       AND t.when_utc = v.expectedWhen AND t.attempt_count = v.expectedAttempt));
            """).ToString();
    }

    public string GetBatchMarkCompletedSql(int count, bool activeOnly = false)
        => (activeOnly ? _activeCompletions : _completions).Get(count);

    private string BuildBatchMarkCompletedSql(StringBuilder sql, int count, bool activeOnly)
    {
        JoinOccurrences(sql, count);
        return sql.Append($"""
            SET is_completed = TRUE,
                completed_at_utc = @CompletedAtUtc,
                completion_status = @CompletionStatus,
                delivered_at_utc = NULL,
                ack_deadline_utc = NULL
            WHERE {(activeOnly ? "t.completion_status IN ('Pending', 'AwaitingAck')" : "TRUE")};
            """).ToString();
    }

    public string GetExpireRemindersSql()
    {
        return $"""
            UPDATE {Table}
            SET is_completed = TRUE,
                completed_at_utc = @Now,
                completion_status = 'Expired',
                delivered_at_utc = NULL,
                ack_deadline_utc = NULL
            WHERE is_completed = FALSE
              AND delivery_deadline_utc IS NOT NULL
              AND delivery_deadline_utc <= @Now
              AND (completion_status <> 'Pending' OR repeat_interval_ticks IS NULL);
            """;
    }

    public string GetCleanupSql()
    {
        return $"""
            DELETE FROM {Table}
            WHERE is_completed = TRUE
              AND completed_at_utc < @OlderThan;
            """;
    }

    public string GetOverviewAggregateSql()
    {
        return $"""
            SELECT COUNT(*) AS total_count, MIN(when_utc) AS next_when_utc
            FROM {Table}
            WHERE is_completed = FALSE
              AND completion_status = 'Pending'
              AND (delivery_deadline_utc IS NULL OR delivery_deadline_utc > @Now OR repeat_interval_ticks IS NOT NULL);
            """;
    }

    public string GetNextReminderTimeSql()
    {
        return $"""
            SELECT when_utc
            FROM {Table}
            WHERE is_completed = FALSE
              AND completion_status = 'Pending'
              AND (delivery_deadline_utc IS NULL OR delivery_deadline_utc > @Now OR repeat_interval_ticks IS NOT NULL)
            ORDER BY when_utc ASC
            LIMIT 1 OFFSET @Skip;
            """;
    }

    public string GetCancelReminderSql()
    {
        return $"""
            UPDATE {Table}
            SET is_completed = TRUE,
                completed_at_utc = @CompletedAtUtc,
                completion_status = 'Cancelled',
                delivered_at_utc = NULL,
                ack_deadline_utc = NULL
            WHERE shard_region_name = @ShardRegionName
              AND entity_id = @EntityId
              AND reminder_key = @ReminderKey
              AND is_completed = FALSE;
            """;
    }

    public string GetCancelAllRemindersSql()
    {
        return $"""
            UPDATE {Table}
            SET is_completed = TRUE,
                completed_at_utc = @CompletedAtUtc,
                completion_status = 'Cancelled',
                delivered_at_utc = NULL,
                ack_deadline_utc = NULL
            WHERE shard_region_name = @ShardRegionName
              AND entity_id = @EntityId
              AND is_completed = FALSE;
            """;
    }

    public string GetFetchRemindersSql()
    {
        return $"""
            SELECT shard_region_name, entity_id, reminder_key, when_utc, due_time_utc, repeat_interval_ticks,
                   serializer_id, manifest, payload, attempt_count, retry_policy, last_failure_reason,
                   max_delivery_window_ticks, delivery_deadline_utc
            FROM {Table}
            WHERE shard_region_name = @ShardRegionName
              AND entity_id = @EntityId
              AND is_completed = FALSE
              AND (delivery_deadline_utc IS NULL
                   OR delivery_deadline_utc > @Now
                   OR (repeat_interval_ticks IS NOT NULL AND completion_status = 'Pending'))
            ORDER BY when_utc ASC;
            """;
    }

    public string GetBatchMarkAsAwaitingAckSql(int count)
        => _awaitingAck.Get(count);

    private string BuildBatchMarkAsAwaitingAckSql(StringBuilder sql, int count)
    {
        JoinOccurrences(sql, count, Occurrence.Delivered, Occurrence.AckDeadline);
        return sql.Append("""
            SET completion_status = 'AwaitingAck',
                delivered_at_utc = v.del,
                ack_deadline_utc = v.ack
            WHERE t.is_completed = FALSE AND t.completion_status = 'Pending';
            """).ToString();
    }

    public string GetTimedOutAckRemindersSql(int maxCount)
    {
        if (maxCount < 1)
            throw new ArgumentOutOfRangeException(nameof(maxCount), "maxCount must be greater than or equal to 1.");

        return $"""
            SELECT shard_region_name, entity_id, reminder_key, when_utc, due_time_utc, repeat_interval_ticks,
                   serializer_id, manifest, payload, attempt_count, retry_policy, last_failure_reason,
                   max_delivery_window_ticks, delivery_deadline_utc, ack_deadline_utc
            FROM {Table}
            WHERE completion_status = 'AwaitingAck'
              AND is_completed = FALSE
              AND ack_deadline_utc <= @Now
            ORDER BY ack_deadline_utc ASC
            LIMIT {maxCount};
            """;
    }

    public string GetAcknowledgeReminderSql()
    {
        return $"""
            UPDATE {Table}
            SET is_completed = TRUE,
                completed_at_utc = @AckedAtUtc,
                completion_status = 'Delivered',
                delivered_at_utc = NULL,
                ack_deadline_utc = NULL
            WHERE shard_region_name = @ShardRegionName
              AND entity_id = @EntityId
              AND reminder_key = @ReminderKey
              AND due_time_utc = @DueTimeUtc
              AND completion_status = 'AwaitingAck'
              AND is_completed = FALSE
              AND (delivery_deadline_utc IS NULL OR delivery_deadline_utc > @AckedAtUtc);
            """;
    }

    public string GetBatchAcknowledgeRemindersSql(int count)
        => _acknowledgements.Get(count);

    private string BuildBatchAcknowledgeRemindersSql(StringBuilder sql, int count)
    {
        JoinOccurrences(sql, count, Occurrence.Acked);
        return sql.Append("""
            SET is_completed = TRUE,
                completed_at_utc = v.acked,
                completion_status = 'Delivered',
                delivered_at_utc = NULL,
                ack_deadline_utc = NULL
            WHERE t.completion_status = 'AwaitingAck'
              AND t.is_completed = FALSE
              AND (t.delivery_deadline_utc IS NULL OR t.delivery_deadline_utc > v.acked);
            """).ToString();
    }

    // Match each occurrence using the same binary, non-padding collation as the unique occurrence key,
    // even if the server default is case-insensitive.
    private void JoinOccurrences(StringBuilder sql, int count, params ReadOnlySpan<Column> fields)
    {
        sql.EnsureCapacity(800 + count * (260 + fields.Length * 32));
        sql.AppendLine($"UPDATE {Table} t").Append("JOIN (");
        for (var i = 0; i < count; i++)
        {
            if (i > 0)
                sql.Append(" UNION ALL ");

            sql.Append($"""
                SELECT CONVERT(@{Occurrence.Region[i]} USING utf8mb4) COLLATE utf8mb4_0900_bin AS sr,
                       CONVERT(@{Occurrence.EntityId[i]} USING utf8mb4) COLLATE utf8mb4_0900_bin AS eid,
                       CONVERT(@{Occurrence.Key[i]} USING utf8mb4) COLLATE utf8mb4_0900_bin AS rk,
                       @{Occurrence.Due[i]} AS due
                """);
            foreach (var field in fields)
                sql.Append($", @{field[i]} AS `{field.Alias}`");
        }

        sql.AppendLine("""
            ) v
              ON t.shard_region_name = v.sr AND t.entity_id = v.eid
             AND t.reminder_key = v.rk AND t.due_time_utc = v.due
            """);
    }

    public void AddParameter(DbCommand command, string name, object? value)
    {
        ((MySqlCommand)command).Parameters.AddWithValue(name, value is DateTimeOffset instant
            ? instant.UtcTicks
            : value ?? DBNull.Value);
    }
}
