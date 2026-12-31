#nullable enable

using System.Data.Common;
using Akka.Actor;
using Akka.Reminders.PostgreSql;
using Akka.Reminders.PostgreSql.Configuration;
using Akka.Reminders.SqlServer;
using Akka.Reminders.SqlServer.Configuration;
using Akka.Reminders.Sqlite;
using Akka.Reminders.Sqlite.Configuration;
using Akka.Reminders.Storage;
using DotNet.Testcontainers.Containers;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;

namespace Akka.Reminders.Tests.Storage;

public sealed class ReminderRetryPolicyUpgradeSpecs
{
    [Theory(DisplayName = "Should_PreserveRetryPolicies_When_CreatingOrUpgradingSchema")]
    [InlineData("sqlserver", true, false)]
    [InlineData("postgres", true, false)]
    [InlineData("sqlite", true, false)]
    [InlineData("sqlserver", false, false)]
    [InlineData("postgres", false, false)]
    [InlineData("sqlite", false, false)]
    [InlineData("sqlserver", false, true)]
    [InlineData("postgres", false, true)]
    [InlineData("sqlite", false, true)]
    public async Task Should_PreserveRetryPolicies_When_CreatingOrUpgradingSchema(string provider, bool autoInitialize, bool freshSchema)
    {
        var ct = TestContext.Current.CancellationToken;
        var system = ActorSystem.Create("retry-policy-upgrade");
        IContainer? container = null;
        var directory = Directory.CreateTempSubdirectory("reminder-policy-upgrade-");
        try
        {
            string connectionString;
            if (provider == "sqlserver")
            {
                var sql = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
                container = sql;
                await sql.StartAsync(ct);
                connectionString = sql.GetConnectionString();
            }
            else if (provider == "postgres")
            {
                var pg = new PostgreSqlBuilder("postgres:16-alpine").Build();
                container = pg;
                await pg.StartAsync(ct);
                connectionString = pg.GetConnectionString();
            }
            else
                connectionString = $"Data Source={Path.Combine(directory.FullName, "reminders.db")}";

            IReminderStorage OpenStorage(bool initialize = true) => provider switch
            {
                "sqlserver" => new SqlServerReminderStorage(SqlServerReminderStorageSettings.Create(connectionString) with { AutoInitialize = initialize }, system),
                "postgres" => new PostgreSqlReminderStorage(PostgreSqlReminderStorageSettings.Create(connectionString) with { AutoInitialize = initialize }, system),
                _ => new SqliteReminderStorage(SqliteReminderStorageSettings.Create(connectionString) with { AutoInitialize = initialize }, system)
            };
            DbConnection Connect() => provider switch
            {
                "sqlserver" => new Microsoft.Data.SqlClient.SqlConnection(connectionString),
                "postgres" => new Npgsql.NpgsqlConnection(connectionString),
                _ => new Microsoft.Data.Sqlite.SqliteConnection(connectionString)
            };
            if (freshSchema)
            {
                var assembly = provider switch
                {
                    "sqlserver" => typeof(SqlServerReminderStorage).Assembly,
                    "postgres" => typeof(PostgreSqlReminderStorage).Assembly,
                    _ => typeof(SqliteReminderStorage).Assembly
                };
                var resource = Assert.Single(assembly.GetManifestResourceNames(), name => name.EndsWith("-Create.sql", StringComparison.Ordinal));
                using var stream = assembly.GetManifestResourceStream(resource);
                Assert.NotNull(stream);
                using var reader = new StreamReader(stream);
                var creationSql = await reader.ReadToEndAsync(ct);
                await using var connection = Connect();
                await connection.OpenAsync(ct);
                await using var command = connection.CreateCommand();
                command.CommandText = creationSql;
                await command.ExecuteNonQueryAsync(ct);
                await command.ExecuteNonQueryAsync(ct); // Fresh-install scripts remain safe to repeat.
            }
            var entity = new ReminderEntity("upgrade", "e1");
            var old = new ScheduledReminder(entity, new ReminderKey("old"), DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).AddHours(1), "old");
            Assert.Equal(ReminderScheduleResponseCode.Success, (await OpenStorage(initialize: !freshSchema).ScheduleReminderAsync(old, ct)).ResponseCode);
            if (!freshSchema)
            {
                await using (var connection = Connect())
                {
                    await connection.OpenAsync(ct);
                    await using var command = connection.CreateCommand();
                    // Remove only the new column to reproduce the schema shipped before this feature.
                    command.CommandText = provider switch
                    {
                        "sqlserver" => """
                            DECLARE @constraint sysname;
                            SELECT @constraint = dc.name FROM sys.default_constraints dc
                            JOIN sys.columns c ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id
                            WHERE dc.parent_object_id = OBJECT_ID('reminders.scheduled_reminders') AND c.name = 'RetryPolicy';
                            EXEC('ALTER TABLE reminders.scheduled_reminders DROP CONSTRAINT [' + @constraint + ']');
                            ALTER TABLE reminders.scheduled_reminders DROP COLUMN RetryPolicy;
                            """,
                        "postgres" => "ALTER TABLE reminders.scheduled_reminders DROP COLUMN retry_policy;",
                        _ => "ALTER TABLE scheduled_reminders DROP COLUMN retry_policy;"
                    };
                    await command.ExecuteNonQueryAsync(ct);
                }
            }
            if (!autoInitialize && !freshSchema)
            {
                var legacy = OpenStorage(false);
                using (var cancelled = new CancellationTokenSource())
                {
                    cancelled.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => legacy.GetRemindersOverviewAsync(old.When, cancelled.Token));
                }
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => legacy.GetRemindersOverviewAsync(old.When, ct));
                Assert.Contains(provider == "sqlserver" ? "RetryPolicy" : "retry_policy", error.Message);
                Assert.Contains("AutoInitialize", error.Message);

                await using var connection = Connect();
                await connection.OpenAsync(ct);
                await using var command = connection.CreateCommand();
                var script = provider == "sqlserver" ? "sql-server.sql" : provider == "postgres" ? "postgresql.sql" : "sqlite.sql";
                command.CommandText = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "RetryPolicyMigrations", script), ct);
                await command.ExecuteNonQueryAsync(ct);
            }
            var upgraded = OpenStorage(autoInitialize);
            var newRow = old with { Key = new ReminderKey("new"), RetryPolicy = ReminderRetryPolicy.UntilAcknowledged };
            Assert.Equal(ReminderScheduleResponseCode.Success, (await upgraded.ScheduleReminderAsync(newRow, ct)).ResponseCode);
            // A fresh instance also exercises repeated initialization and persisted reads.
            var rows = await OpenStorage(autoInitialize).GetRemindersForEntityAsync(entity, ct: ct);
            Assert.Equal(ReminderRetryPolicy.UseConfiguredAttemptLimit, Assert.Single(rows, row => row.Key == old.Key).RetryPolicy);
            Assert.Equal(ReminderRetryPolicy.UntilAcknowledged, Assert.Single(rows, row => row.Key == newRow.Key).RetryPolicy);
        }
        finally
        {
            await system.Terminate();
            if (container is not null)
                await container.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }
}
