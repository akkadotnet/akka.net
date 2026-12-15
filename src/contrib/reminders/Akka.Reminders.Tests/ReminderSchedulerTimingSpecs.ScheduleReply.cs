using Akka.Actor;
using Akka.Hosting;
using Akka.Reminders.SqlServer;
using Akka.Reminders.SqlServer.Configuration;
using Akka.Reminders.Storage;

namespace Akka.Reminders.Tests;

/// <summary>
/// Schedule replies: an oversized key is rejected before any write, and (issue #152) a reminder that
/// was stored is picked up even when the overview read right after the save fails.
/// </summary>
public partial class ReminderSchedulerTimingSpecs
{
    [Theory(DisplayName = "Should_ThrowWithoutStorageRecovery_When_ReminderKeyIsOversized")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Should_ThrowWithoutStorageRecovery_When_ReminderKeyIsOversized(bool recurring)
    {
        var inner = new InMemoryReminderStorage();
        var storage = new FailableReminderStorage(inner)
        {
            KeyLimitStorage = new SqlServerReminderStorage(SqlServerReminderStorageSettings.Create("unused"), Sys)
        };
        var settings = DedicatedSettings() with { StorageTimeout = TimeSpan.FromSeconds(1) };
        var (scheduler, entity, _) = Setup("oversized-key", storage, settings);
        ActorRegistry.For(Sys).Register<ReminderSchedulerProxy>(scheduler, overwrite: true);
        var extension = Sys.ReminderClient();
        var client = extension.CreateClient(entity);
        var due = VirtualTime.Now.AddMinutes(1);
        var interval = TimeSpan.FromMinutes(5);
        var key = new ReminderKey(new string('k', 256));
        var errors = CreateTestProbe();
        Sys.EventStream.Subscribe(errors.Ref, typeof(Error));

        var rejected = await Assert.ThrowsAsync<ArgumentException>(() => recurring
            ? client.ScheduleRecurringReminderAsync(key, due, interval, "payload", ct: Ct)
            : client.ScheduleSingleReminderAsync(key, due, "payload", ct: Ct));
        var convenienceCallRejected = await Assert.ThrowsAsync<ArgumentException>(() => recurring
            ? extension.ScheduleRecurringReminderAsync(entity, key, due, interval, "payload", ct: Ct)
            : extension.ScheduleSingleReminderAsync(entity, key, due, "payload", ct: Ct));

        var expectedMessage = $"Cannot schedule reminder key [{key.Name}] for shard region [{entity.ShardRegionName}], entity ID [{entity.EntityId}]: " +
                              "SQL Server storage limits the shard region name, entity ID, and reminder key to 255 UTF-16 code units each. " +
                              "Measured lengths were shard region name (20), entity ID (2), and reminder key (256, over the limit). " +
                              "The reminder was not scheduled.";
        Assert.Equal(expectedMessage, rejected.Message);
        Assert.Equal(expectedMessage, convenienceCallRejected.Message);
        Assert.Empty(await inner.GetRemindersForEntityAsync(entity, ct: Ct));

        VirtualTime.Advance(settings.StorageTimeout * 2);
        // Round trip through the scheduler's mailbox so a recovery fetch, if one was scheduled, has run.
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
