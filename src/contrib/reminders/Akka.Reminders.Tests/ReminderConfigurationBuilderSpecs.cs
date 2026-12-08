#nullable enable

using Akka.Actor;
using Akka.Reminders.Sql;
using Akka.Reminders.Sql.Configuration;

namespace Akka.Reminders.Tests;

/// <summary>
/// The settings records are immutable, so a configuration callback has to return the settings to use.
/// </summary>
public sealed class ReminderConfigurationBuilderSpecs
{
    [Fact(DisplayName = "Should_ApplyTheReturnedSettings_When_ConfiguringTheClusterBuilderWithAFunc")]
    public void Should_ApplyTheReturnedSettings_When_ConfiguringTheClusterBuilderWithAFunc()
    {
        var setup = new ReminderConfigurationBuilder()
            .WithSettings(new ReminderSettings { MaxBatchSize = 7 })
            .WithSettings(settings => settings with { MaxDeliveryAttempts = 4 })
            .Build();

        Assert.Equal(7, setup.Settings.MaxBatchSize);
        Assert.Equal(4, setup.Settings.MaxDeliveryAttempts);
    }

    [Fact(DisplayName = "Should_ApplyTheReturnedSettings_When_ConfiguringTheLocalBuilderWithAFunc")]
    public void Should_ApplyTheReturnedSettings_When_ConfiguringTheLocalBuilderWithAFunc()
    {
        var settings = new LocalReminderConfigurationBuilder()
            .WithSettings(new ReminderSettings { MaxBatchSize = 7 })
            .WithSettings(s => s with { MaxDeliveryAttempts = 4 })
            .GetSettings();

        Assert.Equal(7, settings.MaxBatchSize);
        Assert.Equal(4, settings.MaxDeliveryAttempts);
    }

    [Fact(DisplayName = "Should_KeepTheConfiguredSettings_When_TheObsoleteActionOverloadIsUsed")]
    public void Should_KeepTheConfiguredSettings_When_TheObsoleteActionOverloadIsUsed()
    {
#pragma warning disable CS0618 // the obsolete overload must no longer reset everything to the defaults
        var setup = new ReminderConfigurationBuilder()
            .WithSettings(new ReminderSettings { MaxBatchSize = 7 })
            .WithSettings(_ => { })
            .Build();
#pragma warning restore CS0618

        Assert.Equal(7, setup.Settings.MaxBatchSize);
    }

    [Fact(DisplayName = "Should_UseTheReturnedTable_When_ConfiguringCompatibilitySqliteStorageWithAFunc")]
    public async Task Should_UseTheReturnedTable_When_ConfiguringCompatibilitySqliteStorageWithAFunc()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("akka-reminders-builder-");
        var connectionString = $"Data Source={Path.Combine(directory.FullName, "reminders.db")};Mode=ReadWriteCreate;Cache=Shared";
        var system = ActorSystem.Create("builder-specs");
        try
        {
            var setup = new ReminderConfigurationBuilder()
                .WithSqliteStorage(settings => settings with { ConnectionString = connectionString, TableName = "custom_reminders" })
                .Build();

            var storage = Assert.IsType<SqlReminderStorage>(setup.StorageFactory(system));
            var reminder = new ScheduledReminder(new ReminderEntity("region", "e1"), new ReminderKey("k"), DateTimeOffset.UtcNow.AddMinutes(5), "payload");
            Assert.Equal(ReminderScheduleResponseCode.Success, (await storage.ScheduleReminderAsync(reminder, ct)).ResponseCode);

            await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(connectionString);
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM custom_reminders";
            Assert.Equal(1L, await command.ExecuteScalarAsync(ct));
        }
        finally
        {
            await system.Terminate();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    [Fact(DisplayName = "Should_StartFromTheProviderDefaults_When_ConfiguringCompatibilityStorageWithAFunc")]
    public async Task Should_StartFromTheProviderDefaults_When_ConfiguringCompatibilityStorageWithAFunc()
    {
        var seen = new List<SqlReminderStorageSettings>();
        var system = ActorSystem.Create("builder-defaults");
        try
        {
            foreach (var configure in new Func<ReminderConfigurationBuilder, ReminderConfigurationBuilder>[]
                     {
                         b => b.WithSqlServerStorage(s => Capture(s, "Server=localhost")),
                         b => b.WithPostgreSqlStorage(s => Capture(s, "Host=localhost")),
                         b => b.WithSqliteStorage(s => Capture(s, "Data Source=:memory:")),
                     })
            {
                // Creating the storage runs the callback; nothing connects to a database yet.
                configure(new ReminderConfigurationBuilder()).Build().StorageFactory(system);
            }
        }
        finally
        {
            await system.Terminate();
        }

        Assert.Collection(seen,
            s => Assert.Equal(("SqlServer", "reminders", "scheduled_reminders"), (s.ProviderName, s.SchemaName, s.TableName)),
            s => Assert.Equal(("PostgreSql", "reminders", "scheduled_reminders"), (s.ProviderName, s.SchemaName, s.TableName)),
            s => Assert.Equal(("Sqlite", "scheduled_reminders"), (s.ProviderName, s.TableName)));
        return;

        SqlReminderStorageSettings Capture(SqlReminderStorageSettings settings, string connectionString)
        {
            seen.Add(settings);
            return settings with { ConnectionString = connectionString, AutoInitialize = false };
        }
    }
}
