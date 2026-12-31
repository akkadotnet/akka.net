#nullable enable

using Akka.Reminders.Storage;

namespace Akka.Reminders.Tests.Storage;

public abstract class DistributedReminderStorageSpecBase : SqlReminderStorageSpecBase
{
    [Theory(DisplayName = "Distributed claims roll back the whole chunk when a local write wins")]
    [InlineData("payload")]
    [InlineData("metadata")]
    [InlineData("cancel")]
    public async Task Should_RejectStaleDelivery_When_DistributedWriteWins(string change)
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Assert.IsAssignableFrom<IDistributedReminderStorage>(Storage);
        store.EnableDistributedWrites();
        var now = WholeSecondNow();
        var original = CreateTestReminder(when: now, message: new string('a', 10000));
        var other = CreateTestReminder(key: CreateTestKey("other"), when: now);
        Assert.True(await store.UpsertReminderOccurrencesAsync([original, other], ct));

        async Task<IReadOnlyList<ScheduledReminder>> ReadAsync() =>
            (await store.GetNextRemindersAsync(now, now, new ReminderBatchSize(10), ct)).Reminders;

        ReminderMutationBatch Claim(IReadOnlyList<ScheduledReminder> rows) => new([], [],
            rows.Select(r => new AwaitingAckReminder(r.Entity, r.Key, r.DueTimeUtc, now, now.AddMinutes(1))
                { ExpectedRevision = r.Revision }).ToArray());

        var observed = await ReadAsync();
        Assert.Equal(2, observed.Count);
        Assert.All(observed, row => Assert.Equal(1L, row.Revision));
        if (change == "cancel")
            Assert.Equal(ReminderCancelResponseCode.Success, (await store.CancelReminderAsync(original.Entity, original.Key, ct)).ResponseCode);
        else
        {
            var replacement = change == "payload"
                ? original with { Message = new string('a', 9999) + "b" }
                : original with { RepeatInterval = TimeSpan.FromMinutes(2) };
            Assert.Equal(ReminderScheduleResponseCode.Success, (await store.ScheduleReminderAsync(replacement, ct)).ResponseCode);
        }

