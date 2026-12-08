#nullable enable

using Akka.Actor;
using Akka.Reminders.PostgreSql;
using Akka.Reminders.PostgreSql.Configuration;
using Akka.Reminders.Sqlite;
using Akka.Reminders.Sqlite.Configuration;
using Akka.Reminders.SqlServer;
using Akka.Reminders.SqlServer.Configuration;
using Akka.Reminders.Storage;
using Npgsql;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;

namespace Akka.Reminders.Tests.Storage;

public sealed class ReminderStorageIdentifierSpecs
{
    private const string Schema = "Reminder's \"Area\" [A]";
    private const string Table = "Daily.Reminder's \"Queue\" [A]";

    [Fact(DisplayName = "Should reopen SQLite reminders with quoted table names")]
    public async Task Should_ReopenSqlite_When_TableContainsDelimiters()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var settings = SqliteReminderStorageSettings.Create($"Data Source={Path.Combine(directory.FullName, "store.db")};Pooling=False", Table);
            await CheckStore(system => new SqliteReminderStorage(settings, system), ct);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact(DisplayName = "Should reuse PostgreSQL indexes across initialization with quoted identifiers")]
    public async Task Should_ReusePostgreSqlIndexes_When_IdentifiersContainDelimiters()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await database.StartAsync(ct);
        var settings = PostgreSqlReminderStorageSettings.Create(database.GetConnectionString(), Schema, Table);
        await CheckStore(system => new PostgreSqlReminderStorage(settings, system), ct);

        await using var connection = new NpgsqlConnection(database.GetConnectionString());
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand("SELECT indexname FROM pg_indexes WHERE schemaname = @schema AND tablename = @table", connection);
        command.Parameters.AddWithValue("schema", Schema);
        command.Parameters.AddWithValue("table", Table);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var names = new List<string>();
        while (await reader.ReadAsync(ct))
            names.Add(reader.GetString(0));

        var folded = Table.ToLowerInvariant();
        Assert.Equal(4, names.Count);
        Assert.Contains($"pk_{folded}", names);
        Assert.Contains($"ix_{folded}_due_reminders", names);
        Assert.Contains($"ix_{folded}_cleanup", names);
        Assert.Contains($"ix_{folded}_awaiting_ack", names);
    }

    [Fact(DisplayName = "Should reopen SQL Server reminders with quoted schema and table names")]
    public async Task Should_ReopenSqlServer_When_IdentifiersContainDelimiters()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
        await database.StartAsync(ct);
        var settings = SqlServerReminderStorageSettings.Create(database.GetConnectionString(), Schema, Table);
        await CheckStore(system => new SqlServerReminderStorage(settings, system), ct);
    }

    private static async Task CheckStore(Func<ActorSystem, IReminderStorage> open, CancellationToken ct)
    {
        var system = ActorSystem.Create("identifier-spec");
        try
        {
            var now = DateTimeOffset.UtcNow;
            var reminder = new ScheduledReminder(new ReminderEntity("orders", "42"), new ReminderKey("daily"), now, "hello");
            var result = await open(system).ScheduleReminderAsync(reminder, ct);
            Assert.Equal(ReminderScheduleResponseCode.Success, result.ResponseCode);

            var reopened = open(system);
            Assert.Null(await reopened.GetNextAwaitingAckDeadlineAsync(ct));
            var batch = await reopened.GetNextRemindersAsync(now.AddMinutes(1), now, new ReminderBatchSize(10), ct);
            Assert.Equal(reminder.Key, Assert.Single(batch.Reminders).Key);
        }
        finally
        {
            await system.Terminate();
        }
    }
}
