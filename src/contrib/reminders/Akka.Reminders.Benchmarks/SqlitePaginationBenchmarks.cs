#nullable enable

using Akka.Actor;
using Akka.Reminders.Sqlite;
using Akka.Reminders.Sqlite.Configuration;
using BenchmarkDotNet.Attributes;
using Microsoft.Data.Sqlite;

namespace Akka.Reminders.Benchmarks;

/// <summary>Read the same page through the public storage API on either revision.</summary>
[MemoryDiagnoser]
public class SqlitePaginationBenchmarks
{
    private readonly ReminderEntity _entity = new("region", "entity");
    private ActorSystem _system = null!;
    private SqliteConnection _keeper = null!;
    private SqliteReminderStorage _storage = null!;

    [GlobalSetup]
    public async Task Setup()
    {
        // Storage opens a connection per call. Keep the named in-memory database alive across calls.
        var connectionString = $"Data Source=bench-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        _keeper = new SqliteConnection(connectionString);
        await _keeper.OpenAsync();
        _system = ActorSystem.Create("pagination-benchmarks");
        _storage = new SqliteReminderStorage(SqliteReminderStorageSettings.Create(connectionString), _system);
        var rows = Enumerable.Range(0, 1000).Select(i => new ScheduledReminder(
            _entity, new ReminderKey($"key-{i}"), DateTimeOffset.UnixEpoch.AddSeconds(i), "payload")).ToArray();
        if (!await _storage.UpsertReminderOccurrencesAsync(rows))
            throw new InvalidOperationException("Failed to populate the SQLite benchmark.");

        var page = await ReadPage();
        if (!page.Select(r => r.Key).SequenceEqual(rows.Skip(5).Take(10).Select(r => r.Key)))
            throw new InvalidOperationException("Unexpected SQLite page.");
    }

    [Benchmark]
    public Task<IReadOnlyList<ScheduledReminder>> ReadPage()
        => _storage.GetRemindersForEntityAsync(_entity, take: 10, skip: 5);

    [GlobalCleanup]
    public async Task Cleanup()
    {
        await _keeper.DisposeAsync();
        await _system.Terminate();
    }
}
