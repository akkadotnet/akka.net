#nullable enable

using Akka.Actor;
using Akka.Reminders.Storage;

namespace Akka.Reminders.Tests;

public partial class ReminderSchedulerTimingSpecs
{
    [Fact(DisplayName = "Should_UsePromptThenCappedExponentialRetries_When_NoAckArrives")]
    public async Task Should_UsePromptThenCappedExponentialRetries_When_NoAckArrives()
    {
        var settings = new ReminderSettings { MaxSlippage = TimeSpan.Zero, MaxDeliveryAttempts = 6 };
        var storage = new InMemoryReminderStorage();
        var (scheduler, entity, region) = Setup("timeout-backoff", storage, settings);
        var key = new ReminderKey("job");
        var due = VirtualTime.Now.AddSeconds(1);
        await ScheduleAsync(scheduler, entity, key, due, interval: null);
        await AwaitStatusAsync(scheduler, entity, key, due, ReminderCompletionStatus.Pending);
        VirtualTime.Advance(due - VirtualTime.Now);

        int[] retryDelaysInSeconds = [2, 120, 240, 480, 600];
        for (var attempt = 0; attempt < retryDelaysInSeconds.Length; attempt++)
        {
            var envelope = await region.ExpectMsgAsync<ReminderEnvelope<string>>(ReplyTimeout, cancellationToken: Ct);
            Assert.Equal(due, envelope.DueTimeUtc);
            var ackDeadline = VirtualTime.Now + settings.AckTimeout;
            Assert.Equal(ackDeadline, envelope.Deadline.UtcDateTime);

            VirtualTime.Advance(settings.AckTimeout);
            await AwaitStatusAsync(scheduler, entity, key, due, ReminderCompletionStatus.Pending);
            var pending = Assert.Single(await storage.GetRemindersForEntityAsync(entity, ct: Ct));
            Assert.Equal(attempt + 1, pending.AttemptCount);
            Assert.Equal(ackDeadline.AddSeconds(retryDelaysInSeconds[attempt]), pending.When);
            VirtualTime.Advance(pending.When - VirtualTime.Now);
        }

        var final = await region.ExpectMsgAsync<ReminderEnvelope<string>>(ReplyTimeout, cancellationToken: Ct);
        Assert.Equal(due, final.DueTimeUtc);
        VirtualTime.Advance(settings.AckTimeout);
        await AwaitStatusAsync(scheduler, entity, key, due, ReminderCompletionStatus.Failed);
        Assert.Equal(settings.MaxDeliveryAttempts, (await StatusAsync(scheduler, entity, key, due))?.AttemptCount);
        Assert.Equal(TimeSpan.FromSeconds(1502), VirtualTime.Now - due);
        Assert.Empty(await storage.GetRemindersForEntityAsync(entity, ct: Ct));
    }

