#nullable enable

using System.Data;
using System.Text.RegularExpressions;
using Akka.Reminders.MySql.Internal;
using Akka.Reminders.PostgreSql.Internal;
using Akka.Reminders.Sql.Shared;
using Akka.Reminders.Sqlite.Internal;
using Akka.Reminders.SqlServer.Internal;
using Akka.Reminders.Storage;
using Microsoft.Data.Sqlite;

namespace Akka.Reminders.Tests.Storage;

public sealed class SqlSharedSpecs
{
    [Theory(DisplayName = "Scoped queries bind only the persisted role with the marker expected by the driver")]
    [InlineData(true, "Scope")]
    [InlineData(false, "@Scope")]
    public void Should_BindOnlyScope_When_PollingMultipleRegions(bool bindWithoutPrefix, string scopeName)
    {
        string[] regions = ["invoices", "payments"];
        var named = new SqlSchedulerScope("billing", regions, bindWithoutPrefix: bindWithoutPrefix);
        Assert.Equal("scope = @Scope AND ", named.Predicate);
        using var billing = new SqliteCommand();
        named.Bind(billing);
        var parameter = Assert.Single(billing.Parameters.Cast<SqliteParameter>());
        Assert.Equal(scopeName, parameter.ParameterName);
        Assert.Equal("billing", parameter.Value);

        var fallback = new SqlSchedulerScope(null, regions, bindWithoutPrefix: bindWithoutPrefix);
        Assert.Equal("scope = 'default' AND ", fallback.Predicate);
        using var defaults = new SqliteCommand();
        fallback.Bind(defaults);
        Assert.Empty(defaults.Parameters);
    }

    [Fact(DisplayName = "MySQL only requests the scoped due index on upgraded tables")]
    public void Should_HintScopedIndex_When_PollingMigratedMySqlTables()
    {
        var dialect = new MySqlDialect("custom_reminders");
        string[] Queries(SqlSchedulerScope? scope) =>
        [
            dialect.GetSelectDueRemindersSql(100, scope),
            dialect.GetOverviewAggregateSql(scope),
            dialect.GetNextReminderTimeSql(scope)
        ];

        Assert.All(Queries(null), sql => Assert.DoesNotContain("ix_scope_due", sql));
        foreach (var scope in new[] { new SqlSchedulerScope(null, []), new SqlSchedulerScope("billing", ["invoices"]) })
        {
            Assert.All(Queries(scope), sql =>
            {
                Assert.Contains("/*+ INDEX(r ix_scope_due) */", sql);
                Assert.Contains("FROM `custom_reminders` AS r", sql);
            });
        }
    }

    [Fact(DisplayName = "Should_BoundEntityQueries_When_ListingAPage")]
    public void Should_BoundEntityQueries_When_ListingAPage()
    {
        var sqlServer = SqlServerDialect.Instance.GetFetchRemindersSql("s", "t");
        Assert.Contains("TOP (@Limit)", sqlServer);
        Assert.Contains("ORDER BY WhenUtc, ReminderKey, DueTimeUtc", sqlServer);

        string[] statements =
        [
            new MySqlDialect("t").GetFetchRemindersSql(),
            PostgreSqlDialect.Instance.GetFetchRemindersSql("s", "t"),
            SqliteDialect.Instance.GetFetchRemindersSql("t")
        ];
        foreach (var sql in statements)
        {
            Assert.Contains("LIMIT @Limit", sql);
            Assert.Contains("ORDER BY when_utc, reminder_key, due_time_utc", sql);
        }
    }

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

    [Fact(DisplayName = "Should_ReuseSlotsAcrossStatements_When_DriversUseDifferentParameterMarkers")]
    public void Should_ReuseSlotsAcrossStatements_When_DriversUseDifferentParameterMarkers()
    {
        const int last = SqlBatchParameters.MaxRemindersPerStatusUpdate - 1;
        Assert.Equal("b299", SqlBatchParameters.Unprefixed.Occurrence.EntityId[last]);
        Assert.Equal("@b299", SqlBatchParameters.Prefixed.Occurrence.EntityId[last]);
        Assert.Same(SqlBatchParameters.Unprefixed.Occurrence.Acked, SqlBatchParameters.Unprefixed.Upsert.WhenUtc);
        Assert.Same(SqlBatchParameters.Prefixed.Occurrence.Acked, SqlBatchParameters.Prefixed.Upsert.WhenUtc);
    }

