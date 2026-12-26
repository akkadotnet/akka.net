#nullable enable

using Akka.Actor;
using Akka.Reminders.PostgreSql;
using Akka.Reminders.PostgreSql.Configuration;
using Akka.Reminders.SqlServer;
using Akka.Reminders.SqlServer.Configuration;
using Akka.Reminders.Sqlite;
using Akka.Reminders.Sqlite.Configuration;
using Akka.Reminders.Storage;
using Testcontainers.PostgreSql;

namespace Akka.Reminders.Tests.Storage;

[Collection("SqlServer")]
public sealed class SqlServerReminderStorageSpecs(MsSqlContainerFixture database)
    : SqlReminderStorageSpecBase, IClassFixture<MsSqlContainerFixture>
{
    private readonly ActorSystem _system = ActorSystem.Create("test-system");
    private readonly string _table = $"r_{Guid.NewGuid():N}";

    [Fact(DisplayName = "Should_RoundTripAndCancel_When_SqlServerPrimaryKeyIs900Bytes")]
    public async Task Should_RoundTripAndCancel_When_SqlServerPrimaryKeyIs900Bytes()
    {
        var ct = TestContext.Current.CancellationToken;
        var entity = CreateTestEntity(new string('r', 255), new string('e', 189));
        var reminder = CreateTestReminder(entity, CreateTestKey("\U0001F642"));

        Assert.Equal(ReminderScheduleResponseCode.Success, (await Storage!.ScheduleReminderAsync(reminder, ct)).ResponseCode);
        Assert.Equal(reminder.Key, Assert.Single(await Storage.GetRemindersForEntityAsync(entity, ct: ct)).Key);
        Assert.Equal(ReminderCancelResponseCode.Success, (await Storage.CancelReminderAsync(entity, reminder.Key, ct)).ResponseCode);
    }

    protected override async Task<bool> CorruptPayloadAsync(ScheduledReminder reminder)
    {
        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(database.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE [reminders].[{_table}] SET SerializerId = 987654 WHERE ReminderKey = '{reminder.Key.Name}'";
        Assert.Equal(1, await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
        return true;
    }

    protected override Task<IReminderStorage> CreateStorage()
    {
        var settings = SqlServerReminderStorageSettings.Create(database.ConnectionString, tableName: _table);
        return Task.FromResult<IReminderStorage>(new SqlServerReminderStorage(settings, _system));
    }

    protected override async Task CleanupStorage(IReminderStorage storage) => await _system.Terminate();
}

public sealed class PostgreSqlContainerFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:16-alpine").Build();

    public string ConnectionString => _container.GetConnectionString();

    public async ValueTask InitializeAsync() => await _container.StartAsync(TestContext.Current.CancellationToken);

    public ValueTask DisposeAsync() => _container.DisposeAsync();
}

[Collection("PostgreSQL")]
public sealed class PostgreSqlReminderStorageSpecs(PostgreSqlContainerFixture database)
    : SqlReminderStorageSpecBase, IClassFixture<PostgreSqlContainerFixture>
{
    private readonly ActorSystem _system = ActorSystem.Create("test-system");
    private readonly string _table = $"r_{Guid.NewGuid():N}";

    [Fact(DisplayName = "Should_RoundTrip_When_PostgreSqlKeyIsAtCombinedByteLimit")]
    public async Task Should_RoundTrip_When_PostgreSqlKeyIsAtCombinedByteLimit()
    {
        var ct = TestContext.Current.CancellationToken;
        // The two 1017-byte fields each force three bytes of padding before the next field.
        var prefix = SupplementaryCharacters(254);
        var entity = CreateTestEntity(prefix + "r", prefix + "e");
        var key = CreateTestKey(SupplementaryCharacters(159));
        var reminder = CreateTestReminder(entity, key);

        Assert.Equal(ReminderScheduleResponseCode.Success, (await Storage!.ScheduleReminderAsync(reminder, ct)).ResponseCode);
        var stored = Assert.Single(await Storage.GetRemindersForEntityAsync(entity, ct: ct));
        Assert.Equal(entity, stored.Entity);
        Assert.Equal(key, stored.Key);

        // Vary the upper and lower UTF-8 bytes to keep PostgreSQL from compressing the fields.
        static string SupplementaryCharacters(int count) =>
            string.Concat(Enumerable.Range(0, count).Select(i => char.ConvertFromUtf32(0x10000 + i * 0x1001)));
    }

    protected override async Task<bool> CorruptPayloadAsync(ScheduledReminder reminder)
    {
        await using var connection = new Npgsql.NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE \"reminders\".\"{_table}\" SET serializer_id = 987654 WHERE reminder_key = '{reminder.Key.Name}'";
        Assert.Equal(1, await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
        return true;
    }

    protected override Task<IReminderStorage> CreateStorage()
    {
        var settings = PostgreSqlReminderStorageSettings.Create(database.ConnectionString, tableName: _table);
        return Task.FromResult<IReminderStorage>(new PostgreSqlReminderStorage(settings, _system));
    }

    protected override async Task CleanupStorage(IReminderStorage storage) => await _system.Terminate();
}

[Collection("Sqlite")]
public class SqliteReminderStorageSpecs : SqlReminderStorageSpecBase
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

    [Fact(DisplayName = "Should_StopReadingAtPageEnd_When_LaterRowHasInvalidTimestamp")]
    public async Task Should_StopReadingAtPageEnd_When_LaterRowHasInvalidTimestamp()
    {
        var ct = TestContext.Current.CancellationToken;
        var entity = CreateTestEntity();
        var now = WholeSecondNow();
        var first = CreateTestReminder(entity, CreateTestKey("first"), now);
        var later = CreateTestReminder(entity, CreateTestKey("later"), now.AddMinutes(1));
        Assert.True(await Storage!.UpsertReminderOccurrencesAsync([first, later], ct));

        // Unlike a corrupt payload, a malformed timestamp throws if the reader reaches it.
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(_connectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE scheduled_reminders SET due_time_utc = 'invalid' WHERE reminder_key = 'later'";
        Assert.Equal(1, await command.ExecuteNonQueryAsync(ct));

        var page = await Storage.GetRemindersForEntityAsync(entity, take: 1, ct: ct);
        Assert.Equal(first.Key, Assert.Single(page).Key);
        await Assert.ThrowsAsync<FormatException>(() => Storage.GetRemindersForEntityAsync(entity, take: 2, ct: ct));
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
