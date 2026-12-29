#nullable enable

using Akka.Actor;
using Akka.Reminders.Sqlite;
using Akka.Reminders.Sqlite.Configuration;
using Akka.Reminders.Sqlite.Internal;
using Akka.Reminders.Storage;
using BenchmarkDotNet.Attributes;
using Microsoft.Data.Sqlite;

namespace Akka.Reminders.Benchmarks;

/// <summary>SQLite limits status updates to 200 rows per statement.</summary>
[MemoryDiagnoser]
public class SqliteBatchConstructionBenchmarks
{
    private readonly SqliteDialect _sqlite = SqliteDialect.Instance;
    private ActorSystem _system = null!;
    private SqliteReminderStorage _sqliteStorage = null!;
    private ReminderAcknowledgement[] _rows = [];

    [Params(1, 100, 200)]
    public int Count { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _system = ActorSystem.Create("sqlite-batch-benchmarks");
        _sqliteStorage = new SqliteReminderStorage(SqliteReminderStorageSettings.Create("Data Source=:memory:"), _system);
        _rows = AcknowledgementInputs.Create(Count);

        // The CASE and VALUES queries differ. Execute both with their own bindings outside the timed loop.
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = _sqlite.GetCreateTableSql("scheduled_reminders");
        command.ExecuteNonQuery();

        command.CommandText = OriginalSqliteSql();
        BindOriginal(command);
        command.ExecuteNonQuery();
        var originalCount = command.Parameters.Count;
        command.Parameters.Clear();
        command.CommandText = SqliteSql();
        _sqliteStorage.BindAcknowledgementParameters(command, _rows, 0, Count);
        command.ExecuteNonQuery();
        if (originalCount != Count * 5 || command.Parameters.Count != originalCount)
            throw new InvalidOperationException("Unexpected acknowledgement parameter count.");
    }

    [GlobalCleanup]
    public Task Cleanup() => _system.Terminate();

    [Benchmark]
    public string SqliteSql() => _sqlite.GetBatchAcknowledgeRemindersSql("scheduled_reminders", Count);

    [Benchmark]
    public int SqliteBinding()
    {
        using var command = new SqliteCommand();
        _sqliteStorage.BindAcknowledgementParameters(command, _rows, 0, Count);
        return command.Parameters.Count;
    }

    // Keep the interpolated parameter names and SQL generation from dev at bb9facb7d.
    [Benchmark]
    public int OriginalSqliteBinding()
    {
        using var command = new SqliteCommand();
        BindOriginal(command);
        return command.Parameters.Count;
    }

    private void BindOriginal(SqliteCommand command)
    {
        for (var i = 0; i < Count; i++)
        {
            var row = _rows[i];
            _sqlite.AddParameter(command, $"@sr{i}", row.Entity.ShardRegionName);
            _sqlite.AddParameter(command, $"@eid{i}", row.Entity.EntityId);
            _sqlite.AddParameter(command, $"@rk{i}", row.Key.Name);
            _sqlite.AddParameter(command, $"@due{i}", row.DueTimeUtc.UtcDateTime);
            _sqlite.AddParameter(command, $"@acked{i}", row.AckedAt.UtcDateTime);
        }
    }

    [Benchmark]
    public string OriginalSqliteSql()
    {
        var fullTableName = SqliteDialect.QuoteIdentifier("scheduled_reminders");
        var predicates = string.Join(" OR ",
            Enumerable.Range(0, Count).Select(i =>
                $"(shard_region_name = @sr{i} AND entity_id = @eid{i} AND reminder_key = @rk{i} AND due_time_utc = @due{i})"));
        var ackedCases = string.Join("\n                ",
            Enumerable.Range(0, Count).Select(i =>
                $"WHEN shard_region_name = @sr{i} AND entity_id = @eid{i} AND reminder_key = @rk{i} AND due_time_utc = @due{i} THEN @acked{i}"));

        return $"""
            UPDATE {fullTableName}
            SET is_completed = 1,
                completed_at_utc = CASE
                    {ackedCases}
                    ELSE completed_at_utc
                END,
                completion_status = 'Delivered',
                delivered_at_utc = NULL,
                ack_deadline_utc = NULL
            WHERE completion_status = 'AwaitingAck'
              AND is_completed = 0
              AND ({predicates})
              AND (delivery_deadline_utc IS NULL OR delivery_deadline_utc > CASE
                    {ackedCases}
                    ELSE completed_at_utc
                END);
            """;
    }
}
