#nullable enable

using System.Data.Common;
using Akka.Reminders.Storage;

namespace Akka.Reminders.Tests.Storage;

public abstract class SqlReminderStorageSpecBase : ReminderStorageSpecBase
{
    [Fact(DisplayName = "Singleton delivery, expiry and retries reject a payload-only replacement")]
    public async Task Should_ProtectNewPayload_When_SingletonReadIsStale()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = WholeSecondNow();
        var original = CreateTestReminder(when: now, message: "one");
        var store = Storage!;
        async Task<ScheduledReminder> ReadAsync() =>
            Assert.Single((await store.GetNextRemindersAsync(now, now, new ReminderBatchSize(1), ct)).Reminders);

        Assert.True(await store.UpsertReminderOccurrencesAsync([original], ct));
        var first = await ReadAsync();
        Assert.Equal(1L, first.Revision);
        var claim = new AwaitingAckReminder(first.Entity, first.Key, now, now, now.AddMinutes(1))
            { ExpectedRevision = first.Revision };
        var expiry = new CompletedReminder(first.Entity, first.Key, now, now, ReminderCompletionStatus.Expired)
            { ExpectedRevision = first.Revision };
        var retry = new ConditionalReminderRetry(first, now.AddMinutes(1), 1, "stale");
        Assert.True(await store.UpsertReminderOccurrencesAsync([original with { Message = "two" }], ct));

