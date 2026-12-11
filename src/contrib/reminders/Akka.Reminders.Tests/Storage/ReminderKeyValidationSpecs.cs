using Akka.Hosting;
using Akka.Reminders.PostgreSql;
using Akka.Reminders.PostgreSql.Configuration;
using Akka.Reminders.Sql;
using Akka.Reminders.Sql.Configuration;
using Akka.Reminders.SqlServer;
using Akka.Reminders.SqlServer.Configuration;
using Akka.Reminders.Storage;

namespace Akka.Reminders.Tests.Storage;

public sealed class ReminderKeyValidationSpecs(ITestOutputHelper output) : Akka.Hosting.TestKit.TestKit(output: output)
{
    protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
    {
    }

    [Theory(DisplayName = "Should_EnforceEachColumnLimit_When_ValidatingSqlKeys")]
    [InlineData(255, 1, 1, false)]
    [InlineData(256, 1, 1, true)]
    [InlineData(1, 255, 1, false)]
    [InlineData(1, 256, 1, true)]
    [InlineData(1, 1, 255, false)]
    [InlineData(1, 1, 256, true)]
    public void Should_EnforceEachColumnLimit_When_ValidatingSqlKeys(int regionLength, int entityLength, int keyLength, bool oversized)
    {
        var entity = new ReminderEntity(new string('r', regionLength), new string('e', entityLength));
        var key = new ReminderKey(new string('k', keyLength));
        foreach (var provider in new[] { "SqlServer", "PostgreSql" })
        {
            var error = CreateStorage(provider).ValidateKey(entity, key);
            if (oversized)
            {
                Assert.Contains("255", error);
                Assert.Contains($"ShardRegionName={regionLength}, EntityId={entityLength}, ReminderKey={keyLength}", error);
            }
            else
            {
                Assert.Null(error);
            }
        }
    }

    [Fact(DisplayName = "Should_EnforceClusteredKeyByteLimit_When_ValidatingSqlServerKeys")]
    public void Should_EnforceClusteredKeyByteLimit_When_ValidatingSqlServerKeys()
    {
        var sqlServer = CreateStorage("SqlServer");
        var postgres = CreateStorage("PostgreSql");
        var entity = new ReminderEntity(new string('r', 255), new string('e', 190));

        Assert.Null(sqlServer.ValidateKey(entity, new ReminderKey("k")));
        var error = sqlServer.ValidateKey(entity, new ReminderKey("kk"));
        Assert.Contains("900 bytes", error);
        Assert.Contains("902 bytes", error);
        Assert.Null(postgres.ValidateKey(entity, new ReminderKey("kk")));
    }

    [Fact(DisplayName = "Should_CountSurrogatePairsUsingProviderUnits_When_ValidatingUnicodeKeys")]
    public void Should_CountSurrogatePairsUsingProviderUnits_When_ValidatingUnicodeKeys()
    {
        var sqlServer = CreateStorage("SqlServer");
        var postgres = CreateStorage("PostgreSql");
        var entity = new ReminderEntity("r", "e");
        var supplementary = string.Concat(Enumerable.Repeat("\U0001F642", 127));
        var atSqlServerLimit = new ReminderKey(supplementary + "k");
        var overSqlServerLimit = new ReminderKey(supplementary + "\U0001F642");
        var atPostgreSqlLimit = new ReminderKey(supplementary + new string('k', 128));

        Assert.Null(sqlServer.ValidateKey(entity, atSqlServerLimit));
        Assert.Contains("ReminderKey=256", sqlServer.ValidateKey(entity, overSqlServerLimit));
        Assert.Null(postgres.ValidateKey(entity, atPostgreSqlLimit));
        Assert.Contains("ReminderKey=256", postgres.ValidateKey(entity, new ReminderKey(atPostgreSqlLimit.Name + "k")));

        var combinedEntity = new ReminderEntity(new string('r', 191), "e");
        Assert.Null(sqlServer.ValidateKey(combinedEntity, new ReminderKey(supplementary)));
        Assert.Contains("902 bytes", sqlServer.ValidateKey(combinedEntity, atSqlServerLimit));
    }

    [Theory(DisplayName = "Should_RejectOversizedKeysBeforeConnecting_When_SchedulingDirectlyToSqlStorage")]
    [InlineData("SqlServer")]
    [InlineData("PostgreSql")]
    public async Task Should_RejectOversizedKeysBeforeConnecting_When_SchedulingDirectlyToSqlStorage(string provider)
    {
        var storage = CreateStorage(provider);
        var ct = TestContext.Current.CancellationToken;
        var oversized = new ScheduledReminder(new ReminderEntity("r", "e"), new ReminderKey(new string('k', 256)), DateTimeOffset.UtcNow, "payload");

        var rejected = await storage.ScheduleReminderAsync(oversized, ct);
        Assert.Equal(ReminderScheduleResponseCode.Error, rejected.ResponseCode);
        Assert.Contains("ReminderKey=256", rejected.Message);
    }

    [Theory(DisplayName = "Should_UseProviderKeyLimits_When_ValidatingThroughSqlCompatibilityStorage")]
    [InlineData("SqlServer", true)]
    [InlineData("PostgreSql", true)]
    [InlineData("Sqlite", false)]
    public void Should_UseProviderKeyLimits_When_ValidatingThroughSqlCompatibilityStorage(string provider, bool rejects)
    {
        IReminderKeyLimitStorage storage = new SqlReminderStorage(
            new SqlReminderStorageSettings { ConnectionString = "invalid connection string", ProviderName = provider }, Sys);
        Assert.Equal(rejects, storage.ValidateKey(new ReminderEntity("r", "e"), new ReminderKey(new string('k', 256))) is not null);
    }

    private IReminderKeyLimitStorage CreateStorage(string provider) => provider switch
    {
        // A malformed connection string makes accidental connection creation fail immediately.
        "SqlServer" => new SqlServerReminderStorage(SqlServerReminderStorageSettings.Create("invalid connection string"), Sys),
        "PostgreSql" => new PostgreSqlReminderStorage(PostgreSqlReminderStorageSettings.Create("invalid connection string"), Sys),
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null)
    };
}
