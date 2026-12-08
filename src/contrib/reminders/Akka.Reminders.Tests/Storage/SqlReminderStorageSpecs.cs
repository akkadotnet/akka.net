#nullable enable

using Akka.Actor;
using Akka.Reminders.PostgreSql;
using Akka.Reminders.PostgreSql.Configuration;
using Akka.Reminders.SqlServer;
using Akka.Reminders.SqlServer.Configuration;
using Akka.Reminders.Sqlite;
using Akka.Reminders.Sqlite.Configuration;
using Akka.Reminders.Storage;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;

namespace Akka.Reminders.Tests.Storage;

[Collection("SqlServer")]
public class SqlServerReminderStorageSpecs : ReminderStorageSpecBase
{
    private MsSqlContainer? _container;
    private ActorSystem? _system;

    private string? _connectionString;

    protected override async Task<bool> CorruptPayloadAsync(ScheduledReminder reminder)
    {
        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(_connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE [reminders].[scheduled_reminders] SET SerializerId = 987654 WHERE ReminderKey = '{reminder.Key.Name}'";
        Assert.Equal(1, await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
        return true;
    }

    protected override async Task<IReminderStorage> CreateStorage()
    {
        _system = ActorSystem.Create("test-system");

        _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest")
            .WithPassword("yourStrong(!)Password")
            .Build();

        await _container.StartAsync();
        var connectionString = _container.GetConnectionString();
        _connectionString = connectionString;
        var settings = SqlServerReminderStorageSettings.Create(connectionString);

        return new SqlServerReminderStorage(settings, _system);
    }

    protected override async Task CleanupStorage(IReminderStorage storage)
    {
        if (_container != null)
        {
            await _container.DisposeAsync();
        }

        if (_system != null)
        {
            await _system.Terminate();
        }
    }
}

[Collection("PostgreSQL")]
public class PostgreSqlReminderStorageSpecs : ReminderStorageSpecBase
{
    private PostgreSqlContainer? _container;
    private ActorSystem? _system;

    private string? _connectionString;

    protected override async Task<bool> CorruptPayloadAsync(ScheduledReminder reminder)
    {
        await using var connection = new Npgsql.NpgsqlConnection(_connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE \"reminders\".\"scheduled_reminders\" SET serializer_id = 987654 WHERE reminder_key = '{reminder.Key.Name}'";
        Assert.Equal(1, await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
        return true;
    }

    protected override async Task<IReminderStorage> CreateStorage()
    {
        _system = ActorSystem.Create("test-system");

        _container = new PostgreSqlBuilder("postgres:16-alpine")
            .Build();

        await _container.StartAsync();
        var connectionString = _container.GetConnectionString();
        _connectionString = connectionString;
        var settings = PostgreSqlReminderStorageSettings.Create(connectionString);

        return new PostgreSqlReminderStorage(settings, _system);
    }

    protected override async Task CleanupStorage(IReminderStorage storage)
    {
        if (_container != null)
        {
            await _container.DisposeAsync();
        }

        if (_system != null)
        {
            await _system.Terminate();
        }
    }
}

[Collection("Sqlite")]
public class SqliteReminderStorageSpecs : ReminderStorageSpecBase
{
    private ActorSystem? _system;

    private string? _connectionString;

    protected override async Task<bool> CorruptPayloadAsync(ScheduledReminder reminder)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(_connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE scheduled_reminders SET serializer_id = 987654 WHERE reminder_key = '{reminder.Key.Name}'";
        Assert.Equal(1, await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
        return true;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    public async Task GetNextRemindersAsync_Should_FinishQuickly_When_ManyLiveRowsAreUnreadable(int batchSize)
    {
        var ct = TestContext.Current.CancellationToken;
        var now = WholeSecondNow();
        var entity = CreateTestEntity("many-poison", "e1");
        var poison = Enumerable.Range(0, 2_000)
            .Select(i => new ScheduledReminder(entity, new ReminderKey($"poison-{i}"), now.AddHours(-1).AddSeconds(i / 10.0), "payload"))
            .ToList();
        var healthy = new ScheduledReminder(entity, new ReminderKey("healthy"), now.AddSeconds(-1), "healthy");
        Assert.True(await Storage!.CommitReminderMutationsAsync(new ReminderMutationBatch([.. poison, healthy], [], []), ct));
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(_connectionString))
        {
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE scheduled_reminders SET serializer_id = 987654 WHERE reminder_key LIKE 'poison-%'";
            Assert.Equal(poison.Count, await command.ExecuteNonQueryAsync(ct));
        }

        // The old fetch re-read every unreadable row on every pass: seconds to minutes at batch size 1.
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var batch = await Storage.GetNextRemindersAsync(now.AddSeconds(1), now, new ReminderBatchSize(batchSize), ct);
        timer.Stop();

        Assert.Equal(healthy.Key, Assert.Single(batch.Reminders).Key);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(20), $"Fetch took {timer.Elapsed}");
    }

    [Fact(DisplayName = "Should_PreserveNewDeliveries_When_FailingUnreadableAckTimeouts")]
    public async Task Should_PreserveNewDeliveries_When_FailingUnreadableAckTimeouts()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = WholeSecondNow();
        var entity = CreateTestEntity("ack-race", "e1");
        var due = now.AddMinutes(-3);
        var reminders = new[] { "first", "pending", "redelivered" }
            .Select(key => new ScheduledReminder(entity, new ReminderKey(key), due, "payload")).ToArray();
        var deliveries = reminders.Select((row, index) => new AwaitingAckReminder(
            entity, row.Key, due, due, now.AddMinutes(-2).AddSeconds(index))).ToArray();
        Assert.True(await Storage!.CommitReminderMutationsAsync(new ReminderMutationBatch(reminders, [], deliveries), ct));

        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(_connectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        // The first cleanup advances two other occurrences after the same scan observed their old deadlines.
        command.CommandText = """
            UPDATE scheduled_reminders SET serializer_id = 987654;
            CREATE TRIGGER advance_delivery AFTER UPDATE OF completion_status ON scheduled_reminders
            WHEN NEW.reminder_key = 'first' AND NEW.completion_status = 'Failed'
            BEGIN
                UPDATE scheduled_reminders SET completion_status = 'Pending', ack_deadline_utc = NULL
                WHERE reminder_key = 'pending';
                UPDATE scheduled_reminders SET ack_deadline_utc = strftime('%Y-%m-%dT%H:%M:%f0000Z', ack_deadline_utc, '+1 second')
                WHERE reminder_key = 'redelivered';
            END;
            """;
        await command.ExecuteNonQueryAsync(ct);

        Assert.Empty(await Storage.GetTimedOutAckRemindersAsync(now, new ReminderBatchSize(10), ct));
        Assert.Equal(ReminderCompletionStatus.Failed, (await Storage.GetReminderOccurrenceStatusAsync(entity, reminders[0].Key, due, ct))?.CompletionStatus);
        Assert.Equal(ReminderCompletionStatus.Pending, (await Storage.GetReminderOccurrenceStatusAsync(entity, reminders[1].Key, due, ct))?.CompletionStatus);
        var redelivered = await Storage.GetReminderOccurrenceStatusAsync(entity, reminders[2].Key, due, ct);
        Assert.Equal(ReminderCompletionStatus.AwaitingAck, redelivered?.CompletionStatus);
        Assert.Equal(deliveries[2].AckDeadline.AddSeconds(1), redelivered?.AckDeadlineUtc);
    }

    private string? _databasePath;

    protected override Task<IReminderStorage> CreateStorage()
    {
        _system = ActorSystem.Create("test-system");

        _databasePath = Path.Combine(Path.GetTempPath(), $"akka-reminders-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={_databasePath};Mode=ReadWriteCreate;Cache=Shared";
        _connectionString = connectionString;
        var settings = SqliteReminderStorageSettings.Create(connectionString);

        IReminderStorage storage = new SqliteReminderStorage(settings, _system);
        return Task.FromResult(storage);
    }

    protected override async Task CleanupStorage(IReminderStorage storage)
    {
        if (_system != null)
        {
            await _system.Terminate();
        }

        if (!string.IsNullOrWhiteSpace(_databasePath) && File.Exists(_databasePath))
        {
            File.Delete(_databasePath);
        }
    }
}
