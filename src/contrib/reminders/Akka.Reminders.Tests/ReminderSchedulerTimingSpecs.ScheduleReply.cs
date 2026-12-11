using Akka.Actor;
using Akka.Reminders.SqlServer;
using Akka.Reminders.SqlServer.Configuration;
using Akka.Reminders.Storage;

namespace Akka.Reminders.Tests;

/// <summary>
/// Issue #152: a reminder that was stored is picked up even when the overview read right after the
/// save fails, and the caller is told it was stored.
/// </summary>
public partial class ReminderSchedulerTimingSpecs
{
    [Theory(DisplayName = "Should_RejectWithoutStorageRecovery_When_ReminderKeyIsOversized")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Should_RejectWithoutStorageRecovery_When_ReminderKeyIsOversized(bool recurring)
    {
        var storage = new FailableReminderStorage(new InMemoryReminderStorage())
        {
            KeyLimitStorage = new SqlServerReminderStorage(SqlServerReminderStorageSettings.Create("unused"), Sys)
        };
        var settings = DedicatedSettings() with { StorageTimeout = TimeSpan.FromSeconds(1) };
        var (scheduler, entity, _) = Setup("oversized-key-" + recurring, storage, settings);
        var due = VirtualTime.Now.AddMinutes(1);
        var key = new ReminderKey(new string('k', 256));
        var errors = CreateTestProbe();
        Sys.EventStream.Subscribe(errors.Ref, typeof(Error));
        Assert.Null(await StatusAsync(scheduler, entity, key, due));

        var rejected = await scheduler.Ask<ReminderProtocol.ReminderScheduled>(
            new ReminderProtocol.ScheduleReminder(entity, key, due, "payload", recurring ? TimeSpan.FromMinutes(1) : null),
            ReplyTimeout, Ct);

        Assert.Equal(ReminderScheduleResponseCode.Error, rejected.ResponseCode);
        Assert.Contains("255 UTF-16 code units", rejected.Message);
        Assert.Contains("ReminderKey=256", rejected.Message);

        VirtualTime.Advance(settings.StorageTimeout * 2);
        Assert.Null(await StatusAsync(scheduler, entity, key, due));
        Assert.Equal(0, storage.Fetches);

        var validKey = new ReminderKey("valid");
        await ScheduleAsync(scheduler, entity, validKey, due, null);
        Assert.Equal(ReminderCompletionStatus.Pending, (await StatusAsync(scheduler, entity, validKey, due))?.CompletionStatus);
        await errors.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100), Ct);
    }

    [Fact(DisplayName = "Should_ReplySuccessAndDeliver_When_OverviewReloadFailsAfterReminderIsStored")]
    public async Task Should_ReplySuccessAndDeliver_When_OverviewReloadFailsAfterReminderIsStored()
    {
        var storage = new FailableReminderStorage(new InMemoryReminderStorage());
        var (scheduler, entity, region) = Setup("stored-then-read-fails", storage);
        var key = new ReminderKey("stored");
        var t0 = VirtualTime.Now;
        Assert.Null(await StatusAsync(scheduler, entity, key, t0)); // the scheduler has finished loading

        storage.FailNextOverviewRead = true;
        var reply = await scheduler.Ask<ReminderProtocol.ReminderScheduled>(
            new ReminderProtocol.ScheduleReminder(entity, key, t0.AddSeconds(5), "payload"), ReplyTimeout, Ct);

        Assert.Equal(ReminderScheduleResponseCode.Success, reply.ResponseCode);
        Assert.False(storage.FailNextOverviewRead);

        VirtualTime.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(t0.AddSeconds(5), await NextDeliveryAsync(region));
    }

    [Theory(DisplayName = "Should_StillDeliverEarlierReminderOnTime_When_OverviewReloadFailsAfterALaterOneIsStored")]
    [InlineData(300)] // B is later than A and later than the stale TimeUntilNext counted from now
    [InlineData(90)]  // B is later than A, but sooner than the stale TimeUntilNext counted from now
    public async Task Should_StillDeliverEarlierReminderOnTime_When_OverviewReloadFailsAfterALaterOneIsStored(int laterDueSeconds)
    {
        var storage = new FailableReminderStorage(new InMemoryReminderStorage());
        var (scheduler, entity, region) = Setup("earlier-stays-on-time-" + laterDueSeconds, storage);
        var t0 = VirtualTime.Now;
        await ScheduleAsync(scheduler, entity, new ReminderKey("a"), t0.AddSeconds(60), null);

        VirtualTime.Advance(TimeSpan.FromSeconds(50));
        storage.FailNextOverviewRead = true;
        var reply = await scheduler.Ask<ReminderProtocol.ReminderScheduled>(
            new ReminderProtocol.ScheduleReminder(entity, new ReminderKey("b"), t0.AddSeconds(laterDueSeconds), "payload"),
            ReplyTimeout, Ct);
        Assert.Equal(ReminderScheduleResponseCode.Success, reply.ResponseCode);
        Assert.False(storage.FailNextOverviewRead);

        // Nothing is due yet: the timer must not fire early because of the later reminder.
        VirtualTime.Advance(TimeSpan.FromTicks(1));
        await Task.Delay(100, Ct);
        Assert.Equal(0, storage.Fetches);

        VirtualTime.Advance(TimeSpan.FromSeconds(10) - TimeSpan.FromTicks(1)); // exactly t0+60
        Assert.Equal(t0.AddSeconds(60), await NextDeliveryAsync(region));
    }
}