        var successor = CreateTestReminder(key: CreateTestKey("successor"), when: now.AddMinutes(1));
        var stale = Claim(observed) with { PendingUpserts = [successor] };
        Assert.False(await store.CommitReminderMutationsAsync(stale, ct));
        Assert.Null(await store.GetReminderOccurrenceStatusAsync(successor.Entity, successor.Key, successor.When, ct));
        var current = await ReadAsync();
        Assert.Equal(change == "cancel" ? 1 : 2, current.Count);
        Assert.Equal(1L, Assert.Single(current, r => r.Key == other.Key).Revision);
        if (change != "cancel")
            Assert.Equal(2L, Assert.Single(current, r => r.Key == original.Key).Revision);
        Assert.True(await store.CommitReminderMutationsAsync(Claim(current), ct));
        Assert.Empty(await ReadAsync());
    }

    [Fact(DisplayName = "A cancelled recurring reminder cannot create a successor during a distributed retry")]
    public async Task Should_CheckNonDeliveryRows_When_DistributedRetryRacesWithCancellation()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Assert.IsAssignableFrom<IDistributedReminderStorage>(Storage);
        store.EnableDistributedWrites();
        var now = WholeSecondNow();
        var row = CreateTestReminder(when: now) with { RepeatInterval = TimeSpan.FromMinutes(1) };
        Assert.True(await store.UpsertReminderOccurrencesAsync([row], ct));
        var observed = (await store.GetNextRemindersAsync(now, now, new ReminderBatchSize(2), ct)).Reminders;
        var successor = row with { When = now.AddMinutes(1) };
        ReminderMutationBatch Retry(ScheduledReminder pending) => new([successor], [], [])
        {
            ConditionalRetries = [new ConditionalReminderRetry(pending, now.AddSeconds(1), 1, "retry")]
        };
        var mutation = Retry(Assert.Single(observed));
        Assert.Equal(ReminderCancelResponseCode.Success, (await store.CancelReminderAsync(row.Entity, row.Key, ct)).ResponseCode);
        Assert.False(await store.CommitReminderMutationsAsync(mutation, ct));
        Assert.Empty(await store.GetRemindersForEntityAsync(row.Entity, ct: ct));

        Assert.True(await store.UpsertReminderOccurrencesAsync([row], ct));
        var fresh = (await store.GetNextRemindersAsync(now, now, new ReminderBatchSize(2), ct)).Reminders;
        // Re-registering the cancelled occurrence must not reset its revision.
        var replaced = Assert.Single(fresh);
        Assert.Equal(2L, replaced.Revision);
        Assert.False(await store.CommitReminderMutationsAsync(mutation, ct));
        var retryMutation = Retry(replaced);
        Assert.True(await store.CommitReminderMutationsAsync(retryMutation, ct));
        Assert.Equal(2, (await store.GetRemindersForEntityAsync(row.Entity, ct: ct)).Count);
        var retry = await store.GetNextRemindersAsync(now.AddSeconds(1), now.AddSeconds(1), new ReminderBatchSize(2), ct);
        Assert.Equal(3L, Assert.Single(retry.Reminders).Revision);
        Assert.False(await store.CommitReminderMutationsAsync(retryMutation, ct));
    }

    [Fact(DisplayName = "A stale distributed expiry rolls back its recurring successor")]
    public async Task Should_RollBackSuccessor_When_ReplacementWinsBeforeExpiry()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Assert.IsAssignableFrom<IDistributedReminderStorage>(Storage);
        store.EnableDistributedWrites();
        var now = WholeSecondNow();
        var row = CreateTestReminder(when: now) with { RepeatInterval = TimeSpan.FromMinutes(1) };
        Assert.True(await store.UpsertReminderOccurrencesAsync([row], ct));
        var pending = Assert.Single((await store.GetNextRemindersAsync(now, now, new ReminderBatchSize(1), ct)).Reminders);
        var successor = row with { When = now.AddMinutes(1), OccurrenceDueTimeUtc = now.AddMinutes(1) };
        var expired = new CompletedReminder(row.Entity, row.Key, now, now, ReminderCompletionStatus.Expired)
            { ExpectedRevision = pending.Revision };
        Assert.True(await store.UpsertReminderOccurrencesAsync([row with { Message = "replacement" }], ct));

        var stale = new ReminderMutationBatch([successor], [expired], []);
        Assert.False(await store.CommitReminderMutationsAsync(stale, ct));
        Assert.Null(await store.GetReminderOccurrenceStatusAsync(row.Entity, row.Key, successor.When, ct));
        var fresh = Assert.Single((await store.GetNextRemindersAsync(now, now, new ReminderBatchSize(1), ct)).Reminders);
        Assert.Equal("replacement", fresh.Message);
        var updated = stale with { CompletedReminders = [expired with { ExpectedRevision = fresh.Revision }] };
        Assert.True(await store.CommitReminderMutationsAsync(updated, ct));
        Assert.Equal(ReminderCompletionStatus.Expired,
            (await store.GetReminderOccurrenceStatusAsync(row.Entity, row.Key, now, ct))?.CompletionStatus);
    }

    [Fact(DisplayName = "A distributed ack timeout remains a no-op when cancellation wins")]
    public async Task Should_SkipStaleAckRetry_When_DistributedCancellationWins()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Assert.IsAssignableFrom<IDistributedReminderStorage>(Storage);
        store.EnableDistributedWrites();
        var now = WholeSecondNow();
        var row = CreateTestReminder(when: now);
        Assert.True(await store.UpsertReminderOccurrencesAsync([row], ct));
        var claim = new AwaitingAckReminder(row.Entity, row.Key, now, now, now.AddSeconds(1)) { ExpectedRevision = 1 };
        Assert.True(await store.CommitReminderMutationsAsync(new ReminderMutationBatch([], [], [claim]), ct));

        var observed = Assert.Single(await store.GetTimedOutAckRemindersAsync(now.AddSeconds(2), new ReminderBatchSize(1), ct));
        Assert.Equal(ReminderCancelResponseCode.Success, (await store.CancelReminderAsync(row.Entity, row.Key, ct)).ResponseCode);
        var retry = ReminderMutationBatch.Empty with
        {
            ConditionalRetries = [new ConditionalReminderRetry(observed, now.AddMinutes(1), 1, "timeout")]
        };
        Assert.True(await store.CommitReminderMutationsAsync(retry, ct));
        Assert.Equal(ReminderCompletionStatus.Cancelled,
            (await store.GetReminderOccurrenceStatusAsync(row.Entity, row.Key, now, ct))?.CompletionStatus);
    }

    [Fact(DisplayName = "A distributed read can finish an unreadable expired occurrence after replacement")]
    public async Task Should_FailUnreadableRow_When_DistributedOccurrenceHasAdvanced()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Assert.IsAssignableFrom<IDistributedReminderStorage>(Storage);
        store.EnableDistributedWrites();
        var now = WholeSecondNow();
        var row = CreateTestReminder(when: now.AddMinutes(-2)) with
        {
            RepeatInterval = TimeSpan.FromMinutes(1),
            DeliveryDeadlineUtc = now.AddMinutes(-1)
        };
        Assert.True(await store.UpsertReminderOccurrencesAsync([row], ct));
        Assert.True(await store.UpsertReminderOccurrencesAsync([row], ct));
        Assert.True(await CorruptPayloadAsync(row));

        Assert.Empty((await store.GetNextRemindersAsync(now, now, new ReminderBatchSize(1), ct)).Reminders);
        Assert.Equal(ReminderCompletionStatus.Failed,
            (await store.GetReminderOccurrenceStatusAsync(row.Entity, row.Key, row.When, ct))?.CompletionStatus);
    }

    [Fact(DisplayName = "A conflict beyond the first SQL statement rejects the entire distributed commit")]
    public async Task Should_RollBackAllClaims_When_LastStatementConflicts()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Assert.IsAssignableFrom<IDistributedReminderStorage>(Storage);
        store.EnableDistributedWrites();
        var now = WholeSecondNow();
        var rows = Enumerable.Range(0, 301).Select(i => CreateTestReminder(key: CreateTestKey($"row-{i}"), when: now)).ToArray();
        Assert.True(await store.UpsertReminderOccurrencesAsync(rows, ct));
        var observed = (await store.GetNextRemindersAsync(now, now, new ReminderBatchSize(rows.Length), ct)).Reminders;
        Assert.Equal(rows.Length, observed.Count);
        var last = observed[^1];
        Assert.Equal(ReminderCancelResponseCode.Success, (await store.CancelReminderAsync(last.Entity, last.Key, ct)).ResponseCode);
        var claims = observed.Select(r => new AwaitingAckReminder(r.Entity, r.Key, r.DueTimeUtc, now, now.AddMinutes(1))
            { ExpectedRevision = r.Revision }).ToArray();
        var batch = new ReminderMutationBatch([], [], claims);
        Assert.False(await store.CommitReminderMutationsAsync(batch, ct));
        Assert.Equal(rows.Length - 1, (await store.GetRemindersOverviewAsync(now, ct)).TotalPendingReminders);
    }
}