    [Fact(DisplayName = "Should_UseDistinctParameterNames_When_BuildingFullBatches")]
    public void Should_UseDistinctParameterNames_When_BuildingFullBatches()
    {
        const int writes = SqlBatchParameters.MaxUpsertedRemindersPerStatement;
        const int updates = SqlBatchParameters.MaxRemindersPerStatusUpdate;
        var dialect = PostgreSqlDialect.Instance;
        AssertNames(dialect.GetBatchUpsertRemindersSql("s", "t", writes), writes * 14);
        AssertNames(dialect.GetBatchUpsertRemindersSql("s", "t", writes, includeRetryPolicy: false), writes * 13);
        AssertNames(dialect.GetBatchConditionalRetriesSql("s", "t", writes), writes * 12);
        AssertNames(dialect.GetBatchMarkCompletedSql("s", "t", updates), updates * 4);
        AssertNames(dialect.GetBatchAcknowledgeRemindersSql("s", "t", updates), updates * 5);
        AssertNames(dialect.GetBatchMarkAsAwaitingAckSql("s", "t", updates), updates * 6);

        static void AssertNames(string sql, int expected)
        {
            var names = Regex.Matches(sql, @"@[a-z]+[0-9]+").Select(match => match.Value);
            Assert.Equal(expected, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }
    }

    [Fact(DisplayName = "Should_KeepCachedRowsSeparate_When_SchemaOrBatchSizeChanges")]
    public void Should_KeepCachedRowsSeparate_When_SchemaOrBatchSizeChanges()
    {
        var current = BatchSql.UpsertRows(includeRetryPolicy: true);
        var legacy = BatchSql.UpsertRows(includeRetryPolicy: false);
        var bareCurrent = BatchSql.UpsertRows(includeRetryPolicy: true, bindWithoutPrefix: true);
        var bareLegacy = BatchSql.UpsertRows(includeRetryPolicy: false, bindWithoutPrefix: true);
        foreach (var count in new[] { 1, 8, 60, 100, 120 })
        {
            var rows = current.Get(count);
            Assert.Same(rows, current.Get(count));
            Assert.Equal(rows, bareCurrent.Get(count));
            Assert.Equal(legacy.Get(count), bareLegacy.Get(count));
            Assert.StartsWith("(@a0, @b0, @c0, @e0, @d0, ", rows);
            Assert.Contains($"@j{count - 1}, @k{count - 1}, @l{count - 1}", rows);
            Assert.DoesNotContain($"@i{count},", rows);
            Assert.DoesNotContain("@k", legacy.Get(count));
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
                Assert.Equal(current, sql.Contains("@k0"));
                Assert.Contains($"@i{count - 1},", sql);
                Assert.DoesNotContain($"@i{count},", sql);
            }
        });
    }

    [Theory(DisplayName = "Should_KeepCommittedResults_When_CancelledAfterFirstAcknowledgement")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Should_KeepCommittedResults_When_CancelledAfterFirstAcknowledgement(bool fallback)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var check = connection.CreateCommand();
        check.CommandText = "CREATE TABLE acknowledgements (id INTEGER PRIMARY KEY)";
        await check.ExecuteNonQueryAsync(ct);

        using var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var first = new ReminderAcknowledgement(new ReminderEntity("region", "id"), new ReminderKey("first"),
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        var second = first with { Key = new ReminderKey("second") };
        var third = first with { Key = new ReminderKey("third") };
        var attempts = 0;
        const string insert = "INSERT INTO acknowledgements DEFAULT VALUES";
        var writer = new AcknowledgementWriter(fallback ? 2 : 1, 30, (command, _, offset, _) =>
        {
            // Force a row count mismatch to exercise the single-row fallback.
            command.CommandText = fallback ? "DELETE FROM acknowledgements WHERE 0" : insert;
            attempts++;
            if (offset == 1)
                source.Cancel();
        }, (command, row) =>
        {
            attempts++;
            command.CommandText = insert;
            if (row == second)
                source.Cancel();
        }, SqliteDialect.Matched);

        var results = await writer.WriteAsync(connection, [first, second, third], source.Token);
        Assert.Equal(fallback ? 3 : 2, attempts);
        Assert.Equal([first.Key, second.Key, third.Key], results.Select(r => r.Key).ToArray());
        Assert.Equal(ReminderAckStorageStatus.Success, results[0].Status);
        Assert.All(results.Skip(1), result => Assert.Equal(ReminderAckStorageStatus.Error, result.Status));

        check.CommandText = "SELECT COUNT(*) FROM acknowledgements";
        Assert.Equal(1L, await check.ExecuteScalarAsync(ct));
    }

    [Fact(DisplayName = "Should_NotReplay_When_FallbackWriteLandsButReplyIsLost")]
    public async Task Should_NotReplay_When_FallbackWriteLandsButReplyIsLost()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var check = connection.CreateCommand();
        check.CommandText = "CREATE TABLE replies (id INTEGER PRIMARY KEY)";
        await check.ExecuteNonQueryAsync(ct);
        var rows = Enumerable.Range(0, 3).Select(i => new ReminderAcknowledgement(
            new ReminderEntity("region", "id"), new ReminderKey($"key{i}"), DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch)).ToArray();
        var calls = 0;
        var writer = new AcknowledgementWriter(3, 30,
            (command, _, _, _) => command.CommandText = "DELETE FROM replies WHERE 0",
            (command, _) => command.CommandText = "INSERT INTO replies DEFAULT VALUES",
            SqliteDialect.Matched, executeUpdate: async (command, token) =>
            {
                var count = await command.ExecuteNonQueryAsync(token);
                if (++calls == 3)
                {
                    source.Cancel();
                    throw new InvalidOperationException("Driver lost the reply after writing");
                }

                return count;
            });

        var results = await writer.WriteAsync(connection, rows, source.Token);
        Assert.Equal(3, calls);
        Assert.True(results[0].Success);
        Assert.All(results.Skip(1), result => Assert.Equal(ReminderAckStorageStatus.Error, result.Status));
        check.CommandText = "SELECT COUNT(*) FROM replies";
        Assert.Equal(2L, await check.ExecuteScalarAsync(ct));
    }
}
