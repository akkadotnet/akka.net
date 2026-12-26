#nullable enable

using Akka.Actor;
using Akka.Reminders.MySql;
using Akka.Reminders.MySql.Configuration;
using Akka.Reminders.Storage;
using MySqlConnector;
using Testcontainers.MySql;

namespace Akka.Reminders.Tests.Storage;

/// <summary>Share the server, with a separate table for each storage spec.</summary>
public sealed class MySqlFixture : IAsyncLifetime
{
    private readonly MySqlContainer _container = new MySqlBuilder("mysql:8.4").Build();

    public string ConnectionString => _container.GetConnectionString();

    public async ValueTask InitializeAsync() => await _container.StartAsync(TestContext.Current.CancellationToken);

    public ValueTask DisposeAsync() => _container.DisposeAsync();
}

public sealed class MySqlReminderStorageSpecs(MySqlFixture fixture) : ReminderStorageSpecBase, IClassFixture<MySqlFixture>
{
    private readonly ActorSystem _system = ActorSystem.Create("mysql-reminders");
    private readonly MySqlReminderStorageSettings _settings = MySqlReminderStorageSettings.Create(
        fixture.ConnectionString, $"reminders_{Guid.NewGuid():N}");

    protected override Task<IReminderStorage> CreateStorage()
        => Task.FromResult<IReminderStorage>(new MySqlReminderStorage(_settings, _system));

    protected override async Task CleanupStorage(IReminderStorage storage) => await _system.Terminate();

    protected override async Task<bool> CorruptPayloadAsync(ScheduledReminder reminder)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new MySqlConnection(_settings.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE `{_settings.TableName}` SET serializer_id = 987654 WHERE reminder_key = @key";
        command.Parameters.AddWithValue("@key", reminder.Key.Name);
        Assert.Equal(1, await command.ExecuteNonQueryAsync(ct));
        return true;
    }

    [Fact(DisplayName = "Should_PreserveRowId_When_UpsertingTheSameOccurrence")]
    public async Task Should_PreserveRowId_When_UpsertingTheSameOccurrence()
    {
        var ct = TestContext.Current.CancellationToken;
        var reminder = CreateTestReminder();
        Assert.True(await Storage!.UpsertReminderOccurrencesAsync([reminder], ct));

        await using var connection = new MySqlConnection(_settings.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT id FROM `{_settings.TableName}`";
        var id = Assert.IsType<long>(await command.ExecuteScalarAsync(ct));

        Assert.True(await Storage.UpsertReminderOccurrencesAsync([reminder with { Message = "updated" }], ct));
        var stored = Assert.Single(await Storage.GetRemindersForEntityAsync(reminder.Entity, ct: ct));
        Assert.Equal("updated", stored.Message);
        Assert.Equal(id, Assert.IsType<long>(await command.ExecuteScalarAsync(ct)));
    }

    [Fact(DisplayName = "Should_AcknowledgeEveryOccurrence_When_BatchesCrossStatementLimits")]
    public async Task Should_AcknowledgeEveryOccurrence_When_BatchesCrossStatementLimits()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow;
        // Cross both the 120-row insert limit and the 300-row update limit.
        var reminders = Enumerable.Range(0, 301)
            .Select(i => CreateTestReminder(key: CreateTestKey($"batch-{i}"), when: now))
            .ToArray();
        Assert.True(await Storage!.UpsertReminderOccurrencesAsync(reminders, ct));
        Assert.True(await Storage.MarkRemindersAsAwaitingAckAsync(reminders.Select(r =>
            new AwaitingAckReminder(r.Entity, r.Key, r.DueTimeUtc, now, now.AddMinutes(1))), ct));

        var results = await Storage.AcknowledgeRemindersAsync(reminders.Select(r =>
            new ReminderAcknowledgement(r.Entity, r.Key, r.DueTimeUtc, now)), ct);
        Assert.Equal(reminders.Select(r => r.Key), results.Select(r => r.Key));
        Assert.All(results, result => Assert.True(result.Success, result.ErrorMessage));
    }

