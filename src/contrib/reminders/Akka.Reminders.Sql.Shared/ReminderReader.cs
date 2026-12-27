#nullable enable

using System.Data;
using System.Data.Common;
using Akka.Event;
using Akka.Reminders.Storage;

namespace Akka.Reminders.Sql.Shared;

internal interface IReminderValues
{
    DateTimeOffset ReadTimestamp(IDataRecord reader, int ordinal);
    int ReadInt32(IDataRecord reader, int ordinal);
    long ReadInt64(IDataRecord reader, int ordinal);
}

internal readonly struct UtcDateTimeValues : IReminderValues
{
    public int ReadInt32(IDataRecord reader, int ordinal) => reader.GetInt32(ordinal);
    public long ReadInt64(IDataRecord reader, int ordinal) => reader.GetInt64(ordinal);
    public DateTimeOffset ReadTimestamp(IDataRecord reader, int ordinal)
        => new(DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc));
}

internal enum ReminderScan
{
    Due,
    TimedOut
}

internal readonly record struct ReminderPage(List<ScheduledReminder> Reminders, int Skipped,
    List<CompletedReminder>? Failed)
{
    // Live unreadable rows still occupy positions in the pending overview. Failed rows are
    // removed by the provider before it queries the overview.
    internal int Consumed => Reminders.Count + Skipped;
}

