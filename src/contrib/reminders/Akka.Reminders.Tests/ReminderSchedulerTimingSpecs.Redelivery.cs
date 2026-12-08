#nullable enable

using Akka.Actor;
using Akka.Reminders.Sqlite;
using Akka.Reminders.Sqlite.Configuration;
using Akka.Reminders.Storage;

namespace Akka.Reminders.Tests;

public partial class ReminderSchedulerTimingSpecs
{
    [Fact(DisplayName = "Should_UseFixedTimeoutDelayAndExponentialNackBackoff_When_RetryingWithAnAttemptLimit")]
    public async Task Should_UseFixedTimeoutDelayAndExponentialNackBackoff_When_RetryingWithAnAttemptLimit()
    {
        var settings = new ReminderSettings { MaxSlippage = TimeSpan.Zero, MaxDeliveryAttempts = 4 };
        var (scheduler, entity, region) = Setup("retry-delays", settings: settings);
        IReminderClient client = new ReminderClient(scheduler, entity);
        var key = new ReminderKey("job");
        var due = VirtualTime.Now.AddSeconds(1);
        await ScheduleAsync(scheduler, entity, key, due, interval: null, window: TimeSpan.FromMinutes(4));
        VirtualTime.Advance(due - VirtualTime.Now + TimeSpan.FromTicks(1));

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var envelope = await region.ExpectMsgAsync<ReminderEnvelope<string>>(ReplyTimeout, cancellationToken: Ct);
            var nack = await client.NackAsync(envelope, "failed", Ct);
            Assert.Equal(ReminderNackResponseCode.RetryScheduled, nack.ResponseCode);
            Assert.Equal(VirtualTime.Now.AddSeconds(60 * (attempt + 1)), nack.NextAttemptAtUtc);
            VirtualTime.Advance(nack.NextAttemptAtUtc!.Value - VirtualTime.Now + TimeSpan.FromTicks(1));
        }

        var third = await region.ExpectMsgAsync<ReminderEnvelope<string>>(ReplyTimeout, cancellationToken: Ct);
        Assert.Equal(due, third.DueTimeUtc);
        Assert.Equal(VirtualTime.Now + settings.AckTimeout, third.Deadline.UtcDateTime);
        VirtualTime.Advance(settings.AckTimeout + TimeSpan.FromTicks(1));
        await AwaitStatusAsync(scheduler, entity, key, due, ReminderCompletionStatus.Pending);
        var pending = Assert.Single((await client.ListRemindersAsync(Ct)).Reminders);
        Assert.Equal(3, pending.AttemptCount);
        Assert.Equal(VirtualTime.Now.AddSeconds(2), pending.When);

        VirtualTime.Advance(TimeSpan.FromSeconds(2) + TimeSpan.FromTicks(1));
        var fourth = await region.ExpectMsgAsync<ReminderEnvelope<string>>(ReplyTimeout, cancellationToken: Ct);
        Assert.Equal(due, fourth.DueTimeUtc);
        VirtualTime.Advance(settings.AckTimeout + TimeSpan.FromTicks(1));
        await AwaitStatusAsync(scheduler, entity, key, due, ReminderCompletionStatus.Failed);
        Assert.Equal(4, (await StatusAsync(scheduler, entity, key, due))?.AttemptCount);
        Assert.Empty((await client.ListRemindersAsync(Ct)).Reminders);
    }

    [Fact(DisplayName = "Should_UseFixedTimeoutDelay_When_AnAckDeadlinePassedDuringShutdown")]
    public async Task Should_UseFixedTimeoutDelay_When_AnAckDeadlinePassedDuringShutdown()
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

    [Fact(DisplayName = "Should_RetryOtherTimedOutReminders_When_AnAwaitingAckPayloadIsUnreadable")]
    public async Task Should_RetryOtherTimedOutReminders_When_AnAwaitingAckPayloadIsUnreadable()
    {
        var connectionString = SqliteConnectionString();
        var storage = new SqliteReminderStorage(SqliteReminderStorageSettings.Create(connectionString), Sys);
        var entity = new ReminderEntity("ack-poison-region", "e1");
        var (poison, healthy) = (new ReminderKey("poison"), new ReminderKey("healthy"));
        var sentAt = VirtualTime.Now.AddMinutes(-2);
        Assert.True(await storage.CommitReminderMutationsAsync(new ReminderMutationBatch(
            [new ScheduledReminder(entity, poison, sentAt, "payload"), new ScheduledReminder(entity, healthy, sentAt, "healthy")],
            [],
            [
                // The unreadable row timed out first, so it heads every read of timed-out rows.
                new AwaitingAckReminder(entity, poison, sentAt, sentAt, VirtualTime.Now.AddMinutes(-1).AddSeconds(-1)),
                new AwaitingAckReminder(entity, healthy, sentAt, sentAt, VirtualTime.Now.AddMinutes(-1)),
            ]), Ct));
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(connectionString))
        {
            await connection.OpenAsync(Ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE scheduled_reminders SET serializer_id = 987654 WHERE reminder_key = 'poison'";
            Assert.Equal(1, await command.ExecuteNonQueryAsync(Ct));
        }

        var settings = new ReminderSettings { MaxSlippage = TimeSpan.Zero };
        var (scheduler, _, region) = Setup("ack-poison", storage, settings);

        // The ack-timeout pass at startup ends the unreadable row and retries the other one.
        await AwaitAssertAsync(async () =>
        {
            // One tick, not zero: see NextDeliveryAsync.
            VirtualTime.Advance(TimeSpan.FromTicks(1));
            Assert.Equal(ReminderCompletionStatus.Failed, (await StatusAsync(scheduler, entity, poison, sentAt))?.CompletionStatus);
        }, ReplyTimeout, TimeSpan.FromMilliseconds(50), cancellationToken: Ct);
        await AwaitStatusAsync(scheduler, entity, healthy, sentAt, ReminderCompletionStatus.Pending);

        VirtualTime.Advance(settings.AckTimeoutRedeliveryDelay + TimeSpan.FromTicks(1));
        var retry = await region.ExpectMsgAsync<ReminderEnvelope<string>>(ReplyTimeout, cancellationToken: Ct);
        Assert.Equal("healthy", retry.Message);
        Assert.Equal(sentAt, retry.DueTimeUtc);
    }
}
