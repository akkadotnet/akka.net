#nullable enable

using Akka.Reminders.Storage;

namespace Akka.Reminders.Tests.Storage;

public abstract class SqlReminderStorageSpecBase : ReminderStorageSpecBase
{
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
}
