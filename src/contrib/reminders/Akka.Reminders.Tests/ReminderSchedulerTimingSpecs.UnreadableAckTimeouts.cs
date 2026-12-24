using Akka.Reminders.Storage;
using Akka.Reminders.Sqlite;
using Akka.Reminders.Sqlite.Configuration;

namespace Akka.Reminders.Tests;

/// <summary>
/// One timed-out delivery whose payload cannot be read must not stop the others from being retried.
/// See https://github.com/akkadotnet/akka.net/issues/9187
/// </summary>
public partial class ReminderSchedulerTimingSpecs
{
    [Fact(DisplayName = "An unreadable timed-out delivery should not block other retries or make the timeout check spin")]
    public async Task Should_RetryOtherTimedOutDeliveries_When_OnePayloadIsUnreadable()
    {
        var connectionString = SqliteConnectionString();
        var storage = new FailableReminderStorage(
            new SqliteReminderStorage(SqliteReminderStorageSettings.Create(connectionString), Sys));
        var (scheduler, entity, region) = Setup("unreadable-ack", storage, DedicatedSettings(5, ackTimeout: TimeSpan.FromSeconds(2)));
        var (poison, innocent) = (new ReminderKey("poison"), new ReminderKey("innocent"));
        var due = VirtualTime.Now.AddSeconds(1);
        await ScheduleAsync(scheduler, entity, poison, due, null, message: "poison");
        await ScheduleAsync(scheduler, entity, innocent, due, null, message: "innocent");

        // Both are delivered and never acked
        VirtualTime.Advance(TimeSpan.FromSeconds(1));
        var first = new[]
        {
            (await region.ExpectMsgAsync<ReminderEnvelope<string>>(ReplyTimeout, cancellationToken: Ct)).Message,
            (await region.ExpectMsgAsync<ReminderEnvelope<string>>(ReplyTimeout, cancellationToken: Ct)).Message
        };
        Assert.Equivalent(new[] { "poison", "innocent" }, first);
        await AwaitStatusAsync(scheduler, entity, poison, due, ReminderCompletionStatus.AwaitingAck);
        await AwaitStatusAsync(scheduler, entity, innocent, due, ReminderCompletionStatus.AwaitingAck);

        // The poison row's message type is gone by the time its ack times out
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(connectionString))
        {
            await connection.OpenAsync(Ct);
            await using var command = connection.CreateCommand();
            command.CommandText = $"UPDATE scheduled_reminders SET serializer_id = 987654 WHERE reminder_key = '{poison.Name}'";
            Assert.Equal(1, await command.ExecuteNonQueryAsync(Ct));
        }

        // Past the ack timeout, then past the redelivery delay: the readable one is retried
        VirtualTime.Advance(TimeSpan.FromSeconds(2));
        await AwaitStatusAsync(scheduler, entity, innocent, due, ReminderCompletionStatus.Pending);
        VirtualTime.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("innocent", (await region.ExpectMsgAsync<ReminderEnvelope<string>>(ReplyTimeout, cancellationToken: Ct)).Message);

        // The skipped row keeps its old deadline. The check must back off rather than run again at once.
        var reads = storage.TimedOutAckReads;
        for (var i = 0; i < 10; i++)
        {
            VirtualTime.Advance(TimeSpan.FromTicks(1));
            await Task.Delay(20, Ct);
        }
        Assert.InRange(storage.TimedOutAckReads, reads, reads + 1);
        Assert.Equal(ReminderCompletionStatus.AwaitingAck, (await StatusAsync(scheduler, entity, poison, due))?.CompletionStatus);
    }
}
