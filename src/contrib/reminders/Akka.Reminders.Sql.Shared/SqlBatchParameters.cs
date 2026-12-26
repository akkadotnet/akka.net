#nullable enable

namespace Akka.Reminders.Sql.Shared;

// PostgreSQL, SQL Server and SQLite use the same parameter spelling. The arrays
// cover the largest statement supported by these providers. SQLite uses a subset.
internal static class SqlBatchParameters
{
    internal const int MaxUpsertedRemindersPerStatement = 120;
    internal const int MaxRemindersPerStatusUpdate = 300;

    internal static class Occurrence
    {
        internal static readonly BatchParameter Region = new("@sr", MaxRemindersPerStatusUpdate);
        internal static readonly BatchParameter EntityId = new("@eid", MaxRemindersPerStatusUpdate);
        internal static readonly BatchParameter Key = new("@rk", MaxRemindersPerStatusUpdate);
        internal static readonly BatchParameter Due = new("@due", MaxRemindersPerStatusUpdate);
        internal static readonly BatchParameter AckDeadline = new("@ack", MaxRemindersPerStatusUpdate);
        internal static readonly BatchParameter Acked = new("@acked", MaxRemindersPerStatusUpdate);
        internal static readonly BatchParameter Delivered = new("@del", MaxRemindersPerStatusUpdate);
    }

    internal static class Retry
    {
        internal static readonly BatchParameter ExpectedWhen = new("@expectedWhen", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter ExpectedAttempt = new("@expectedAttempt", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter ExpectedAck = new("@expectedAck", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter When = new("@when", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter Attempt = new("@attempt", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter Reason = new("@reason", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter Status = new("@status", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter Completed = new("@completed", MaxUpsertedRemindersPerStatement);
    }

    internal static class Upsert
    {
        internal static readonly BatchParameter ShardRegionName = new("@ShardRegionName", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter EntityId = new("@EntityId", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter ReminderKey = new("@ReminderKey", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter WhenUtc = new("@WhenUtc", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter DueTimeUtc = new("@DueTimeUtc", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter RepeatIntervalTicks = new("@RepeatIntervalTicks", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter SerializerId = new("@SerializerId", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter Manifest = new("@Manifest", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter Payload = new("@Payload", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter AttemptCount = new("@AttemptCount", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter RetryPolicy = new("@RetryPolicy", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter LastFailureReason = new("@LastFailureReason", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter MaxDeliveryWindowTicks = new("@MaxDeliveryWindowTicks", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter DeliveryDeadlineUtc = new("@DeliveryDeadlineUtc", MaxUpsertedRemindersPerStatement);
    }
}
