#nullable enable

using Akka.Reminders.Storage;

namespace Akka.Reminders.Sql.Shared;

internal static class ReminderBatches
{
    // Materialize deferred inputs once before writing. Scheduler batches are already indexed.
    internal static IReadOnlyList<T> AsReadOnlyList<T>(IEnumerable<T> items)
        => items as IReadOnlyList<T> ?? items.ToArray();

    internal static ILookup<(ReminderCompletionStatus Status, DateTimeOffset CompletedAt), CompletedReminder>
        GroupCompletions(IEnumerable<CompletedReminder> reminders)
        => reminders.ToLookup(r => (r.Status, r.CompletedAt));
}
