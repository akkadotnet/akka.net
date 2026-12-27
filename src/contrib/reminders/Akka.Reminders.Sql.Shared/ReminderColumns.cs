#nullable enable

using System.Data;

namespace Akka.Reminders.Sql.Shared;

// Resolve the projection once per result set. Legacy schemas can omit the retry policy,
// and only acknowledgement reads need the acknowledgement deadline.
internal readonly struct ReminderColumns(IDataRecord reader, bool includeRetryPolicy = true,
    bool includeAckDeadline = false, bool pascalCase = false)
{
    internal readonly int Region = reader.GetOrdinal(pascalCase ? "ShardRegionName" : "shard_region_name");
    internal readonly int EntityId = reader.GetOrdinal(pascalCase ? "EntityId" : "entity_id");
    internal readonly int Key = reader.GetOrdinal(pascalCase ? "ReminderKey" : "reminder_key");
    internal readonly int When = reader.GetOrdinal(pascalCase ? "WhenUtc" : "when_utc");
    internal readonly int Due = reader.GetOrdinal(pascalCase ? "DueTimeUtc" : "due_time_utc");
    internal readonly int RepeatInterval = reader.GetOrdinal(pascalCase ? "RepeatIntervalTicks" : "repeat_interval_ticks");
    internal readonly int SerializerId = reader.GetOrdinal(pascalCase ? "SerializerId" : "serializer_id");
    internal readonly int Manifest = reader.GetOrdinal(pascalCase ? "Manifest" : "manifest");
    internal readonly int Payload = reader.GetOrdinal(pascalCase ? "Payload" : "payload");
    internal readonly int AttemptCount = reader.GetOrdinal(pascalCase ? "AttemptCount" : "attempt_count");
    internal readonly int RetryPolicy = includeRetryPolicy
        ? reader.GetOrdinal(pascalCase ? "RetryPolicy" : "retry_policy")
        : -1;
    internal readonly int LastFailureReason = reader.GetOrdinal(pascalCase ? "LastFailureReason" : "last_failure_reason");
    internal readonly int MaxWindow = reader.GetOrdinal(pascalCase ? "MaxDeliveryWindowTicks" : "max_delivery_window_ticks");
    internal readonly int DeliveryDeadline = reader.GetOrdinal(pascalCase ? "DeliveryDeadlineUtc" : "delivery_deadline_utc");
    internal readonly int AckDeadline = includeAckDeadline
        ? reader.GetOrdinal(pascalCase ? "AckDeadlineUtc" : "ack_deadline_utc")
        : -1;
}
