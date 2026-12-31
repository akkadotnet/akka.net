#nullable enable

using System.Data.Common;
using System.Text;
using Akka.Reminders.Sql.Shared;
using MySqlConnector;
using static Akka.Reminders.Sql.Shared.SqlBatchParameters.Unprefixed;

namespace Akka.Reminders.MySql.Internal;

internal sealed class MySqlDialect
{
    private readonly string _rowAlias;
    private readonly BatchSql _upserts;
    private readonly BatchSql _inserts;
    private readonly BatchSql _legacyRetries;
    private readonly BatchSql _migratedRetries;
    private readonly BatchSql _pendingRetries;
    private readonly BatchSql _awaitingAckRetries;
    private readonly BatchSql _completions;
    private readonly BatchSql _activeCompletions;
    private readonly BatchSql _versionedCompletions;
    private readonly BatchSql _awaitingAck;
    private readonly BatchSql _versionedAwaitingAck;
    private readonly BatchSql _acknowledgements;

    internal MySqlDialect(string tableName)
    {
        Table = $"`{tableName.Replace("`", "``")}`";
        // MySQL requires the new-row alias to differ from the target table.
        _rowAlias = tableName.Equals("incoming", StringComparison.OrdinalIgnoreCase) ? "incoming_row" : "incoming";
        _upserts = new BatchSql((sql, count) => BuildBatchUpsertRemindersSql(sql, count, insertIfAbsent: false));
        _inserts = new BatchSql((sql, count) => BuildBatchUpsertRemindersSql(sql, count, insertIfAbsent: true));
        _legacyRetries = CreateRetryBatch(RetryGuard.Legacy);
        _migratedRetries = CreateRetryBatch(RetryGuard.Migrated);
        _pendingRetries = CreateRetryBatch(RetryGuard.Pending);
        _awaitingAckRetries = CreateRetryBatch(RetryGuard.AwaitingAck);
        _completions = new BatchSql((sql, count) => BuildBatchMarkCompletedSql(sql, count, activeOnly: false));
        _versionedCompletions = new BatchSql((sql, count) => BuildBatchMarkCompletedSql(sql, count, activeOnly: false, checkRevision: true));
        _activeCompletions = new BatchSql((sql, count) => BuildBatchMarkCompletedSql(sql, count, activeOnly: true));
        _awaitingAck = new BatchSql((sql, count) => BuildBatchMarkAsAwaitingAckSql(sql, count, false));
        _versionedAwaitingAck = new BatchSql((sql, count) => BuildBatchMarkAsAwaitingAckSql(sql, count, true));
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
                scope VARCHAR(255) NOT NULL DEFAULT 'default',
                revision BIGINT NOT NULL DEFAULT 0,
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
                INDEX ix_scope_due (scope, is_completed, completion_status, when_utc),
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
                 is_completed, completed_at_utc, completion_status, delivered_at_utc, ack_deadline_utc, scope, revision)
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
                 @{Upsert.MaxDeliveryWindowTicks[i]}, @{Upsert.DeliveryDeadlineUtc[i]}, FALSE, NULL, 'Pending', NULL, NULL, @Scope, 1)
                """);
        }

        sql.AppendLine();
        if (insertIfAbsent)
            return sql.Append("ON DUPLICATE KEY UPDATE when_utc = when_utc;").ToString();

        return sql.Append($"""
            AS {_rowAlias} ON DUPLICATE KEY UPDATE
                revision = {Table}.revision + 1,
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

    // MySQL can prefer ix_due for ordered reads and walk another scheduler's entire backlog.
    // Use a fixed alias so a configured table name never appears inside an optimizer hint.
    private const string DueIndexHint = "/*+ INDEX(r ix_scope_due) */ ";

    public string GetSelectDueRemindersSql(int maxCount, SqlSchedulerScope scope)
    {
        if (maxCount < 1)
            throw new ArgumentOutOfRangeException(nameof(maxCount), "maxCount must be greater than or equal to 1.");

        return $"""
            SELECT {DueIndexHint}shard_region_name, entity_id, reminder_key, when_utc, due_time_utc, repeat_interval_ticks,
                   serializer_id, manifest, payload, attempt_count, retry_policy, last_failure_reason,
                   max_delivery_window_ticks, delivery_deadline_utc, revision
            FROM {Table} AS r
            WHERE {scope.Predicate}is_completed = FALSE
              AND completion_status = 'Pending'
              AND when_utc <= @UntilDeadline
              AND (delivery_deadline_utc IS NULL OR delivery_deadline_utc > @Now OR repeat_interval_ticks IS NOT NULL)
            ORDER BY when_utc ASC
            LIMIT {maxCount};
            """;
    }

    public string GetBatchConditionalRetriesSql(int count, RetryGuard guard = RetryGuard.Legacy)
        => guard switch
        {
            RetryGuard.Legacy => _legacyRetries.Get(count),
            RetryGuard.Migrated => _migratedRetries.Get(count),
            RetryGuard.Pending => _pendingRetries.Get(count),
            RetryGuard.AwaitingAck => _awaitingAckRetries.Get(count),
            _ => throw new ArgumentOutOfRangeException(nameof(guard), guard, null)
        };

    private BatchSql CreateRetryBatch(RetryGuard guard) => new((sql, count) =>
    {
        if (BatchSql.UsesRevision(guard))
            JoinOccurrences(sql, count, true, (Retry.When, "when"), (Retry.Attempt, "attempt"),
                (Retry.Reason, "reason"), (Retry.Status, "status"), (Retry.Completed, "completed"));
        else
            JoinOccurrences(sql, count, false, (Retry.ExpectedWhen, "expected_when"), (Retry.ExpectedAttempt, "expected_attempt"),
                (Retry.ExpectedAck, "expected_ack"), (Retry.When, "when"), (Retry.Attempt, "attempt"),
                (Retry.Reason, "reason"), (Retry.Status, "status"), (Retry.Completed, "completed"));
        return sql.Append($"""
            SET revision = t.revision + 1,
                when_utc = v.`when`,
                attempt_count = v.attempt,
                last_failure_reason = v.reason,
                completion_status = v.status,
                is_completed = v.status <> 'Pending',
                completed_at_utc = v.completed,
                delivered_at_utc = NULL,
                ack_deadline_utc = NULL
            WHERE t.is_completed = FALSE
              AND {BatchSql.RetryPredicate(guard)};
            """).ToString();
    });

    public string GetBatchMarkCompletedSql(int count, bool activeOnly = false, bool checkRevision = false)
        => (activeOnly ? _activeCompletions : checkRevision ? _versionedCompletions : _completions).Get(count);

    private string BuildBatchMarkCompletedSql(StringBuilder sql, int count, bool activeOnly, bool checkRevision = false)
    {
        JoinOccurrences(sql, count, checkRevision);
        return sql.Append($"""
            SET is_completed = TRUE,
                completed_at_utc = @CompletedAtUtc,
                completion_status = @CompletionStatus,
                delivered_at_utc = NULL,
                ack_deadline_utc = NULL
            WHERE {(activeOnly ? "t.completion_status IN ('Pending', 'AwaitingAck')" : "TRUE")}
              {(checkRevision ? "AND t.revision = v.expected_revision AND t.is_completed = FALSE AND t.completion_status = 'Pending'" : "")};
            """).ToString();
    }

    public string GetExpireRemindersSql(SqlSchedulerScope scope)
    {
        return $"""
            UPDATE {Table}
            SET is_completed = TRUE,
                completed_at_utc = @Now,
                completion_status = 'Expired',
                delivered_at_utc = NULL,
                ack_deadline_utc = NULL
            WHERE {scope.Predicate}is_completed = FALSE
              AND delivery_deadline_utc IS NOT NULL
              AND delivery_deadline_utc <= @Now
              AND (completion_status <> 'Pending' OR repeat_interval_ticks IS NULL);
            """;
    }

    public string GetCleanupSql(SqlSchedulerScope scope)
    {
        return $"""
            DELETE FROM {Table}
            WHERE {scope.Predicate}is_completed = TRUE
              AND completed_at_utc < @OlderThan;
            """;
    }

    public string GetOverviewAggregateSql(SqlSchedulerScope scope)
    {
        return $"""
            SELECT {DueIndexHint}COUNT(*) AS total_count, MIN(when_utc) AS next_when_utc
            FROM {Table} AS r
            WHERE {scope.Predicate}is_completed = FALSE
              AND completion_status = 'Pending'
              AND (delivery_deadline_utc IS NULL OR delivery_deadline_utc > @Now OR repeat_interval_ticks IS NOT NULL);
            """;
    }

    public string GetNextReminderTimeSql(SqlSchedulerScope scope)
    {
        return $"""
            SELECT {DueIndexHint}when_utc
            FROM {Table} AS r
            WHERE {scope.Predicate}is_completed = FALSE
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
            ORDER BY when_utc, reminder_key, due_time_utc
            LIMIT @Limit;
            """;
    }

    public string GetBatchMarkAsAwaitingAckSql(int count, bool checkRevision = false)
        => (checkRevision ? _versionedAwaitingAck : _awaitingAck).Get(count);

    private string BuildBatchMarkAsAwaitingAckSql(StringBuilder sql, int count, bool checkRevision)
    {
        JoinOccurrences(sql, count, checkRevision, (Occurrence.Delivered, "del"), (Occurrence.AckDeadline, "ack"));
        return sql.Append($"""
            SET completion_status = 'AwaitingAck',
                delivered_at_utc = v.del,
                ack_deadline_utc = v.ack
            WHERE t.is_completed = FALSE AND t.completion_status = 'Pending'
              {(checkRevision ? "AND t.revision = v.expected_revision" : "")};
            """).ToString();
    }

    public string GetTimedOutAckRemindersSql(int maxCount, SqlSchedulerScope scope)
    {
        if (maxCount < 1)
            throw new ArgumentOutOfRangeException(nameof(maxCount), "maxCount must be greater than or equal to 1.");

        return $"""
            SELECT shard_region_name, entity_id, reminder_key, when_utc, due_time_utc, repeat_interval_ticks,
                   serializer_id, manifest, payload, attempt_count, retry_policy, last_failure_reason,
                   max_delivery_window_ticks, delivery_deadline_utc, ack_deadline_utc, revision
            FROM {Table}
            WHERE {scope.Predicate}completion_status = 'AwaitingAck'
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
        JoinOccurrences(sql, count, false, (Occurrence.Acked, "acked"));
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
    private void JoinOccurrences(StringBuilder sql, int count, bool checkRevision,
        params ReadOnlySpan<(BatchParameter Parameter, string Alias)> fields)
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
            if (checkRevision)
                sql.Append($", @{Occurrence.Revision[i]} AS expected_revision");
            foreach (var field in fields)
                sql.Append($", @{field.Parameter[i]} AS `{field.Alias}`");
        }

        sql.AppendLine("""
            ) v
              ON t.shard_region_name = v.sr AND t.entity_id = v.eid
             AND t.reminder_key = v.rk AND t.due_time_utc = v.due
            """);
    }

    // UseAffectedRows=false makes replayed completions count as matches.
    internal static bool Matched(int affected, int expected) => affected == expected;

    public void AddParameter(DbCommand command, string name, object? value)
    {
        ((MySqlCommand)command).Parameters.AddWithValue(name, value is DateTimeOffset instant
            ? instant.UtcTicks
            : value ?? DBNull.Value);
    }
}
