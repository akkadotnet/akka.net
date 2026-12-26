#nullable enable

using Akka.Actor;
using Akka.Reminders.MySql;
using Akka.Reminders.MySql.Configuration;
using Akka.Reminders.MySql.Internal;
using Akka.Reminders.PostgreSql;
using Akka.Reminders.PostgreSql.Configuration;
using Akka.Reminders.PostgreSql.Internal;
using Akka.Reminders.SqlServer;
using Akka.Reminders.SqlServer.Configuration;
using Akka.Reminders.SqlServer.Internal;
using Akka.Reminders.Storage;
using BenchmarkDotNet.Attributes;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;

namespace Akka.Reminders.Benchmarks;

/// <summary>CPU and managed allocations only. No connections are opened.</summary>
[MemoryDiagnoser]
public class BatchConstructionBenchmarks
{
    private readonly MySqlDialect _mysql = new("scheduled_reminders");
    private readonly PostgreSqlDialect _postgres = PostgreSqlDialect.Instance;
    private readonly SqlServerDialect _sqlServer = SqlServerDialect.Instance;
    private SqlServerReminderStorage _sqlServerStorage = null!;
    private ActorSystem _system = null!;
    private MySqlReminderStorage _mysqlStorage = null!;
    private PostgreSqlReminderStorage _postgresStorage = null!;
    private ReminderAcknowledgement[] _rows = [];

    [Params(1, 100, 300)]
    public int Count { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _system = ActorSystem.Create("batch-benchmarks");
        _mysqlStorage = new MySqlReminderStorage(MySqlReminderStorageSettings.Create("Server=localhost"), _system);
        _postgresStorage = new PostgreSqlReminderStorage(PostgreSqlReminderStorageSettings.Create("Host=localhost"), _system);
        _sqlServerStorage = new SqlServerReminderStorage(SqlServerReminderStorageSettings.Create("Server=localhost"), _system);
        _rows = AcknowledgementInputs.Create(Count);
        AcknowledgementInputs.Check(OriginalPostgresSql(), PostgresSql(), OriginalPostgresBinding(), PostgresBinding(), Count);
        var expectedSqlServer = OriginalSqlServerSql() + Environment.NewLine + "SET @ReminderRows = @@ROWCOUNT;";
        AcknowledgementInputs.Check(expectedSqlServer.ReplaceLineEndings(), SqlServerSql().ReplaceLineEndings(), OriginalSqlServerBinding(), SqlServerBinding(), Count);
        if (MySqlBinding() != 5 * Count)
            throw new InvalidOperationException("Unexpected MySQL acknowledgement parameter count.");
    }

    [GlobalCleanup]
    public Task Cleanup() => _system.Terminate();

    [Benchmark]
    public string MySqlSql() => _mysql.GetBatchAcknowledgeRemindersSql(Count);

    [Benchmark]
    public string PostgresSql() => _postgres.GetBatchAcknowledgeRemindersSql("reminders", "scheduled_reminders", Count);

    [Benchmark]
    public int MySqlBinding()
    {
        using var command = new MySqlCommand();
        _mysqlStorage.BindAcknowledgementParameters(command, _rows, 0, Count);
        return command.Parameters.Count;
    }

    [Benchmark]
    public int PostgresBinding()
    {
        using var command = new NpgsqlCommand();
        _postgresStorage.BindAcknowledgementParameters(command, _rows, 0, Count);
        return command.Parameters.Count;
    }

    // Baseline from 382e85214, before caching numbered names and VALUES fragments.
    [Benchmark]
    public int OriginalPostgresBinding()
    {
        using var command = new NpgsqlCommand();
        for (var i = 0; i < Count; i++)
        {
            var row = _rows[i];
            _postgres.AddParameter(command, $"@sr{i}", row.Entity.ShardRegionName);
            _postgres.AddParameter(command, $"@eid{i}", row.Entity.EntityId);
            _postgres.AddParameter(command, $"@rk{i}", row.Key.Name);
            _postgres.AddParameter(command, $"@due{i}", row.DueTimeUtc);
            _postgres.AddParameter(command, $"@acked{i}", row.AckedAt);
        }
        return command.Parameters.Count;
    }

