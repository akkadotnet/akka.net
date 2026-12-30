#nullable enable

using Akka.Reminders.Storage;

namespace Akka.Reminders.Tests.Storage;

public sealed class ReminderScopeUpgradeSpecs
{
    [Theory(DisplayName = "A shared reminder table keeps legacy and scoped work isolated after automatic and manual upgrades")]
    [InlineData("Sqlite", "sqlite")]
    [InlineData("PostgreSql", "postgresql")]
    [InlineData("MySql", "mysql")]
    [InlineData("SqlServer", "sql-server")]
    public Task Should_IsolateWork_When_UpgradingExistingRows(string provider, string script)
    {
        return SqlIdentifierSpecs.WithDatabaseAsync(provider, async (connection, system, ct) =>
        {
            var connectionString = connection.ConnectionString;
            var table = provider is "PostgreSql" or "SqlServer" ? "reminders.scheduled_reminders" : "scheduled_reminders";
            var column = provider == "SqlServer" ? "[Scope]" : "scope";
            var due = DateTimeOffset.FromUnixTimeSeconds(1800000000);
            var key = new ReminderKey("work");
            var legacy = new ScheduledReminder(new ReminderEntity("invoices", "42"), key, due, "old");
            var named = new ScheduledReminder(new ReminderEntity("pay'ments", "42"), key, due.AddSeconds(1), "new");
            var other = new ScheduledReminder(new ReminderEntity("alerts", "42"), key, due, "default");

            IReminderStorage Open(bool auto) =>
                SqlIdentifierSpecs.CreateStorage(provider, connectionString, system, null, "scheduled_reminders", auto);

            IScopedReminderStorage Scoped(bool auto, string? scope)
            {
                var store = Assert.IsAssignableFrom<IScopedReminderStorage>(Open(auto));
                store.ConfigureScope(scope, ["invoices", "pay'ments"]);
                return store;
            }

            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            foreach (var auto in new[] { true, false })
            {
                Assert.True(await Open(true).UpsertReminderOccurrencesAsync([legacy], ct));
                command.CommandText = provider switch
                {
                    "SqlServer" => $"DROP INDEX IX_ScopeDue ON {table}; ALTER TABLE {table} DROP COLUMN [Scope];",
                    "MySql" => $"ALTER TABLE {table} DROP INDEX ix_scope_due, DROP COLUMN scope;",
                    "Sqlite" => $"DROP INDEX ix_scheduled_reminders_scope_due; ALTER TABLE {table} DROP COLUMN scope;",
                    _ => $"ALTER TABLE {table} DROP COLUMN scope;"
                };
                await command.ExecuteNonQueryAsync(ct);

                Assert.Equal(1, (await Open(false).GetRemindersOverviewAsync(due, ct)).TotalPendingReminders);
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    Scoped(false, "billing").GetRemindersOverviewAsync(due, ct));
                Assert.Contains("scope", error.Message);
                if (!auto)
                {
                    command.CommandText = await File.ReadAllTextAsync(
                        Path.Combine(AppContext.BaseDirectory, "ScopeMigrations", script + ".sql"), ct);
                    await command.ExecuteNonQueryAsync(ct);
                }

                var billing = Scoped(auto, "billing");
                var fallback = Scoped(auto, null);
                Assert.True(await billing.UpsertReminderOccurrencesAsync([legacy with { Message = "updated" }, named], ct));
                Assert.True(await fallback.UpsertReminderOccurrencesAsync([other], ct));
                command.CommandText = $"SELECT COUNT(*) FROM {table} WHERE {column} IS NULL";
                Assert.Equal(2, Convert.ToInt64(await command.ExecuteScalarAsync(ct)));
                command.CommandText = $"SELECT {column} FROM {table} WHERE {column} IS NOT NULL";
                Assert.Equal("billing", await command.ExecuteScalarAsync(ct));

                var now = due.AddMinutes(1);
                var page = await billing.GetNextRemindersAsync(now, now, new ReminderBatchSize(1), ct);
                Assert.Equal("updated", Assert.Single(page.Reminders).Message);
                Assert.Equal(1, page.NextOverview.TotalPendingReminders);
                Assert.Equal(named.When - now, page.NextOverview.TimeUntilNext);
                var defaults = await fallback.GetNextRemindersAsync(now, now, new ReminderBatchSize(10), ct);
                Assert.Equal("default", Assert.Single(defaults.Reminders).Message);
                Assert.Equal(0, defaults.NextOverview.TotalPendingReminders);

                var deadline = now.AddMinutes(1);
                Assert.True(await billing.MarkRemindersAsAwaitingAckAsync(
                    [new AwaitingAckReminder(named.Entity, key, named.When, now, deadline)], ct));
                Assert.Null(await fallback.GetNextAwaitingAckDeadlineAsync(ct));
                Assert.Equal(deadline, await billing.GetNextAwaitingAckDeadlineAsync(ct));
                Assert.Empty(await fallback.GetTimedOutAckRemindersAsync(deadline.AddSeconds(1), new ReminderBatchSize(10), ct));
                Assert.Single(await billing.GetTimedOutAckRemindersAsync(deadline.AddSeconds(1), new ReminderBatchSize(10), ct));

                Assert.True(await billing.UpsertReminderOccurrencesAsync([named with { DeliveryDeadlineUtc = now }], ct));
                Assert.Equal(0, await fallback.ExpireRemindersAsync(deadline, ct));
                Assert.Equal(1, await billing.ExpireRemindersAsync(deadline, ct));
                Assert.True(await fallback.CleanUpCompletedRemindersAsync(deadline.AddDays(1), ct));
                Assert.NotNull(await billing.GetReminderOccurrenceStatusAsync(named.Entity, key, named.When, ct));
                Assert.True(await billing.CleanUpCompletedRemindersAsync(deadline.AddDays(1), ct));
                Assert.Null(await billing.GetReminderOccurrenceStatusAsync(named.Entity, key, named.When, ct));

                command.CommandText = $"DROP TABLE {table};";
                await command.ExecuteNonQueryAsync(ct);
            }
        }, TestContext.Current.CancellationToken);
    }
}
