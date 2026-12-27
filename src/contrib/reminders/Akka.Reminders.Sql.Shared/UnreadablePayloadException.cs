#nullable enable

namespace Akka.Reminders.Sql.Shared;

internal sealed class UnreadablePayloadException(ReminderIdentity identity, DateTimeOffset? deliveryDeadlineUtc,
    int serializerId, string? manifest, Exception inner)
    : Exception($"Reminder payload could not be deserialized (serializer [{serializerId}], manifest [{manifest}]): {inner.Message}", inner)
{
    public ReminderEntity Entity => identity.Entity;
    public ReminderKey Key => identity.Key;
    public DateTimeOffset DueTimeUtc => identity.DueTimeUtc;
    public DateTimeOffset? DeliveryDeadlineUtc { get; } = deliveryDeadlineUtc;
}
