#nullable enable

using Akka.Actor;
using Akka.Cluster;
using Akka.Cluster.Hosting;
using Akka.Hosting;
using Akka.Remote.Hosting;
using Akka.Reminders.Sqlite;
using Akka.Reminders.Sqlite.Configuration;
using Akka.Reminders.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Akka.Reminders.Tests;

public sealed class RoleSchedulerClusterSpecs : Akka.Hosting.TestKit.TestKit
{
    private const string Hocon = """
        akka.cluster.sharding.state-store-mode = ddata
        akka.cluster.sharding.distributed-data.durable.keys = []
        akka.coordinated-shutdown.phases.cluster-exiting.timeout = 30s
        """;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private readonly List<IHost> _nodes = [];
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.db");

    public RoleSchedulerClusterSpecs(ITestOutputHelper output) : base(output: output) { }

    protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
    {
        // This node owns the entities, but only has proxies for the schedulers.
        builder.AddHocon(Hocon, HoconAddMode.Prepend)
            .WithRemoting("127.0.0.1", 0)
            .WithClustering(new ClusterOptions { Roles = ["caller"], SeedNodes = [] })
            .WithShardRegion<Billing>("billing", (_, _, _) => id => Props.Create(() => new Target("billing", id, TestActor)),
                new ProxyTestMessageExtractor(), new ShardOptions { Role = "caller" })
            .WithShardRegion<Recording>("recording", (_, _, _) => id => Props.Create(() => new Target("recording", id, TestActor)),
                new ProxyTestMessageExtractor(), new ShardOptions { Role = "caller" })
            .WithReminders("render", s => s.WithScheduler("admin", "billing"));
    }

    [Fact(DisplayName = "A proxy-only caller can schedule and acknowledge during another role's durable handoff")]
    public async Task Should_KeepRenderingAvailable_When_AdminSingletonMoves()
    {
        var ct = TestContext.Current.CancellationToken;
        var cluster = Cluster.Cluster.Get(Sys);
        await cluster.JoinAsync(cluster.SelfAddress, ct);
        var first = await StartNodeAsync("admin", ct);
        await StartNodeAsync("render", ct);
        var extension = Sys.ReminderClient();
        var billing = extension.CreateClient("billing", "42");
        var recording = extension.CreateClient("recording", "42");
        var key = new ReminderKey("work");
        await AwaitAssertAsync(async () =>
        {
            foreach (var client in new[] { billing, recording })
                Assert.Equal(FetchRemindersResponseCode.Success, (await client.ListRemindersAsync(ct)).ResponseCode);
        }, Timeout, cancellationToken: ct);

        // Warm up both shard regions and check direct vs bound client routing with identical keys.
        var due = DateTimeOffset.UtcNow;
        Assert.Equal(ReminderScheduleResponseCode.Success,
            (await extension.ScheduleSingleReminderAsync(billing.Entity, key, due, "invoice", ct: ct)).ResponseCode);
        var invoice = await ReceiveAsync(billing, "invoice", ct);
        Assert.Equal(ReminderScheduleResponseCode.Success,
            (await recording.ScheduleSingleReminderAsync(key, due, "retry", ct: ct)).ResponseCode);
        var retry = await ReceiveAsync(recording, "retry", ct);
        Assert.Equal(ReminderAckResponseCode.Success, (await extension.AckAsync(invoice, ct)).ResponseCode);
        Assert.Equal(ReminderCompletionStatus.AwaitingAck,
            (await recording.GetOccurrenceStatusAsync(key, retry.DueTimeUtc, ct)).Status?.CompletionStatus);
        Assert.Equal(ReminderAckResponseCode.Success, (await recording.AckAsync(retry, ct)).ResponseCode);

        var standby = await StartNodeAsync("admin", ct);
        var committed = new TaskCompletionSource<AwaitingAckReminder>(TaskCreationOptions.RunContinuationsAsynchronously);
        standby.Store.OnCommit = batch =>
        {
            foreach (var occurrence in batch.AwaitingAckReminders)
                committed.TrySetResult(occurrence);
        };
        var pending = await billing.ScheduleSingleReminderAsync(key, DateTimeOffset.UtcNow.AddSeconds(6), "pending", ct: ct);
        Assert.Equal(ReminderScheduleResponseCode.Success, pending.ResponseCode);

        // Hold the outgoing scheduler's mailbox until the other group has completed a delivery.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.Store.ListReadGate = gate.Task;
        var read = billing.ListRemindersAsync(ct);
        Task leaving;
        try
        {
            await first.Store.ListReadStarted.WaitAsync(Timeout, ct);
            leaving = first.Cluster.LeaveAsync(ct);
            await AwaitConditionAsync(() => Task.FromResult(cluster.State.Members.Any(m =>
                m.Address.Equals(first.Cluster.SelfAddress) && m.Status is MemberStatus.Leaving or MemberStatus.Exiting)),
                Timeout, cancellationToken: ct);

            Assert.Equal(ReminderScheduleResponseCode.Success,
                (await recording.ScheduleSingleReminderAsync(key, DateTimeOffset.UtcNow, "during", ct: ct)).ResponseCode);
            var during = await ReceiveAsync(recording, "during", ct);
            Assert.Equal(ReminderAckResponseCode.Success, (await extension.AckAsync(during, ct)).ResponseCode);
            Assert.False(leaving.IsCompleted);
        }
        finally
        {
            gate.TrySetResult();
        }

        await read;
        await leaving.WaitAsync(Timeout, ct);
        var recovered = await ReceiveAsync(billing, "pending", ct);
        Assert.Equal(ReminderAckResponseCode.Success, (await extension.AckAsync(recovered, ct)).ResponseCode);
        var occurrence = await committed.Task.WaitAsync(Timeout, ct);
        Assert.Equal(billing.Entity, occurrence.Entity);
        Assert.Equal(recovered.DueTimeUtc, occurrence.DueTimeUtc);
        Assert.Equal(ReminderCompletionStatus.Delivered,
            (await billing.GetOccurrenceStatusAsync(key, recovered.DueTimeUtc, ct)).Status?.CompletionStatus);
    }

