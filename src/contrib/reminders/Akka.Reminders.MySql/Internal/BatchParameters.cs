#nullable enable

using Akka.Reminders.Sql.Shared;

namespace Akka.Reminders.MySql.Internal;

// Names depend only on the row position, so every table and batch size can share them.
// Keep the @ marker in the SQL only. MySqlConnector otherwise strips it on every bind.
internal static class BatchParameters
{
    internal const int MaxUpsertedRemindersPerStatement = 120;
    internal const int MaxRemindersPerStatusUpdate = 300;

    internal static class Occurrence
    {
        internal static readonly BatchParameter Region = new("sr", MaxRemindersPerStatusUpdate);
        internal static readonly BatchParameter EntityId = new("ei", MaxRemindersPerStatusUpdate);
        internal static readonly BatchParameter Key = new("rk", MaxRemindersPerStatusUpdate);
        internal static readonly BatchParameter Due = new("du", MaxRemindersPerStatusUpdate);
        internal static readonly BatchParameter AckDeadline = new("ad", MaxRemindersPerStatusUpdate, "ack");
        internal static readonly BatchParameter Acked = new("ak", MaxRemindersPerStatusUpdate, "acked");
        internal static readonly BatchParameter Delivered = new("dl", MaxRemindersPerStatusUpdate, "del");
    }

    internal static class Retry
    {
        internal static readonly BatchParameter ExpectedWhen = new("ew", MaxUpsertedRemindersPerStatement, "expectedWhen");
        internal static readonly BatchParameter ExpectedAttempt = new("et", MaxUpsertedRemindersPerStatement, "expectedAttempt");
        internal static readonly BatchParameter ExpectedAck = new("ea", MaxUpsertedRemindersPerStatement, "expectedAck");
        internal static readonly BatchParameter When = new("w", MaxUpsertedRemindersPerStatement, "when");
        internal static readonly BatchParameter Attempt = new("a", MaxUpsertedRemindersPerStatement, "attempt");
        internal static readonly BatchParameter Reason = new("r", MaxUpsertedRemindersPerStatement, "reason");
        internal static readonly BatchParameter Status = new("s", MaxUpsertedRemindersPerStatement, "status");
        internal static readonly BatchParameter Completed = new("c", MaxUpsertedRemindersPerStatement, "completed");
    }

    internal static class Upsert
    {
        internal static readonly BatchParameter WhenUtc = new("wu", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter RepeatIntervalTicks = new("ri", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter SerializerId = new("si", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter Manifest = new("m", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter Payload = new("p", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter AttemptCount = new("ac", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter RetryPolicy = new("rp", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter LastFailureReason = new("lf", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter MaxDeliveryWindowTicks = new("mw", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter DeliveryDeadlineUtc = new("dd", MaxUpsertedRemindersPerStatement);
    }
}
