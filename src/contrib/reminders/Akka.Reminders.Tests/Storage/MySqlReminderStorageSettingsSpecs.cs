#nullable enable

using Akka.Configuration;
using Akka.Reminders.MySql.Configuration;

namespace Akka.Reminders.Tests.Storage;

public sealed class MySqlReminderStorageSettingsSpecs
{
    [Fact(DisplayName = "Should_UseRemindersDefaults_When_OnlyConnectionStringIsProvided")]
    public void Should_UseRemindersDefaults_When_OnlyConnectionStringIsProvided()
    {
        const string connection = "Server=localhost;Database=reminders";
        var config = ConfigurationFactory.ParseString("""
            akka.reminders.mysql.connection-string = "Server=localhost;Database=reminders"
            """).GetConfig(MySqlReminderStorageSettings.DefaultConfigPath);
        var settings = MySqlReminderStorageSettings.Create(config);
        Assert.Equal(MySqlReminderStorageSettings.Create(connection), settings);
        Assert.True(settings.AutoInitialize);
        Assert.Equal("scheduled_reminders", settings.TableName);
        Assert.Equal(TimeSpan.FromSeconds(30), settings.CommandTimeout);
    }

    [Theory(DisplayName = "Should_PreferCommandTimeout_When_LegacyTimeoutIsConfigured")]
    [InlineData("", 15)]
    [InlineData("command-timeout = 45s", 45)]
    public void Should_PreferCommandTimeout_When_LegacyTimeoutIsConfigured(string option, int seconds)
    {
        var config = ConfigurationFactory.ParseString($"""
            connection-string = "ignored"
            table-name = "my_reminders"
            auto-initialize = off
            connection-timeout = 15s
            {option}
            """);
        var settings = MySqlReminderStorageSettings.Create(config, "Server=localhost");
        Assert.Equal("Server=localhost", settings.ConnectionString);
        Assert.False(settings.AutoInitialize);
        Assert.Equal("my_reminders", settings.TableName);
        Assert.Equal(TimeSpan.FromSeconds(seconds), settings.CommandTimeout);
    }

    [Fact(DisplayName = "Should_RejectInvalidSettings_When_ValidatingBeforeConnecting")]
    public void Should_RejectInvalidSettings_When_ValidatingBeforeConnecting()
    {
        Assert.Throws<ArgumentException>(() => MySqlReminderStorageSettings.Create(ConfigurationFactory.Empty));
        var settings = MySqlReminderStorageSettings.Create("Server=localhost");
        Assert.Throws<ArgumentException>(() => (settings with { TableName = new string('a', 65) }).Validate());
        Assert.Throws<ArgumentException>(() => (settings with { CommandTimeout = TimeSpan.Zero }).Validate());
    }
}
