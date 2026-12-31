#nullable enable

using Akka.Reminders.Storage;

namespace Akka.Reminders.Tests.Storage;

public sealed class ReminderRevisionUpgradeSpecs
{
    [Theory(DisplayName = "Automatic and manual revision upgrades preserve existing reminder occurrences")]
    [InlineData("PostgreSql", "postgresql")]
    [InlineData("MySql", "mysql")]
    [InlineData("Sqlite", "sqlite")]
    [InlineData("SqlServer", "sql-server")]
    public Task Should_PreserveExistingRows_When_AddingRevisions(string provider, string script)
    {
        return SqlIdentifierSpecs.WithDatabaseAsync(provider, async (connection, system, ct) =>
        {
            var connectionString = connection.ConnectionString;
            var table = provider is "MySql" or "Sqlite" ? "scheduled_reminders" : "reminders.scheduled_reminders";
            var now = DateTimeOffset.FromUnixTimeSeconds(1800000000);
            var row = new ScheduledReminder(new ReminderEntity("billing", "1"), new ReminderKey("invoice"), now, "original");
            var size = new ReminderBatchSize(1);
            IReminderStorage Open(bool auto) =>
                SqlIdentifierSpecs.CreateStorage(provider, connectionString, system, null, "scheduled_reminders", auto);

            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            foreach (var auto in new[] { false, true })
            {
                Assert.True(await Open(true).UpsertReminderOccurrencesAsync([row], ct));
                command.CommandText = provider == "SqlServer" ? $"""
                    DECLARE @constraint sysname;
                    SELECT @constraint = dc.name FROM sys.default_constraints dc
                    JOIN sys.columns c ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id
                    WHERE dc.parent_object_id = OBJECT_ID('{table}') AND c.name = 'Revision';
                    EXEC('ALTER TABLE {table} DROP CONSTRAINT [' + @constraint + ']');
                    ALTER TABLE {table} DROP COLUMN Revision;
                    """ : $"ALTER TABLE {table} DROP COLUMN revision;";
                await command.ExecuteNonQueryAsync(ct);

                var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    Open(false).GetNextRemindersAsync(now, now, size, ct));
                Assert.Contains("revision", error.Message);

                if (!auto)
                {
                    command.CommandText = await File.ReadAllTextAsync(
                        Path.Combine(AppContext.BaseDirectory, "RevisionMigrations", script + ".sql"), ct);
                    await command.ExecuteNonQueryAsync(ct);
                }

                var host = Open(auto);
                var observed = Assert.Single((await host.GetNextRemindersAsync(now, now, size, ct)).Reminders);
                Assert.Equal("original", observed.Message);
                Assert.Equal(0L, observed.Revision);
                ReminderMutationBatch Retry(ScheduledReminder pending) => ReminderMutationBatch.Empty with
                {
                    ConditionalRetries = [new ConditionalReminderRetry(pending, now, 2, "retry")]
                };

                // A writer from the previous release can still update a migrated row at revision zero.
                var attempt = provider == "SqlServer" ? "AttemptCount" : "attempt_count";
                command.CommandText = $"UPDATE {table} SET {attempt} = 1;";
                await command.ExecuteNonQueryAsync(ct);
                Assert.False(await host.CommitReminderMutationsAsync(Retry(observed), ct));
                var changed = Assert.Single((await host.GetNextRemindersAsync(now, now, size, ct)).Reminders);
                Assert.Equal(0L, changed.Revision);
                Assert.Equal(1, changed.AttemptCount);

                if (auto)
                    Assert.True(await host.CommitReminderMutationsAsync(Retry(changed), ct));
                else
                    Assert.Equal(ReminderScheduleResponseCode.Success, (await Open(false).ScheduleReminderAsync(
                        changed with { Message = "replacement" }, ct)).ResponseCode);

                Assert.False(await host.CommitReminderMutationsAsync(Retry(changed), ct));
                var current = Assert.Single((await Open(auto).GetNextRemindersAsync(now, now, size, ct)).Reminders);
                Assert.Equal(1L, current.Revision);
                Assert.Equal(auto ? 2 : 1, current.AttemptCount);
                Assert.Equal(auto ? "original" : "replacement", current.Message);
                command.CommandText = $"DROP TABLE {table};";
                await command.ExecuteNonQueryAsync(ct);
            }
        }, TestContext.Current.CancellationToken);
    }
}
