#nullable enable

using System.Text;
using Akka.Configuration;

namespace Akka.Reminders.MySql.Configuration;

/// <summary>
/// Configuration settings for MySQL reminder storage.
/// </summary>
public sealed record MySqlReminderStorageSettings
{
    /// <summary>
    /// Default HOCON path for MySQL reminder storage settings.
    /// </summary>
    public const string DefaultConfigPath = "akka.reminders.mysql";

    /// <summary>
    /// The MySQL connection string.
    /// </summary>
    public required string ConnectionString { get; init; }

    /// <summary>
    /// The table name for storing reminders.
    /// Default: "scheduled_reminders"
    /// </summary>
    public string TableName { get; init; } = "scheduled_reminders";

    /// <summary>
    /// Whether to automatically create the table if it does not exist.
    /// Default: true
    /// </summary>
    public bool AutoInitialize { get; init; } = true;

    /// <summary>
    /// The timeout for database operations.
    /// Default: 30 seconds
    /// </summary>
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Creates settings for MySQL.
    /// </summary>
    public static MySqlReminderStorageSettings Create(
        string connectionString,
        string? tableName = null,
        bool? autoInitialize = null)
    {
        return new MySqlReminderStorageSettings
        {
            ConnectionString = connectionString,
            TableName = tableName ?? "scheduled_reminders",
            AutoInitialize = autoInitialize ?? true
        };
    }

    /// <summary>
    /// Creates settings from HOCON.
    /// </summary>
    /// <param name="config">HOCON config section.</param>
    /// <param name="connectionString">Optional connection string override.</param>
    public static MySqlReminderStorageSettings Create(
        Config config,
        string? connectionString = null)
    {
        var resolvedConnectionString = connectionString ?? config.GetString("connection-string", null);

        if (string.IsNullOrWhiteSpace(resolvedConnectionString))
            throw new ArgumentException(
                "connection-string is required in HOCON config or must be provided explicitly.",
                nameof(connectionString));

        return new MySqlReminderStorageSettings
        {
            ConnectionString = resolvedConnectionString,
            TableName = config.GetString("table-name", "scheduled_reminders"),
            AutoInitialize = config.HasPath("auto-initialize") ? config.GetBoolean("auto-initialize") : true,
            CommandTimeout = config.HasPath("command-timeout")
                ? config.GetTimeSpan("command-timeout")
                : config.GetTimeSpan("connection-timeout", TimeSpan.FromSeconds(30))
        };
    }

    /// <summary>
    /// Validates the settings and throws if invalid.
    /// </summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ConnectionString))
            throw new ArgumentException("ConnectionString cannot be null or empty.", nameof(ConnectionString));

        if (string.IsNullOrWhiteSpace(TableName))
            throw new ArgumentException("TableName cannot be null or empty.", nameof(TableName));

        if (TableName.Length > 64 || TableName.Contains('\0') || TableName.EndsWith(' '))
            throw new ArgumentException("Invalid MySQL table name.", nameof(TableName));

        if (CommandTimeout <= TimeSpan.Zero || CommandTimeout.TotalSeconds > int.MaxValue)
            throw new ArgumentException("CommandTimeout must be positive.", nameof(CommandTimeout));
    }

    // Replaces the compiler-generated member list so ToString() never prints the connection string.
    // New properties must be added here to show up.
    private bool PrintMembers(StringBuilder builder)
    {
        builder
            .Append("ConnectionString = ***")
            .Append(", TableName = ").Append(TableName)
            .Append(", AutoInitialize = ").Append(AutoInitialize)
            .Append(", CommandTimeout = ").Append(CommandTimeout);
        return true;
    }
}
