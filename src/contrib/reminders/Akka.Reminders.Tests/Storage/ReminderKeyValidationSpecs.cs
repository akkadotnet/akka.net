#nullable enable

using Akka.Hosting;
using Akka.Reminders.MySql;
using Akka.Reminders.MySql.Configuration;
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
        foreach (var (provider, unit) in new[] { ("SqlServer", "UTF-16 code units"), ("PostgreSql", "characters"), ("MySql", "characters") })
        {
            var error = CreateStorage(provider).ValidateKey(entity, key);
            if (oversized)
            {
                Assert.Contains($"255 {unit} each", error);
                Assert.Contains("(256, over the limit)", error);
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
        Assert.Contains("446 UTF-16 code units", error);
        Assert.Contains("Shard region name (255) + entity ID (190) + reminder key (2) = 447 UTF-16 code units", error);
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
        Assert.Contains("reminder key (256, over the limit)", sqlServer.ValidateKey(entity, overSqlServerLimit));
        Assert.Null(postgres.ValidateKey(entity, atPostgreSqlLimit));
        Assert.Contains("reminder key (256, over the limit)", postgres.ValidateKey(entity, new ReminderKey(atPostgreSqlLimit.Name + "k")));
    }

    [Fact(DisplayName = "Should_ReportExactCodePointCounts_When_OneMySqlKeyFieldExceedsTheLimit")]
    public void Should_ReportExactCodePointCounts_When_OneMySqlKeyFieldExceedsTheLimit()
    {
        var storage = CreateStorage("MySql");
        var entity = new ReminderEntity("r🙂", "🙂");
        var limit = string.Concat(Enumerable.Repeat("🙂", 255));

        Assert.Null(storage.ValidateKey(entity, new ReminderKey("short🙂")));
        Assert.Null(storage.ValidateKey(entity, new ReminderKey(limit)));
        var error = storage.ValidateKey(entity, new ReminderKey(limit + "x"));
        Assert.Contains("shard region name (2), entity ID (1), and reminder key (256, over the limit)", error);
    }

    [Fact(DisplayName = "Should_EnforceCombinedKeyByteLimit_When_ValidatingPostgreSqlKeys")]
    public void Should_EnforceCombinedKeyByteLimit_When_ValidatingPostgreSqlKeys()
    {
        var storage = CreateStorage("PostgreSql");
        var supplementary = string.Concat(Enumerable.Repeat("\U0001F642", 254));
        var entity = new ReminderEntity(supplementary + "r", supplementary + "e");
        var key = new ReminderKey(string.Concat(Enumerable.Repeat("\U0001F642", 159)));
        var overLimit = new ReminderKey(key.Name + "k");
        const string expected = "PostgreSQL storage limits the shard region name, entity ID, and reminder key to 2670 UTF-8 bytes combined. " +
                                "Shard region name (1017) + entity ID (1017) + reminder key (637) = 2671 UTF-8 bytes.";

        Assert.Null(storage.ValidateKey(entity, key));
        Assert.Equal(expected, storage.ValidateKey(entity, overLimit));
    }

    [Fact(DisplayName = "Should_AcceptThreeFullLengthFields_When_ValidatingPostgreSqlCjkKeys")]
    public void Should_AcceptThreeFullLengthFields_When_ValidatingPostgreSqlCjkKeys()
    {
        var field = new string('漢', 255);
        var storage = CreateStorage("PostgreSql");

        Assert.Null(storage.ValidateKey(new ReminderEntity(field, field), new ReminderKey(field)));
    }

    [Theory(DisplayName = "Should_RejectOversizedKeysBeforeConnecting_When_SchedulingDirectlyToSqlStorage")]
    [InlineData("SqlServer")]
    [InlineData("PostgreSql")]
    [InlineData("MySql")]
    public async Task Should_RejectOversizedKeysBeforeConnecting_When_SchedulingDirectlyToSqlStorage(string provider)
    {
        var storage = CreateStorage(provider);
        var ct = TestContext.Current.CancellationToken;
        var oversized = new ScheduledReminder(new ReminderEntity("r", "e"), new ReminderKey(new string('k', 256)), DateTimeOffset.UtcNow, "payload");

        var rejected = await storage.ScheduleReminderAsync(oversized, ct);
        Assert.Equal(ReminderScheduleResponseCode.InvalidKey, rejected.ResponseCode);
        Assert.Contains("reminder key (256, over the limit)", rejected.Message);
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
        "MySql" => new MySqlReminderStorage(MySqlReminderStorageSettings.Create("invalid connection string"), Sys),
        "PostgreSql" => new PostgreSqlReminderStorage(PostgreSqlReminderStorageSettings.Create("invalid connection string"), Sys),
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null)
    };
}
