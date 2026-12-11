using Akka.Actor;
using Akka.Hosting;
using Akka.Reminders.Sharding;
using Akka.Reminders.Storage;
using FluentAssertions;

namespace Akka.Reminders.Tests;

/// <summary>
/// How the scheduler stops for a singleton handover or shutdown.
/// See https://github.com/akkadotnet/akka.net/issues/9186
/// </summary>
public sealed class ReminderSchedulerStopSpecs : Akka.Hosting.TestKit.TestKit
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static readonly ReminderSettings Settings = new()
    {
        MaxSlippage = TimeSpan.FromMilliseconds(200),
        StorageTimeout = TimeSpan.FromSeconds(10)
    };

    public ReminderSchedulerStopSpecs(ITestOutputHelper output) : base(output: output)
    {
    }

    protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
    {
    }

    [Fact(DisplayName = "A scheduler told to stop should first write the acks it has buffered")]
    public async Task Should_WriteBufferedAcks_When_StoppedForHandover()
    {
        var storage = new FailableReminderStorage(new InMemoryReminderStorage());
        var region = CreateTestProbe();
        var resolver = new TestShardRegionResolver();
        resolver.RegisterShardRegion("region", region);
        var scheduler = Sys.ActorOf(Props.Create(() => new ReminderScheduler(Settings, resolver, storage, Sys.Scheduler)));
        Watch(scheduler);

        var entity = new ReminderEntity("region", "e1");
        var key = new ReminderKey("k");
        var scheduled = await scheduler.Ask<ReminderProtocol.ReminderScheduled>(
            new ReminderProtocol.ScheduleReminder(entity, key, DateTimeOffset.UtcNow.AddMilliseconds(100), "payload"),
            Timeout, TestContext.Current.CancellationToken);
        scheduled.ResponseCode.Should().Be(ReminderScheduleResponseCode.Success);

        var envelope = await region.ExpectMsgAsync<ReminderEnvelope<string>>(Timeout, cancellationToken: TestContext.Current.CancellationToken);
        await AwaitAssertAsync(async () =>
        {
            var status = await storage.GetReminderOccurrenceStatusAsync(entity, key, envelope.DueTimeUtc);
            status!.CompletionStatus.Should().Be(ReminderCompletionStatus.AwaitingAck);
        }, Timeout, cancellationToken: TestContext.Current.CancellationToken);

        // Hold the mailbox with a list read, then queue the ack and the stop behind it. When the read
        // finishes, the ack is buffered and its flush is queued after the stop message, as happens when
        // the singleton manager's termination message arrives right after an ack.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        storage.ListReadGate = gate.Task;
        scheduler.Tell(new ReminderProtocol.GetReminders(entity), CreateTestProbe());
        await storage.ListReadStarted.WaitAsync(Timeout, TestContext.Current.CancellationToken);

        var acker = CreateTestProbe();
        scheduler.Tell(new ReminderProtocol.ReminderAck(entity, key, envelope.DueTimeUtc), acker);
        scheduler.Tell(ReminderScheduler.StopScheduler.Instance);
        gate.SetResult();

        await ExpectTerminatedAsync(scheduler, Timeout, cancellationToken: TestContext.Current.CancellationToken);

        var reply = await acker.ExpectMsgAsync<ReminderProtocol.ReminderAckResponse>(Timeout, cancellationToken: TestContext.Current.CancellationToken);
        reply.ResponseCode.Should().Be(ReminderAckResponseCode.Success);
        var stored = await storage.GetReminderOccurrenceStatusAsync(entity, key, envelope.DueTimeUtc, TestContext.Current.CancellationToken);
        stored!.CompletionStatus.Should().Be(ReminderCompletionStatus.Delivered);
    }

    [Fact(DisplayName = "A scheduler told to stop should stop at once while its storage cannot load")]
    public async Task Should_StopAtOnce_When_StoppedBeforeInitialization()
    {
        // The initial load keeps failing and retrying, so the scheduler never leaves initialization
        var storage = new FailableReminderStorage(new InMemoryReminderStorage()) { FailFetchAndOverview = true };
        var scheduler = Sys.ActorOf(Props.Create(() => new ReminderScheduler(Settings, new TestShardRegionResolver(), storage, Sys.Scheduler)));
        Watch(scheduler);

        scheduler.Tell(ReminderScheduler.StopScheduler.Instance);

        await ExpectTerminatedAsync(scheduler, Timeout, cancellationToken: TestContext.Current.CancellationToken);
    }
}
