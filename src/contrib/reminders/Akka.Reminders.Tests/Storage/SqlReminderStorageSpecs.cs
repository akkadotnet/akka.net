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
    : DistributedReminderStorageSpecBase, IClassFixture<MsSqlContainerFixture>
{
    private readonly ActorSystem _system = ActorSystem.Create("test-system");
    private readonly string _table = $"r_{Guid.NewGuid():N}";

    [Theory(DisplayName = "Should_PropagateCancellation_When_UpdateIsBlocked")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Should_PropagateCancellation_When_UpdateIsBlocked(bool acknowledge)
    {
        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(database.ConnectionString);
        await CheckBlockedWriteAsync(connection, $"UPDATE [reminders].[{_table}] SET AttemptCount = AttemptCount",
            "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @@SPID", acknowledge);
    }

    [Fact(DisplayName = "Should_BindSchemaSizedKeys_When_AcknowledgingWithoutTruncation")]
    public async Task Should_BindSchemaSizedKeys_When_AcknowledgingWithoutTruncation()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = WholeSecondNow();
        var entity = CreateTestEntity();
        var key = CreateTestKey(new string('k', 253) + "\U0001F642");
        var ack = new ReminderAcknowledgement(entity, key, now, now);
        var storage = Assert.IsType<SqlServerReminderStorage>(Storage);
        using var command = new Microsoft.Data.SqlClient.SqlCommand();
        storage.BindAcknowledgementParameters(command, [ack], 0, 1);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(System.Data.SqlDbType.NVarChar, command.Parameters[i].SqlDbType);
            Assert.Equal(255, command.Parameters[i].Size);
        }

        // Direct storage callers can supply an oversized key that shares a valid prefix.
        var row = CreateTestReminder(entity, key, now);
        Assert.True(await storage.CommitReminderMutationsAsync(new ReminderMutationBatch([row], [],
            [new AwaitingAckReminder(entity, key, now, now, now.AddMinutes(1))]), ct));
        var miss = await storage.AcknowledgeReminderAsync(entity, CreateTestKey(key.Name + "x"), now, now, ct);
        Assert.Equal(ReminderAckStorageStatus.NotFound, miss.Status);
        Assert.True((await storage.AcknowledgeReminderAsync(entity, key, now, now, ct)).Success);
    }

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

    [Theory(DisplayName = "Should_ReportOnlyDeliveredOccurrences_When_AuditTriggerRuns")]
    [InlineData(false, "single")]
    [InlineData(true, "single")]
    [InlineData(false, "missing")]
    [InlineData(true, "missing")]
    [InlineData(false, "duplicate")]
    [InlineData(true, "duplicate")]
    public async Task Should_ReportOnlyDeliveredOccurrences_When_AuditTriggerRuns(bool noCount, string scenario)
    {
        var ct = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow;
        var entity = CreateTestEntity();
        var key = CreateTestKey("r0");
        var missing = CreateTestKey("r999");
        var row = new ScheduledReminder(entity, key, now, "payload");
        var ack = new ReminderAcknowledgement(entity, key, now, now);
        Assert.True(await Storage!.CommitReminderMutationsAsync(new ReminderMutationBatch([row], [],
            [new AwaitingAckReminder(entity, key, now, now, now.AddMinutes(1))]), ct));
        await InstallAuditTriggerAsync(noCount, ct);

        if (scenario == "single")
        {
            var result = await Storage.AcknowledgeReminderAsync(entity, key, now, now, ct);
            Assert.Equal(ReminderAckStorageStatus.Success, result.Status);
        }
        else
        {
            var second = scenario == "duplicate" ? ack : ack with { Key = missing };
            var results = await Storage.AcknowledgeRemindersAsync([ack, second], ct);
            Assert.Equal(ReminderAckStorageStatus.Success, results[0].Status);
            Assert.Equal(ReminderAckStorageStatus.NotFound, results[1].Status);
        }

        var status = await Storage.GetReminderOccurrenceStatusAsync(entity, key, now, ct);
        Assert.Equal(ReminderCompletionStatus.Delivered, status?.CompletionStatus);
        Assert.Null(await Storage.GetReminderOccurrenceStatusAsync(entity, missing, now, ct));
        Assert.True(await Storage.CommitReminderMutationsAsync(ReminderMutationBatch.Empty with
        {
            ConditionalRetries = [new ConditionalReminderRetry(row, now.AddMinutes(2), 1, "stale")],
            ActiveCompletions = [new CompletedReminder(entity, key, now, now, ReminderCompletionStatus.Failed)]
        }, ct));
        Assert.Equal(status, await Storage.GetReminderOccurrenceStatusAsync(entity, key, now, ct));
    }

    [Theory(DisplayName = "Should_RollBackMissingRequiredTransitions_When_AuditTriggerRuns")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Should_RollBackMissingRequiredTransitions_When_AuditTriggerRuns(bool noCount, bool complete)
    {
        var ct = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow;
        var entity = CreateTestEntity();
        var key = CreateTestKey("r2");
        var missing = CreateTestKey("r999");
        var unrelated = new ScheduledReminder(entity, CreateTestKey("r400"), now, "payload");
        AwaitingAckReminder Awaiting(ReminderKey k) => new(entity, k, now, now, now.AddMinutes(1));
        CompletedReminder Completed(ReminderKey k) => new(entity, k, now, now);

        Assert.True(await Storage!.UpsertReminderOccurrencesAsync([new ScheduledReminder(entity, key, now, "payload")], ct));
        if (complete)
            Assert.True(await Storage.MarkRemindersAsAwaitingAckAsync([Awaiting(key)], ct));
        await InstallAuditTriggerAsync(noCount, ct);

        var batch = complete
            ? new ReminderMutationBatch([unrelated], [Completed(key), Completed(missing)], [])
            : new ReminderMutationBatch([unrelated], [], [Awaiting(key), Awaiting(missing)]);
        Assert.False(await Storage.CommitReminderMutationsAsync(batch, ct));
        var status = await Storage.GetReminderOccurrenceStatusAsync(entity, key, now, ct);
        Assert.Equal(complete ? ReminderCompletionStatus.AwaitingAck : ReminderCompletionStatus.Pending, status?.CompletionStatus);
        Assert.Null(await Storage.GetReminderOccurrenceStatusAsync(entity, unrelated.Key, now, ct));
        Assert.Null(await Storage.GetReminderOccurrenceStatusAsync(entity, missing, now, ct));
    }

    [Fact(DisplayName = "Should_CountOnlyExpiredReminders_When_AuditTriggerReportsRows")]
    public async Task Should_CountOnlyExpiredReminders_When_AuditTriggerReportsRows()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow;
        var row = new ScheduledReminder(CreateTestEntity(), CreateTestKey("expired"), now.AddMinutes(-2), "payload",
            MaxDeliveryWindow: TimeSpan.FromMinutes(1), DeliveryDeadlineUtc: now.AddMinutes(-1));
        Assert.True(await Storage!.UpsertReminderOccurrencesAsync([row], ct));
        await InstallAuditTriggerAsync(false, ct);
        Assert.Equal(1, await Storage.ExpireRemindersAsync(now, ct));
        Assert.Equal(0, await Storage.ExpireRemindersAsync(now, ct));
    }

    [Fact(DisplayName = "Should_ReportMissingCancellation_When_TriggerAuditsEveryStatement")]
    public async Task Should_ReportMissingCancellation_When_TriggerAuditsEveryStatement()
    {
        var ct = TestContext.Current.CancellationToken;
        var row = CreateTestReminder();
        Assert.True(await Storage!.UpsertReminderOccurrencesAsync([row], ct));
        await InstallAuditTriggerAsync(false, ct, auditEveryStatement: true);
        Assert.Equal(ReminderCancelResponseCode.Success, (await Storage.CancelReminderAsync(row.Entity, row.Key, ct)).ResponseCode);
        Assert.Equal(ReminderCancelResponseCode.NotFound, (await Storage.CancelReminderAsync(row.Entity, row.Key, ct)).ResponseCode);
    }

    private async Task InstallAuditTriggerAsync(bool noCount, CancellationToken ct, bool auditEveryStatement = false)
    {
        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(database.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"CREATE TABLE [reminders].[audit_{_table}] (k nvarchar(255));";
        await command.ExecuteNonQueryAsync(ct);
        command.CommandText = $"""
            CREATE TRIGGER [reminders].[trigger_{_table}] ON [reminders].[{_table}]
            AFTER UPDATE AS
            BEGIN
                SET NOCOUNT {(noCount ? "ON" : "OFF")};
                INSERT INTO [reminders].[audit_{_table}] (k)
                    {(auditEveryStatement ? "VALUES ('update')" : "SELECT ReminderKey FROM inserted")};
            END;
            """;
        await command.ExecuteNonQueryAsync(ct);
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
    : DistributedReminderStorageSpecBase, IClassFixture<PostgreSqlContainerFixture>
{
    private readonly ActorSystem _system = ActorSystem.Create("test-system");
    private readonly string _table = $"r_{Guid.NewGuid():N}";

    [Theory(DisplayName = "Should_PropagateCancellation_When_UpdateIsBlocked")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Should_PropagateCancellation_When_UpdateIsBlocked(bool acknowledge)
    {
        await using var connection = new Npgsql.NpgsqlConnection(database.ConnectionString);
        await CheckBlockedWriteAsync(connection, $"UPDATE reminders.{_table} SET attempt_count = attempt_count",
            "SELECT COUNT(*) FROM pg_locks WHERE NOT granted AND pg_backend_pid() = ANY(pg_blocking_pids(pid))", acknowledge);
    }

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

    [Theory(DisplayName = "Should_UseEachOccurrenceTimestamp_When_AcknowledgingTheSameKey")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Should_UseEachOccurrenceTimestamp_When_AcknowledgingTheSameKey(bool atDeadline)
    {
        var ct = TestContext.Current.CancellationToken;
        var now = WholeSecondNow();
        var first = CreateTestReminder(when: now.AddMinutes(-2)) with { DeliveryDeadlineUtc = now.AddSeconds(5) };
        var second = CreateTestReminder(first.Entity, first.Key, now.AddMinutes(-1));
        var rows = new[] { first, second };
        Assert.True(await Storage!.UpsertReminderOccurrencesAsync(rows, ct));
        Assert.True(await Storage.MarkRemindersAsAwaitingAckAsync(rows.Select(r =>
            new AwaitingAckReminder(r.Entity, r.Key, r.DueTimeUtc, now, now.AddMinutes(1))), ct));

        var results = await Storage.AcknowledgeRemindersAsync([
            new ReminderAcknowledgement(second.Entity, second.Key, second.DueTimeUtc, now.AddSeconds(9)),
            new ReminderAcknowledgement(first.Entity, first.Key, first.DueTimeUtc, now.AddSeconds(atDeadline ? 5 : 4))
        ], ct);

        Assert.Equal(ReminderAckStorageStatus.Success, results[0].Status);
        Assert.Equal(atDeadline ? ReminderAckStorageStatus.NotFound : ReminderAckStorageStatus.Success, results[1].Status);
        var a = await Storage.GetReminderOccurrenceStatusAsync(first.Entity, first.Key, first.DueTimeUtc, ct);
        var b = await Storage.GetReminderOccurrenceStatusAsync(second.Entity, second.Key, second.DueTimeUtc, ct);
        Assert.NotNull(a);
        Assert.NotNull(b);
        Assert.Equal(atDeadline ? (DateTimeOffset?)null : now.AddSeconds(4), a.CompletedAtUtc);
        Assert.Equal(now.AddSeconds(9), b.CompletedAtUtc);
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
