#nullable enable

using Akka.Actor;
using Akka.Cluster.Hosting;
using Akka.Hosting;
using Akka.Reminders.PostgreSql;
using Akka.Reminders.PostgreSql.Configuration;
using Akka.Reminders.PostgreSql.Hosting;
using Akka.Reminders.Sharding;
using Akka.Reminders.Storage;
using Akka.Reminders.Tests.Storage;
using Akka.Remote.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Akka.Reminders.Tests;

[Collection("PostgreSQL")]
public sealed class DistributedWriteClusterSpecs : Akka.Hosting.TestKit.TestKit, IClassFixture<PostgreSqlContainerFixture>
{
    private readonly PostgreSqlReminderStorageSettings _storageSettings;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    public DistributedWriteClusterSpecs(PostgreSqlContainerFixture database, ITestOutputHelper output) : base(output: output)
    {
        _storageSettings = PostgreSqlReminderStorageSettings.Create(database.ConnectionString, tableName: $"r_{Guid.NewGuid():N}");
    }

    protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
    {
        builder.WithRemoting("127.0.0.1", 0)
            .WithClustering(new ClusterOptions { Roles = ["caller"], SeedNodes = [] })
            .WithReminders("host", s => s
                .WithScheduler("billing", "invoices")
                .WithPostgreSqlStorage(_storageSettings)
                .WithDistributedWrites()
                .WithResolver(_ => throw new InvalidOperationException("A writer must not resolve shard regions.")));
    }

    [Fact(DisplayName = "Local writes and cancellations persist in the correct scopes without any scheduler")]
    public async Task Should_PersistLocally_When_NoSingletonCanStart()
    {
        var ct = TestContext.Current.CancellationToken;
        var extension = Sys.ReminderClient();
        var billing = extension.CreateClient("invoices", "42");
        var alerts = extension.CreateClient("alerts", "42");
        var key = new ReminderKey("work");
        var due = DateTimeOffset.UtcNow.AddHours(1);
        Assert.Equal(ReminderScheduleResponseCode.Success,
            (await extension.ScheduleRecurringReminderAsync(billing.Entity, key, due, TimeSpan.FromHours(1), "first", ct: ct)).ResponseCode);
        Assert.Equal(ReminderScheduleResponseCode.Success,
            (await billing.ScheduleSingleReminderAsync(key, due, "replacement", ct: ct)).ResponseCode);
        Assert.Equal(ReminderScheduleResponseCode.Success,
            (await alerts.ScheduleRecurringReminderAsync(key, due, TimeSpan.FromMinutes(1), "default", ct: ct)).ResponseCode);

        // Independent connections see both commits before a singleton has even joined the cluster.
        var settings = _storageSettings;
        var named = new PostgreSqlReminderStorage(settings, Sys);
        ((IScopedReminderStorage)named).ConfigureScope("billing", ["invoices"]);
        var fallback = new PostgreSqlReminderStorage(settings, Sys);
        var limit = new ReminderBatchSize(10);
        Assert.Equal("replacement", Assert.Single((await named.GetNextRemindersAsync(due, due, limit, ct)).Reminders).Message);
        Assert.Equal("default", Assert.Single((await fallback.GetNextRemindersAsync(due, due, limit, ct)).Reminders).Message);

        Assert.Equal(ReminderCancelResponseCode.Success, (await billing.CancelReminderAsync(key, ct)).ResponseCode);
        Assert.Equal(ReminderCancelResponseCode.Success, (await alerts.CancelAllRemindersAsync(ct)).ResponseCode);
        Assert.Equal(0, (await named.GetRemindersOverviewAsync(due, ct)).TotalPendingReminders);
        Assert.Equal(0, (await fallback.GetRemindersOverviewAsync(due, ct)).TotalPendingReminders);
    }

