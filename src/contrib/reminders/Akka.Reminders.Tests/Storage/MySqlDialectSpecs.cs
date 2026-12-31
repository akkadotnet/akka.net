#nullable enable

using System.Text.RegularExpressions;
using Akka.Reminders.MySql.Internal;
using Akka.Reminders.Sql.Shared;
using MySqlConnector;

namespace Akka.Reminders.Tests.Storage;

public sealed class MySqlDialectSpecs
{
    [Fact(DisplayName = "Should_KeepNumberedParametersDistinct_When_BuildingMaximumBatches")]
    public void Should_KeepNumberedParametersDistinct_When_BuildingMaximumBatches()
    {
        var dialect = new MySqlDialect("reminders");
        const int writes = SqlBatchParameters.MaxUpsertedRemindersPerStatement;
        const int updates = SqlBatchParameters.MaxRemindersPerStatusUpdate;

        Check(dialect.GetBatchUpsertRemindersSql(writes), writes * 14);
        Check(dialect.GetBatchConditionalRetriesSql(writes), writes * 12);
        Check(dialect.GetBatchConditionalRetriesSql(writes, RetryGuard.AwaitingAck), writes * 10);
        Assert.Contains("revision = `reminders`.revision + 1", dialect.GetBatchUpsertRemindersSql(writes));
        Check(dialect.GetBatchMarkCompletedSql(updates), updates * 4);
        Check(dialect.GetBatchMarkAsAwaitingAckSql(updates), updates * 6);
        Check(dialect.GetBatchAcknowledgeRemindersSql(updates), updates * 5);

        static void Check(string sql, int expected)
        {
            var names = Regex.Matches(sql, @"@[a-z]{1,2}\d+\b").Select(m => m.Value);
            Assert.Equal(expected, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }
    }

    [Fact(DisplayName = "Should_ReuseNamesWithSeparateValues_When_BindingDifferentCommands")]
    public void Should_ReuseNamesWithSeparateValues_When_BindingDifferentCommands()
    {
        var dialect = new MySqlDialect("reminders");
        const int index = SqlBatchParameters.MaxRemindersPerStatusUpdate - 1;
        using var first = new MySqlCommand(dialect.GetBatchAcknowledgeRemindersSql(index + 1));
        using var second = new MySqlCommand(dialect.GetBatchMarkAsAwaitingAckSql(index + 1));
        dialect.AddParameter(first, SqlBatchParameters.Unprefixed.Occurrence.EntityId[index], "first");
        dialect.AddParameter(second, SqlBatchParameters.Unprefixed.Occurrence.EntityId[index], "second");

        var placeholder = $"@b{index}";
        Assert.Contains(placeholder, first.CommandText);
        Assert.Contains(placeholder, second.CommandText);
        Assert.Same(first.Parameters[placeholder].ParameterName, second.Parameters[placeholder].ParameterName);
        Assert.Equal("first", first.Parameters[placeholder].Value);
        Assert.Equal("second", second.Parameters[placeholder].Value);
    }

    [Theory(DisplayName = "Should_ReuseCommonBatches_When_SqlShapeMatches")]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(100)]
    [InlineData(120)]
    public void Should_ReuseCommonBatches_When_SqlShapeMatches(int count)
    {
        var dialect = new MySqlDialect("reminders");
        var upsert = dialect.GetBatchUpsertRemindersSql(count);
        var insert = dialect.GetBatchUpsertRemindersSql(count, insertIfAbsent: true);
        var complete = dialect.GetBatchMarkCompletedSql(count);
        var active = dialect.GetBatchMarkCompletedSql(count, activeOnly: true);

        Assert.Same(upsert, dialect.GetBatchUpsertRemindersSql(count));
        Assert.Same(insert, dialect.GetBatchUpsertRemindersSql(count, insertIfAbsent: true));
        Assert.Same(complete, dialect.GetBatchMarkCompletedSql(count));
        Assert.Same(active, dialect.GetBatchMarkCompletedSql(count, activeOnly: true));
        Assert.Contains("incoming.payload", upsert);
        Assert.DoesNotContain("incoming.payload", insert);
        Assert.Contains("t.completion_status IN", active);
        Assert.DoesNotContain("t.completion_status IN", complete);
    }

    [Fact(DisplayName = "Should_ReuseOnlyMatchingRetrySql_When_GuardsShareABatchSize")]
    public void Should_ReuseOnlyMatchingRetrySql_When_GuardsShareABatchSize()
    {
        var dialect = new MySqlDialect("reminders");
        RetryGuard[] guards = [RetryGuard.Pending, RetryGuard.Legacy, RetryGuard.AwaitingAck, RetryGuard.Migrated];
        foreach (var guard in guards)
        {
            var sql = dialect.GetBatchConditionalRetriesSql(8, guard);
            Assert.EndsWith($"AND {BatchSql.RetryPredicate(guard)};", sql);
            Assert.Same(sql, dialect.GetBatchConditionalRetriesSql(8, guard));
        }
    }

    [Fact(DisplayName = "Should_IsolateTablesAndCounts_When_ReusingBatchSql")]
    public void Should_IsolateTablesAndCounts_When_ReusingBatchSql()
    {
        var first = new MySqlDialect("first");
        var second = new MySqlDialect("second");
        foreach (var count in new[] { 1, 2, 8, 9, 100, 120, 256, 300 })
        {
            var sql = first.GetBatchAcknowledgeRemindersSql(count);
            Assert.Contains("UPDATE `first`", sql);
            Assert.Contains("UPDATE `second`", second.GetBatchAcknowledgeRemindersSql(count));
            Assert.Contains($"@e{count - 1} AS", sql);
            Assert.DoesNotContain($"@e{count} AS", sql);
            Assert.Equal(sql, first.GetBatchAcknowledgeRemindersSql(count));
        }
    }

    [Fact(DisplayName = "Should_KeepPooledBuffersIsolated_When_GeneratingBatchesConcurrently")]
    public void Should_KeepPooledBuffersIsolated_When_GeneratingBatchesConcurrently()
    {
        var dialect = new MySqlDialect("shared");
        var reference = new MySqlDialect("shared");
        var counts = new[] { 1, 9, 100, 113, 120 };
        var expected = counts.Select(count => reference.GetBatchConditionalRetriesSql(count)).ToArray();

        Parallel.For(0, 100, i =>
        {
            var index = i % counts.Length;
            Assert.Equal(expected[index], dialect.GetBatchConditionalRetriesSql(counts[index]));
        });
    }
}