    [Benchmark]
    public string OriginalPostgresSql()
    {
        var fullTableName = PostgreSqlDialect.QualifyTableName("reminders", "scheduled_reminders");
        var values = string.Join(",\n                ",
            Enumerable.Range(0, Count).Select(i =>
                $"(@sr{i}::varchar, @eid{i}::varchar, @rk{i}::varchar, @due{i}::timestamptz, @acked{i}::timestamptz)"));

        return $"""
            UPDATE {fullTableName} t
            SET is_completed = TRUE,
                completed_at_utc = v.acked_at_utc,
                completion_status = 'Delivered',
                delivered_at_utc = NULL,
                ack_deadline_utc = NULL
            FROM (VALUES
                {values}
            ) AS v(shard_region_name, entity_id, reminder_key, due_time_utc, acked_at_utc)
            WHERE t.shard_region_name = v.shard_region_name
              AND t.entity_id = v.entity_id
              AND t.reminder_key = v.reminder_key
              AND t.due_time_utc = v.due_time_utc
              AND t.completion_status = 'AwaitingAck'
              AND t.is_completed = FALSE
              AND (t.delivery_deadline_utc IS NULL OR t.delivery_deadline_utc > v.acked_at_utc);
            """;
    }

    [Benchmark]
    public string SqlServerSql() => _sqlServer.GetBatchAcknowledgeRemindersSql("reminders", "scheduled_reminders", Count);

    [Benchmark]
    public int SqlServerBinding()
    {
        using var command = new SqlCommand();
        _sqlServerStorage.BindAcknowledgementParameters(command, _rows, 0, Count);
        return command.Parameters.Count;
    }

    // Keep the interpolated parameter names and SQL generation from dev at bb9facb7d.
    [Benchmark]
    public int OriginalSqlServerBinding()
    {
        using var command = new SqlCommand();
        for (var i = 0; i < Count; i++)
        {
            var row = _rows[i];
            _sqlServer.AddParameter(command, $"@sr{i}", row.Entity.ShardRegionName);
            _sqlServer.AddParameter(command, $"@eid{i}", row.Entity.EntityId);
            _sqlServer.AddParameter(command, $"@rk{i}", row.Key.Name);
            _sqlServer.AddParameter(command, $"@due{i}", row.DueTimeUtc.UtcDateTime);
            _sqlServer.AddParameter(command, $"@acked{i}", row.AckedAt.UtcDateTime);
        }
        return command.Parameters.Count;
    }

    [Benchmark]
    public string OriginalSqlServerSql()
    {
        var fullTableName = SqlServerDialect.QualifyTableName("reminders", "scheduled_reminders");
        var values = string.Join(",\n                ",
            Enumerable.Range(0, Count).Select(i => $"(@sr{i}, @eid{i}, @rk{i}, @due{i}, @acked{i})"));

        return $"""
            UPDATE t
            SET t.IsCompleted = 1,
                t.CompletedAtUtc = v.AckedAtUtc,
                t.CompletionStatus = 'Delivered',
                t.DeliveredAtUtc = NULL,
                t.AckDeadlineUtc = NULL
            FROM {fullTableName} t
            INNER JOIN (VALUES
                {values}
            ) AS v(ShardRegionName, EntityId, ReminderKey, DueTimeUtc, AckedAtUtc)
            ON t.ShardRegionName = v.ShardRegionName
               AND t.EntityId = v.EntityId
               AND t.ReminderKey = v.ReminderKey
               AND t.DueTimeUtc = v.DueTimeUtc
            WHERE t.CompletionStatus = 'AwaitingAck'
              AND t.IsCompleted = 0
              AND (t.DeliveryDeadlineUtc IS NULL OR t.DeliveryDeadlineUtc > v.AckedAtUtc);
            """;
    }
}

internal static class AcknowledgementInputs
{
    internal static ReminderAcknowledgement[] Create(int count)
        => Enumerable.Range(0, count).Select(i => new ReminderAcknowledgement(
            new ReminderEntity("region", $"entity-{i}"), new ReminderKey($"key-{i}"),
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(1))).ToArray();

    internal static void Check(string original, string current, int before, int after, int count)
    {
        var expected = original.Replace("@sr", "@a").Replace("@eid", "@b").Replace("@rk", "@c")
            .Replace("@due", "@d").Replace("@acked", "@e");
        if (expected != current || before != count * 5 || after != before)
            throw new InvalidOperationException("Acknowledgement batch shape changed.");
    }
}
