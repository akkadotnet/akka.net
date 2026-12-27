#nullable enable

using Akka.Actor;
using Akka.Reminders.MySql.Configuration;

namespace Akka.Reminders.MySql.Hosting;

/// <summary>
/// Extension methods for configuring MySQL reminder storage.
/// </summary>
public static class MySqlStorageExtensions
{
    /// <summary>Configures MySQL reminder storage in the database selected by the connection string.</summary>
    public static ReminderConfigurationBuilder WithMySqlStorage(
        this ReminderConfigurationBuilder builder,
        string connectionString,
        string? tableName = null,
        bool? autoInitialize = null)
    {
        var settings = MySqlReminderStorageSettings.Create(
            connectionString,
            tableName,
            autoInitialize);

        return builder.WithStorage(system => new MySqlReminderStorage(settings, system));
    }

    /// <summary>Configures MySQL reminder storage in the database selected by the connection string.</summary>
    public static ReminderConfigurationBuilder WithMySqlStorage(
        this ReminderConfigurationBuilder builder,
        MySqlReminderStorageSettings settings)
    {
        return builder.WithStorage(system => new MySqlReminderStorage(settings, system));
    }

    /// <summary>Configures MySQL reminder storage in the database selected by the connection string.</summary>
    public static ReminderConfigurationBuilder WithMySqlStorage(
        this ReminderConfigurationBuilder builder,
        Func<ActorSystem, MySqlReminderStorageSettings> settingsFactory)
    {
        return builder.WithStorage(system =>
        {
            var settings = settingsFactory(system);
            return new MySqlReminderStorage(settings, system);
        });
    }

    /// <summary>
    /// Configures MySQL storage using HOCON settings.
    /// </summary>
    /// <param name="builder">Reminder configuration builder.</param>
    /// <param name="configPath">HOCON section path. Defaults to akka.reminders.mysql.</param>
    /// <param name="connectionString">Optional connection string override.</param>
    public static ReminderConfigurationBuilder WithMySqlStorageFromConfig(
        this ReminderConfigurationBuilder builder,
        string configPath = MySqlReminderStorageSettings.DefaultConfigPath,
        string? connectionString = null)
    {
        return builder.WithStorage(system =>
        {
            var config = system.Settings.Config.GetConfig(configPath);

            if (config == null)
                throw new ArgumentException($"HOCON path '{configPath}' was not found.", nameof(configPath));

            var settings = MySqlReminderStorageSettings.Create(config, connectionString);
            return new MySqlReminderStorage(settings, system);
        });
    }
}
