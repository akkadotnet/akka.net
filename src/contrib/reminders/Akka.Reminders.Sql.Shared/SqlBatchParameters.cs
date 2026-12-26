#nullable enable

namespace Akka.Reminders.Sql.Shared;

// PostgreSQL, SQL Server and SQLite use the same parameter spelling. The arrays
// cover the largest statement supported by these providers. SQLite uses a subset.
internal static class SqlBatchParameters
{
    internal const int MaxUpsertedRemindersPerStatement = 120;
    internal const int MaxRemindersPerStatusUpdate = 300;

    // Slots are local to a statement. The first four identify the occurrence in every shape.
    // Status updates need at most six slots per row. Only smaller batches use the rest.
    private static class ParamHolder
    {
        internal static readonly BatchParameter PReminders0 = new("@a", MaxRemindersPerStatusUpdate);
        internal static readonly BatchParameter PReminders1 = new("@b", MaxRemindersPerStatusUpdate);
        internal static readonly BatchParameter PReminders2 = new("@c", MaxRemindersPerStatusUpdate);
        internal static readonly BatchParameter PReminders3 = new("@d", MaxRemindersPerStatusUpdate);
        internal static readonly BatchParameter PReminders4 = new("@e", MaxRemindersPerStatusUpdate);
        internal static readonly BatchParameter PReminders5 = new("@f", MaxRemindersPerStatusUpdate);

        internal static readonly BatchParameter PUpsert0 = new("@g", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter PUpsert1 = new("@h", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter PUpsert2 = new("@i", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter PUpsert3 = new("@j", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter PUpsert4 = new("@k", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter PUpsert5 = new("@l", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter PUpsert6 = new("@m", MaxUpsertedRemindersPerStatement);
        internal static readonly BatchParameter PUpsert7 = new("@n", MaxUpsertedRemindersPerStatement);
    }

    internal static class Occurrence
    {
        internal static readonly BatchParameter Region = ParamHolder.PReminders0;
        internal static readonly BatchParameter EntityId = ParamHolder.PReminders1;
        internal static readonly BatchParameter Key = ParamHolder.PReminders2;
        internal static readonly BatchParameter Due = ParamHolder.PReminders3;
        internal static readonly BatchParameter AckDeadline = ParamHolder.PReminders5;
        internal static readonly BatchParameter Acked = ParamHolder.PReminders4;
        internal static readonly BatchParameter Delivered = ParamHolder.PReminders4;
    }

    internal static class Retry
    {
        internal static readonly BatchParameter ExpectedWhen = ParamHolder.PReminders4;
        internal static readonly BatchParameter ExpectedAttempt = ParamHolder.PReminders5;
        internal static readonly BatchParameter ExpectedAck = ParamHolder.PUpsert0;
        internal static readonly BatchParameter When = ParamHolder.PUpsert1;
        internal static readonly BatchParameter Attempt = ParamHolder.PUpsert2;
        internal static readonly BatchParameter Reason = ParamHolder.PUpsert3;
        internal static readonly BatchParameter Status = ParamHolder.PUpsert4;
        internal static readonly BatchParameter Completed = ParamHolder.PUpsert5;
    }

    internal static class Upsert
    {
        internal static readonly BatchParameter WhenUtc = ParamHolder.PReminders4;
        internal static readonly BatchParameter RepeatIntervalTicks = ParamHolder.PReminders5;
        internal static readonly BatchParameter SerializerId = ParamHolder.PUpsert0;
        internal static readonly BatchParameter Manifest = ParamHolder.PUpsert1;
        internal static readonly BatchParameter Payload = ParamHolder.PUpsert2;
        internal static readonly BatchParameter AttemptCount = ParamHolder.PUpsert3;
        internal static readonly BatchParameter RetryPolicy = ParamHolder.PUpsert4;
        internal static readonly BatchParameter LastFailureReason = ParamHolder.PUpsert5;
        internal static readonly BatchParameter MaxDeliveryWindowTicks = ParamHolder.PUpsert6;
        internal static readonly BatchParameter DeliveryDeadlineUtc = ParamHolder.PUpsert7;
    }
}