        Assert.False(await store.CommitReminderMutationsAsync(new ReminderMutationBatch([], [], [claim]), ct));
        Assert.False(await store.CommitReminderMutationsAsync(new ReminderMutationBatch([], [expiry], []), ct));
        Assert.False(await store.CommitReminderMutationsAsync(ReminderMutationBatch.Empty with { ConditionalRetries = [retry] }, ct));
        var current = await ReadAsync();
        Assert.Equal("two", current.Message);
        Assert.Equal(2L, current.Revision);
        Assert.True(await store.CommitReminderMutationsAsync(ReminderMutationBatch.Empty with
        {
            ConditionalRetries = [retry with { Observed = current, When = now }]
        }, ct));
        Assert.Equal(3L, (await ReadAsync()).Revision);
    }

    [Fact(DisplayName = "Ack retries skip a replacement even when it has the same ack deadline")]
    public async Task Should_SkipStaleRetry_When_AckDeadlineIsReused()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = WholeSecondNow();
        var row = CreateTestReminder(when: now);
        var store = Storage!;
        var claim = new AwaitingAckReminder(row.Entity, row.Key, now, now, now.AddSeconds(1));
        Assert.True(await store.CommitReminderMutationsAsync(new ReminderMutationBatch([row], [], [claim]), ct));
        var first = Assert.Single(await store.GetTimedOutAckRemindersAsync(now.AddSeconds(2), new ReminderBatchSize(1), ct));
        Assert.Equal(1L, first.Revision);
        Assert.True(await store.CommitReminderMutationsAsync(
            new ReminderMutationBatch([row with { Message = "replacement" }], [], [claim]), ct));
        var retry = new ConditionalReminderRetry(first, now.AddMinutes(1), 1, "timeout");
        Assert.True(await store.CommitReminderMutationsAsync(ReminderMutationBatch.Empty with { ConditionalRetries = [retry] }, ct));
        var current = await store.GetAwaitingAckReminderAsync(row.Entity, row.Key, now, ct);
        Assert.NotNull(current);
        Assert.Equal("replacement", current.Message);
        Assert.Equal(2L, current.Revision);
        Assert.True(await store.CommitReminderMutationsAsync(ReminderMutationBatch.Empty with
        {
            ConditionalRetries = [retry with { Observed = current }]
        }, ct));
        var pending = await store.GetNextRemindersAsync(retry.When, retry.When, new ReminderBatchSize(1), ct);
        Assert.Equal(3L, Assert.Single(pending.Reminders).Revision);
    }

    [Fact(DisplayName = "Should_CancelBeforeWriting_When_StorageAlreadyInitialized")]
    public async Task Should_CancelBeforeWriting_When_StorageAlreadyInitialized()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = WholeSecondNow();
        var row = CreateTestReminder(when: now);
        Assert.True(await Storage!.UpsertReminderOccurrencesAsync([row], ct));
        var cancelled = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Storage.ScheduleReminderAsync(row, cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Storage.CancelReminderAsync(row.Entity, row.Key, cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Storage.CancelAllRemindersForEntityAsync(row.Entity, cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Storage.MarkRemindersAsCompletedAsync(
            [new CompletedReminder(row.Entity, row.Key, now, now)], cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Storage.MarkRemindersAsAwaitingAckAsync(
            [new AwaitingAckReminder(row.Entity, row.Key, now, now, now.AddMinutes(1))], cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Storage.CleanUpCompletedRemindersAsync(now, cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Storage.ExpireRemindersAsync(now, cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Storage.AcknowledgeReminderAsync(
            row.Entity, row.Key, now, now, cancelled));
        Assert.Equal(ReminderCompletionStatus.Pending,
            (await Storage.GetReminderOccurrenceStatusAsync(row.Entity, row.Key, now, ct))?.CompletionStatus);
    }

    // The lock owner observes the blocked command before cancelling it. A timer alone could
    // cancel before the driver has even started the UPDATE.
    protected async Task CheckBlockedWriteAsync(DbConnection blocker, string lockRow, string waiting, bool acknowledge)
    {
        var ct = TestContext.Current.CancellationToken;
        var now = WholeSecondNow();
        var row = CreateTestReminder(when: now);
        var other = CreateTestReminder(key: CreateTestKey("other"), when: now);
        var awaiting = new AwaitingAckReminder(row.Entity, row.Key, now, now, now.AddMinutes(1));
        Assert.True(await Storage!.CommitReminderMutationsAsync(new ReminderMutationBatch([row], [], [awaiting]), ct));

        await blocker.OpenAsync(ct);
        await using var transaction = await blocker.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        await using var command = blocker.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = lockRow;
        await command.ExecuteNonQueryAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task write = acknowledge
            ? Storage.AcknowledgeReminderAsync(row.Entity, row.Key, now, now, source.Token)
            : Storage.CommitReminderMutationsAsync(new ReminderMutationBatch([other],
                [new CompletedReminder(row.Entity, row.Key, now, now)], []), source.Token);
        try
        {
            command.CommandText = waiting;
            while (Convert.ToInt32(await command.ExecuteScalarAsync(timeout.Token)) == 0)
            {
                Assert.False(write.IsCompleted, "Write finished before the blocking lock was observed");
                await Task.Delay(20, timeout.Token);
            }

            source.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write.WaitAsync(TimeSpan.FromSeconds(10), ct));
        }
        finally
        {
            source.Cancel();
            await transaction.RollbackAsync(CancellationToken.None);
        }

        Assert.Null(await Storage.GetReminderOccurrenceStatusAsync(other.Entity, other.Key, now, ct));
        Assert.Equal(ReminderCompletionStatus.AwaitingAck,
            (await Storage.GetReminderOccurrenceStatusAsync(row.Entity, row.Key, now, ct))?.CompletionStatus);
        Assert.True((await Storage.AcknowledgeReminderAsync(row.Entity, row.Key, now, now, ct)).Success);
    }

    [Fact(DisplayName = "Should_RollBackOtherWrites_When_CompletedOccurrenceIsMissing")]
    public async Task Should_RollBackOtherWrites_When_CompletedOccurrenceIsMissing()
    {
        var ct = TestContext.Current.CancellationToken;
        var entity = CreateTestEntity();
        var now = WholeSecondNow();
        // All providers split this group before the missing occurrence (200 or 300 per statement).
        var rows = Enumerable.Range(0, 301)
            .Select(i => CreateTestReminder(entity, CreateTestKey($"row-{i}"), now))
            .ToArray();
        Assert.True(await Storage!.UpsertReminderOccurrencesAsync(rows, ct));

        var next = CreateTestReminder(entity, CreateTestKey("next"), now.AddMinutes(1));
        var completions = rows.Select(r => new CompletedReminder(entity, r.Key, r.DueTimeUtc, now))
            .Append(new CompletedReminder(entity, CreateTestKey("missing"), now, now))
            .ToArray();
        var batch = new ReminderMutationBatch([next], completions, []);
        Assert.False(await Storage.CommitReminderMutationsAsync(batch, ct));
        Assert.Null(await Storage.GetReminderOccurrenceStatusAsync(entity, next.Key, next.DueTimeUtc, ct));
        foreach (var row in new[] { rows[0], rows[^1] })
        {
            var status = await Storage.GetReminderOccurrenceStatusAsync(entity, row.Key, row.DueTimeUtc, ct);
            Assert.Equal(ReminderCompletionStatus.Pending, status?.CompletionStatus);
        }
    }

    [Fact(DisplayName = "Should_CommitSuccessor_When_RequiredCompletionIsReplayed")]
    public async Task Should_CommitSuccessor_When_RequiredCompletionIsReplayed()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = WholeSecondNow();
        var first = CreateTestReminder(when: now);
        var completed = new CompletedReminder(first.Entity, first.Key, first.DueTimeUtc, now);
        Assert.True(await Storage!.UpsertReminderOccurrencesAsync([first], ct));
        Assert.True(await Storage.MarkRemindersAsCompletedAsync([completed], ct));

        var next = CreateTestReminder(first.Entity, CreateTestKey("next"), now.AddMinutes(1));
        Assert.True(await Storage.CommitReminderMutationsAsync(new ReminderMutationBatch([next], [completed], []), ct));
        Assert.Equal(next.Key, Assert.Single(await Storage.GetRemindersForEntityAsync(first.Entity, ct: ct)).Key);
    }

    [Fact(DisplayName = "Should_RespectStatementLimits_When_BatchSizeCrossesBoundary")]
    public async Task Should_RespectStatementLimits_When_BatchSizeCrossesBoundary()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = WholeSecondNow();
        int[] limits = Storage is Sqlite.SqliteReminderStorage ? [60, 200] : [120, 300];
        foreach (var count in limits.SelectMany(limit => new[] { limit - 1, limit, limit + 1 }))
        {
            var entity = CreateTestEntity(entityId: $"boundary-{count}");
            var rows = Enumerable.Range(0, count)
                .Select(i => CreateTestReminder(entity, CreateTestKey($"key-{i}"), now)).ToArray();
            var deliveries = rows.Select(r => new AwaitingAckReminder(entity, r.Key, now, now, now.AddMinutes(1))).ToArray();
            Assert.True(await Storage!.CommitReminderMutationsAsync(new ReminderMutationBatch(rows, [], deliveries), ct));
            var results = await Storage.AcknowledgeRemindersAsync(rows.Select(r =>
                new ReminderAcknowledgement(entity, r.Key, now, now)), ct);
            Assert.Equal(count, results.Count);
            Assert.All(results, result => Assert.True(result.Success, result.ErrorMessage));
        }
    }

    [Theory(DisplayName = "Should_KeepWinningState_When_RetryRacesWithAckOrCancellation")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Should_KeepWinningState_When_RetryRacesWithAckOrCancellation(bool cancel)
    {
        var ct = TestContext.Current.CancellationToken;
        var now = WholeSecondNow();
        var row = CreateTestReminder(when: now);
        var deadline = now.AddSeconds(1);
        var delivery = new AwaitingAckReminder(row.Entity, row.Key, now, now, deadline);
        Assert.True(await Storage!.CommitReminderMutationsAsync(new ReminderMutationBatch([row], [], [delivery]), ct));
        var observed = Assert.Single(await Storage.GetTimedOutAckRemindersAsync(deadline.AddSeconds(1), new ReminderBatchSize(1), ct));
        var batch = ReminderMutationBatch.Empty with
        {
            ConditionalRetries = [new ConditionalReminderRetry(observed, now.AddMinutes(1), 1, "timeout")]
        };
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Retry()
        {
            await start.Task;
            return await Storage.CommitReminderMutationsAsync(batch, ct);
        }

        async Task<bool> Finish()
        {
            await start.Task;
            if (cancel)
                return (await Storage.CancelReminderAsync(row.Entity, row.Key, ct)).ResponseCode == ReminderCancelResponseCode.Success;

            var ack = await Storage.AcknowledgeReminderAsync(row.Entity, row.Key, now, deadline, ct);
            Assert.NotEqual(ReminderAckStorageStatus.Error, ack.Status);
            return ack.Success;
        }

        var retry = Retry();
        var finish = Finish();
        start.SetResult();
        await Task.WhenAll(retry, finish);
        Assert.True(await retry);
        var status = await Storage.GetReminderOccurrenceStatusAsync(row.Entity, row.Key, now, ct);
        Assert.NotNull(status);
        if (cancel)
        {
            Assert.True(await finish);
            Assert.Equal(ReminderCompletionStatus.Cancelled, status.CompletionStatus);
        }
        else if (await finish)
        {
            Assert.Equal(ReminderCompletionStatus.Delivered, status.CompletionStatus);
            Assert.Equal(0, status.AttemptCount);
        }
        else
        {
            Assert.Equal(ReminderCompletionStatus.Pending, status.CompletionStatus);
            Assert.Equal(1, status.AttemptCount);
        }
    }

    [Fact(DisplayName = "Should_PageInOccurrenceOrder_When_TimesTieAndRowsAreUnreadable")]
    public async Task Should_PageInOccurrenceOrder_When_TimesTieAndRowsAreUnreadable()
    {
        var ct = TestContext.Current.CancellationToken;
        var entity = CreateTestEntity();
        var now = WholeSecondNow();
        var rows = Enumerable.Range(0, 12)
            .Select(i => CreateTestReminder(entity, CreateTestKey($"k{i:D2}"), now))
            .ToList();
        rows.Add(rows[^1] with { OccurrenceDueTimeUtc = now.AddSeconds(1) });
        Assert.True(await Storage!.UpsertReminderOccurrencesAsync(rows.AsEnumerable().Reverse(), ct));

        // The first two-row page needs multiple wider reads. Later pages must skip
        // readable occurrences only, including two of the same key with different due times.
        int[] bad = [0, 1, 2, 3, 4, 6, 9];
        foreach (var i in bad)
            Assert.True(await CorruptPayloadAsync(rows[i]));
        var expected = rows.Where((_, i) => !bad.Contains(i)).ToArray();
        for (var skip = 0; skip <= expected.Length; skip += 2)
        {
            var page = await Storage.GetRemindersForEntityAsync(entity, take: 2, skip: skip, ct: ct);
            Assert.Equal(expected.Skip(skip).Take(2).Select(r => (r.Key, r.DueTimeUtc)),
                page.Select(r => (r.Key, r.DueTimeUtc)));
        }

        Assert.Empty(await Storage.GetRemindersForEntityAsync(entity, take: 0, ct: ct));
        Assert.Empty(await Storage.GetRemindersForEntityAsync(entity, take: 2, skip: int.MaxValue, ct: ct));
        Assert.Equal(expected.Length, (await Storage.GetRemindersForEntityAsync(entity, int.MaxValue, -1, ct)).Count);
    }

    [Fact(DisplayName = "Should_CancelEveryKey_When_EntityExceedsOnePage")]
    public async Task Should_CancelEveryKey_When_EntityExceedsOnePage()
    {
        var ct = TestContext.Current.CancellationToken;
        var entity = CreateTestEntity();
        var rows = Enumerable.Range(0, 11).Select(i => CreateTestReminder(entity, CreateTestKey($"k{i}"))).ToArray();
        Assert.True(await Storage!.UpsertReminderOccurrencesAsync(rows, ct));
        Assert.Equal(10, (await Storage.GetRemindersForEntityAsync(entity, ct: ct)).Count);

        var cancelled = await Storage.CancelAllRemindersForEntityAsync(entity, ct);
        Assert.True(rows.Select(r => r.Key).ToHashSet().SetEquals(cancelled.Keys));
        Assert.Empty(await Storage.GetRemindersForEntityAsync(entity, ct: ct));
    }
}
