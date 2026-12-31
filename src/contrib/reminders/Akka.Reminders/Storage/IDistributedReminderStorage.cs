#nullable enable

namespace Akka.Reminders.Storage;

/// <summary>
/// Storage that supports independent writers. Populate <see cref="ScheduledReminder.Revision"/>
/// on pending and awaiting-ack reads. A conditional delivery, expiry or retry that no longer matches the pending
/// revision must roll back its batch and return false from <see cref="IReminderStorage.CommitReminderMutationsAsync"/>.
/// Propagate storage errors so the scheduler can distinguish them from a rejected batch.
/// </summary>
public interface IDistributedReminderStorage : IConditionalReminderRetryStorage
{
    /// <summary>Enable distributed writes before first use on scheduler hosts and local writers.</summary>
    void EnableDistributedWrites();
}
