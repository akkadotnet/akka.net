#nullable enable

using Akka.Reminders.Storage;

namespace Akka.Reminders.Tests.Storage;

public abstract partial class ReminderStorageSpecBase
{
    // The storage contract accepts deferred sequences, including forward-only inputs.
    private static IEnumerable<T> SinglePass<T>(IEnumerable<T> items)
    {
        var enumerated = false;
        return Enumerate();

        IEnumerable<T> Enumerate()
        {
            Assert.False(enumerated, "The batch was enumerated twice.");
            enumerated = true;
            foreach (var item in items)
                yield return item;
        }
    }

    [Fact(DisplayName = "Should_PreserveAckOrder_When_SecondBatchContainsStaleOccurrence")]
    public async Task Should_PreserveAckOrder_When_SecondBatchContainsStaleOccurrence()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = WholeSecondNow();
        var reminders = Enumerable.Range(0, 301)
            .Select(i => CreateTestReminder(key: CreateTestKey($"ack-{i}"), when: now))
            .ToArray();
        Assert.True(await Storage!.UpsertReminderOccurrencesAsync(reminders, ct));
        Assert.True(await Storage.MarkRemindersAsAwaitingAckAsync(SinglePass(reminders.Select(r =>
            new AwaitingAckReminder(r.Entity, r.Key, r.DueTimeUtc, now, now.AddMinutes(1)))), ct));

        var acks = reminders.Select(r => new ReminderAcknowledgement(r.Entity, r.Key, r.DueTimeUtc, now)).ToList();
        acks.Insert(300, acks[0]);
        var results = await Storage.AcknowledgeRemindersAsync(SinglePass(acks), ct);

        Assert.Equal(acks.Select(a => a.Key), results.Select(r => r.Key));
        Assert.All(results, (result, i) => Assert.Equal(
            i == 300 ? ReminderAckStorageStatus.NotFound : ReminderAckStorageStatus.Success, result.Status));
    }

    [Fact(DisplayName = "Should_PreserveCompletionGroups_When_OneGroupSpansStatements")]
    public async Task Should_PreserveCompletionGroups_When_OneGroupSpansStatements()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = WholeSecondNow();
        var reminders = Enumerable.Range(0, 303)
            .Select(i => CreateTestReminder(key: CreateTestKey($"complete-{i}"), when: now))
            .ToArray();
        Assert.True(await Storage!.UpsertReminderOccurrencesAsync(reminders, ct));
        var completions = reminders.Select((r, i) => new CompletedReminder(r.Entity, r.Key, r.DueTimeUtc,
            i == 1 ? now.AddMinutes(1) : now,
            i == 0 ? ReminderCompletionStatus.Failed : ReminderCompletionStatus.Delivered)).ToArray();
        Assert.True(await Storage.MarkRemindersAsCompletedAsync(SinglePass(completions), ct));

        foreach (var row in new[] { completions[0], completions[1], completions[2], completions[^1] })
        {
            var status = await Storage.GetReminderOccurrenceStatusAsync(row.Entity, row.Key, row.DueTimeUtc, ct);
            Assert.NotNull(status);
            Assert.Equal(row.Status, status.CompletionStatus);
            Assert.Equal(row.CompletedAt, status.CompletedAtUtc);
        }
    }

    [Fact(DisplayName = "Should_PageOnlyReadableReminders_When_FirstPayloadIsCorrupt")]
    public async Task Should_PageOnlyReadableReminders_When_FirstPayloadIsCorrupt()
    {
        var ct = TestContext.Current.CancellationToken;
        var entity = CreateTestEntity();
        var now = WholeSecondNow();
        var reminders = Enumerable.Range(0, 4)
            .Select(i => CreateTestReminder(entity, CreateTestKey($"page-{i}"), now.AddMinutes(i)))
            .ToArray();
        Assert.True(await Storage!.UpsertReminderOccurrencesAsync(reminders, ct));
        if (!await CorruptPayloadAsync(reminders[0]))
            return;

        var page = await Storage.GetRemindersForEntityAsync(entity, take: 1, skip: 1, ct);
        Assert.Equal(reminders[2].Key, Assert.Single(page).Key);
    }
}