    [Theory(DisplayName = "Should_UseBackoffAndRespectTheDeliveryWindow_When_ATimeoutFollowsANack")]
    [InlineData(180, ReminderCompletionStatus.Expired)]
    [InlineData(240, ReminderCompletionStatus.Failed)]
    public async Task Should_UseBackoffAndRespectTheDeliveryWindow_When_ATimeoutFollowsANack(
        int windowSeconds, ReminderCompletionStatus finalStatus)
    {
        var settings = new ReminderSettings { MaxSlippage = TimeSpan.Zero, MaxDeliveryAttempts = 3 };
        var (scheduler, entity, region) = Setup("nack-then-timeout", settings: settings);
        IReminderClient client = new ReminderClient(scheduler, entity);
        var key = new ReminderKey("job");
        var due = VirtualTime.Now.AddSeconds(1);
        var window = TimeSpan.FromSeconds(windowSeconds);
        await ScheduleAsync(scheduler, entity, key, due, interval: null, window: window);
        await AwaitStatusAsync(scheduler, entity, key, due, ReminderCompletionStatus.Pending);
        VirtualTime.Advance(due - VirtualTime.Now);

        var first = await region.ExpectMsgAsync<ReminderEnvelope<string>>(ReplyTimeout, cancellationToken: Ct);
        var nack = await client.NackAsync(first, "failed", Ct);
        Assert.Equal(ReminderNackResponseCode.RetryScheduled, nack.ResponseCode);
        Assert.Equal(due.AddSeconds(60), nack.NextAttemptAtUtc);
        VirtualTime.Advance(nack.NextAttemptAtUtc!.Value - VirtualTime.Now);

        var second = await region.ExpectMsgAsync<ReminderEnvelope<string>>(ReplyTimeout, cancellationToken: Ct);
        var ackDeadline = VirtualTime.Now + settings.AckTimeout;
        Assert.Equal(finalStatus == ReminderCompletionStatus.Expired ? due + window : ackDeadline, second.Deadline.UtcDateTime);
        VirtualTime.Advance(settings.AckTimeout);

        if (finalStatus == ReminderCompletionStatus.Failed)
        {
            await AwaitStatusAsync(scheduler, entity, key, due, ReminderCompletionStatus.Pending);
            var pending = Assert.Single((await client.ListRemindersAsync(Ct)).Reminders);
            Assert.Equal(2, pending.AttemptCount);
            Assert.Equal(ackDeadline.AddSeconds(120), pending.When);

            VirtualTime.Advance(pending.When - VirtualTime.Now);
            var third = await region.ExpectMsgAsync<ReminderEnvelope<string>>(ReplyTimeout, cancellationToken: Ct);
            Assert.Equal(due, third.DueTimeUtc);
            VirtualTime.Advance(settings.AckTimeout);
        }

        await AwaitStatusAsync(scheduler, entity, key, due, finalStatus);
        Assert.Equal(finalStatus == ReminderCompletionStatus.Expired ? 2 : 3,
            (await StatusAsync(scheduler, entity, key, due))?.AttemptCount);
        Assert.Empty((await client.ListRemindersAsync(Ct)).Reminders);
    }

    [Fact(DisplayName = "Should_UseTheFirstTimeoutDelay_When_TheInitialAckDeadlinePassedDuringShutdown")]
    public async Task Should_UseTheFirstTimeoutDelay_When_TheInitialAckDeadlinePassedDuringShutdown()
    {
        var settings = new ReminderSettings
        {
            MaxSlippage = TimeSpan.Zero,
            AckTimeoutRedeliveryDelay = TimeSpan.FromSeconds(3)
        };
        var storage = new InMemoryReminderStorage();
        var (scheduler, entity, region) = Setup("orphan", storage, settings);
        var key = new ReminderKey("job");
        var due = VirtualTime.Now.AddSeconds(1);
        await ScheduleAsync(scheduler, entity, key, due, interval: null);
        VirtualTime.Advance(due - VirtualTime.Now + TimeSpan.FromTicks(1));
        await region.ExpectMsgAsync<ReminderEnvelope<string>>(ReplyTimeout, cancellationToken: Ct);
        await WatchAsync(scheduler);
        Sys.Stop(scheduler);
        await ExpectTerminatedAsync(scheduler, ReplyTimeout, cancellationToken: Ct);

        VirtualTime.Advance(settings.AckTimeout + TimeSpan.FromMinutes(1));
        var restartedAt = VirtualTime.Now;
        var restarted = StartScheduler(settings, storage, "orphan-restarted");
        IReminderClient client = new ReminderClient(restarted, entity);
        await AwaitAssertAsync(async () =>
        {
            VirtualTime.Advance(TimeSpan.FromTicks(1));
            Assert.Equal(ReminderCompletionStatus.Pending, (await StatusAsync(restarted, entity, key, due))?.CompletionStatus);
        }, ReplyTimeout, TimeSpan.FromMilliseconds(20), cancellationToken: Ct);
        var pending = Assert.Single((await client.ListRemindersAsync(Ct)).Reminders);
        Assert.InRange(pending.When, restartedAt + settings.AckTimeoutRedeliveryDelay,
            VirtualTime.Now + settings.AckTimeoutRedeliveryDelay);

        VirtualTime.Advance(pending.When - VirtualTime.Now + TimeSpan.FromTicks(1));
        var retry = await region.ExpectMsgAsync<ReminderEnvelope<string>>(ReplyTimeout, cancellationToken: Ct);
        Assert.Equal(due, retry.DueTimeUtc);
        Assert.Equal(ReminderAckResponseCode.Success, (await client.AckAsync(retry, Ct)).ResponseCode);
    }
}
