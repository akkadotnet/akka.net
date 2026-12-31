#nullable enable

using System.Data;
using System.Data.Common;
using Akka.Reminders.Sql.Shared;
using Microsoft.Data.SqlClient;
using static Akka.Reminders.Sql.Shared.SqlBatchParameters.Prefixed;

namespace Akka.Reminders.SqlServer.Internal;

internal sealed class SqlServerDialect
{
    public static readonly SqlServerDialect Instance = new();

    private SqlServerDialect() { }

    private static readonly BatchSql Upserts = BatchSql.UpsertRows();
    private static readonly BatchSql Completions = OccurrenceRows();
    private static readonly BatchSql AwaitingAck = OccurrenceRows(Occurrence.Delivered, Occurrence.AckDeadline);
    private static readonly BatchSql VersionedCompletions = OccurrenceRows(Occurrence.Revision);
    private static readonly BatchSql VersionedAwaitingAck = OccurrenceRows(Occurrence.Delivered, Occurrence.AckDeadline, Occurrence.Revision);
    private static readonly BatchSql Acknowledgements = OccurrenceRows(Occurrence.Acked);

    private static BatchSql OccurrenceRows(params BatchParameter[] fields)
        => BatchSql.Rows((sql, i) =>
        {
            sql.Append($"({Occurrence.Region[i]}, {Occurrence.EntityId[i]}, {Occurrence.Key[i]}, {Occurrence.Due[i]}");
            foreach (var field in fields)
                sql.Append($", {field[i]}");
            sql.Append(')');
        });

    internal static string QualifyTableName(string schemaName, string tableName)
        => $"{QuoteIdentifier(schemaName)}.{QuoteIdentifier(tableName)}";