internal sealed class ReminderReader<TValues>(Akka.Serialization.Serialization serialization, ILoggingAdapter log,
    Func<int, string> dueSql, Func<int, string> timedOutSql,
    string aggregateSql, string nextTimeSql, Action<DbCommand, int> bindSkip, bool pascalCase = false)
    where TValues : struct, IReminderValues
{
    internal async Task<ReminderPage> ReadBatchAsync(DbCommand command, ReminderScan scan, int maxCount,
        DateTimeOffset now, bool includeRetryPolicy, CancellationToken cancellationToken)
    {
        var timedOut = scan == ReminderScan.TimedOut;
        var selectSql = timedOut ? timedOutSql : dueSql;
        var reminders = new List<ScheduledReminder>();
        var seen = new HashSet<ReminderIdentity>();
        List<CompletedReminder>? failed = null;
        UnreadablePayloadException? firstSkipped = null;
        var skipped = 0;

        // Each wider query repeats the prefix. Check identity before deserializing it again.
        for (var limit = maxCount; ; limit = (int)Math.Min(int.MaxValue, limit * 2L))
        {
            command.CommandText = selectSql(limit);
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                break;

            var columns = new ReminderColumns(reader, includeRetryPolicy, timedOut, pascalCase);
            var rows = 0;
            var widen = false;
            do
            {
                rows++;
                var identity = ReadIdentity(reader, in columns);
                if (!seen.Add(identity))
                    continue;

                try
                {
                    var reminder = ReadReminderFromReader(reader, in columns, in identity);
                    // Stop at the first retry still in backoff so the overview offset points to it.
                    if (!timedOut && reminder.RetryPolicy == ReminderRetryPolicy.UntilAcknowledged
                        && reminder.AttemptCount > 0 && reminder.When > now)
                    {
                        widen = false;
                        break;
                    }

                    reminders.Add(reminder);
                    if (reminders.Count == maxCount)
                        break;
                }
                catch (UnreadablePayloadException ex)
                {
                    widen = true;
                    if (!timedOut && ex.DeliveryDeadlineUtc <= now)
                    {
                        var row = new CompletedReminder(ex.Entity, ex.Key, ex.DueTimeUtc, now, ReminderCompletionStatus.Failed);
                        log.Error(ex, "Marking reminder occurrence {0} as Failed", row);
                        (failed ??= []).Add(row);
                    }
                    else
                    {
                        skipped++;
                        firstSkipped ??= ex;
                    }
                }
            } while (await reader.ReadAsync(cancellationToken));

            if (!widen || reminders.Count == maxCount || rows < limit || limit == int.MaxValue)
                break;
        }

        if (firstSkipped is not null)
            log.Error(firstSkipped, timedOut
                    ? "Skipped [{0}] timed-out reminder occurrence(s) whose payload could not be deserialized; they stay AwaitingAck. First: [{1}] / [{2}] due at [{3}]"
                    : "Skipped [{0}] pending reminder occurrence(s) whose payload could not be deserialized; they stay Pending. First: [{1}] / [{2}] due at [{3}]",
                skipped, firstSkipped.Entity, firstSkipped.Key, firstSkipped.DueTimeUtc);

        return new ReminderPage(reminders, skipped, failed);
    }

    internal async Task<PendingRemindersWithSummary> ReadRemainingAsync(DbCommand command, ReminderPage page,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        // The scan reader has been disposed. Reuse its command and provider-specific @Now value.
        command.Parameters.RemoveAt("@UntilDeadline");
        command.CommandText = aggregateSql;
        var total = await command.ExecuteScalarAsync(cancellationToken);
        // A concurrent cancellation can reduce the count between the scan and the aggregate.
        var remaining = Math.Max(0L, Convert.ToInt64(total, System.Globalization.CultureInfo.InvariantCulture) - page.Consumed);
        var timeUntilNext = TimeSpan.MaxValue;
        if (remaining > 0)
        {
            command.CommandText = nextTimeSql;
            bindSkip(command, page.Consumed);
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
                timeUntilNext = default(TValues).ReadTimestamp(reader, 0) - now;
        }

        return new PendingRemindersWithSummary(page.Reminders, new ReminderOverview
        {
            TimeUntilNext = timeUntilNext,
            TotalPendingReminders = remaining
        });
    }

    internal async Task<IReadOnlyList<ScheduledReminder>> ReadListingAsync(DbDataReader reader, int take,
        int skip, bool includeRetryPolicy, CancellationToken cancellationToken)
    {
        var reminders = new List<ScheduledReminder>();
        var columns = new ReminderColumns(reader, includeRetryPolicy, pascalCase: pascalCase);
        while (reminders.Count < take && await reader.ReadAsync(cancellationToken))
        {
            try
            {
                var identity = ReadIdentity(reader, in columns);
                var reminder = ReadReminderFromReader(reader, in columns, in identity);
                // Only readable rows count toward the page offset.
                if (skip > 0)
                    skip--;
                else
                    reminders.Add(reminder);
            }
            catch (UnreadablePayloadException ex)
            {
                log.Error(ex, "Skipping reminder [{0}] / [{1}] due at [{2}] in listing: payload could not be deserialized", ex.Entity, ex.Key, ex.DueTimeUtc);
            }
        }

        return reminders;
    }

    internal ScheduledReminder ReadAwaitingAck(IDataRecord reader, bool includeRetryPolicy)
    {
        var columns = new ReminderColumns(reader, includeRetryPolicy, includeAckDeadline: true, pascalCase: pascalCase);
        var identity = ReadIdentity(reader, in columns);
        return ReadReminderFromReader(reader, in columns, in identity);
    }

    private static ReminderIdentity ReadIdentity(IDataRecord reader, in ReminderColumns columns)
        => new(new ReminderEntity(reader.GetString(columns.Region), reader.GetString(columns.EntityId)),
            new ReminderKey(reader.GetString(columns.Key)), default(TValues).ReadTimestamp(reader, columns.Due));

    internal static DateTimeOffset? ReadNullableTimestamp(IDataRecord reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : default(TValues).ReadTimestamp(reader, ordinal);

    private static TimeSpan? ReadInterval(IDataRecord reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : TimeSpan.FromTicks(default(TValues).ReadInt64(reader, ordinal));

    private ScheduledReminder ReadReminderFromReader(IDataRecord reader, in ReminderColumns columns,
        in ReminderIdentity identity)
    {
        var serializerId = default(TValues).ReadInt32(reader, columns.SerializerId);
        var manifest = reader.IsDBNull(columns.Manifest) ? null : reader.GetString(columns.Manifest);
        var payload = (byte[])reader.GetValue(columns.Payload);
        var deliveryDeadlineUtc = ReadNullableTimestamp(reader, columns.DeliveryDeadline);
        var message = ReminderPayload.Deserialize(serialization, serializerId, manifest, payload,
            in identity, deliveryDeadlineUtc);

        return new ScheduledReminder(
            identity.Entity,
            identity.Key,
            default(TValues).ReadTimestamp(reader, columns.When),
            message,
            ReadInterval(reader, columns.RepeatInterval),
            default(TValues).ReadInt32(reader, columns.AttemptCount),
            reader.IsDBNull(columns.LastFailureReason) ? null : reader.GetString(columns.LastFailureReason),
            ReadInterval(reader, columns.MaxWindow),
            deliveryDeadlineUtc,
            identity.DueTimeUtc)
        {
            RetryPolicy = columns.RetryPolicy >= 0
                ? (ReminderRetryPolicy)default(TValues).ReadInt32(reader, columns.RetryPolicy)
                : default,
            AckDeadlineUtc = columns.AckDeadline >= 0 ? ReadNullableTimestamp(reader, columns.AckDeadline) : null
        };
    }
}
