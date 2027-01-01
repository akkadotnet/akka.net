#nullable enable

using System.Data.Common;
using Akka.Actor;
using Akka.Reminders.MySql;
using Akka.Reminders.MySql.Configuration;
using Akka.Reminders.PostgreSql;
using Akka.Reminders.PostgreSql.Configuration;
using Akka.Reminders.Sqlite;
using Akka.Reminders.Sqlite.Configuration;
using Akka.Reminders.SqlServer;
using Akka.Reminders.SqlServer.Configuration;
using Akka.Reminders.Storage;
using DotNet.Testcontainers.Containers;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;
using Testcontainers.MsSql;
using Testcontainers.MySql;
using Testcontainers.PostgreSql;

namespace Akka.Reminders.Tests.Storage;

public sealed partial class SqlIdentifierSpecs
{
    [Theory(DisplayName = "Should_PreserveIndexNames_When_InitializingOrdinaryIdentifiers")]
    [InlineData("Sqlite")]
    [InlineData("PostgreSql")]
    [InlineData("SqlServer")]
    public Task Should_PreserveIndexNames_When_InitializingOrdinaryIdentifiers(string provider)
    {
        return WithDatabaseAsync(provider, async (connection, system, ct) =>
        {
            var connectionString = connection.ConnectionString;
            await connection.OpenAsync(ct);
            (string? Schema, string Table)[] names = provider == "Sqlite"
                ? [(null, "scheduled_reminders"), (null, "Reminders")]
                : [(null, "scheduled_reminders"), (null, "Reminders"),
                    ("CustomSchema", "scheduled_reminders"), ("CustomSchema", "Reminders")];
            if (provider == "PostgreSql")
                names = [.. names, ("CustomSchema", "ÄReminders")];

            await using var command = connection.CreateCommand();
            foreach (var (schema, table) in names)
            {
                var catalogSchema = schema ?? "reminders";
                command.CommandText = provider switch
                {
                    "PostgreSql" => LegacyPostgreSqlDdl(catalogSchema, table),
                    "SqlServer" => LegacySqlServerDdl(catalogSchema, table),
                    _ => LegacySqliteDdl(table)
                };
                await command.ExecuteNonQueryAsync(ct);

                var legacyIndexes = await ReadIndexNamesAsync(connection, provider, catalogSchema, table, ct);
                Assert.Equal(4, legacyIndexes.Length);

                var storage = CreateStorage(provider, connectionString, system, schema, table);
                Assert.Empty(await storage.GetRemindersForEntityAsync(new ReminderEntity("test", "entity"), ct: ct));
                var upgradedIndexes = await ReadIndexNamesAsync(connection, provider, catalogSchema, table, ct);
                Assert.Empty(legacyIndexes.Except(upgradedIndexes));
                Assert.Single(upgradedIndexes.Except(legacyIndexes));

                // Also compare fresh installs, since SQL Server skips index creation for existing tables.
                var tableReference = provider switch
                {
                    "PostgreSql" => $"\"{catalogSchema}\".\"{table}\"",
                    "SqlServer" => $"[{catalogSchema}].[{table}]",
                    _ => $"\"{table}\""
                };
                command.CommandText = $"DROP TABLE {tableReference};";
                await command.ExecuteNonQueryAsync(ct);

                var fresh = CreateStorage(provider, connectionString, system, schema, table);
                Assert.Empty(await fresh.GetRemindersForEntityAsync(new ReminderEntity("test", "entity"), ct: ct));
                Assert.Equal(upgradedIndexes, await ReadIndexNamesAsync(connection, provider, catalogSchema, table, ct));
            }
        }, TestContext.Current.CancellationToken);
    }

    [Theory(DisplayName = "Should_RoundTripReminders_When_IdentifiersContainPunctuation")]
    [InlineData("Sqlite", null, "my-reminders.v2 \"team's\"", false)]
    [InlineData("PostgreSql", "team's \"schema.v2\"", "my-reminders.v2 \"team's\"", false)]
    [InlineData("SqlServer", "team's [schema.v2]", "my-reminders.v2 [team's]", false)]
    [InlineData("SqlServer", "team's [schema.v2]", "my-reminders.v2 [team's]", true)]
    public Task Should_RoundTripReminders_When_IdentifiersContainPunctuation(string provider, string? schema, string table, bool createWithScript)
    {
        return WithDatabaseAsync(provider, async (connection, system, ct) =>
        {
            var connectionString = connection.ConnectionString;
            if (createWithScript)
                await RunSqlServerCreationScriptAsync(connection, schema!, table, ct);

            var entity = new ReminderEntity("test", "entity");
            var key = new ReminderKey("quoted-name");
            var due = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var deadline = due.AddMinutes(1);
            var reminder = new ScheduledReminder(entity, key, due, "payload")
            {
                RetryPolicy = ReminderRetryPolicy.UntilAcknowledged
            };
            var writer = CreateStorage(provider, connectionString, system, schema, table, autoInitialize: !createWithScript);
            Assert.Equal(ReminderScheduleResponseCode.Success, (await writer.ScheduleReminderAsync(reminder, ct)).ResponseCode);

            var reader = CreateStorage(provider, connectionString, system, schema, table, autoInitialize: !createWithScript);
            var stored = Assert.Single(await reader.GetRemindersForEntityAsync(entity, ct: ct));
            Assert.Equal(key, stored.Key);
            Assert.Equal(due, stored.DueTimeUtc);
            Assert.Equal("payload", stored.Message);
            Assert.Equal(ReminderRetryPolicy.UntilAcknowledged, stored.RetryPolicy);

            Assert.True(await reader.MarkRemindersAsAwaitingAckAsync([new AwaitingAckReminder(entity, key, due, due, deadline)], ct));
            Assert.Equal("payload", (await reader.GetAwaitingAckReminderAsync(entity, key, due, ct))?.Message);
            Assert.Equal(deadline, await reader.GetNextAwaitingAckDeadlineAsync(ct));
            Assert.Equal(ReminderCompletionStatus.AwaitingAck,
                (await reader.GetReminderOccurrenceStatusAsync(entity, key, due, ct))?.CompletionStatus);

            Assert.Equal(ReminderCancelResponseCode.Success, (await reader.CancelReminderAsync(entity, key, ct)).ResponseCode);
            Assert.Empty(await reader.GetRemindersForEntityAsync(entity, ct: ct));
        }, TestContext.Current.CancellationToken);
    }

