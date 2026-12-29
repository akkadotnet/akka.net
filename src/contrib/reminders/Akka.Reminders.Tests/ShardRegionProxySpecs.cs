using System.Threading.Channels;
using Akka.Actor;
using Akka.Cluster;
using Akka.Cluster.Hosting;
using Akka.Cluster.Sharding;
using Akka.Hosting;
using Akka.Remote.Hosting;
using Akka.Reminders.Sharding;
using Akka.Reminders.Storage;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Akka.Reminders.Tests;

/// <summary>
/// The scheduler's node does not need to host a shard region to deliver to it: a shard region proxy
/// is enough. See https://github.com/akkadotnet/akka.net/issues/9108
/// </summary>
public sealed class ShardRegionProxySpecs : Akka.Hosting.TestKit.TestKit
{
    private const string ReminderHostRole = "reminder-host";
    private const string EntityRole = "entity-host";

    // hosted on the scheduler's node
    private const string HostedRegion = "hosted-entity";

    // started with WithShardRegionProxy on the scheduler's node, hosted on the second node
    private const string ProxiedRegion = "proxied-entity";

    // started with WithShardRegion on the scheduler's node, which lacks the region's role, so
    // sharding starts a proxy there instead
    private const string OtherRoleRegion = "other-role-entity";

    private const string SharedHocon = """
        akka.cluster.sharding.state-store-mode = ddata
        akka.cluster.sharding.distributed-data.durable.keys = []
        """;

    private static readonly TimeSpan DeliveryTimeout = TimeSpan.FromSeconds(30);

    private readonly InMemoryReminderStorage _storage = new();
    private readonly Channel<string> _deliveries = Channel.CreateUnbounded<string>();
    private IHost? _entityNode;

    public ShardRegionProxySpecs(ITestOutputHelper output) : base(output: output)
    {
    }

    protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
    {
        builder
            .AddHocon(SharedHocon, HoconAddMode.Prepend)
            .WithRemoting("127.0.0.1", 0)
            .WithClustering(new ClusterOptions
            {
                Roles = [ReminderHostRole],
                SeedNodes = []
            })
            .WithShardRegion<HostedRegionKey>(
                HostedRegion,
                (_, _, _) => entityId => Props.Create(() => new ProxyTestEntity(entityId, _deliveries.Writer)),
                new ProxyTestMessageExtractor(),
                new ShardOptions { Role = ReminderHostRole })
            .WithShardRegionProxy<ProxiedRegionKey>(ProxiedRegion, EntityRole, new ProxyTestMessageExtractor())
            .WithShardRegion<OtherRoleRegionKey>(
                OtherRoleRegion,
                (_, _, _) => entityId => Props.Create(() => new ProxyTestEntity(entityId, _deliveries.Writer)),
                new ProxyTestMessageExtractor(),
                new ShardOptions { Role = EntityRole })
            .WithReminders(ReminderHostRole, reminders => reminders
                .WithStorage(_ => _storage)
                .WithSettings(new ReminderSettings
                {
                    MaxSlippage = TimeSpan.FromMilliseconds(200),
                    StorageTimeout = TimeSpan.FromSeconds(10)
                }));
    }

    protected override async Task AfterAllAsync()
    {
        if (_entityNode is not null)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await _entityNode.StopAsync(cts.Token);
            _entityNode.Dispose();
        }