    [Fact(DisplayName = "A remote write hint wakes an idle role singleton before its next poll")]
    public async Task Should_DeliverBeforePoll_When_RemoteWriterSendsHint()
    {
        var ct = TestContext.Current.CancellationToken;
        var cluster = Cluster.Cluster.Get(Sys);
        await cluster.JoinAsync(cluster.SelfAddress, ct);
        var region = CreateTestProbe();
        using var host = new HostBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureServices(services => services.AddAkka(Sys.Name, builder => builder
                .WithRemoting("127.0.0.1", 0)
                .WithClustering(new ClusterOptions { Roles = ["billing"], SeedNodes = [cluster.SelfAddress.ToString()] })
                .WithReminders("host", s => s
                    .WithScheduler("billing", "invoices")
                    .WithPostgreSqlStorage(_storageSettings)
                    .WithDistributedWrites(TimeSpan.FromHours(1))
                    .WithResolver(_ => new TestShardRegionResolver(new Dictionary<string, IActorRef>
                    {
                        ["invoices"] = region.Ref
                    })))))
            .Build();
        await host.StartAsync(ct);
        try
        {
            var extension = Sys.ReminderClient();
            var client = extension.CreateClient("invoices", "42");
            // Wait for the remote singleton to finish its initial empty read.
            await AwaitAssertAsync(async () =>
            {
                var result = await client.ListRemindersAsync(ct);
                Assert.Equal(FetchRemindersResponseCode.Success, result.ResponseCode);
                Assert.Empty(result.Reminders);
            }, Timeout, cancellationToken: ct);

            var result = await extension.ScheduleSingleReminderAsync(client.Entity, new ReminderKey("invoice"),
                DateTimeOffset.UtcNow, "due", ct: ct);
            Assert.Equal(ReminderScheduleResponseCode.Success, result.ResponseCode);
            var delivery = await region.ExpectMsgAsync<ReminderEnvelope<string>>(TimeSpan.FromSeconds(5), cancellationToken: ct);
            Assert.Equal("due", delivery.Message);
            Assert.Equal(ReminderAckResponseCode.Success, (await extension.AckAsync(delivery, ct)).ResponseCode);
        }
        finally
        {
            await host.StopAsync(ct);
        }
    }

    [Fact(DisplayName = "A single scheduler recovers a write made on its host before the cluster formed")]
    public async Task Should_LoadCommittedWrites_When_SingletonStartsLater()
    {
        var ct = TestContext.Current.CancellationToken;
        var region = CreateTestProbe();
        using var host = new HostBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureServices(services => services.AddAkka(Sys.Name, builder => builder
                .WithRemoting("127.0.0.1", 0)
                .WithClustering(new ClusterOptions { Roles = ["host"], SeedNodes = [] })
                .WithReminders("host", s => s.WithPostgreSqlStorage(_storageSettings)
                    .WithDistributedWrites()
                    .WithResolver(_ => new TestShardRegionResolver(new Dictionary<string, IActorRef>
                    {
                        ["orders"] = region.Ref
                    })))))
            .Build();
        await host.StartAsync(ct);
        try
        {
            var system = host.Services.GetRequiredService<ActorSystem>();
            var client = system.ReminderClient().CreateClient("orders", "42");
            var stored = await client.ScheduleSingleReminderAsync(new ReminderKey("work"), DateTimeOffset.UtcNow,
                "before joining", ReminderRetryPolicy.UntilAcknowledged, ct: ct);
            Assert.Equal(ReminderScheduleResponseCode.Success, stored.ResponseCode);
            Assert.Equal(ReminderRetryPolicy.UntilAcknowledged, stored.OriginalCommand.RetryPolicy);
            await region.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100), ct);

            var cluster = Cluster.Cluster.Get(system);
            await cluster.JoinAsync(cluster.SelfAddress, ct);
            var delivery = await region.ExpectMsgAsync<ReminderEnvelope<string>>(Timeout, cancellationToken: ct);
            Assert.Equal("before joining", delivery.Message);
            Assert.Equal(ReminderAckResponseCode.Success, (await client.AckAsync(delivery, ct)).ResponseCode);
        }
        finally
        {
            await host.StopAsync(ct);
        }
    }
}
