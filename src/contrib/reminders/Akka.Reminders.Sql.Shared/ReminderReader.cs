#nullable enable

using System.Data;
using System.Data.Common;
using Akka.Event;
using Akka.Reminders.Storage;

namespace Akka.Reminders.Sql.Shared;

internal interface IReminderValues
{
    static abstract DateTimeOffset ReadTimestamp(IDataRecord reader, int ordinal);
    static virtual int ReadInt32(IDataRecord reader, int ordinal) => reader.GetInt32(ordinal);
    static virtual long ReadInt64(IDataRecord reader, int ordinal) => reader.GetInt64(ordinal);
}

internal readonly struct UtcDateTimeValues : IReminderValues
{
    public static DateTimeOffset ReadTimestamp(IDataRecord reader, int ordinal)
        => new(DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc));
}

internal enum ReminderScan
{
    Due,
    TimedOut,
    Listing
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
    Func<string> aggregateSql, Func<string> nextTimeSql, Action<DbCommand, int> bindSkip, bool pascalCase = false)
    where TValues : struct, IReminderValues
{
    // The scheduler scope is established on first storage use.
    private readonly Lazy<string> _aggregateSql = new(aggregateSql);
    private readonly Lazy<string> _nextTimeSql = new(nextTimeSql);

    internal async Task<ReminderPage> ReadBatchAsync(DbCommand command, ReminderScan scan, int maxCount,
        DateTimeOffset now, CancellationToken cancellationToken)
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
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                break;

            var columns = new ReminderColumns(reader, scan, pascalCase);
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
                        var row = new CompletedReminder(ex.Entity, ex.Key, ex.DueTimeUtc, now, ReminderCompletionStatus.Failed)
                        {
                            ExpectedRevision = TValues.ReadInt64(reader, columns.Revision)
                        };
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
        // Keep the scan parameters in place. Removing one before adding @Skip can invalidate
        // the provider's name lookup for the remaining scope parameters.
        command.CommandText = _aggregateSql.Value;
        var total = await command.ExecuteScalarAsync(cancellationToken);
        // A concurrent cancellation can reduce the count between the scan and the aggregate.
        var remaining = Math.Max(0L, Convert.ToInt64(total, System.Globalization.CultureInfo.InvariantCulture) - page.Consumed);
        var timeUntilNext = TimeSpan.MaxValue;
        if (remaining > 0)
        {
            command.CommandText = _nextTimeSql.Value;
            bindSkip(command, page.Consumed);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
                timeUntilNext = TValues.ReadTimestamp(reader, 0) - now;
        }

        return new PendingRemindersWithSummary(page.Reminders, new ReminderOverview
        {
            TimeUntilNext = timeUntilNext,
            TotalPendingReminders = remaining
        });
    }

    internal async Task<IReadOnlyList<ScheduledReminder>> ReadListingAsync(DbCommand command, int take,
        int skip, CancellationToken cancellationToken)
    {
        // An unreadable row does not consume an offset. Limit the prefix on the server,
        // then widen it only when the page is short and more rows may exist.
        var limitParameter = command.CreateParameter();
        limitParameter.ParameterName = "@Limit";
        limitParameter.DbType = DbType.Int32;
        command.Parameters.Add(limitParameter);
        var limit = (int)Math.Min(int.MaxValue, (long)Math.Max(0, skip) + take);
        var reminders = new List<ScheduledReminder>();
        UnreadablePayloadException? firstSkipped = null;
        while (true)
        {
            // Rebuild from a single query so changes between reads cannot duplicate a row.
            reminders.Clear();
            var remainingSkip = skip;
            limitParameter.Value = limit;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            // Entity listings omit the scheduler's concurrency token.
            var columns = new ReminderColumns(reader, ReminderScan.Listing, pascalCase);
            var rows = 0;
            while (reminders.Count < take && await reader.ReadAsync(cancellationToken))
            {
                rows++;
                try
                {
                    var identity = ReadIdentity(reader, in columns);
                    var reminder = ReadReminderFromReader(reader, in columns, in identity);
                    if (remainingSkip > 0)
                        remainingSkip--;
                    else
                        reminders.Add(reminder);
                }
                catch (UnreadablePayloadException ex)
                {
                    firstSkipped ??= ex;
                }
            }

            if (reminders.Count == take || rows < limit || limit == int.MaxValue)
                break;

            limit = (int)Math.Min(int.MaxValue, limit * 2L);
        }

        if (firstSkipped is not null)
            log.Error(firstSkipped, "Skipped unreadable reminders in listing. First [{0}] / [{1}] due at [{2}]",
                firstSkipped.Entity, firstSkipped.Key, firstSkipped.DueTimeUtc);
        return reminders;
    }

    internal ScheduledReminder ReadAwaitingAck(IDataRecord reader)
    {
        var columns = new ReminderColumns(reader, ReminderScan.TimedOut, pascalCase);
        var identity = ReadIdentity(reader, in columns);
        return ReadReminderFromReader(reader, in columns, in identity);
    }

    private static ReminderIdentity ReadIdentity(IDataRecord reader, in ReminderColumns columns)
        => new(new ReminderEntity(reader.GetString(columns.Region), reader.GetString(columns.EntityId)),
            new ReminderKey(reader.GetString(columns.Key)), TValues.ReadTimestamp(reader, columns.Due));

    internal static DateTimeOffset? ReadNullableTimestamp(IDataRecord reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : TValues.ReadTimestamp(reader, ordinal);

    private static TimeSpan? ReadInterval(IDataRecord reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : TimeSpan.FromTicks(TValues.ReadInt64(reader, ordinal));

    private ScheduledReminder ReadReminderFromReader(IDataRecord reader, in ReminderColumns columns,
        in ReminderIdentity identity)
    {
        var serializerId = TValues.ReadInt32(reader, columns.SerializerId);
        var manifest = reader.IsDBNull(columns.Manifest) ? null : reader.GetString(columns.Manifest);
        var payload = (byte[])reader.GetValue(columns.Payload);
        var deliveryDeadlineUtc = ReadNullableTimestamp(reader, columns.DeliveryDeadline);
        var message = ReminderPayload.Deserialize(serialization, serializerId, manifest, payload,
            in identity, deliveryDeadlineUtc);

        return new ScheduledReminder(
            identity.Entity,
            identity.Key,
            TValues.ReadTimestamp(reader, columns.When),
            message,
            ReadInterval(reader, columns.RepeatInterval),
            TValues.ReadInt32(reader, columns.AttemptCount),
            reader.IsDBNull(columns.LastFailureReason) ? null : reader.GetString(columns.LastFailureReason),
            ReadInterval(reader, columns.MaxWindow),
            deliveryDeadlineUtc,
            identity.DueTimeUtc)
        {
            Revision = columns.Revision >= 0 ? TValues.ReadInt64(reader, columns.Revision) : null,
            RetryPolicy = (ReminderRetryPolicy)TValues.ReadInt32(reader, columns.RetryPolicy),
            AckDeadlineUtc = columns.AckDeadline >= 0 ? ReadNullableTimestamp(reader, columns.AckDeadline) : null
        };
    }
}
