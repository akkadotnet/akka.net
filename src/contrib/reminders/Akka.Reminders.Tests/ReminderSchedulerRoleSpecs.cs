#nullable enable

using Akka.Actor;
using Akka.Cluster.Hosting;
using Akka.Configuration;
using Akka.Hosting;
using Akka.Reminders.Sharding;
using Akka.Reminders.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Akka.Reminders.Tests;

public sealed class ReminderSchedulerRoleSpecs : Akka.Hosting.TestKit.TestKit
{
    private IReminderClient? _earlyBilling;
    private IReminderClient? _earlyAlerts;

    public ReminderSchedulerRoleSpecs(ITestOutputHelper output) : base(output: output) { }

    protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
    {
        builder.WithClustering(new ClusterOptions { Roles = ["admin", "notifications"], SeedNodes = [] })
            .WithActors((system, registry) =>
            {
                Assert.False(registry.TryGet<ReminderSchedulerProxy>(out _));
                var clients = system.ReminderClient();
                _earlyBilling = clients.CreateClient("billing", "42");
                _earlyAlerts = clients.CreateClient("alerts", "42");
            })
            .WithReminders("notifications", s => s
                .WithScheduler(role: "admin", shardRegions: ["billing", "subscriptions"])
                .WithScheduler(role: "absent", shardRegions: ["offline"])
                .WithResolver(_ => new TestShardRegionResolver(new Dictionary<string, IActorRef>
                {
                    ["billing"] = TestActor, ["subscriptions"] = TestActor, ["alerts"] = TestActor
                }))
                .WithInMemoryStorage()
                .WithSettings(settings => settings with { MaxDeliveryAttempts = 1 }));
    }

    [Fact(DisplayName = "Mapped and default clients created before reminder startup can use their proxies after startup")]
    public async Task Should_UseBothProxies_When_ClientsAreCreatedBeforeReminderStartup()
    {
        var ct = TestContext.Current.CancellationToken;
        var cluster = Cluster.Cluster.Get(Sys);
        await cluster.JoinAsync(cluster.SelfAddress, ct);
        Assert.NotNull(_earlyBilling);
        Assert.NotNull(_earlyAlerts);
        await AwaitAssertAsync(async () =>
        {
            Assert.Equal(FetchRemindersResponseCode.Success, (await _earlyBilling.ListRemindersAsync(ct)).ResponseCode);
            Assert.Equal(FetchRemindersResponseCode.Success, (await _earlyAlerts.ListRemindersAsync(ct)).ResponseCode);
        }, TimeSpan.FromSeconds(20), cancellationToken: ct);
    }

    [Fact(DisplayName = "Each scheduler role has one proxy shared by all its shard regions")]
    public void Should_ShareProxy_When_RegionsUseTheSameRole()
    {
        var routes = Sys.GetExtension<ReminderSchedulerRoutes>().ByRegion;
        Assert.Same(routes["billing"], routes["subscriptions"]);
        Assert.NotSame(routes["billing"], ActorRegistry.For(Sys).Get<ReminderSchedulerProxy>());
        Assert.Equal("reminder-scheduler-proxy-admin", routes["billing"].Path.Name);
        Assert.Equal("reminder-scheduler-proxy-absent", routes["offline"].Path.Name);
    }

    [Fact(DisplayName = "Roles on one node share settings and isolate identical entity keys")]
    public async Task Should_IsolateOperations_When_NodeHasMultipleRoles()
    {
        var ct = TestContext.Current.CancellationToken;
        var cluster = Cluster.Cluster.Get(Sys);
        await cluster.JoinAsync(cluster.SelfAddress, ct);
        var extension = Sys.ReminderClient();
        var billing = extension.CreateClient("billing", "42");
        var alerts = extension.CreateClient("alerts", "42");
        var subscriptions = extension.CreateClient("subscriptions", "42");
        var key = new ReminderKey("work");
        var future = DateTimeOffset.UtcNow.AddHours(1);
        await AwaitAssertAsync(async () =>
        {
            foreach (var client in new[] { billing, alerts })
                Assert.Equal(FetchRemindersResponseCode.Success, (await client.ListRemindersAsync(ct)).ResponseCode);
        }, TimeSpan.FromSeconds(20), cancellationToken: ct);

        Assert.Equal(ReminderScheduleResponseCode.Success, (await extension.ScheduleRecurringReminderAsync(
            subscriptions.Entity, key, future, TimeSpan.FromMinutes(1), "repeat", ct: ct)).ResponseCode);
        Assert.Equal(ReminderScheduleResponseCode.Success, (await alerts.ScheduleSingleReminderAsync(key, future, "alert", ct: ct)).ResponseCode);

        // Older clients always address the original proxy, even for a mapped region.
        var proxy = ActorRegistry.For(Sys).Get<ReminderSchedulerProxy>();
        var listed = await proxy.Ask<ReminderProtocol.RemindersForEntity>(
            new ReminderProtocol.GetReminders(subscriptions.Entity), TimeSpan.FromSeconds(5), ct);
        Assert.Equal("repeat", Assert.Single(listed.Reminders).Message);

        await subscriptions.ScheduleSingleReminderAsync(key, future.AddMinutes(2), "replacement", ct: ct);
        Assert.Equal("replacement", Assert.Single((await subscriptions.ListRemindersAsync(ct)).Reminders).Message);
        Assert.Equal(ReminderCancelResponseCode.Success, (await subscriptions.CancelAllRemindersAsync(ct)).ResponseCode);
        Assert.Equal("alert", Assert.Single((await alerts.ListRemindersAsync(ct)).Reminders).Message);
        Assert.Equal(ReminderCancelResponseCode.Success, (await alerts.CancelReminderAsync(key, ct)).ResponseCode);

        foreach (var client in new[] { billing, alerts })
        {
            await client.ScheduleSingleReminderAsync(key, DateTimeOffset.UtcNow, "reject", ct: ct);
            var envelope = await ExpectMsgAsync<ReminderEnvelope<string>>(TimeSpan.FromSeconds(10), cancellationToken: ct);
            Assert.Equal(client.Entity, envelope.Entity);
            var nack = await client.NackAsync(envelope, "test", ct);
            Assert.Equal(ReminderNackResponseCode.Failed, nack.ResponseCode);
        }
    }

