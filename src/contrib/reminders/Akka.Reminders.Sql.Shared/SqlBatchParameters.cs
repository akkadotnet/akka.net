#nullable enable

namespace Akka.Reminders.Sql.Shared;

// SQL always uses @. MySqlConnector and Npgsql strip it from bound names, so they
// share bare names. SqlClient and SQLite can use the prefixed names directly.
internal static class SqlBatchParameters
{
    internal const int MaxUpsertedRemindersPerStatement = 120;
    internal const int MaxRemindersPerStatusUpdate = 300;
    internal const int MaxVersionedDeliveriesPerStatement = 256;

    internal static class Prefixed
    {
        private static readonly ParamHolder Slots = new("@");
        internal static readonly OccurrenceParameters Occurrence = new(Slots);
        internal static readonly RetryParameters Retry = new(Slots);
        internal static readonly UpsertParameters Upsert = new(Slots);
    }

    internal static class Unprefixed
    {
        private static readonly ParamHolder Slots = new("");
        internal static readonly OccurrenceParameters Occurrence = new(Slots);
        internal static readonly RetryParameters Retry = new(Slots);
        internal static readonly UpsertParameters Upsert = new(Slots);
    }

    // Every statement uses P_300_0 through P_300_3 for the occurrence identity. Retries and upserts
    // reuse the two remaining 300-row slots for their first two extra fields, then use
    // the P_120_* slots. A slot can only represent one field within a statement.
    internal sealed class ParamHolder(string prefix)
    {
        internal readonly BatchParameter Revision = new(prefix + "v", MaxRemindersPerStatusUpdate);
        internal readonly BatchParameter P_300_0 = new(prefix + "a", MaxRemindersPerStatusUpdate);
        internal readonly BatchParameter P_300_1 = new(prefix + "b", MaxRemindersPerStatusUpdate);
        internal readonly BatchParameter P_300_2 = new(prefix + "c", MaxRemindersPerStatusUpdate);
        internal readonly BatchParameter P_300_3 = new(prefix + "d", MaxRemindersPerStatusUpdate);
        internal readonly BatchParameter P_300_4 = new(prefix + "e", MaxRemindersPerStatusUpdate);
        internal readonly BatchParameter P_300_5 = new(prefix + "f", MaxRemindersPerStatusUpdate);

        internal readonly BatchParameter P_120_0 = new(prefix + "g", MaxUpsertedRemindersPerStatement);
        internal readonly BatchParameter P_120_1 = new(prefix + "h", MaxUpsertedRemindersPerStatement);
        internal readonly BatchParameter P_120_2 = new(prefix + "i", MaxUpsertedRemindersPerStatement);
        internal readonly BatchParameter P_120_3 = new(prefix + "j", MaxUpsertedRemindersPerStatement);
        internal readonly BatchParameter P_120_4 = new(prefix + "k", MaxUpsertedRemindersPerStatement);
        internal readonly BatchParameter P_120_5 = new(prefix + "l", MaxUpsertedRemindersPerStatement);
        internal readonly BatchParameter P_120_6 = new(prefix + "m", MaxUpsertedRemindersPerStatement);
        internal readonly BatchParameter P_120_7 = new(prefix + "n", MaxUpsertedRemindersPerStatement);
    }

    internal sealed class OccurrenceParameters(ParamHolder slots)
    {
        internal readonly BatchParameter Revision = slots.Revision;
        internal readonly BatchParameter Region = slots.P_300_0;
        internal readonly BatchParameter EntityId = slots.P_300_1;
        internal readonly BatchParameter Key = slots.P_300_2;
        internal readonly BatchParameter Due = slots.P_300_3;
        internal readonly BatchParameter AckDeadline = slots.P_300_5;
        internal readonly BatchParameter Acked = slots.P_300_4;
        internal readonly BatchParameter Delivered = slots.P_300_4;
    }

    internal sealed class RetryParameters(ParamHolder slots)
    {
        internal readonly BatchParameter ExpectedWhen = slots.P_300_4;
        internal readonly BatchParameter ExpectedAttempt = slots.P_300_5;
        internal readonly BatchParameter ExpectedAck = slots.P_120_0;
        internal readonly BatchParameter When = slots.P_120_1;
        internal readonly BatchParameter Attempt = slots.P_120_2;
        internal readonly BatchParameter Reason = slots.P_120_3;
        internal readonly BatchParameter Status = slots.P_120_4;
        internal readonly BatchParameter Completed = slots.P_120_5;
    }

    internal sealed class UpsertParameters(ParamHolder slots)
    {
        internal readonly BatchParameter WhenUtc = slots.P_300_4;
        internal readonly BatchParameter RepeatIntervalTicks = slots.P_300_5;
        internal readonly BatchParameter SerializerId = slots.P_120_0;
        internal readonly BatchParameter Manifest = slots.P_120_1;
        internal readonly BatchParameter Payload = slots.P_120_2;
        internal readonly BatchParameter AttemptCount = slots.P_120_3;
        internal readonly BatchParameter RetryPolicy = slots.P_120_4;
        internal readonly BatchParameter LastFailureReason = slots.P_120_5;
        internal readonly BatchParameter MaxDeliveryWindowTicks = slots.P_120_6;
        internal readonly BatchParameter DeliveryDeadlineUtc = slots.P_120_7;
    }
}
