#nullable enable

using Akka.Actor;
using Akka.Reminders.MySql;
using Akka.Reminders.MySql.Configuration;
using Akka.Reminders.PostgreSql;
using Akka.Reminders.PostgreSql.Configuration;
using Akka.Reminders.Storage;
using BenchmarkDotNet.Attributes;
using MySqlConnector;
using Npgsql;
using NpgsqlTypes;

namespace Akka.Reminders.Benchmarks;

/// <summary>
/// Storage benchmarks against a dedicated PostgreSQL or MySQL database.
/// </summary>
public abstract class SqlReminderBenchmarkBase
{
    private static string? MySqlConnectionString =>
        Environment.GetEnvironmentVariable("REMINDERS_BENCHMARK_MYSQL_CONNECTION_STRING");

    public static string ConnectionString =>
        Environment.GetEnvironmentVariable("REMINDERS_BENCHMARK_CONNECTION_STRING") ??
        "Host=localhost;Port=5432;Database=reminders_bench;Username=postgres;Password=postgres";

    protected const string BenchmarkRegionName = "bench-region";
    protected const string BenchmarkMessage = "benchmark-message";

    private ActorSystem? _system;
    private readonly string _mysqlTable = $"bench_{Guid.NewGuid():N}";
    protected IReminderStorage Storage { get; private set; } = null!;

    [GlobalSetup]
    public async Task GlobalSetup()
    {
        _system = ActorSystem.Create("benchmark-system");

        Storage = MySqlConnectionString is { } mysql
            ? new MySqlReminderStorage(MySqlReminderStorageSettings.Create(mysql, _mysqlTable), _system)
            : new PostgreSqlReminderStorage(PostgreSqlReminderStorageSettings.Create(ConnectionString), _system);

        // Force table creation via auto-initialize
        await Storage.GetRemindersOverviewAsync(DateTimeOffset.UtcNow);

        // Start with a clean table
        await ResetReminders();
    }

    [GlobalCleanup]
    public async Task GlobalCleanup()
    {
        if (MySqlConnectionString is { } mysql)
            await ExecuteMySqlAsync(mysql, $"DROP TABLE IF EXISTS `{_mysqlTable}`");

        if (_system != null)
        {
            await _system.Terminate();
        }
    }

    protected async Task PopulateReminders(int count, DateTimeOffset dueAt)
    {
        if (MySqlConnectionString is not null)
        {
            var rows = Enumerable.Range(0, count).Select(i => CreateReminder(i, dueAt));
            if (!await Storage.UpsertReminderOccurrencesAsync(rows))
                throw new InvalidOperationException("MySQL benchmark setup failed.");
            return;
        }

        // PostgreSQL COPY keeps setup outside the measured operation.
        var serialization = _system!.Serialization;
        const string message = BenchmarkMessage;
        var serializer = serialization.FindSerializerFor(message);
        var manifest = Akka.Serialization.Serialization.ManifestFor(serializer, message);
        var payload = serializer.ToBinary(message);

        dueAt = TruncateToMicroseconds(dueAt);

        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();

        await using var writer = await conn.BeginBinaryImportAsync(
            """
            COPY "reminders"."scheduled_reminders" (
                shard_region_name, entity_id, reminder_key, when_utc, due_time_utc,
                repeat_interval_ticks, serializer_id, manifest, payload,
                attempt_count, last_failure_reason, is_completed,
                completed_at_utc, completion_status
            ) FROM STDIN (FORMAT BINARY)
            """);

        for (var i = 0; i < count; i++)
        {
            await writer.StartRowAsync();
            await writer.WriteAsync(BenchmarkRegionName, NpgsqlDbType.Varchar);
            await writer.WriteAsync($"entity-{i}", NpgsqlDbType.Varchar);
            await writer.WriteAsync($"key-{i}", NpgsqlDbType.Varchar);
            await writer.WriteAsync(dueAt, NpgsqlDbType.TimestampTz);
            await writer.WriteAsync(dueAt, NpgsqlDbType.TimestampTz);
            await writer.WriteNullAsync(); // repeat_interval_ticks
            await writer.WriteAsync(serializer.Identifier, NpgsqlDbType.Integer);
            await writer.WriteAsync(manifest, NpgsqlDbType.Varchar);
            await writer.WriteAsync(payload, NpgsqlDbType.Bytea);
            await writer.WriteAsync(0, NpgsqlDbType.Integer); // attempt_count
            await writer.WriteNullAsync(); // last_failure_reason
            await writer.WriteAsync(false, NpgsqlDbType.Boolean); // is_completed
            await writer.WriteNullAsync(); // completed_at_utc
            await writer.WriteAsync("Pending", NpgsqlDbType.Varchar); // completion_status
        }

        await writer.CompleteAsync();
    }

