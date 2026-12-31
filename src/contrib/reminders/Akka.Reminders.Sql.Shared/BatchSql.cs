#nullable enable

using System.Text;
using Microsoft.Extensions.ObjectPool;
using static Akka.Reminders.Sql.Shared.SqlBatchParameters.Prefixed;

namespace Akka.Reminders.Sql.Shared;

// Each instance caches one SQL shape. Only table-independent fragments can be shared
// across storage instances. Statements containing identifiers belong to a single table.
internal sealed class BatchSql(Func<StringBuilder, int, string> build)
{
    // Share only scratch buffers across tables. SQL contains placeholders, never payloads.
    private static readonly ObjectPool<StringBuilder> Builders =
        new DefaultObjectPoolProvider { MaximumRetained = 2 }.CreateStringBuilderPool(1024, 110_000);

    private readonly string?[] _common = new string?[14];

    internal static BatchSql Rows(Action<StringBuilder, int> appendRow, string separator = ",\n                ")
        => new((sql, count) =>
        {
            for (var i = 0; i < count; i++)
            {
                if (i > 0)
                    sql.Append(separator);
                appendRow(sql, i);
            }
            return sql.ToString();
        });

    // PostgreSQL, SQL Server and SQLite bind the same ordered values. The dialect supplies
    // any trailing initial state columns.
    internal static BatchSql UpsertRows(string initialState = "", bool bindWithoutPrefix = false)
    {
        var occurrence = bindWithoutPrefix ? SqlBatchParameters.Unprefixed.Occurrence : Occurrence;
        var upsert = bindWithoutPrefix ? SqlBatchParameters.Unprefixed.Upsert : Upsert;
        var marker = bindWithoutPrefix ? "@" : "";
        return Rows((sql, i) =>
        {
            sql.Append($"({marker}{occurrence.Region[i]}, {marker}{occurrence.EntityId[i]}, {marker}{occurrence.Key[i]}, {marker}{upsert.WhenUtc[i]}, {marker}{occurrence.Due[i]}, ");
            sql.Append($"{marker}{upsert.RepeatIntervalTicks[i]}, {marker}{upsert.SerializerId[i]}, {marker}{upsert.Manifest[i]}, {marker}{upsert.Payload[i]}, {marker}{upsert.AttemptCount[i]}, ");
            sql.Append($"{marker}{upsert.RetryPolicy[i]}, ");
            sql.Append($"{marker}{upsert.LastFailureReason[i]}, {marker}{upsert.MaxDeliveryWindowTicks[i]}, {marker}{upsert.DeliveryDeadlineUtc[i]}");
            sql.Append(initialState).Append(')');
        });
    }

    internal static bool UsesRevision(RetryGuard guard) => guard is RetryGuard.Pending or RetryGuard.AwaitingAck;

    internal static string RetryPredicate(RetryGuard guard) => guard switch
    {
        RetryGuard.Pending => "t.completion_status = 'Pending' AND t.revision = v.expected_revision",
        RetryGuard.AwaitingAck => "t.completion_status = 'AwaitingAck' AND t.revision = v.expected_revision",
        RetryGuard.Migrated => "t.revision = 0 AND " + LegacyRetryPredicate,
        _ => LegacyRetryPredicate
    };

    private const string LegacyRetryPredicate = """
        ((t.completion_status = 'AwaitingAck' AND t.ack_deadline_utc = v.expected_ack)
         OR (t.completion_status = 'Pending' AND v.expected_ack IS NULL
             AND t.when_utc = v.expected_when AND t.attempt_count = v.expected_attempt))
        """;

    // SQL Server and SQLite accept the same retry rows. PostgreSQL casts nullable timestamps.
    internal static readonly BatchSql RetryRows = BuildRetryRows(false);
    internal static readonly BatchSql VersionedRetryRows = BuildRetryRows(true);

    private static BatchSql BuildRetryRows(bool versioned) => Rows((sql, i) =>
    {
        sql.Append($"({Occurrence.Region[i]}, {Occurrence.EntityId[i]}, {Occurrence.Key[i]}, {Occurrence.Due[i]}, ");
        if (versioned)
            sql.Append($"{Occurrence.Revision[i]}, ");
        else
            sql.Append($"{Retry.ExpectedWhen[i]}, {Retry.ExpectedAttempt[i]}, {Retry.ExpectedAck[i]}, ");
        sql.Append($"{Retry.When[i]}, {Retry.Attempt[i]}, {Retry.Reason[i]}, {Retry.Status[i]}, {Retry.Completed[i]})");
    });

    internal string Get(int count)
    {
        // Small batches, scheduler defaults (100, 256), and full provider chunks.
        var slot = count switch
        {
            >= 1 and <= 8 => count - 1,
            60 => 8,
            100 => 9,
            120 => 10,
            200 => 11,
            256 => 12,
            300 => 13,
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
