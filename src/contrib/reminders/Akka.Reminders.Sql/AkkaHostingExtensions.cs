using Akka.Actor;
using Akka.Reminders.Sql;
using Akka.Reminders.Sql.Configuration;

namespace Akka.Reminders;

/// <summary>
/// Extension methods for configuring SQL-based reminder storage with Akka.Hosting.
/// </summary>
public static class SqlReminderStorageHostingExtensions
{
    /// <summary>
    /// Configures the reminder system to use SQL Server storage.
    /// </summary>
    /// <param name="builder">The reminder configuration builder.</param>
    /// <param name="connectionString">The SQL Server connection string.</param>
    /// <param name="schemaName">Optional schema name (defaults to "dbo").</param>
    /// <param name="tableName">Optional table name (defaults to "reminders").</param>
    /// <param name="autoInitialize">Whether to automatically create the schema if it doesn't exist (defaults to true).</param>
    /// <returns>The builder for method chaining.</returns>
    /// <remarks>
    /// These defaults (<c>[dbo].[reminders]</c>) differ from the <c>Akka.Reminders.SqlServer</c> package and from
    /// <see cref="SqlReminderStorageSettings"/>, which default to <c>[reminders].[scheduled_reminders]</c>. When moving
    /// to the provider package, pass the schema and table names explicitly, or it uses (and with auto-initialization
    /// creates) a different, empty table and the stored reminders never fire.
    /// </remarks>
    /// <example>
    /// <code>
    /// builder.WithReminders("reminder-host", reminders => reminders
    ///     .WithSqlServerStorage(
    ///         connectionString: "Server=localhost;Database=Reminders;...",
    ///         schemaName: "dbo",
    ///         tableName: "akka_reminders"));
    /// </code>
    /// </example>
    public static ReminderConfigurationBuilder WithSqlServerStorage(
        this ReminderConfigurationBuilder builder,
        string connectionString,
        string schemaName = "dbo",
        string tableName = "reminders",
        bool autoInitialize = true)
    {
        return builder.WithStorage(system =>
        {
            var settings = SqlReminderStorageSettings.CreateSqlServer(
                connectionString,
                schemaName,
                tableName,
                autoInitialize);
            return new SqlReminderStorage(settings, system);
        });
    }

    /// <summary>
    /// Configures the reminder system to use SQL Server storage with custom settings.
    /// </summary>
    /// <param name="builder">The reminder configuration builder.</param>
    /// <param name="configure">
    /// Returns the settings to use, given SQL Server settings with an empty connection string and the
    /// <see cref="SqlReminderStorageSettings"/> defaults (<c>[reminders].[scheduled_reminders]</c>).
    /// </param>
    /// <returns>The builder for method chaining.</returns>
    /// <example>
    /// <code>
    /// builder.WithReminders("reminder-host", reminders => reminders
    ///     .WithSqlServerStorage(settings => settings with
    ///     {
    ///         ConnectionString = "Server=localhost;...",
    ///         SchemaName = "custom",
    ///         CommandTimeout = TimeSpan.FromSeconds(60)
    ///     }));
    /// </code>
    /// </example>
    public static ReminderConfigurationBuilder WithSqlServerStorage(
        this ReminderConfigurationBuilder builder,
        Func<SqlReminderStorageSettings, SqlReminderStorageSettings> configure)
        => builder.WithConfiguredStorage(SqlReminderStorageSettings.CreateSqlServer(""), configure);

    /// <summary>
    /// Configures the reminder system to use SQL Server storage with custom settings.
    /// </summary>
    /// <param name="builder">The reminder configuration builder.</param>
    /// <param name="configure">Action to configure the SQL Server storage settings.</param>
    /// <returns>The builder for method chaining.</returns>
    /// <remarks>
    /// <see cref="SqlReminderStorageSettings"/> has only init-only properties, so this callback cannot set the
    /// connection string and the storage always fails validation when it is created.
    /// </remarks>
    [Obsolete("SqlReminderStorageSettings is immutable, so this callback cannot set anything and validation always fails. Use the Func<SqlReminderStorageSettings, SqlReminderStorageSettings> overload, e.g. settings => settings with { ConnectionString = ... }. Obsolete since v1.6.0")]
    public static ReminderConfigurationBuilder WithSqlServerStorage(
        this ReminderConfigurationBuilder builder,
        Action<SqlReminderStorageSettings> configure)
    {
        return builder.WithStorage(system =>
        {
            var settings = SqlReminderStorageSettings.CreateSqlServer("");
            configure(settings);
            settings.Validate();
            return new SqlReminderStorage(settings, system);
        });
    }

