#nullable enable

using Akka.Reminders.Sharding;
using Akka.Reminders.Storage;

namespace Akka.Reminders;

// Both write paths must persist identical deadlines and enforce the same provider capabilities.
internal static class ReminderWrite
{
    internal static ReminderProtocol.ReminderScheduled? Validate(ReminderProtocol.ScheduleReminder command,
        ReminderSettings settings, IReminderStorage storage, ILoggingAdapter log,
        IShardRegionResolver? resolver = null)
    {
        ReminderProtocol.ReminderScheduled Error(string message) =>
            new(command, ReminderScheduleResponseCode.Error, message);

        if (!Enum.IsDefined(command.RetryPolicy)
            || (command.RetryPolicy == ReminderRetryPolicy.UntilAcknowledged && command.RepeatInterval.HasValue))
            return Error("Unsupported retry policy for this reminder.");

        if (command.RetryPolicy == ReminderRetryPolicy.UntilAcknowledged)
        {
            if (settings.RetryBackoffBase <= TimeSpan.Zero || settings.MaxRetryBackoff <= TimeSpan.Zero)
                return Error("UntilAcknowledged requires positive retry backoff settings.");
            if (storage is not IReminderRetryPolicyStorage)
                return Error("Retry policies require storage implementing IReminderRetryPolicyStorage.");
        }

        if (command.RepeatInterval.HasValue && storage is not IConditionalReminderMutationStorage)
            return Error("Recurring reminders require storage implementing IConditionalReminderMutationStorage.");

        if (storage is IReminderKeyLimitStorage limits &&
            limits.ValidateKey(command.Entity, command.Key) is { } validationError)
            return new(command, ReminderScheduleResponseCode.InvalidKey, validationError);

        // Only the delivery host needs access to a region or its proxy.
        if (resolver != null && resolver.TryResolve(command.Entity) == null)
            return new(command, ReminderScheduleResponseCode.ShardRegionNotFound,
                $"ShardRegion [{command.Entity.ShardRegionName}] not found");

        var messageType = command.Message.GetType();
        if (ReminderEnvelopeFactory.CanCreate(messageType))
            return null;

        var error = ReminderEnvelopeFactory.NotRegisteredMessage(messageType);
        log.Error("Rejected reminder {0}: {1}", command, error);
        return Error(error);
    }

    internal static ScheduledReminder Create(ReminderProtocol.ScheduleReminder scheduleReminder, ReminderSettings settings)
    {
        var dueTimeUtc = scheduleReminder.When.ToUniversalTime();
        var maxDeliveryWindow = scheduleReminder.MaxDeliveryWindow ?? settings.DefaultMaxDeliveryWindow;
        return new ScheduledReminder(
            scheduleReminder.Entity,
            scheduleReminder.Key,
            dueTimeUtc,
            scheduleReminder.Message,
            scheduleReminder.RepeatInterval,
            MaxDeliveryWindow: maxDeliveryWindow,
            DeliveryDeadlineUtc: ComputeDeliveryDeadlineUtc(
                dueTimeUtc,
                scheduleReminder.RepeatInterval,
                maxDeliveryWindow),
            OccurrenceDueTimeUtc: dueTimeUtc) { RetryPolicy = scheduleReminder.RetryPolicy };
    }

    /// <summary>
    /// Computes the absolute UTC deadline for a reminder occurrence.
    ///
    /// Rules:
    /// - No window, no repeat: null (infinite — retries until MaxDeliveryAttempts).
    /// - Window set: due + window.
    /// - Recurring: clamped to the next occurrence's due time (latest-only semantics).
    /// - Both: min(due + window, next due).
    /// </summary>
    internal static DateTimeOffset? ComputeDeliveryDeadlineUtc(
        DateTimeOffset dueTimeUtc,
        TimeSpan? repeatInterval,
        TimeSpan? maxDeliveryWindow)
    {
        DateTimeOffset? deadline = null;
        if (maxDeliveryWindow.HasValue)
            deadline = dueTimeUtc.Add(maxDeliveryWindow.Value);

        if (repeatInterval.HasValue)
        {
            var nextDue = dueTimeUtc.Add(repeatInterval.Value);
            deadline = deadline.HasValue && deadline.Value < nextDue ? deadline.Value : nextDue;
        }

        return deadline;
    }
}