    [Fact(DisplayName = "An unavailable scheduler never falls back to the default")]
    public async Task Should_FailWithoutFallback_When_NoHostExists()
    {
        var ct = TestContext.Current.CancellationToken;
        var cluster = Cluster.Cluster.Get(Sys);
        await cluster.JoinAsync(cluster.SelfAddress, ct);
        var extension = Sys.ReminderClient();
        var result = await extension.CreateClient("offline", "42").ListRemindersAsync(ct);
        Assert.Equal(FetchRemindersResponseCode.Error, result.ResponseCode);
        Assert.Contains("timed out", result.Message);
    }

    [Fact(DisplayName = "Startup rejects shared instances and missing host storage")]
    public void Should_RejectUnsafeStores_When_StartingHosts()
    {
        void Reject(Action<ReminderConfigurationBuilder> storage, string reason)
        {
            var builder = new AkkaConfigurationBuilder(new ServiceCollection(), "test")
                .WithReminders("admin", s => storage(s.WithScheduler("notifications", "b")));
            var setup = Assert.Single(builder.Setups.OfType<ReminderSchedulersSetup>());
            Assert.Contains(reason, Assert.Throws<ConfigurationException>(() => setup.CreateStores(Sys)).Message);
        }

        var shared = new InMemoryReminderStorage();
        Reject(s => s.WithStorage(_ => shared), "fresh instance");
        Reject(_ => { }, "WithInMemoryStorage");
    }
}

public sealed class ReminderSchedulerConfigurationSpecs
{
    private static AkkaConfigurationBuilder Builder() => new(new ServiceCollection(), "test");

    [Theory(DisplayName = "Invalid scheduler roles fail during configuration")]
    [InlineData("")]
    [InlineData("$reserved")]
    [InlineData("a/b")]
    [InlineData("a b")]
    [InlineData("*")]
    [InlineData("default")]
    public void Should_RejectInvalidRole_When_RoutingByRegion(string role)
    {
        Assert.Throws<ConfigurationException>(() => Builder().WithReminders("host", s => s.WithScheduler(role, "a")));
    }

    [Fact(DisplayName = "Single and local registrations reject region routing in either order")]
    public void Should_RejectMixedModes_When_ConfiguringSchedulers()
    {
        static AkkaConfigurationBuilder AddRole(AkkaConfigurationBuilder builder) =>
            builder.WithReminders("default", s => s.WithScheduler("admin", "billing"));

        var scoped = AddRole(Builder());
        Assert.Throws<ConfigurationException>(() => scoped.WithReminders("other"));
        Assert.Throws<ConfigurationException>(() => scoped.WithLocalReminders());
        Assert.Throws<ConfigurationException>(() => AddRole(Builder().WithReminders("other")));
        Assert.Throws<ConfigurationException>(() => AddRole(Builder().WithLocalReminders()));
    }

    [Fact(DisplayName = "A role may register once and each region may have only one owner")]
    public void Should_RejectConflicts_When_AssigningRegions()
    {
        void Reject(Action<ReminderConfigurationBuilder> configure) =>
            Assert.Throws<ConfigurationException>(() => Builder().WithReminders("default", configure));

        Reject(s => s.WithScheduler("admin", "a").WithScheduler("admin", "b"));
        Reject(s => s.WithScheduler("admin", "a").WithScheduler("render", "a"));
        Reject(s => s.WithScheduler("default", "a"));
        Reject(s => s.WithScheduler("admin"));
        Reject(s => s.WithScheduler("admin", " "));
        Reject(s => s.WithScheduler("admin", "a", "a"));
        Reject(s => s.WithRole("other").WithScheduler("admin", "b"));
    }
}
