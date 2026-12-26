#nullable enable

namespace Akka.Reminders.Sql.Shared;

internal readonly record struct ReminderIdentity(
    ReminderEntity Entity,
    ReminderKey Key,
    DateTimeOffset DueTimeUtc);
