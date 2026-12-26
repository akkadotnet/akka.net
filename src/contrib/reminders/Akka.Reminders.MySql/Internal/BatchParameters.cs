#nullable enable

namespace Akka.Reminders.MySql.Internal;

// Names depend only on the row position, so every table and batch size can share them.
// Keep the @ marker in the SQL only. MySqlConnector otherwise strips it on every bind.
internal static class BatchParameters
{
    internal const int MaxUpsertedRemindersPerStatement = 120;
    internal const int MaxRemindersPerStatusUpdate = 300;

    internal sealed class Column
    {
        private readonly string[] _names;

        internal Column(string prefix, int count, string? alias = null)
        {
            Alias = alias ?? prefix;
            _names = new string[count];
            for (var i = 0; i < count; i++)
                _names[i] = $"{prefix}{i}";
        }

        internal string Alias { get; }
        internal string this[int index] => _names[index];
    }

    internal static class Occurrence
    {
        internal static readonly Column Region = new("sr", MaxRemindersPerStatusUpdate);
        internal static readonly Column EntityId = new("ei", MaxRemindersPerStatusUpdate);
        internal static readonly Column Key = new("rk", MaxRemindersPerStatusUpdate);
        internal static readonly Column Due = new("du", MaxRemindersPerStatusUpdate);
        internal static readonly Column AckDeadline = new("ad", MaxRemindersPerStatusUpdate, "ack");
        internal static readonly Column Acked = new("ak", MaxRemindersPerStatusUpdate, "acked");
        internal static readonly Column Delivered = new("dl", MaxRemindersPerStatusUpdate, "del");
    }

    internal static class Retry
    {
        internal static readonly Column ExpectedWhen = new("ew", MaxUpsertedRemindersPerStatement, "expectedWhen");
        internal static readonly Column ExpectedAttempt = new("et", MaxUpsertedRemindersPerStatement, "expectedAttempt");
        internal static readonly Column ExpectedAck = new("ea", MaxUpsertedRemindersPerStatement, "expectedAck");
        internal static readonly Column When = new("w", MaxUpsertedRemindersPerStatement, "when");
        internal static readonly Column Attempt = new("a", MaxUpsertedRemindersPerStatement, "attempt");
        internal static readonly Column Reason = new("r", MaxUpsertedRemindersPerStatement, "reason");
        internal static readonly Column Status = new("s", MaxUpsertedRemindersPerStatement, "status");
        internal static readonly Column Completed = new("c", MaxUpsertedRemindersPerStatement, "completed");
    }

    internal static class Upsert
    {
        internal static readonly Column WhenUtc = new("wu", MaxUpsertedRemindersPerStatement);
        internal static readonly Column RepeatIntervalTicks = new("ri", MaxUpsertedRemindersPerStatement);
        internal static readonly Column SerializerId = new("si", MaxUpsertedRemindersPerStatement);
        internal static readonly Column Manifest = new("m", MaxUpsertedRemindersPerStatement);
        internal static readonly Column Payload = new("p", MaxUpsertedRemindersPerStatement);
        internal static readonly Column AttemptCount = new("ac", MaxUpsertedRemindersPerStatement);
        internal static readonly Column RetryPolicy = new("rp", MaxUpsertedRemindersPerStatement);
        internal static readonly Column LastFailureReason = new("lf", MaxUpsertedRemindersPerStatement);
        internal static readonly Column MaxDeliveryWindowTicks = new("mw", MaxUpsertedRemindersPerStatement);
        internal static readonly Column DeliveryDeadlineUtc = new("dd", MaxUpsertedRemindersPerStatement);
    }
}