    /// <summary>
    /// Resets the database by truncating the table.
    /// </summary>
    protected async Task ResetReminders()
    {
        if (MySqlConnectionString is { } mysql)
        {
            await ExecuteMySqlAsync(mysql, $"TRUNCATE TABLE `{_mysqlTable}`");
            return;
        }

        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """TRUNCATE TABLE "reminders"."scheduled_reminders" """;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteMySqlAsync(string connectionString, string sql)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    protected static ReminderEntity CreateEntity(int index)
        => new(BenchmarkRegionName, $"entity-{index}");

    protected static ReminderKey CreateKey(int index)
        => new($"key-{index}");

    protected static ScheduledReminder CreateReminder(
        int index,
        DateTimeOffset when,
        DateTimeOffset? dueTimeUtc = null,
        TimeSpan? repeatInterval = null,
        int attemptCount = 0,
        string? lastFailureReason = null,
        TimeSpan? maxDeliveryWindow = null,
        DateTimeOffset? deliveryDeadlineUtc = null,
        object? message = null)
        => new(
            CreateEntity(index),
            CreateKey(index),
            TruncateToMicroseconds(when),
            message ?? BenchmarkMessage,
            repeatInterval,
            attemptCount,
            lastFailureReason,
            maxDeliveryWindow,
            deliveryDeadlineUtc.HasValue ? TruncateToMicroseconds(deliveryDeadlineUtc.Value) : null,
            dueTimeUtc.HasValue ? TruncateToMicroseconds(dueTimeUtc.Value) : null);

    protected static CompletedReminder CreateCompletedReminder(
        int index,
        DateTimeOffset dueTimeUtc,
        DateTimeOffset completedAt,
        ReminderCompletionStatus status = ReminderCompletionStatus.Delivered)
        => new(
            CreateEntity(index),
            CreateKey(index),
            TruncateToMicroseconds(dueTimeUtc),
            TruncateToMicroseconds(completedAt),
            status);

    protected static AwaitingAckReminder CreateAwaitingAckReminder(
        int index,
        DateTimeOffset dueTimeUtc,
        DateTimeOffset deliveredAt,
        DateTimeOffset ackDeadline)
        => new(
            CreateEntity(index),
            CreateKey(index),
            TruncateToMicroseconds(dueTimeUtc),
            TruncateToMicroseconds(deliveredAt),
            TruncateToMicroseconds(ackDeadline));

    protected static ReminderAcknowledgement CreateAcknowledgement(
        int index,
        DateTimeOffset dueTimeUtc,
        DateTimeOffset ackedAt)
        => new(
            CreateEntity(index),
            CreateKey(index),
            TruncateToMicroseconds(dueTimeUtc),
            TruncateToMicroseconds(ackedAt));

    protected static DateTimeOffset TruncateToMicroseconds(DateTimeOffset value)
    {
        var ticksToRemove = value.Ticks % 10;
        return ticksToRemove == 0 ? value : new DateTimeOffset(value.Ticks - ticksToRemove, value.Offset);
    }
}