    private async Task<ReminderEnvelope> ReceiveAsync(IReminderClient client, string payload, CancellationToken ct)
    {
        var delivery = await ExpectMsgAsync<Delivery>(Timeout, cancellationToken: ct);
        Assert.Equal(client.Entity, delivery.Target);
        Assert.Equal(client.Entity, delivery.Envelope.Entity);
        Assert.Equal(payload, delivery.Envelope.Message);
        return delivery.Envelope;
    }

    private async Task<(Cluster.Cluster Cluster, FailableReminderStorage Store)> StartNodeAsync(string role, CancellationToken ct)
    {
        var cluster = Cluster.Cluster.Get(Sys);
        FailableReminderStorage? store = null;
        var node = new HostBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureServices(services => services.AddAkka(Sys.Name, builder => builder
                .AddHocon(Hocon, HoconAddMode.Prepend)
                .WithRemoting("127.0.0.1", 0)
                .WithClustering(new ClusterOptions { Roles = [role], SeedNodes = [cluster.SelfAddress.ToString()] })
                .WithShardRegionProxy<Billing>("billing", "caller", new ProxyTestMessageExtractor())
                .WithShardRegionProxy<Recording>("recording", "caller", new ProxyTestMessageExtractor())
                .WithReminders("render", s => s
                    .WithScheduler("admin", "billing")
                    .WithSettings(settings => settings with { AckTimeout = Timeout })
                    .WithStorage(CreateStore))))
            .Build();
        _nodes.Add(node);
        await node.StartAsync(ct);
        var joined = Cluster.Cluster.Get(node.Services.GetRequiredService<ActorSystem>());
        await AwaitConditionAsync(() => Task.FromResult(cluster.State.Members.Any(m =>
            m.Address.Equals(joined.SelfAddress) && m.Status == MemberStatus.Up)), Timeout, cancellationToken: ct);
        return (joined, Assert.IsType<FailableReminderStorage>(store));

        IReminderStorage CreateStore(ActorSystem system)
        {
            Assert.Null(store);
            var settings = SqliteReminderStorageSettings.Create($"Data Source={_file};Pooling=False");
            return store = new FailableReminderStorage(new SqliteReminderStorage(settings, system));
        }
    }

    protected override async Task AfterAllAsync()
    {
        foreach (var node in _nodes)
        {
            using var cts = new CancellationTokenSource(Timeout);
            await node.StopAsync(cts.Token);
            node.Dispose();
        }
        File.Delete(_file);
        await base.AfterAllAsync();
    }

    private sealed class Billing { }
    private sealed class Recording { }
    private sealed record Delivery(ReminderEntity Target, ReminderEnvelope Envelope);

    private sealed class Target : ReceiveActor
    {
        public Target(string region, string id, IActorRef observer)
        {
            Receive<ReminderEnvelope>(e => observer.Tell(new Delivery(new ReminderEntity(region, id), e)));
        }
    }
}