    internal static IReminderStorage CreateStorage(
        string provider, string connectionString, ActorSystem system, string? schema, string table, bool autoInitialize = true)
        => provider switch
        {
            "MySql" => new MySqlReminderStorage(MySqlReminderStorageSettings.Create(connectionString, table, autoInitialize), system),
            "PostgreSql" => new PostgreSqlReminderStorage(PostgreSqlReminderStorageSettings.Create(connectionString, schema, table, autoInitialize), system),
            "SqlServer" => new SqlServerReminderStorage(SqlServerReminderStorageSettings.Create(connectionString, schema, table, autoInitialize), system),
            _ => new SqliteReminderStorage(SqliteReminderStorageSettings.Create(connectionString, table, autoInitialize), system)
        };

    internal static async Task WithDatabaseAsync(string provider, Func<DbConnection, ActorSystem, CancellationToken, Task> test, CancellationToken ct)
    {
        var directory = Directory.CreateTempSubdirectory("reminder-identifiers-");
        var system = ActorSystem.Create("reminder-identifiers");
        IContainer? container = null;
        try
        {
            container = provider switch
            {
                "MySql" => new MySqlBuilder("mysql:8.4").Build(),
                "PostgreSql" => new PostgreSqlBuilder("postgres:16-alpine").Build(),
                "SqlServer" => new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build(),
                _ => null
            };
            if (container != null)
                await container.StartAsync(ct);

            await using DbConnection connection = container switch
            {
                MySqlContainer mysql => new MySqlConnection(mysql.GetConnectionString()),
                PostgreSqlContainer pg => new NpgsqlConnection(pg.GetConnectionString()),
                MsSqlContainer sql => new SqlConnection(sql.GetConnectionString()),
                _ => new SqliteConnection($"Data Source={Path.Combine(directory.FullName, "reminders.db")};Pooling=False")
            };
            await test(connection, system, ct);
        }
        finally
        {
            await system.Terminate();
            if (container != null)
                await container.DisposeAsync();
            directory.Delete(recursive: true);
        }
    }

    private static async Task RunSqlServerCreationScriptAsync(DbConnection connection, string schema, string table, CancellationToken ct)
    {
        var assembly = typeof(SqlServerReminderStorage).Assembly;
        var resource = Assert.Single(assembly.GetManifestResourceNames(), name => name.EndsWith("SqlServer-Create.sql", StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(resource);
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        var script = await reader.ReadToEndAsync(ct);

        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = script
            .Replace("= N'reminders';", "= @CustomSchema;", StringComparison.Ordinal)
            .Replace("= N'scheduled_reminders';", "= @CustomTable;", StringComparison.Ordinal);
        AddParameter(command, "@CustomSchema", schema);
        AddParameter(command, "@CustomTable", table);
        await command.ExecuteNonQueryAsync(ct);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<string[]> ReadIndexNamesAsync(DbConnection connection, string provider, string schema, string table, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = provider switch
        {
            "PostgreSql" => "SELECT indexname FROM pg_indexes WHERE schemaname = @SchemaName AND tablename = @TableName;",
            "SqlServer" => """
                SELECT i.name FROM sys.indexes i
                JOIN sys.tables t ON i.object_id = t.object_id
                JOIN sys.schemas s ON t.schema_id = s.schema_id
                WHERE s.name = @SchemaName AND t.name = @TableName AND i.name IS NOT NULL;
                """,
            _ => "SELECT name FROM sqlite_schema WHERE type = 'index' AND tbl_name = @TableName;"
        };
        if (provider != "Sqlite")
            AddParameter(command, "@SchemaName", schema);
        AddParameter(command, "@TableName", table);

        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            names.Add(reader.GetString(0));
        return names.Order(StringComparer.Ordinal).ToArray();
    }

    private static void AddParameter(DbCommand command, string name, string value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
