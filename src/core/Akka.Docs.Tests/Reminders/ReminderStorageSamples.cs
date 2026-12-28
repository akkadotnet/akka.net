//-----------------------------------------------------------------------
// <copyright file="ReminderStorageSamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using Akka.Reminders;
using Akka.Reminders.MySql.Hosting;
using Akka.Reminders.PostgreSql.Hosting;
using Akka.Reminders.Sqlite;
using Akka.Reminders.Sqlite.Configuration;
using Akka.Reminders.Sqlite.Hosting;
using Akka.Reminders.SqlServer.Configuration;
using Akka.Reminders.SqlServer.Hosting;
using Microsoft.Data.SqlClient;

namespace DocsExamples.Reminders;

public static class ReminderStorageSamples
{
    #region sqlserver-storage
    public static ReminderConfigurationBuilder UseSqlServer(
        ReminderConfigurationBuilder reminders, string connectionString)
    {
        return reminders.WithSqlServerStorage(
            connectionString,
            schemaName: "reminders",
            tableName: "scheduled_reminders",
            autoInitialize: false); // the schema is applied by a database migration
    }
    #endregion

    #region sqlserver-settings
    public static ReminderConfigurationBuilder UseSqlServerSettings(
        ReminderConfigurationBuilder reminders, string connectionString)
    {
        return reminders.WithSqlServerStorage(new SqlServerReminderStorageSettings
        {
            ConnectionString = connectionString,
            SchemaName = "billing",
            TableName = "reminders",
            CommandTimeout = TimeSpan.FromSeconds(60),
            AutoInitialize = false
        });
    }
    #endregion

    #region sqlserver-connection-factory
    public static ReminderConfigurationBuilder UseSqlServerWithAccessToken(
        ReminderConfigurationBuilder reminders,
        string connectionString,
        Func<CancellationToken, Task<string>> getAccessToken)
    {
        // called once per storage operation, so each connection gets a fresh token
        return reminders.WithSqlServerStorage(
            connectionFactory: async ct => new SqlConnection(connectionString)
            {
                AccessToken = await getAccessToken(ct)
            },
            autoInitialize: false);
    }
    #endregion

    #region postgresql-storage
    public static ReminderConfigurationBuilder UsePostgreSql(
        ReminderConfigurationBuilder reminders, string connectionString)
    {
        return reminders.WithPostgreSqlStorage(connectionString, autoInitialize: false);
    }
    #endregion

    #region postgresql-hocon
    public static ReminderConfigurationBuilder UsePostgreSqlFromHocon(ReminderConfigurationBuilder reminders)
    {
        // reads akka.reminders.postgresql from the ActorSystem's configuration
        return reminders.WithPostgreSqlStorageFromConfig();
    }
    #endregion

    #region mysql-storage
    public static ReminderConfigurationBuilder UseMySql(
        ReminderConfigurationBuilder reminders, string connectionString)
    {
        // the connection string must select an existing database
        return reminders.WithMySqlStorage(connectionString, autoInitialize: false);
    }
    #endregion

    #region sqlite-storage
    public static ReminderConfigurationBuilder UseSqlite(ReminderConfigurationBuilder reminders)
    {
        // creates the table on first use
        return reminders.WithSqliteStorage("Data Source=reminders.db");
    }
    #endregion

    #region sqlite-local-storage
    public static LocalReminderConfigurationBuilder UseSqliteLocally(LocalReminderConfigurationBuilder reminders)
    {
        // the With*Storage helpers target WithReminders, so local mode creates the storage directly
        return reminders.WithStorage(system => new SqliteReminderStorage(
            SqliteReminderStorageSettings.Create("Data Source=reminders.db"),
            system));
    }
    #endregion

    #region in-memory-storage
    public static ReminderConfigurationBuilder UseInMemory(ReminderConfigurationBuilder reminders)
    {
        // nothing survives a restart - tests and local development only
        return reminders.WithInMemoryStorage();
    }
    #endregion
}