    /// <summary>
    /// Configures the reminder system to use PostgreSQL storage.
    /// </summary>
    /// <param name="builder">The reminder configuration builder.</param>
    /// <param name="connectionString">The PostgreSQL connection string.</param>
    /// <param name="schemaName">Optional schema name (defaults to "reminders").</param>
    /// <param name="tableName">Optional table name (defaults to "scheduled_reminders").</param>
    /// <param name="autoInitialize">Whether to automatically create the schema if it doesn't exist (defaults to true).</param>
    /// <returns>The builder for method chaining.</returns>
    /// <example>
    /// <code>
    /// builder.WithReminders("reminder-host", reminders => reminders
    ///     .WithPostgreSqlStorage(
    ///         connectionString: "Host=localhost;Database=Reminders;...",
    ///         schemaName: "reminders",
    ///         tableName: "akka_reminders"));
    /// </code>
    /// </example>
    public static ReminderConfigurationBuilder WithPostgreSqlStorage(
        this ReminderConfigurationBuilder builder,
        string connectionString,
        string schemaName = "reminders",
        string tableName = "scheduled_reminders",
        bool autoInitialize = true)
    {
        return builder.WithStorage(system =>
        {
            var settings = SqlReminderStorageSettings.CreatePostgreSql(
                connectionString,
                schemaName,
                tableName,
                autoInitialize);
            return new SqlReminderStorage(settings, system);
        });
    }

    /// <summary>
    /// Configures the reminder system to use PostgreSQL storage with custom settings.
    /// </summary>
    /// <param name="builder">The reminder configuration builder.</param>
    /// <param name="configure">
    /// Returns the settings to use, given PostgreSQL settings with an empty connection string and the
    /// <see cref="SqlReminderStorageSettings"/> defaults (<c>"reminders"."scheduled_reminders"</c>).
    /// </param>
    /// <returns>The builder for method chaining.</returns>
    /// <example>
    /// <code>
    /// builder.WithReminders("reminder-host", reminders => reminders
    ///     .WithPostgreSqlStorage(settings => settings with
    ///     {
    ///         ConnectionString = "Host=localhost;...",
    ///         SchemaName = "custom",
    ///         CommandTimeout = TimeSpan.FromSeconds(60)
    ///     }));
    /// </code>
    /// </example>
    public static ReminderConfigurationBuilder WithPostgreSqlStorage(
        this ReminderConfigurationBuilder builder,
        Func<SqlReminderStorageSettings, SqlReminderStorageSettings> configure)
        => builder.WithConfiguredStorage(SqlReminderStorageSettings.CreatePostgreSql(""), configure);

    /// <summary>
    /// Configures the reminder system to use PostgreSQL storage with custom settings.
    /// </summary>
    /// <param name="builder">The reminder configuration builder.</param>
    /// <param name="configure">Action to configure the PostgreSQL storage settings.</param>
    /// <returns>The builder for method chaining.</returns>
    /// <remarks>
    /// <see cref="SqlReminderStorageSettings"/> has only init-only properties, so this callback cannot set the
    /// connection string and the storage always fails validation when it is created.
    /// </remarks>
    [Obsolete("SqlReminderStorageSettings is immutable, so this callback cannot set anything and validation always fails. Use the Func<SqlReminderStorageSettings, SqlReminderStorageSettings> overload, e.g. settings => settings with { ConnectionString = ... }. Obsolete since v1.6.0")]
    public static ReminderConfigurationBuilder WithPostgreSqlStorage(
        this ReminderConfigurationBuilder builder,
        Action<SqlReminderStorageSettings> configure)
    {
        return builder.WithStorage(system =>
        {
            var settings = SqlReminderStorageSettings.CreatePostgreSql("");
            configure(settings);
            settings.Validate();
            return new SqlReminderStorage(settings, system);
        });
    }

    /// <summary>
    /// Configures the reminder system to use PostgreSQL storage with settings loaded from HOCON.
    /// </summary>
    /// <param name="builder">The reminder configuration builder.</param>
    /// <param name="configPath">HOCON section path (default: akka.reminders.postgresql).</param>
    /// <param name="connectionString">Optional connection string override.</param>
    /// <returns>The builder for method chaining.</returns>
    public static ReminderConfigurationBuilder WithPostgreSqlStorageFromConfig(
        this ReminderConfigurationBuilder builder,
        string configPath = "akka.reminders.postgresql",
        string? connectionString = null)
    {
        return builder.WithStorage(system =>
        {
            var config = system.Settings.Config.GetConfig(configPath);

            if (config == null)
                throw new ArgumentException($"HOCON path '{configPath}' was not found.", nameof(configPath));

            var providerSettings = Akka.Reminders.PostgreSql.Configuration.PostgreSqlReminderStorageSettings.Create(config, connectionString);

            var settings = SqlReminderStorageSettings.CreatePostgreSql(
                providerSettings.ConnectionString,
                providerSettings.SchemaName,
                providerSettings.TableName,
                providerSettings.AutoInitialize) with
            {
                CommandTimeout = providerSettings.CommandTimeout
            };

            return new SqlReminderStorage(settings, system);
        });
    }