        await base.AfterAllAsync();
    }

    [Fact(DisplayName = "DefaultShardRegionResolver should return the region this node hosts")]
    public void Should_ReturnHostedRegion_When_NodeHostsRegion()
    {
        var sharding = ClusterSharding.Get(Sys);
        var resolver = new DefaultShardRegionResolver(Sys);

        resolver.TryResolve(new ReminderEntity(HostedRegion, "e1"))
            .Should().Be(sharding.ShardRegion(HostedRegion));
    }

    [Fact(DisplayName = "DefaultShardRegionResolver should return a proxy started with WithShardRegionProxy")]
    public void Should_ReturnProxy_When_NodeOnlyHasProxy()
    {
        var sharding = ClusterSharding.Get(Sys);
        sharding.ShardTypeNames.Should().NotContain(ProxiedRegion, "this node only has a proxy");

        var resolver = new DefaultShardRegionResolver(Sys);

        resolver.TryResolve(new ReminderEntity(ProxiedRegion, "e1"))
            .Should().Be(sharding.ShardRegionProxy(ProxiedRegion));
    }

    [Fact(DisplayName = "DefaultShardRegionResolver should return the proxy that sharding starts for a region without this node's role")]
    public void Should_ReturnProxy_When_NodeLacksRegionRole()
    {
        var sharding = ClusterSharding.Get(Sys);
        sharding.ShardTypeNames.Should().NotContain(OtherRoleRegion, "this node lacks the region's role");

        var resolver = new DefaultShardRegionResolver(Sys);

        resolver.TryResolve(new ReminderEntity(OtherRoleRegion, "e1"))
            .Should().Be(sharding.ShardRegionProxy(OtherRoleRegion));
    }

    [Fact(DisplayName = "DefaultShardRegionResolver should return null for a region that was never started")]
    public void Should_ReturnNull_When_RegionUnknown()
    {
        var resolver = new DefaultShardRegionResolver(Sys);

        resolver.TryResolve(new ReminderEntity("no-such-region", "e1")).Should().BeNull();
    }

    [Fact(DisplayName = "Scheduling for a region that is neither hosted nor proxied should return ShardRegionNotFound")]
    public async Task Should_ReturnShardRegionNotFound_When_RegionUnknown()
    {
        await FormClusterAsync();
        var client = Sys.ReminderClient().CreateClient("no-such-region", "e1");

        var result = await client.ScheduleSingleReminderAsync(
            new ReminderKey("k"), DateTimeOffset.UtcNow.AddSeconds(1), "payload",
            ct: TestContext.Current.CancellationToken);

        result.ResponseCode.Should().Be(ReminderScheduleResponseCode.ShardRegionNotFound);
    }

    [Fact(DisplayName = "A reminder scheduled for a proxied region should be delivered to the node that hosts it")]
    public async Task Should_DeliverThroughProxy_When_SchedulerNodeOnlyHasProxy()
    {
        await FormClusterAsync();
        await StartEntityNodeAsync();
        var entity = new ReminderEntity(ProxiedRegion, "e1");
        var client = Sys.ReminderClient().CreateClient(entity.ShardRegionName, entity.EntityId);

        var result = await client.ScheduleSingleReminderAsync(
            new ReminderKey("scheduled"), DateTimeOffset.UtcNow.AddMilliseconds(500), "payload",
            ct: TestContext.Current.CancellationToken);

        result.ResponseCode.Should().Be(ReminderScheduleResponseCode.Success);
        (await NextDeliveryAsync()).Should().Be("e1:scheduled:payload");
        await AwaitStatusAsync(entity, new ReminderKey("scheduled"), result.OriginalCommand.When,
            ReminderCompletionStatus.Delivered);
    }

    [Fact(DisplayName = "A reminder stored before the scheduler starts should be delivered through a proxy")]
    public async Task Should_DeliverStoredReminderThroughProxy_When_SchedulerNodeOnlyHasProxy()
    {
        // The scheduler only starts once the cluster forms, so this row is already in storage then
        var entity = new ReminderEntity(ProxiedRegion, "e2");
        var due = DateTimeOffset.UtcNow.AddSeconds(2);
        await _storage.ScheduleReminderAsync(
            new ScheduledReminder(entity, new ReminderKey("stored"), due, "payload"),
            TestContext.Current.CancellationToken);

        await FormClusterAsync();
        await StartEntityNodeAsync();

        (await NextDeliveryAsync()).Should().Be("e2:stored:payload");
        await AwaitStatusAsync(entity, new ReminderKey("stored"), due, ReminderCompletionStatus.Delivered);
    }

    private async Task FormClusterAsync()
    {
        var cluster = Akka.Cluster.Cluster.Get(Sys);
        await cluster.JoinAsync(cluster.SelfAddress, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Starts a second node with the entity role. It hosts <see cref="ProxiedRegion"/> and
    /// <see cref="OtherRoleRegion"/>, and only has a proxy for the reminder scheduler.
    /// </summary>
    private async Task StartEntityNodeAsync()
    {
        var seed = Akka.Cluster.Cluster.Get(Sys).SelfAddress.ToString();
        var deliveries = _deliveries.Writer;

        _entityNode = new HostBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureServices(services => services.AddAkka(Sys.Name, builder => builder
                .AddHocon(SharedHocon, HoconAddMode.Prepend)
                .WithRemoting("127.0.0.1", 0)
                .WithClustering(new ClusterOptions
                {
                    Roles = [EntityRole],
                    SeedNodes = [seed]
                })
                .WithShardRegion<ProxiedRegionKey>(
                    ProxiedRegion,
                    (_, _, _) => entityId => Props.Create(() => new ProxyTestEntity(entityId, deliveries)),
                    new ProxyTestMessageExtractor(),
                    new ShardOptions { Role = EntityRole })
                .WithShardRegion<OtherRoleRegionKey>(
                    OtherRoleRegion,
                    (_, _, _) => entityId => Props.Create(() => new ProxyTestEntity(entityId, deliveries)),
                    new ProxyTestMessageExtractor(),
                    new ShardOptions { Role = EntityRole })
                .WithShardRegionProxy<HostedRegionKey>(HostedRegion, ReminderHostRole, new ProxyTestMessageExtractor())
                .WithReminders(ReminderHostRole, reminders => reminders
                    .WithStorage(_ => throw new InvalidOperationException("only scheduler hosts create storage")))))
            .Build();

        await _entityNode.StartAsync(TestContext.Current.CancellationToken);

        var cluster = Akka.Cluster.Cluster.Get(Sys);
        await AwaitConditionAsync(
            () => Task.FromResult(cluster.State.Members.Count(m => m.Status == MemberStatus.Up) == 2),
            TimeSpan.FromSeconds(20),
            TimeSpan.FromMilliseconds(100),
            cancellationToken: TestContext.Current.CancellationToken);
    }

    private async Task<string> NextDeliveryAsync()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(DeliveryTimeout);
        return await _deliveries.Reader.ReadAsync(cts.Token);
    }

    private async Task AwaitStatusAsync(
        ReminderEntity entity,
        ReminderKey key,
        DateTimeOffset due,
        ReminderCompletionStatus expected)
    {
        await AwaitAssertAsync(async () =>
        {
            var status = await _storage.GetReminderOccurrenceStatusAsync(entity, key, due);
            status.Should().NotBeNull();
            status!.CompletionStatus.Should().Be(expected);
        }, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(100),
            cancellationToken: TestContext.Current.CancellationToken);
    }
}

/// <summary>
/// Reports each reminder it receives as "entity:key:payload", then acks it.
/// </summary>
internal sealed class ProxyTestEntity : ReceiveActor
{
    public ProxyTestEntity(string entityId, ChannelWriter<string> deliveries)
    {
        ReceiveAsync<ReminderEnvelope>(async envelope =>
        {
            deliveries.TryWrite($"{entityId}:{envelope.Key.Name}:{envelope.Message}");
            await Context.System.ReminderClient().AckAsync(envelope);
        });
    }
}

internal sealed class HostedRegionKey { }

internal sealed class ProxiedRegionKey { }

internal sealed class OtherRoleRegionKey { }

/// <summary>
/// <see cref="DefaultShardRegionResolver"/> wraps each reminder in a <c>ShardingEnvelope</c>, which
/// <see cref="HashCodeMessageExtractor"/> unwraps itself, so nothing else needs routing.
/// </summary>
internal sealed class ProxyTestMessageExtractor : HashCodeMessageExtractor
{
    public ProxyTestMessageExtractor() : base(10)
    {
    }

    public override string? EntityId(object message) => null;
}
