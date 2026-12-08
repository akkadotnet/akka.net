#nullable enable

using Akka.Actor;
using Akka.Reminders.Storage;

namespace Akka.Reminders.Tests;

public partial class ReminderSchedulerTimingSpecs
{
    [Fact(DisplayName = "Should_WriteBufferedAcksBeforeStopping_When_TheSingletonHandsOver")]
    public async Task Should_WriteBufferedAcksBeforeStopping_When_TheSingletonHandsOver()
    {
        var settings = new ReminderSettings { MaxSlippage = TimeSpan.Zero };
        var storage = new InMemoryReminderStorage();
        var (scheduler, entity, region) = Setup("handover", storage, settings);
        var key = new ReminderKey("job");
        var due = VirtualTime.Now.AddSeconds(1);
        await ScheduleAsync(scheduler, entity, key, due, interval: null);
        VirtualTime.Advance(due - VirtualTime.Now + TimeSpan.FromTicks(1));
        var envelope = await region.ExpectMsgAsync<ReminderEnvelope<string>>(ReplyTimeout, cancellationToken: Ct);

        // The ack is buffered, and its flush message is queued behind the termination message
        // the singleton manager sends at handover.
        var acker = CreateTestProbe();
        await WatchAsync(scheduler);
        scheduler.Tell(new ReminderProtocol.ReminderAck(entity, key, envelope.DueTimeUtc), acker);
        scheduler.Tell(ReminderScheduler.FlushAcksAndStop.Instance);

        var reply = await acker.ExpectMsgAsync<ReminderProtocol.ReminderAckResponse>(ReplyTimeout, cancellationToken: Ct);
        Assert.Equal(ReminderAckResponseCode.Success, reply.ResponseCode);
        await ExpectTerminatedAsync(scheduler, ReplyTimeout, cancellationToken: Ct);

        // The next singleton finds the occurrence delivered and does not send it again.
        var next = StartScheduler(settings, storage, "handover-next");
        Assert.Equal(ReminderCompletionStatus.Delivered, (await StatusAsync(next, entity, key, due))?.CompletionStatus);
        VirtualTime.Advance(settings.AckTimeout + TimeSpan.FromMinutes(1));
        await region.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(300), Ct);
    }

    [Fact(DisplayName = "Should_StopAtOnce_When_TheSingletonHandsOverBeforeStorageIsLoaded")]
    public async Task Should_StopAtOnce_When_TheSingletonHandsOverBeforeStorageIsLoaded()
    {
        // The overview read fails, and the retry waits for virtual time, so the scheduler stays initializing.
        var storage = new FailableReminderStorage(new InMemoryReminderStorage()) { FailFetchAndOverview = true };
        var scheduler = StartScheduler(DedicatedSettings(), storage, "handover-initializing");
        await WatchAsync(scheduler);

        scheduler.Tell(ReminderScheduler.FlushAcksAndStop.Instance);

        await ExpectTerminatedAsync(scheduler, ReplyTimeout, cancellationToken: Ct);
    }
}