    /// <summary>
    /// Configures the reminder system to use SQLite storage.
    /// </summary>
    /// <param name="builder">The reminder configuration builder.</param>
    /// <param name="connectionString">The SQLite connection string.</param>
    /// <param name="tableName">Optional table name (defaults to "reminders").</param>
    /// <param name="autoInitialize">Whether to automatically create the table if it doesn't exist (defaults to true).</param>
    /// <returns>The builder for method chaining.</returns>
    /// <remarks>
    /// This default (<c>reminders</c>) differs from the <c>Akka.Reminders.Sqlite</c> package and from
    /// <see cref="SqlReminderStorageSettings"/>, which default to <c>scheduled_reminders</c>. When moving to the
    /// provider package, pass the table name explicitly, or it uses (and with auto-initialization creates) a
    /// different, empty table and the stored reminders never fire.
    /// </remarks>
    public static ReminderConfigurationBuilder WithSqliteStorage(
        this ReminderConfigurationBuilder builder,
        string connectionString,
        string tableName = "reminders",
        bool autoInitialize = true)
    {
        return builder.WithStorage(system =>
        {
            var settings = SqlReminderStorageSettings.CreateSqlite(
                connectionString,
                tableName,
                autoInitialize);
            return new SqlReminderStorage(settings, system);
        });
    }

    /// <summary>
    /// Configures the reminder system to use SQLite storage with custom settings.
    /// </summary>
    /// <param name="builder">The reminder configuration builder.</param>
    /// <param name="configure">
    /// Returns the settings to use, given SQLite settings with an empty connection string and the
    /// <see cref="SqlReminderStorageSettings"/> defaults (table <c>scheduled_reminders</c>).
    /// </param>
    /// <returns>The builder for method chaining.</returns>
    /// <example>
    /// <code>
    /// builder.WithReminders("reminder-host", reminders => reminders
    ///     .WithSqliteStorage(settings => settings with { ConnectionString = "Data Source=reminders.db" }));
    /// </code>
    /// </example>
    public static ReminderConfigurationBuilder WithSqliteStorage(
        this ReminderConfigurationBuilder builder,
        Func<SqlReminderStorageSettings, SqlReminderStorageSettings> configure)
        => builder.WithConfiguredStorage(SqlReminderStorageSettings.CreateSqlite(""), configure);

    /// <summary>
    /// Configures the reminder system to use SQLite storage with custom settings.
    /// </summary>
    /// <param name="builder">The reminder configuration builder.</param>
    /// <param name="configure">Action to configure the SQLite storage settings.</param>
    /// <returns>The builder for method chaining.</returns>
    /// <remarks>
    /// <see cref="SqlReminderStorageSettings"/> has only init-only properties, so this callback cannot set the
    /// connection string and the storage always fails validation when it is created.
    /// </remarks>
    [Obsolete("SqlReminderStorageSettings is immutable, so this callback cannot set anything and validation always fails. Use the Func<SqlReminderStorageSettings, SqlReminderStorageSettings> overload, e.g. settings => settings with { ConnectionString = ... }. Obsolete since v1.6.0")]
    public static ReminderConfigurationBuilder WithSqliteStorage(
        this ReminderConfigurationBuilder builder,
        Action<SqlReminderStorageSettings> configure)
    {
        return builder.WithStorage(system =>
        {
            var settings = SqlReminderStorageSettings.CreateSqlite("");
            configure(settings);
            settings.Validate();
            return new SqlReminderStorage(settings, system);
        });
    }

    private static ReminderConfigurationBuilder WithConfiguredStorage(
        this ReminderConfigurationBuilder builder,
        SqlReminderStorageSettings defaults,
        Func<SqlReminderStorageSettings, SqlReminderStorageSettings> configure)
    {
        if (configure is null)
            throw new ArgumentNullException(nameof(configure));

        return builder.WithStorage(system =>
        {
            var settings = configure(defaults) ?? throw new InvalidOperationException("The settings callback returned null.");
            settings.Validate();
            return new SqlReminderStorage(settings, system);
        });
    }
}