    [Fact(DisplayName = "Should_PreserveAckOrder_When_SecondBatchContainsStaleOccurrence")]
    public async Task Should_PreserveAckOrder_When_SecondBatchContainsStaleOccurrence()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow;
        var reminders = Enumerable.Range(0, 301)
            .Select(i => CreateTestReminder(key: CreateTestKey($"ack-{i}"), when: now))
            .ToArray();
        Assert.True(await Storage!.UpsertReminderOccurrencesAsync(reminders, ct));
        Assert.True(await Storage.MarkRemindersAsAwaitingAckAsync(reminders.Select(r =>
            new AwaitingAckReminder(r.Entity, r.Key, r.DueTimeUtc, now, now.AddMinutes(1))).ToArray(), ct));

        var acks = reminders.Select(r => new ReminderAcknowledgement(r.Entity, r.Key, r.DueTimeUtc, now)).ToList();
        acks.Insert(300, acks[0]);
        var results = await Storage.AcknowledgeRemindersAsync(acks, ct);

        Assert.Equal(acks.Select(a => a.Key), results.Select(r => r.Key));
        Assert.All(results, (result, i) => Assert.Equal(
            i == 300 ? ReminderAckStorageStatus.NotFound : ReminderAckStorageStatus.Success, result.Status));
    }

    [Fact(DisplayName = "Should_PreserveCompletionGroups_When_OneGroupSpansStatements")]
    public async Task Should_PreserveCompletionGroups_When_OneGroupSpansStatements()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow;
        var reminders = Enumerable.Range(0, 303)
            .Select(i => CreateTestReminder(key: CreateTestKey($"complete-{i}"), when: now))
            .ToArray();
        Assert.True(await Storage!.UpsertReminderOccurrencesAsync(reminders, ct));
        var completions = reminders.Select((r, i) => new CompletedReminder(r.Entity, r.Key, r.DueTimeUtc,
            i == 1 ? now.AddMinutes(1) : now,
            i == 0 ? ReminderCompletionStatus.Failed : ReminderCompletionStatus.Delivered)).ToArray();
        Assert.True(await Storage.MarkRemindersAsCompletedAsync(completions, ct));

        foreach (var row in new[] { completions[0], completions[1], completions[2], completions[^1] })
        {
            var status = await Storage.GetReminderOccurrenceStatusAsync(row.Entity, row.Key, row.DueTimeUtc, ct);
            Assert.NotNull(status);
            Assert.Equal(row.Status, status.CompletionStatus);
            Assert.Equal(row.CompletedAt, status.CompletedAtUtc);
        }
    }

    [Fact(DisplayName = "Should_PageOnlyReadableReminders_When_FirstPayloadIsCorrupt")]
    public async Task Should_PageOnlyReadableReminders_When_FirstPayloadIsCorrupt()
    {
        var ct = TestContext.Current.CancellationToken;
        var entity = CreateTestEntity();
        var now = DateTimeOffset.UtcNow;
        var reminders = Enumerable.Range(0, 4)
            .Select(i => CreateTestReminder(entity, CreateTestKey($"page-{i}"), now.AddMinutes(i)))
            .ToArray();
        Assert.True(await Storage!.UpsertReminderOccurrencesAsync(reminders, ct));
        await CorruptPayloadAsync(reminders[0]);

        var page = await Storage.GetRemindersForEntityAsync(entity, take: 1, skip: 1, ct);
        Assert.Equal(reminders[2].Key, Assert.Single(page).Key);
    }

    [Fact(DisplayName = "Should_MatchManualSchema_When_AutoInitializing")]
    public async Task Should_MatchManualSchema_When_AutoInitializing()
    {
        var ct = TestContext.Current.CancellationToken;
        await Storage!.GetRemindersOverviewAsync(DateTimeOffset.UtcNow, ct);
        await using var connection = new MySqlConnection(_settings.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "MySql-Create.sql"), ct);
        await command.ExecuteNonQueryAsync(ct);

        async Task<string> DefinitionAsync(string table)
        {
            command.CommandText = $"SHOW CREATE TABLE `{table}`";
            await using var reader = await command.ExecuteReaderAsync(ct);
            Assert.True(await reader.ReadAsync(ct));
            var ddl = reader.GetString(1);
            return ddl[ddl.IndexOf('(')..];
        }

        Assert.Equal(await DefinitionAsync("scheduled_reminders"), await DefinitionAsync(_settings.TableName));
    }

    [Fact(DisplayName = "Should_LeaveMissingTableAbsent_When_AutoInitializeIsDisabled")]
    public async Task Should_LeaveMissingTableAbsent_When_AutoInitializeIsDisabled()
    {
        var ct = TestContext.Current.CancellationToken;
        var storage = new MySqlReminderStorage(_settings with { AutoInitialize = false }, _system);
        var error = await Assert.ThrowsAsync<MySqlException>(() => storage.GetRemindersOverviewAsync(DateTimeOffset.UtcNow, ct));
        Assert.Equal(MySqlErrorCode.NoSuchTable, error.ErrorCode);
    }

    [Fact(DisplayName = "Should_QuoteTableName_When_ItContainsABacktick")]
    public async Task Should_QuoteTableName_When_ItContainsABacktick()
    {
        var ct = TestContext.Current.CancellationToken;
        var storage = new MySqlReminderStorage(_settings with { TableName = _settings.TableName + "`test" }, _system);
        var reminder = CreateTestReminder();
        Assert.Equal(ReminderScheduleResponseCode.Success, (await storage.ScheduleReminderAsync(reminder, ct)).ResponseCode);
        Assert.Single(await storage.GetRemindersForEntityAsync(reminder.Entity, cancellationToken: ct));
    }

    [Fact(DisplayName = "Should_PreserveIdentity_When_KeysDifferByCaseAccentOrTrailingSpace")]
    public async Task Should_PreserveIdentity_When_KeysDifferByCaseAccentOrTrailingSpace()
    {
        var ct = TestContext.Current.CancellationToken;
        var due = DateTimeOffset.UtcNow.AddHours(1).ToOffset(TimeSpan.FromHours(3));
        var keys = new[] { "key", "Key", "kéy", "key " };
        foreach (var name in keys)
        {
            var reminder = CreateTestReminder(key: CreateTestKey(name), when: due);
            Assert.Equal(ReminderScheduleResponseCode.Success, (await Storage!.ScheduleReminderAsync(reminder, ct)).ResponseCode);
        }

        var persisted = new MySqlReminderStorage(_settings with { AutoInitialize = false }, _system);
        var rows = await persisted.GetRemindersForEntityAsync(CreateTestEntity(), cancellationToken: ct);
        Assert.Equal(keys.Order(StringComparer.Ordinal), rows.Select(r => r.Key.Name).Order(StringComparer.Ordinal));
        Assert.All(rows, r => Assert.Equal(due, r.DueTimeUtc));
    }

    [Fact(DisplayName = "Should_RoundTrip_When_AllKeyColumnsUseFourByteCharacters")]
    public async Task Should_RoundTrip_When_AllKeyColumnsUseFourByteCharacters()
    {
        var ct = TestContext.Current.CancellationToken;
        var value = string.Concat(Enumerable.Repeat("🙂", 255));
        var entity = CreateTestEntity(value, value);
        var reminder = CreateTestReminder(entity, CreateTestKey(value));
        Assert.Equal(ReminderScheduleResponseCode.Success, (await Storage!.ScheduleReminderAsync(reminder, ct)).ResponseCode);
        Assert.Equal(reminder.Key, Assert.Single(await Storage.GetRemindersForEntityAsync(entity, ct: ct)).Key);
    }
}