    private static string QuoteIdentifier(string name) => $"[{name.Replace("]", "]]")}]";

    private static string QuoteLiteral(string value) => $"N'{value.Replace("'", "''")}'";

    public string GetCreateTableSql(string schemaName, string tableName)
    {
        var fullTableName = QualifyTableName(schemaName, tableName);

        return $"""
            IF NOT EXISTS (SELECT * FROM sys.schemas WHERE name = {QuoteLiteral(schemaName)})
            BEGIN
                EXEC({QuoteLiteral($"CREATE SCHEMA {QuoteIdentifier(schemaName)}")})
            END

            IF NOT EXISTS (SELECT * FROM sys.tables t
                          JOIN sys.schemas s ON t.schema_id = s.schema_id
                          WHERE s.name = {QuoteLiteral(schemaName)} AND t.name = {QuoteLiteral(tableName)})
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
                    [Scope] NVARCHAR(255) COLLATE Latin1_General_100_BIN2 NOT NULL DEFAULT N'default',
                    Revision BIGINT NOT NULL DEFAULT 0,
                    LastFailureReason NVARCHAR(MAX) NULL,
                    MaxDeliveryWindowTicks BIGINT NULL,
                    DeliveryDeadlineUtc DATETIME2 NULL,
                    IsCompleted BIT NOT NULL DEFAULT 0,
                    CompletedAtUtc DATETIME2 NULL,
                    CompletionStatus VARCHAR(20) NOT NULL DEFAULT 'Pending',
                    DeliveredAtUtc DATETIME2 NULL,
                    AckDeadlineUtc DATETIME2 NULL,

                    CONSTRAINT {QuoteIdentifier($"PK_{tableName}")} PRIMARY KEY (ShardRegionName, EntityId, ReminderKey, DueTimeUtc)
                );

                CREATE INDEX {QuoteIdentifier($"IX_{tableName}_DueReminders")}
                ON {fullTableName} (WhenUtc, ShardRegionName, EntityId)
                WHERE IsCompleted = 0 AND CompletionStatus = 'Pending';

                CREATE INDEX {QuoteIdentifier($"IX_{tableName}_Cleanup")}
                ON {fullTableName} (CompletedAtUtc)
                WHERE IsCompleted = 1;

                CREATE INDEX {QuoteIdentifier($"IX_{tableName}_AwaitingAck")}
                ON {fullTableName} (AckDeadlineUtc)
                WHERE CompletionStatus = 'AwaitingAck' AND IsCompleted = 0;
            END

            IF COL_LENGTH({QuoteLiteral(fullTableName)}, 'RetryPolicy') IS NULL
                ALTER TABLE {fullTableName} ADD RetryPolicy INT NOT NULL DEFAULT 0;

            IF COL_LENGTH({QuoteLiteral(fullTableName)}, 'Revision') IS NULL
                ALTER TABLE {fullTableName} ADD Revision BIGINT NOT NULL DEFAULT 0;

            IF COL_LENGTH({QuoteLiteral(fullTableName)}, 'Scope') IS NULL
                ALTER TABLE {fullTableName} ADD [Scope] NVARCHAR(255) COLLATE Latin1_General_100_BIN2 NOT NULL DEFAULT N'default';

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID({QuoteLiteral(fullTableName)})
                           AND name = N'IX_ScopeDue')
                EXEC({QuoteLiteral($"CREATE INDEX IX_ScopeDue ON {fullTableName} ([Scope], WhenUtc) WHERE IsCompleted = 0 AND CompletionStatus = 'Pending'")});
            """;
    }

    public string GetBatchUpsertRemindersSql(string schemaName, string tableName, int count, bool insertIfAbsent = false)
    {
        var fullTableName = QualifyTableName(schemaName, tableName);
        var values = Upserts.Get(count);

        var whenMatched = insertIfAbsent ? "" : $"""
            WHEN MATCHED THEN
                UPDATE SET
                    Revision = target.Revision + 1,
                    WhenUtc = source.WhenUtc,
                    RepeatIntervalTicks = source.RepeatIntervalTicks,
                    SerializerId = source.SerializerId,
                    Manifest = source.Manifest,
                    Payload = source.Payload,
                    AttemptCount = source.AttemptCount,
                    RetryPolicy = source.RetryPolicy,
                    LastFailureReason = source.LastFailureReason,
                    MaxDeliveryWindowTicks = source.MaxDeliveryWindowTicks,
                    DeliveryDeadlineUtc = source.DeliveryDeadlineUtc,
                    IsCompleted = 0,
                    CompletedAtUtc = NULL,
                    CompletionStatus = 'Pending',
                    DeliveredAtUtc = NULL,
                    AckDeadlineUtc = NULL
            """;

        return $"""
            MERGE {fullTableName}{(insertIfAbsent ? " WITH (HOLDLOCK)" : "")} AS target
            USING (VALUES
                {values}
            ) AS source(ShardRegionName, EntityId, ReminderKey, WhenUtc, DueTimeUtc, RepeatIntervalTicks,
                        SerializerId, Manifest, Payload, AttemptCount, RetryPolicy, LastFailureReason,
                        MaxDeliveryWindowTicks, DeliveryDeadlineUtc)
            ON target.ShardRegionName = source.ShardRegionName
               AND target.EntityId = source.EntityId
               AND target.ReminderKey = source.ReminderKey
               AND target.DueTimeUtc = source.DueTimeUtc
            {whenMatched}
            WHEN NOT MATCHED THEN
                INSERT (ShardRegionName, EntityId, ReminderKey, WhenUtc, DueTimeUtc, RepeatIntervalTicks,
                        SerializerId, Manifest, Payload, AttemptCount, RetryPolicy, LastFailureReason,
                        MaxDeliveryWindowTicks, DeliveryDeadlineUtc,
                        IsCompleted, CompletedAtUtc, CompletionStatus, DeliveredAtUtc, AckDeadlineUtc, [Scope], Revision)
                VALUES (source.ShardRegionName, source.EntityId, source.ReminderKey, source.WhenUtc, source.DueTimeUtc,
                        source.RepeatIntervalTicks, source.SerializerId, source.Manifest, source.Payload,
                        source.AttemptCount, source.RetryPolicy, source.LastFailureReason, source.MaxDeliveryWindowTicks,
                        source.DeliveryDeadlineUtc, 0, NULL, 'Pending', NULL, NULL, @Scope, 1);
            """;
    }

    public string GetSelectDueRemindersSql(string schemaName, string tableName, int maxCount, SqlSchedulerScope scope)
    {
        if (maxCount < 1)
            throw new ArgumentOutOfRangeException(nameof(maxCount), "maxCount must be greater than or equal to 1.");

        var fullTableName = QualifyTableName(schemaName, tableName);

        return $"""
            SELECT TOP ({maxCount}) ShardRegionName, EntityId, ReminderKey, WhenUtc, DueTimeUtc, RepeatIntervalTicks,
                   SerializerId, Manifest, Payload, AttemptCount, RetryPolicy, LastFailureReason,
                   MaxDeliveryWindowTicks, DeliveryDeadlineUtc, Revision
            FROM {fullTableName}
            WHERE {scope.Predicate}IsCompleted = 0
              AND CompletionStatus = 'Pending'
              AND WhenUtc <= @UntilDeadline
              AND (DeliveryDeadlineUtc IS NULL OR DeliveryDeadlineUtc > @Now OR RepeatIntervalTicks IS NOT NULL)
            ORDER BY WhenUtc ASC;
            """;
    }

    public string GetBatchConditionalRetriesSql(string schemaName, string tableName, int count, RetryGuard guard = RetryGuard.Legacy)
    {
        var fullTableName = QualifyTableName(schemaName, tableName);
        var expected = BatchSql.UsesRevision(guard) ? "expected_revision" : "expected_when, expected_attempt, expected_ack";
        var values = (BatchSql.UsesRevision(guard) ? BatchSql.VersionedRetryRows : BatchSql.RetryRows).Get(count);

        const string legacy = """
            ((t.CompletionStatus = 'AwaitingAck' AND t.AckDeadlineUtc = v.expected_ack)
             OR (t.CompletionStatus = 'Pending' AND v.expected_ack IS NULL
                 AND t.WhenUtc = v.expected_when AND t.AttemptCount = v.expected_attempt))
            """;
        var predicate = guard switch
        {
            RetryGuard.Pending => "t.CompletionStatus = 'Pending' AND t.Revision = v.expected_revision",
            RetryGuard.AwaitingAck => "t.CompletionStatus = 'AwaitingAck' AND t.Revision = v.expected_revision",
            RetryGuard.Migrated => "t.Revision = 0 AND " + legacy,
            _ => legacy
        };

        return $"""
            UPDATE t
            SET Revision = t.Revision + 1,
                WhenUtc = v.retry_at,
                AttemptCount = v.retry_attempt,
                LastFailureReason = v.reason,
                CompletionStatus = v.status,
                IsCompleted = CASE WHEN v.status = 'Pending' THEN 0 ELSE 1 END,
                CompletedAtUtc = v.completed_at,
                DeliveredAtUtc = NULL,
                AckDeadlineUtc = NULL
            FROM {fullTableName} AS t
            INNER JOIN (VALUES {values}) AS v(region, entity, reminder, due, {expected}, retry_at, retry_attempt, reason, status, completed_at)
                ON t.ShardRegionName = v.region AND t.EntityId = v.entity
              AND t.ReminderKey = v.reminder AND t.DueTimeUtc = v.due
              AND t.IsCompleted = 0
              AND {predicate};
            {CaptureRowCount}
            """;
    }

    public string GetBatchMarkCompletedSql(string schemaName, string tableName, int count, bool activeOnly = false, bool checkRevision = false)
    {
        var fullTableName = QualifyTableName(schemaName, tableName);
        var values = (checkRevision ? VersionedCompletions : Completions).Get(count);

        return $"""
            UPDATE t
            SET t.IsCompleted = 1,
                t.CompletedAtUtc = @CompletedAtUtc,
                t.CompletionStatus = @CompletionStatus,
                t.DeliveredAtUtc = NULL,
                t.AckDeadlineUtc = NULL
            FROM {fullTableName} t
            INNER JOIN (VALUES
                {values}
            ) AS v(ShardRegionName, EntityId, ReminderKey, DueTimeUtc{(checkRevision ? ", ExpectedRevision" : "")})
            ON t.ShardRegionName = v.ShardRegionName
               AND t.EntityId = v.EntityId
               AND t.ReminderKey = v.ReminderKey
               AND t.DueTimeUtc = v.DueTimeUtc
               {(checkRevision ? "AND t.Revision = v.ExpectedRevision AND t.IsCompleted = 0 AND t.CompletionStatus = 'Pending'" : "")}
            {(activeOnly ? "WHERE t.CompletionStatus IN ('Pending', 'AwaitingAck')" : "")};
            {CaptureRowCount}
            """;
    }

    public string GetExpireRemindersSql(string schemaName, string tableName, SqlSchedulerScope scope)
    {
        var fullTableName = QualifyTableName(schemaName, tableName);

        return $"""
            UPDATE {fullTableName}
            SET IsCompleted = 1,
                CompletedAtUtc = @Now,
                CompletionStatus = 'Expired',
                DeliveredAtUtc = NULL,
                AckDeadlineUtc = NULL
            WHERE {scope.Predicate}IsCompleted = 0
              AND DeliveryDeadlineUtc IS NOT NULL
              AND DeliveryDeadlineUtc <= @Now
              AND (CompletionStatus <> 'Pending' OR RepeatIntervalTicks IS NULL);
            {CaptureRowCount}
            """;
    }

    public string GetCleanupSql(string schemaName, string tableName, SqlSchedulerScope scope)
    {
        var fullTableName = QualifyTableName(schemaName, tableName);

        return $"""
            DELETE FROM {fullTableName}
            WHERE {scope.Predicate}IsCompleted = 1
              AND CompletedAtUtc < @OlderThan;
            """;
    }

    public string GetOverviewAggregateSql(string schemaName, string tableName, SqlSchedulerScope scope)
    {
        var fullTableName = QualifyTableName(schemaName, tableName);

        return $"""
            SELECT COUNT(*) AS TotalCount, MIN(WhenUtc) AS NextWhenUtc
            FROM {fullTableName}
            WHERE {scope.Predicate}IsCompleted = 0
              AND CompletionStatus = 'Pending'
              AND (DeliveryDeadlineUtc IS NULL OR DeliveryDeadlineUtc > @Now OR RepeatIntervalTicks IS NOT NULL);
            """;
    }

    public string GetNextReminderTimeSql(string schemaName, string tableName, SqlSchedulerScope scope)
    {
        var fullTableName = QualifyTableName(schemaName, tableName);

        return $"""
            SELECT WhenUtc
            FROM {fullTableName}
            WHERE {scope.Predicate}IsCompleted = 0
              AND CompletionStatus = 'Pending'
              AND (DeliveryDeadlineUtc IS NULL OR DeliveryDeadlineUtc > @Now OR RepeatIntervalTicks IS NOT NULL)
            ORDER BY WhenUtc ASC
            OFFSET @Skip ROWS FETCH NEXT 1 ROW ONLY;
            """;
    }

    public string GetCancelReminderSql(string schemaName, string tableName)
    {
        var fullTableName = QualifyTableName(schemaName, tableName);

        return $"""
            UPDATE {fullTableName}
            SET IsCompleted = 1,
                CompletedAtUtc = @CompletedAtUtc,
                CompletionStatus = 'Cancelled',
                DeliveredAtUtc = NULL,
                AckDeadlineUtc = NULL
            WHERE ShardRegionName = @ShardRegionName
              AND EntityId = @EntityId
              AND ReminderKey = @ReminderKey
              AND IsCompleted = 0;
            {CaptureRowCount}
            """;
    }

    public string GetCancelAllRemindersSql(string schemaName, string tableName)
    {
        var fullTableName = QualifyTableName(schemaName, tableName);

        return $"""
            UPDATE {fullTableName}
            SET IsCompleted = 1,
                CompletedAtUtc = @CompletedAtUtc,
                CompletionStatus = 'Cancelled',
                DeliveredAtUtc = NULL,
                AckDeadlineUtc = NULL
            WHERE ShardRegionName = @ShardRegionName
              AND EntityId = @EntityId
              AND IsCompleted = 0;
            """;
    }

    public string GetFetchRemindersSql(string schemaName, string tableName, bool paged = true)
    {
        var fullTableName = QualifyTableName(schemaName, tableName);

        return $"""
            SELECT {(paged ? "TOP (@Limit) " : "")}ShardRegionName, EntityId, ReminderKey, WhenUtc, DueTimeUtc, RepeatIntervalTicks,
                   SerializerId, Manifest, Payload, AttemptCount, RetryPolicy, LastFailureReason,
                   MaxDeliveryWindowTicks, DeliveryDeadlineUtc
            FROM {fullTableName}
            WHERE ShardRegionName = @ShardRegionName
              AND EntityId = @EntityId
              AND IsCompleted = 0
              AND (DeliveryDeadlineUtc IS NULL
                   OR DeliveryDeadlineUtc > @Now
                   OR (RepeatIntervalTicks IS NOT NULL AND CompletionStatus = 'Pending'))
            ORDER BY WhenUtc, ReminderKey, DueTimeUtc;
            """;
    }

    public string GetBatchMarkAsAwaitingAckSql(string schemaName, string tableName, int count, bool checkRevision = false)
    {
        var fullTableName = QualifyTableName(schemaName, tableName);
        var values = (checkRevision ? VersionedAwaitingAck : AwaitingAck).Get(count);

        return $"""
            UPDATE t
            SET t.CompletionStatus = 'AwaitingAck',
                t.DeliveredAtUtc = v.DeliveredAtUtc,
                t.AckDeadlineUtc = v.AckDeadlineUtc
            FROM {fullTableName} t
            INNER JOIN (VALUES
                {values}
            ) AS v(ShardRegionName, EntityId, ReminderKey, DueTimeUtc, DeliveredAtUtc, AckDeadlineUtc{(checkRevision ? ", ExpectedRevision" : "")})
            ON t.ShardRegionName = v.ShardRegionName
               AND t.EntityId = v.EntityId
               AND t.ReminderKey = v.ReminderKey
               AND t.DueTimeUtc = v.DueTimeUtc
            WHERE t.IsCompleted = 0
              AND t.CompletionStatus = 'Pending'
              {(checkRevision ? "AND t.Revision = v.ExpectedRevision" : "")};
            {CaptureRowCount}
            """;
    }

    public string GetTimedOutAckRemindersSql(string schemaName, string tableName, int maxCount, SqlSchedulerScope scope)
    {
        if (maxCount < 1)
            throw new ArgumentOutOfRangeException(nameof(maxCount), "maxCount must be greater than or equal to 1.");

        var fullTableName = QualifyTableName(schemaName, tableName);

        return $"""
            SELECT TOP ({maxCount}) ShardRegionName, EntityId, ReminderKey, WhenUtc, DueTimeUtc, RepeatIntervalTicks,
                   SerializerId, Manifest, Payload, AttemptCount, RetryPolicy, LastFailureReason,
                   MaxDeliveryWindowTicks, DeliveryDeadlineUtc, AckDeadlineUtc, Revision
            FROM {fullTableName}
            WHERE {scope.Predicate}CompletionStatus = 'AwaitingAck'
              AND IsCompleted = 0
              AND AckDeadlineUtc <= @Now
            ORDER BY AckDeadlineUtc ASC;
            """;
    }

    public string GetAcknowledgeReminderSql(string schemaName, string tableName)
    {
        var fullTableName = QualifyTableName(schemaName, tableName);

        return $"""
            UPDATE {fullTableName}
            SET IsCompleted = 1,
                CompletedAtUtc = @AckedAtUtc,
                CompletionStatus = 'Delivered',
                DeliveredAtUtc = NULL,
                AckDeadlineUtc = NULL
            WHERE ShardRegionName = @ShardRegionName
              AND EntityId = @EntityId
              AND ReminderKey = @ReminderKey
              AND DueTimeUtc = @DueTimeUtc
              AND CompletionStatus = 'AwaitingAck'
              AND IsCompleted = 0
              AND (DeliveryDeadlineUtc IS NULL OR DeliveryDeadlineUtc > @AckedAtUtc);
            {CaptureRowCount}
            """;
    }

    public string GetBatchAcknowledgeRemindersSql(string schemaName, string tableName, int count)
    {
        var fullTableName = QualifyTableName(schemaName, tableName);
        var values = Acknowledgements.Get(count);

        return $"""
            UPDATE t
            SET t.IsCompleted = 1,
                t.CompletedAtUtc = v.AckedAtUtc,
                t.CompletionStatus = 'Delivered',
                t.DeliveredAtUtc = NULL,
                t.AckDeadlineUtc = NULL
            FROM {fullTableName} t
            INNER JOIN (VALUES
                {values}
            ) AS v(ShardRegionName, EntityId, ReminderKey, DueTimeUtc, AckedAtUtc)
            ON t.ShardRegionName = v.ShardRegionName
               AND t.EntityId = v.EntityId
               AND t.ReminderKey = v.ReminderKey
               AND t.DueTimeUtc = v.DueTimeUtc
            WHERE t.CompletionStatus = 'AwaitingAck'
              AND t.IsCompleted = 0
              AND (t.DeliveryDeadlineUtc IS NULL OR t.DeliveryDeadlineUtc > v.AckedAtUtc);
            {CaptureRowCount}
            """;
    }

    public DbConnection CreateConnection(string connectionString)
    {
        return new SqlConnection(connectionString);
    }

    // ExecuteNonQuery includes writes performed by triggers. Capture the target UPDATE's
    // count immediately, using an output parameter so trigger result sets cannot mask it.
    private const string CaptureRowCount = "SET @ReminderRows = @@ROWCOUNT;";

    internal static async Task<int> ExecuteUpdateAsync(DbCommand command, CancellationToken cancellationToken)
    {
        var rows = new SqlParameter("@ReminderRows", SqlDbType.Int) { Direction = ParameterDirection.Output };
        command.Parameters.Add(rows);
        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
            return (int)rows.Value;
        }
        catch (SqlException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("SQL Server reminder update cancelled.", ex, cancellationToken);
        }
    }

    internal static bool Matched(int affected, int expected) => affected == expected;

    internal const int MaxKeyColumnLength = 255;

    internal static void BindBatchKey(DbCommand command, int index, ReminderEntity entity, ReminderKey key)
    {
        var parameters = ((SqlCommand)command).Parameters;
        Add(Occurrence.Region[index], entity.ShardRegionName);
        Add(Occurrence.EntityId[index], entity.EntityId);
        Add(Occurrence.Key[index], key.Name);

        void Add(string name, string? value)
        {
            // Match the indexed columns so SQL Server can seek on the VALUES join.
            // SqlClient truncates to Size. Keep oversized inputs intact for direct callers.
            var size = value is { Length: > MaxKeyColumnLength } ? -1 : MaxKeyColumnLength;
            parameters.Add(name, SqlDbType.NVarChar, size).Value = (object?)value ?? DBNull.Value;
        }
    }

    public void AddParameter(DbCommand command, string name, object value)
    {
        var sqlCommand = (SqlCommand)command;

        if (value == null)
        {
            sqlCommand.Parameters.AddWithValue(name, DBNull.Value);
            return;
        }

        switch (value)
        {
            case DateTimeOffset dto:
                sqlCommand.Parameters.Add(name, SqlDbType.DateTime2).Value = dto.UtcDateTime;
                break;
            case DateTime dt:
                sqlCommand.Parameters.Add(name, SqlDbType.DateTime2).Value = dt;
                break;
            case byte[] bytes:
                sqlCommand.Parameters.Add(name, SqlDbType.VarBinary, -1).Value = bytes;
                break;
            case string str:
                sqlCommand.Parameters.Add(name, SqlDbType.NVarChar, -1).Value = str;
                break;
            case long lng:
                sqlCommand.Parameters.Add(name, SqlDbType.BigInt).Value = lng;
                break;
            case int i:
                sqlCommand.Parameters.Add(name, SqlDbType.Int).Value = i;
                break;
            case bool b:
                sqlCommand.Parameters.Add(name, SqlDbType.Bit).Value = b;
                break;
            default:
                sqlCommand.Parameters.AddWithValue(name, value);
                break;
        }
    }
}
