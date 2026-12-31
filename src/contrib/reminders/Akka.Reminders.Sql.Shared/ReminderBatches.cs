#nullable enable

using Akka.Reminders.Storage;

namespace Akka.Reminders.Sql.Shared;

internal enum RetryGuard
{
    Legacy,
    Migrated,
    Pending,
    AwaitingAck
}

internal static class ReminderBatches
{
    // Rollout compatibility shim for migrated rows that older writers can still update at revision zero.
    // Direct storage callers can also omit the observed revision.
    private static RetryGuard GuardFor(ScheduledReminder observed) => observed.Revision switch
    {
        null => RetryGuard.Legacy,
        0 => RetryGuard.Migrated,
        _ => observed.AckDeadlineUtc.HasValue ? RetryGuard.AwaitingAck : RetryGuard.Pending
    };

    // Keep each statement uniform so a skipped ack retry never masks a stale pending row.
    internal static (int Count, RetryGuard Guard, bool RequireMatch) NextRetryBatch(
        IReadOnlyList<ConditionalReminderRetry> retries, int offset, int limit)
    {
        var first = retries[offset].Observed;
        var guard = GuardFor(first);
        var awaitingAck = first.AckDeadlineUtc.HasValue;
        var count = 1;
        while (count < limit && offset + count < retries.Count)
        {
            var next = retries[offset + count].Observed;
            if (GuardFor(next) != guard || next.AckDeadlineUtc.HasValue != awaitingAck)
                break;
            count++;
        }

        return (count, guard, !awaitingAck && first.Revision.HasValue);
    }

    internal static int DeliveryBatchSize(IReadOnlyList<AwaitingAckReminder> rows, int offset, int limit)
    {
        var versioned = rows[offset].ExpectedRevision.HasValue;
        var count = 1;
        while (count < limit && offset + count < rows.Count && rows[offset + count].ExpectedRevision.HasValue == versioned)
            count++;
        return count;
    }

    // Materialize deferred inputs once before writing. Scheduler batches are already indexed.
    internal static IReadOnlyList<T> AsReadOnlyList<T>(IEnumerable<T> items)
        => items as IReadOnlyList<T> ?? items.ToArray();

    internal static ILookup<(ReminderCompletionStatus Status, DateTimeOffset CompletedAt, bool Versioned), CompletedReminder>
        GroupCompletions(IEnumerable<CompletedReminder> reminders)
        => reminders.ToLookup(r => (r.Status, r.CompletedAt, r.ExpectedRevision.HasValue));
}
