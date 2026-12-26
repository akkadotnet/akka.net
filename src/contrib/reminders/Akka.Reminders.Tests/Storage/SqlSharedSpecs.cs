#nullable enable

using System.Data;
using Akka.Reminders.PostgreSql.Internal;
using Akka.Reminders.Sql.Shared;
using Akka.Reminders.Sqlite.Internal;
using Akka.Reminders.SqlServer.Internal;
using Akka.Reminders.Storage;
using Microsoft.Data.Sqlite;

namespace Akka.Reminders.Tests.Storage;

public sealed class SqlSharedSpecs
{
    [Theory(DisplayName = "Should_ResolveOnlyProjectedColumns_When_ColumnOrderAndSchemaVary")]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void Should_ResolveOnlyProjectedColumns_When_ColumnOrderAndSchemaVary(
        bool pascalCase, bool retryPolicy, bool ackDeadline)
    {
        using var table = new DataTable();
        if (ackDeadline)
            table.Columns.Add(pascalCase ? "AckDeadlineUtc" : "ack_deadline_utc");

        string[] names = pascalCase
            ? ["Payload", "ReminderKey", "EntityId", "DueTimeUtc", "ShardRegionName", "WhenUtc",
                "RepeatIntervalTicks", "SerializerId", "Manifest", "AttemptCount", "LastFailureReason",
                "MaxDeliveryWindowTicks", "DeliveryDeadlineUtc"]
            : ["payload", "reminder_key", "entity_id", "due_time_utc", "shard_region_name", "when_utc",
                "repeat_interval_ticks", "serializer_id", "manifest", "attempt_count", "last_failure_reason",
                "max_delivery_window_ticks", "delivery_deadline_utc"];
        foreach (var name in names)
            table.Columns.Add(name);
        if (retryPolicy)
            table.Columns.Add(pascalCase ? "RetryPolicy" : "retry_policy");

        using var reader = table.CreateDataReader();
        var columns = new ReminderColumns(reader, retryPolicy, ackDeadline, pascalCase);
        Assert.Equal(ackDeadline ? 0 : -1, columns.AckDeadline);
        Assert.Equal(retryPolicy ? reader.FieldCount - 1 : -1, columns.RetryPolicy);
        Assert.Equal(names, new[] { columns.Payload, columns.Key, columns.EntityId, columns.Due, columns.Region,
            columns.When, columns.RepeatInterval, columns.SerializerId, columns.Manifest, columns.AttemptCount,
            columns.LastFailureReason, columns.MaxWindow, columns.DeliveryDeadline }.Select(reader.GetName));
    }

    [Fact(DisplayName = "Should_KeepCachedRowsSeparate_When_SchemaOrBatchSizeChanges")]
    public void Should_KeepCachedRowsSeparate_When_SchemaOrBatchSizeChanges()
    {
        var current = BatchSql.UpsertRows(includeRetryPolicy: true);
        var legacy = BatchSql.UpsertRows(includeRetryPolicy: false);
        foreach (var count in new[] { 1, 8, 60, 100, 120 })
        {
            var rows = current.Get(count);
            Assert.Same(rows, current.Get(count));
            Assert.Contains($"@AttemptCount{count - 1}, @RetryPolicy{count - 1}, @LastFailureReason{count - 1}", rows);
            Assert.DoesNotContain($"@Payload{count},", rows);
            Assert.DoesNotContain("@RetryPolicy", legacy.Get(count));
        }
    }

    [Fact(DisplayName = "Should_ReuseOnlyCommonSizes_When_BuildingNumberedPredicates")]
    public void Should_ReuseOnlyCommonSizes_When_BuildingNumberedPredicates()
    {
        var predicates = BatchSql.Rows(static (sql, i) => sql.Append($"id = @id{i}"), " OR ");
        Assert.Equal("id = @id0 OR id = @id1", predicates.Get(2));
        foreach (var count in new[] { 200, 256, 300 })
        {
            var rows = predicates.Get(count);
            Assert.EndsWith($"id = @id{count - 1}", rows);
            Assert.Same(rows, predicates.Get(count));
        }

        var uncommon = predicates.Get(9);
        Assert.Equal(uncommon, predicates.Get(9));
        Assert.NotSame(uncommon, predicates.Get(9));
    }

    [Fact(DisplayName = "Should_DeduplicateOnlyMatchingOccurrences_When_ReadingOverlappingPages")]
    public void Should_DeduplicateOnlyMatchingOccurrences_When_ReadingOverlappingPages()
    {
        var first = new ReminderIdentity(new ReminderEntity("region", "entity"), new ReminderKey("key"),
            DateTimeOffset.UnixEpoch);
        var seen = new HashSet<ReminderIdentity> { first };
        Assert.False(seen.Add(new ReminderIdentity(first.Entity, first.Key, first.DueTimeUtc)));
        Assert.True(seen.Add(first with { DueTimeUtc = first.DueTimeUtc.AddTicks(1) }));
        Assert.True(seen.Add(first with { Key = new ReminderKey("KEY") }));
        Assert.True(seen.Add(first with { Entity = new ReminderEntity("region", "other") }));
    }

    [Fact(DisplayName = "Should_IsolateTablesAndLegacyColumns_When_BatchesAreBuiltConcurrently")]
    public void Should_IsolateTablesAndLegacyColumns_When_BatchesAreBuiltConcurrently()
    {
        Parallel.For(0, 96, i =>
        {
            var schema = $"schema_{i}";
            var table = $"table_{i}";
            var current = i % 2 == 0;
            var count = i % 3 == 0 ? 1 : 60;
            string[] statements =
            [
                PostgreSqlDialect.Instance.GetBatchUpsertRemindersSql(schema, table, count, includeRetryPolicy: current),
                SqlServerDialect.Instance.GetBatchUpsertRemindersSql(schema, table, count, includeRetryPolicy: current),
                SqliteDialect.Instance.GetBatchUpsertRemindersSql(table, count, includeRetryPolicy: current)
            ];
            Assert.Contains(schema, statements[0]);
            Assert.Contains(schema, statements[1]);
            foreach (var sql in statements)
            {
                Assert.Contains(table, sql);
                Assert.Equal(current, sql.Contains("@RetryPolicy0"));
                Assert.Contains($"@Payload{count - 1},", sql);
                Assert.DoesNotContain($"@Payload{count},", sql);
            }
        });
    }

    [Theory(DisplayName = "Should_PropagateCancellation_When_AcknowledgingBatchOrFallback")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Should_PropagateCancellation_When_AcknowledgingBatchOrFallback(bool fallback)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        using var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var writer = new AcknowledgementWriter(1, 30, (command, _, _, _) =>
        {
            if (!fallback)
                source.Cancel();
            command.CommandText = "SELECT 1";
        }, (_, _) => source.Cancel(), SqliteDialect.Matched);
        var ack = new ReminderAcknowledgement(new ReminderEntity("region", "id"), new ReminderKey("key"),
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer.WriteAsync(connection, [ack], source.Token));
    }
}
