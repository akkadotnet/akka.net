#nullable enable

using System.Data;
using System.Data.Common;
using System.Text;
using Akka.Actor;
using Akka.Reminders.MySql.Configuration;
using Akka.Reminders.MySql.Internal;
using Akka.Reminders.Storage;
using MySqlConnector;
using static Akka.Reminders.MySql.Internal.BatchParameters;

namespace Akka.Reminders.MySql;

/// <summary>
/// MySQL implementation of <see cref="IReminderStorage"/>.
/// </summary>
public sealed class MySqlReminderStorage : IConditionalReminderMutationStorage, IConditionalReminderRetryStorage, IReminderRetryPolicyStorage, IReminderKeyLimitStorage
{
    private readonly MySqlReminderStorageSettings _settings;
    private readonly MySqlDialect _dialect;
    private readonly Lazy<string> _connectionString;
    private readonly Akka.Serialization.Serialization _serialization;
    private readonly ILoggingAdapter _log;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _initialized;

    private const int MaxKeyColumnLength = 255;

    /// <summary>Creates reminder storage using the actor system's serializers.</summary>
    public MySqlReminderStorage(MySqlReminderStorageSettings settings, ActorSystem system)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _settings.Validate();

        _serialization = system.Serialization;
        _log = Logging.GetLogger(system, GetType());
        _dialect = new MySqlDialect(settings.TableName);
        _connectionString = new Lazy<string>(() =>
        {
            // Completion checks need matched rows, including unchanged rows on replay.
            var builder = new MySqlConnectionStringBuilder(settings.ConnectionString);
            if (!builder.UseAffectedRows)
                return settings.ConnectionString;

            builder.UseAffectedRows = false;
            return builder.ConnectionString;
        });
    }

    string? IReminderKeyLimitStorage.ValidateKey(ReminderEntity entity, ReminderKey key) => ValidateKey(entity, key);

    private static string? ValidateKey(ReminderEntity entity, ReminderKey key)
    {
        // A Unicode code point occupies at least one UTF-16 code unit.
        static bool Fits(string? value) => value is null || value.Length <= MaxKeyColumnLength;

        if (Fits(entity.ShardRegionName) && Fits(entity.EntityId) && Fits(key.Name))
            return null;

        var regionLength = CountCharacters(entity.ShardRegionName);
        var entityIdLength = CountCharacters(entity.EntityId);
        var keyLength = CountCharacters(key.Name);
        if (regionLength > MaxKeyColumnLength || entityIdLength > MaxKeyColumnLength || keyLength > MaxKeyColumnLength)
            return $"MySQL storage limits the shard region name, entity ID, and reminder key to {MaxKeyColumnLength} characters each. " +
                   $"Measured lengths were {DescribeLength("shard region name", regionLength)}, " +
                   $"{DescribeLength("entity ID", entityIdLength)}, and {DescribeLength("reminder key", keyLength)}.";

        return null;

        static string DescribeLength(string field, int length)
            => length > MaxKeyColumnLength ? $"{field} ({length}, over the limit)" : $"{field} ({length})";
    }

    // MySQL TEXT holds 65,535 bytes. Keep the retry even if its diagnostic text is larger.
    private string? LimitFailureReason(ScheduledReminder reminder, string? reason)
    {
        const int maxBytes = 65_535;
        // A UTF-16 code unit requires at most three UTF-8 bytes, even for surrogate pairs.
        if (reason is null || reason.Length <= maxBytes / 3)
            return reason;

        var remaining = maxBytes;
        var length = 0;
        foreach (var rune in reason.EnumerateRunes())
        {
            if (rune.Utf8SequenceLength > remaining)
            {
                if (_log.IsWarningEnabled)
                {
                    _log.Warning("Truncating MySQL failure reason for reminder [{0}] / [{1}] due at [{2}] from {3} to {4} UTF-8 bytes",
                        reminder.Entity, reminder.Key, reminder.DueTimeUtc, Encoding.UTF8.GetByteCount(reason), maxBytes - remaining);
                }

                return reason[..length];
            }

            remaining -= rune.Utf8SequenceLength;
            length += rune.Utf16SequenceLength;
        }

        return reason;
    }

    private static int CountCharacters(string? value)
    {
        if (value is null)
            return 0;

        var count = value.Length;
        for (var i = 0; i < value.Length - 1; i++)
        {
            if (char.IsSurrogatePair(value, i))
            {
                count--;
                i++;
            }
        }

        return count;
    }

    /// <inheritdoc/>
    public async Task<ReminderProtocol.ReminderScheduled> ScheduleReminderAsync(
        ScheduledReminder reminder,
        CancellationToken cancellationToken = default)
    {
        if (ValidateKey(reminder.Entity, reminder.Key) is { } validationError)
            return new ReminderProtocol.ReminderScheduled(reminder.ToScheduleReminder(), ReminderScheduleResponseCode.InvalidKey, validationError);

        await EnsureInitializedAsync(cancellationToken);
        try
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

            await using (var cancelCommand = CreateCommand(connection, transaction))
            {
                cancelCommand.CommandText = _dialect.GetCancelReminderSql();
                _dialect.AddParameter(cancelCommand, "@ShardRegionName", reminder.Entity.ShardRegionName);
                _dialect.AddParameter(cancelCommand, "@EntityId", reminder.Entity.EntityId);
                _dialect.AddParameter(cancelCommand, "@ReminderKey", reminder.Key.Name);
                _dialect.AddParameter(cancelCommand, "@CompletedAtUtc", DateTimeOffset.UtcNow);
                await cancelCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            if (!await UpsertReminderOccurrencesAsync(connection, transaction, [reminder], cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return new ReminderProtocol.ReminderScheduled(
                    reminder.ToScheduleReminder(),
                    ReminderScheduleResponseCode.Error,
                    "Failed to persist reminder occurrence");
            }

            await transaction.CommitAsync(cancellationToken);

            return new ReminderProtocol.ReminderScheduled(reminder.ToScheduleReminder(), ReminderScheduleResponseCode.Success);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ReminderProtocol.ReminderScheduled(reminder.ToScheduleReminder(), ReminderScheduleResponseCode.Error, ex.Message);
        }
    }

    /// <inheritdoc/>
    public async Task<bool> UpsertReminderOccurrencesAsync(
        IEnumerable<ScheduledReminder> reminders,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        return await UpsertReminderOccurrencesAsync(connection, null, AsReadOnlyList(reminders), cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<bool> CommitReminderMutationsAsync(ReminderMutationBatch mutationBatch, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        if (mutationBatch.IsEmpty)
            return true;
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        try
        {
            if (!await UpsertReminderOccurrencesAsync(connection, transaction,
                    mutationBatch.PendingInserts, cancellationToken, insertIfAbsent: true))
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            if (!await UpsertReminderOccurrencesAsync(connection, transaction,
                    mutationBatch.PendingUpserts, cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            await ApplyConditionalRetriesAsync(connection, transaction, mutationBatch.ConditionalRetries, cancellationToken);

            if (!await MarkRemindersAsCompletedAsync(connection, transaction,
                    GroupCompletions(mutationBatch.CompletedReminders), cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            if (!await MarkRemindersAsCompletedAsync(connection, transaction,
                    GroupCompletions(mutationBatch.ActiveCompletions), cancellationToken, activeOnly: true))
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            if (!await MarkRemindersAsAwaitingAckAsync(connection, transaction,
                    mutationBatch.AwaitingAckReminders, cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error(ex, "Failed to commit MySQL reminder mutations");
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }
    }

    private async Task ApplyConditionalRetriesAsync(
        DbConnection connection,
        DbTransaction transaction,
        IReadOnlyList<ConditionalReminderRetry> retries,
        CancellationToken cancellationToken)
    {
        for (var offset = 0; offset < retries.Count; offset += MaxUpsertedRemindersPerStatement)
        {
            var count = Math.Min(MaxUpsertedRemindersPerStatement, retries.Count - offset);
            await using var command = CreateCommand(connection, transaction);
            command.CommandText = _dialect.GetBatchConditionalRetriesSql(count);

            for (var i = 0; i < count; i++)
            {
                var retry = retries[offset + i];
                var observed = retry.Observed;
                _dialect.AddParameter(command, Occurrence.Region[i], observed.Entity.ShardRegionName);
                _dialect.AddParameter(command, Occurrence.EntityId[i], observed.Entity.EntityId);
                _dialect.AddParameter(command, Occurrence.Key[i], observed.Key.Name);
                _dialect.AddParameter(command, Occurrence.Due[i], observed.DueTimeUtc);
                _dialect.AddParameter(command, Retry.ExpectedWhen[i], observed.When.ToUniversalTime());
                _dialect.AddParameter(command, Retry.ExpectedAttempt[i], observed.AttemptCount);
                _dialect.AddParameter(command, Retry.ExpectedAck[i], (object?)observed.AckDeadlineUtc?.ToUniversalTime() ?? DBNull.Value);
                _dialect.AddParameter(command, Retry.When[i], retry.When.ToUniversalTime());
                _dialect.AddParameter(command, Retry.Attempt[i], retry.AttemptCount);
                _dialect.AddParameter(command, Retry.Reason[i], LimitFailureReason(observed, retry.FailureReason));
                _dialect.AddParameter(command, Retry.Status[i], retry.Status.ToString());
                _dialect.AddParameter(command, Retry.Completed[i], (object?)retry.CompletedAt?.ToUniversalTime() ?? DBNull.Value);
            }

            // Zero affected rows means the observed attempt changed before the write.
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    // Enumerate deferred inputs once before writing. Scheduler batches are already indexed.
    private static IReadOnlyList<T> AsReadOnlyList<T>(IEnumerable<T> items)
        => items as IReadOnlyList<T> ?? items.ToArray();

    private async Task<bool> UpsertReminderOccurrencesAsync(
        DbConnection connection,
        DbTransaction? transaction,
        IReadOnlyList<ScheduledReminder> reminders,
        CancellationToken cancellationToken,
        bool insertIfAbsent = false)
    {
        try
        {
            for (var offset = 0; offset < reminders.Count; offset += MaxUpsertedRemindersPerStatement)
            {
                var count = Math.Min(MaxUpsertedRemindersPerStatement, reminders.Count - offset);
                await using var command = CreateCommand(connection, transaction);
                command.CommandText = _dialect.GetBatchUpsertRemindersSql(count, insertIfAbsent);

                for (var i = 0; i < count; i++)
                {
                    BindReminderParameters(command, i, reminders[offset + i]);
                }

                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error(ex, "MySQL reminder operation failed");
            return false;
        }
    }

    /// <inheritdoc/>
    public async Task<PendingRemindersWithSummary> GetNextRemindersAsync(DateTimeOffset untilDeadline, DateTimeOffset now, ReminderBatchSize maxCount, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        var reminders = new List<ScheduledReminder>();
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var unreadable = new List<CompletedReminder>();
        var skipped = 0;
        var reachedRetryBackoff = false;
        UnreadablePayloadException? firstSkipped = null;
        var seen = new HashSet<ReminderIdentity>();

        // A live row whose payload cannot be read is skipped and stays Pending, so the page is
        // widened past such rows until it holds maxCount readable rows or no more rows are due.
        // The limit doubles each pass, and rows already seen are skipped before their payload is read.
        for (var limit = maxCount.Value; ; limit = (int)Math.Min(int.MaxValue, Math.Max(limit * 2L, (long)maxCount.Value + skipped + unreadable.Count)))
        {
            var unusable = skipped + unreadable.Count;
            var rows = 0;
            await using var command = CreateCommand(connection, null);
            command.CommandText = _dialect.GetSelectDueRemindersSql(limit);
            _dialect.AddParameter(command, "@UntilDeadline", untilDeadline);
            _dialect.AddParameter(command, "@Now", now);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                break;

            var columns = new ReminderColumns(reader);
            do
            {
                rows++;
                var identity = ReadIdentity(reader, columns);
                if (!seen.Add(identity))
                    continue;

                try
                {
                    var reminder = ReadReminderFromReader(reader, columns, identity);
                    if (reminder.RetryPolicy == ReminderRetryPolicy.UntilAcknowledged && reminder.AttemptCount > 0 && reminder.When > now)
                    {
                        // Stop at this prefix boundary so the next-overview offset still points at
                        // the first remaining row. Read-ahead must never consume this retry's backoff.
                        reachedRetryBackoff = true;
                        break;
                    }
                    reminders.Add(reminder);
                    if (reminders.Count >= maxCount.Value)
                        break;
                }
                catch (UnreadablePayloadException ex)
                {
                    if (ex.DeliveryDeadlineUtc <= now)
                    {
                        // Past its deadline, where storage expired it before 1.5.73: end it as Failed.
                        var row = new CompletedReminder(ex.Entity, ex.Key, ex.DueTimeUtc, now, ReminderCompletionStatus.Failed);
                        _log.Error(ex, "Marking reminder occurrence {0} as Failed", row);
                        unreadable.Add(row);
                    }
                    else
                    {
                        // Still live: it stays Pending, so fixing the type mapping recovers it.
                        skipped++;
                        firstSkipped ??= ex;
                    }
                }
            } while (await reader.ReadAsync(cancellationToken));

            if (reachedRetryBackoff || reminders.Count >= maxCount.Value || skipped + unreadable.Count == unusable || rows < limit)
                break;
        }

        if (firstSkipped is not null)
            _log.Error(firstSkipped, "Skipped [{0}] pending reminder occurrence(s) whose payload could not be deserialized; they stay Pending. First: [{1}] / [{2}] due at [{3}]",
                skipped, firstSkipped.Entity, firstSkipped.Key, firstSkipped.DueTimeUtc);

        if (unreadable.Count > 0)
            await MarkRemindersAsCompletedAsync(connection, null, GroupCompletions(unreadable), cancellationToken);

        long totalPending = 0;
        await using (var cmd2 = CreateCommand(connection, null))
        {
            cmd2.CommandText = _dialect.GetOverviewAggregateSql();
            _dialect.AddParameter(cmd2, "@Now", now);
            await using var reader2 = await cmd2.ExecuteReaderAsync(cancellationToken);
            if (await reader2.ReadAsync(cancellationToken))
                totalPending = reader2.GetInt64(reader2.GetOrdinal("total_count"));
        }

        // Skipped rows stay Pending ahead of the rest. Leave them out of the count and the next due
        // time, or an overdue skipped row would arm an immediate tick after every fetch.
        var consumed = reminders.Count + skipped;
        var remainingCount = totalPending - consumed;
        var timeUntilNext = TimeSpan.MaxValue;

        if (remainingCount > 0)
        {
            await using var cmd3 = CreateCommand(connection, null);
            cmd3.CommandText = _dialect.GetNextReminderTimeSql();
            _dialect.AddParameter(cmd3, "@Skip", consumed);
            _dialect.AddParameter(cmd3, "@Now", now);

            var result = await cmd3.ExecuteScalarAsync(cancellationToken);
            if (result is long nextWhenUtc)
            {
                timeUntilNext = new DateTimeOffset(nextWhenUtc, TimeSpan.Zero) - now;
            }
        }

        return new PendingRemindersWithSummary(reminders, new ReminderOverview
        {
            TimeUntilNext = timeUntilNext,
            TotalPendingReminders = remainingCount
        });
    }

    /// <inheritdoc/>
    public async Task<bool> MarkRemindersAsCompletedAsync(IEnumerable<CompletedReminder> completedReminders, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        var groups = GroupCompletions(completedReminders);
        if (groups.Count == 0)
            return true;

        try
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken);
            return await MarkRemindersAsCompletedAsync(connection, null, groups, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error(ex, "MySQL reminder operation failed");
            return false;
        }
    }

    /// <inheritdoc/>
    public async Task<int> ExpireRemindersAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = CreateCommand(connection, null);
        command.CommandText = _dialect.GetExpireRemindersSql();
        _dialect.AddParameter(command, "@Now", now);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<ReminderOverview> GetRemindersOverviewAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = CreateCommand(connection, null);
        command.CommandText = _dialect.GetOverviewAggregateSql();
        _dialect.AddParameter(command, "@Now", now);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        if (await reader.ReadAsync(cancellationToken))
        {
            var totalCount = reader.GetInt64(reader.GetOrdinal("total_count"));
            var nextWhenUtcOrdinal = reader.GetOrdinal("next_when_utc");
            if (totalCount == 0 || reader.IsDBNull(nextWhenUtcOrdinal))
                return ReminderOverview.Empty;

            var nextWhenUtc = reader.GetInt64(nextWhenUtcOrdinal);
            return new ReminderOverview
            {
                TotalPendingReminders = totalCount,
                TimeUntilNext = new DateTimeOffset(nextWhenUtc, TimeSpan.Zero) - now
            };
        }

        return ReminderOverview.Empty;
    }

    /// <inheritdoc/>
    public async Task<bool> CleanUpCompletedRemindersAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        try
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken);
            await using var command = CreateCommand(connection, null);
            command.CommandText = _dialect.GetCleanupSql();
            _dialect.AddParameter(command, "@OlderThan", olderThan);
            await command.ExecuteNonQueryAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error(ex, "MySQL reminder operation failed");
            return false;
        }
    }

    /// <inheritdoc/>
    public async Task<ReminderProtocol.RemindersCancelled> CancelReminderAsync(ReminderEntity entity, ReminderKey key, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        try
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken);
            await using var command = CreateCommand(connection, null);
            command.CommandText = _dialect.GetCancelReminderSql();
            _dialect.AddParameter(command, "@ShardRegionName", entity.ShardRegionName);
            _dialect.AddParameter(command, "@EntityId", entity.EntityId);
            _dialect.AddParameter(command, "@ReminderKey", key.Name);
            _dialect.AddParameter(command, "@CompletedAtUtc", DateTimeOffset.UtcNow);
            var count = await command.ExecuteNonQueryAsync(cancellationToken);
            return count > 0
                ? new ReminderProtocol.RemindersCancelled(entity, ReminderCancelResponseCode.Success, [key])
                : new ReminderProtocol.RemindersCancelled(entity, ReminderCancelResponseCode.NotFound, []);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ReminderProtocol.RemindersCancelled(entity, ReminderCancelResponseCode.Error, [], ex.Message);
        }
    }

    /// <inheritdoc/>
    public async Task<ReminderProtocol.RemindersCancelled> CancelAllRemindersForEntityAsync(ReminderEntity entity, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        try
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var cancelledKeys = new HashSet<ReminderKey>();

            await using (var selectCommand = CreateCommand(connection, transaction))
            {
                selectCommand.CommandText = $"""
                    SELECT reminder_key FROM {_dialect.Table}
                    WHERE shard_region_name = @ShardRegionName AND entity_id = @EntityId
                      AND is_completed = FALSE
                    FOR UPDATE;
                    """;
                _dialect.AddParameter(selectCommand, "@ShardRegionName", entity.ShardRegionName);
                _dialect.AddParameter(selectCommand, "@EntityId", entity.EntityId);
                await using var reader = await selectCommand.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    cancelledKeys.Add(new ReminderKey(reader.GetString(reader.GetOrdinal("reminder_key"))));
                }
            }

            if (cancelledKeys.Count == 0)
                return new ReminderProtocol.RemindersCancelled(entity, ReminderCancelResponseCode.NotFound, []);

            await using var command = CreateCommand(connection, transaction);
            command.CommandText = _dialect.GetCancelAllRemindersSql();
            _dialect.AddParameter(command, "@ShardRegionName", entity.ShardRegionName);
            _dialect.AddParameter(command, "@EntityId", entity.EntityId);
            _dialect.AddParameter(command, "@CompletedAtUtc", DateTimeOffset.UtcNow);
            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return new ReminderProtocol.RemindersCancelled(entity, ReminderCancelResponseCode.Success, cancelledKeys.ToList());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ReminderProtocol.RemindersCancelled(entity, ReminderCancelResponseCode.Error, [], ex.Message);
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ScheduledReminder>> GetRemindersForEntityAsync(ReminderEntity entity, int take = 10, int skip = 0, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        if (take <= 0)
            return [];

        var reminders = new List<ScheduledReminder>();
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = CreateCommand(connection, null);
        command.CommandText = _dialect.GetFetchRemindersSql();
        _dialect.AddParameter(command, "@ShardRegionName", entity.ShardRegionName);
        _dialect.AddParameter(command, "@EntityId", entity.EntityId);
        _dialect.AddParameter(command, "@Now", DateTimeOffset.UtcNow);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var columns = new ReminderColumns(reader);
        while (await reader.ReadAsync(cancellationToken))
        {
            try
            {
                var identity = ReadIdentity(reader, columns);
                var reminder = ReadReminderFromReader(reader, columns, identity);
                // Only readable rows count toward the page offset.
                if (skip > 0)
                {
                    skip--;
                    continue;
                }

                reminders.Add(reminder);
                if (reminders.Count == take)
                    break;
            }
            catch (UnreadablePayloadException ex)
            {
                _log.Error(ex, "Skipping reminder [{0}] / [{1}] due at [{2}] in listing: payload could not be deserialized", ex.Entity, ex.Key, ex.DueTimeUtc);
            }
        }

        return reminders;
    }

    /// <inheritdoc/>
    public async Task<bool> MarkRemindersAsAwaitingAckAsync(IEnumerable<AwaitingAckReminder> reminders, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        var remindersList = AsReadOnlyList(reminders);
        if (remindersList.Count == 0)
            return true;

        try
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken);
            return await MarkRemindersAsAwaitingAckAsync(connection, null,
                remindersList, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error(ex, "MySQL reminder operation failed");
            return false;
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ScheduledReminder>> GetTimedOutAckRemindersAsync(DateTimeOffset now, ReminderBatchSize maxCount, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        var reminders = new List<ScheduledReminder>();
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var skipped = 0;
        UnreadablePayloadException? firstSkipped = null;
        var seen = new HashSet<ReminderIdentity>();

        // Skip rows whose payload can't be read and leave them AwaitingAck; widen the page past them,
        // as GetNextRemindersAsync does, so they can't block the other timed-out deliveries.
        for (var limit = maxCount.Value; ; limit = (int)Math.Min(int.MaxValue, Math.Max(limit * 2L, (long)maxCount.Value + skipped)))
        {
            var skippedBefore = skipped;
            var rows = 0;
            await using var command = CreateCommand(connection, null);
            command.CommandText = _dialect.GetTimedOutAckRemindersSql(limit);
            _dialect.AddParameter(command, "@Now", now);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                break;

            var columns = new ReminderColumns(reader, includeAckDeadline: true);
            do
            {
                rows++;
                var identity = ReadIdentity(reader, columns);
                if (!seen.Add(identity))
                    continue;

                try
                {
                    reminders.Add(ReadReminderFromReader(reader, columns, identity));
                    if (reminders.Count >= maxCount.Value)
                        break;
                }
                catch (UnreadablePayloadException ex)
                {
                    skipped++;
                    firstSkipped ??= ex;
                }
            } while (await reader.ReadAsync(cancellationToken));

            if (reminders.Count >= maxCount.Value || skipped == skippedBefore || rows < limit)
                break;
        }

        if (firstSkipped is not null)
            _log.Error(firstSkipped, "Skipped [{0}] timed-out reminder occurrence(s) whose payload could not be deserialized; they stay AwaitingAck. First: [{1}] / [{2}] due at [{3}]",
                skipped, firstSkipped.Entity, firstSkipped.Key, firstSkipped.DueTimeUtc);

        return reminders;
    }

    /// <inheritdoc/>
    public async Task<ScheduledReminder?> GetAwaitingAckReminderAsync(
        ReminderEntity entity,
        ReminderKey key,
        DateTimeOffset dueTimeUtc,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = CreateCommand(connection, null);
        command.CommandText = $"""
            SELECT *
            FROM {_dialect.Table}
            WHERE shard_region_name = @ShardRegionName
              AND entity_id = @EntityId
              AND reminder_key = @ReminderKey
              AND due_time_utc = @DueTimeUtc
              AND completion_status = 'AwaitingAck'
              AND is_completed = FALSE
            LIMIT 1;
            """;
        _dialect.AddParameter(command, "@ShardRegionName", entity.ShardRegionName);
        _dialect.AddParameter(command, "@EntityId", entity.EntityId);
        _dialect.AddParameter(command, "@ReminderKey", key.Name);
        _dialect.AddParameter(command, "@DueTimeUtc", dueTimeUtc);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        var columns = new ReminderColumns(reader, includeAckDeadline: true);
        return ReadReminderFromReader(reader, columns, ReadIdentity(reader, columns));
    }

    /// <inheritdoc/>
    public async Task<DateTimeOffset?> GetNextAwaitingAckDeadlineAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = CreateCommand(connection, null);
        command.CommandText = $"SELECT MIN(ack_deadline_utc) FROM {_dialect.Table} WHERE completion_status = 'AwaitingAck' AND is_completed = FALSE;";
        var result = await command.ExecuteScalarAsync(cancellationToken);

        return result is long next
            ? new DateTimeOffset(next, TimeSpan.Zero)
            : (DateTimeOffset?)null;
    }

    /// <inheritdoc/>
    public async Task<AckResult> AcknowledgeReminderAsync(ReminderEntity entity, ReminderKey key, DateTimeOffset dueTimeUtc, DateTimeOffset ackedAt, CancellationToken cancellationToken = default)
        => (await AcknowledgeRemindersAsync([new ReminderAcknowledgement(entity, key, dueTimeUtc, ackedAt)], cancellationToken))[0];

    /// <inheritdoc/>
    public async Task<IReadOnlyList<AckResult>> AcknowledgeRemindersAsync(
        IEnumerable<ReminderAcknowledgement> acknowledgements,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        var ackList = AsReadOnlyList(acknowledgements);
        var results = new AckResult[ackList.Count];

        if (ackList.Count == 0)
            return results;

        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        for (var offset = 0; offset < ackList.Count; offset += MaxRemindersPerStatusUpdate)
        {
            var count = Math.Min(MaxRemindersPerStatusUpdate, ackList.Count - offset);
            await AcknowledgeReminderChunkAsync(connection, ackList, offset, count, results, cancellationToken);
        }

        return results;
    }

    /// <inheritdoc/>
    public async Task<ReminderOccurrenceStatus?> GetReminderOccurrenceStatusAsync(
        ReminderEntity entity,
        ReminderKey key,
        DateTimeOffset dueTimeUtc,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = CreateCommand(connection, null);
        command.CommandText = $"""
            SELECT when_utc, attempt_count, last_failure_reason, completion_status,
                   delivery_deadline_utc, delivered_at_utc, ack_deadline_utc, completed_at_utc
            FROM {_dialect.Table}
            WHERE shard_region_name = @ShardRegionName
              AND entity_id = @EntityId
              AND reminder_key = @ReminderKey
              AND due_time_utc = @DueTimeUtc
            LIMIT 1;
            """;
        _dialect.AddParameter(command, "@ShardRegionName", entity.ShardRegionName);
        _dialect.AddParameter(command, "@EntityId", entity.EntityId);
        _dialect.AddParameter(command, "@ReminderKey", key.Name);
        _dialect.AddParameter(command, "@DueTimeUtc", dueTimeUtc);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        var statusText = reader.GetString(reader.GetOrdinal("completion_status"));
        if (!Enum.TryParse<ReminderCompletionStatus>(statusText, out var completionStatus))
            throw new InvalidOperationException($"Unknown reminder completion status '{statusText}'.");

        return new ReminderOccurrenceStatus(
            entity,
            key,
            dueTimeUtc.ToUniversalTime(),
            completionStatus == ReminderCompletionStatus.Pending ? ReadUtc(reader, "when_utc") : null,
            reader.GetInt32(reader.GetOrdinal("attempt_count")),
            ReadString(reader, "last_failure_reason"),
            completionStatus,
            ReadUtc(reader, "delivery_deadline_utc"),
            ReadUtc(reader, "delivered_at_utc"),
            ReadUtc(reader, "ack_deadline_utc"),
            ReadUtc(reader, "completed_at_utc"));
    }

    private static string? ReadString(IDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static DateTimeOffset? ReadUtc(IDataReader reader, string name)
        => ReadUtc(reader, reader.GetOrdinal(name));

    private static DateTimeOffset? ReadUtc(IDataReader reader, int ordinal)
    {
        return reader.IsDBNull(ordinal)
            ? null
            : new DateTimeOffset(reader.GetInt64(ordinal), TimeSpan.Zero);
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (!_settings.AutoInitialize || _initialized)
            return;

        await _initLock.WaitAsync(cancellationToken);
        try
        {
            if (_initialized)
                return;

            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken);
            await using var command = CreateCommand(connection, null);
            command.CommandText = _dialect.GetCreateTableSql();
            await command.ExecuteNonQueryAsync(cancellationToken);
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private async Task AcknowledgeReminderChunkAsync(
        DbConnection connection,
        IReadOnlyList<ReminderAcknowledgement> acknowledgements,
        int offset,
        int count,
        AckResult[] results,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using var command = CreateCommand(connection, transaction);
            command.CommandText = _dialect.GetBatchAcknowledgeRemindersSql(count);

            for (var i = 0; i < count; i++)
            {
                var acknowledgement = acknowledgements[offset + i];
                _dialect.AddParameter(command, Occurrence.Region[i], acknowledgement.Entity.ShardRegionName);
                _dialect.AddParameter(command, Occurrence.EntityId[i], acknowledgement.Entity.EntityId);
                _dialect.AddParameter(command, Occurrence.Key[i], acknowledgement.Key.Name);
                _dialect.AddParameter(command, Occurrence.Due[i], acknowledgement.DueTimeUtc);
                _dialect.AddParameter(command, Occurrence.Acked[i], acknowledgement.AckedAt);
            }

            var updated = await command.ExecuteNonQueryAsync(cancellationToken);
            if (updated == count)
            {
                await transaction.CommitAsync(cancellationToken);
                for (var i = offset; i < offset + count; i++)
                    results[i] = ToSuccessfulAckResult(acknowledgements[i]);
                return;
            }

            await transaction.RollbackAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            for (var i = offset; i < offset + count; i++)
            {
                var ack = acknowledgements[i];
                results[i] = new AckResult(ack.Entity, ack.Key, ack.DueTimeUtc, ReminderAckStorageStatus.Error, ex.Message);
            }
            return;
        }

        // A stale or duplicate acknowledgement rolled back this chunk. Resolve only its rows.
        for (var i = offset; i < offset + count; i++)
        {
            var acknowledgement = acknowledgements[i];
            try
            {
                await using var command = CreateCommand(connection, null);
                command.CommandText = _dialect.GetAcknowledgeReminderSql();
                _dialect.AddParameter(command, "@ShardRegionName", acknowledgement.Entity.ShardRegionName);
                _dialect.AddParameter(command, "@EntityId", acknowledgement.Entity.EntityId);
                _dialect.AddParameter(command, "@ReminderKey", acknowledgement.Key.Name);
                _dialect.AddParameter(command, "@DueTimeUtc", acknowledgement.DueTimeUtc);
                _dialect.AddParameter(command, "@AckedAtUtc", acknowledgement.AckedAt);
                var affected = await command.ExecuteNonQueryAsync(cancellationToken);
                results[i] = affected > 0
                    ? ToSuccessfulAckResult(acknowledgement)
                    : ToMissingAckResult(acknowledgement);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                results[i] = new AckResult(
                    acknowledgement.Entity,
                    acknowledgement.Key,
                    acknowledgement.DueTimeUtc,
                    ReminderAckStorageStatus.Error,
                    ex.Message);
            }
        }
    }

    private static AckResult ToSuccessfulAckResult(ReminderAcknowledgement acknowledgement)
        => new(
            acknowledgement.Entity,
            acknowledgement.Key,
            acknowledgement.DueTimeUtc,
            ReminderAckStorageStatus.Success);

    private static AckResult ToMissingAckResult(ReminderAcknowledgement acknowledgement)
        => new(
            acknowledgement.Entity,
            acknowledgement.Key,
            acknowledgement.DueTimeUtc,
            ReminderAckStorageStatus.NotFound,
            "Reminder occurrence was not awaiting acknowledgement or was already stale.");

    private static ILookup<(ReminderCompletionStatus Status, DateTimeOffset CompletedAt), CompletedReminder>
        GroupCompletions(IEnumerable<CompletedReminder> reminders)
        => reminders.ToLookup(r => (r.Status, r.CompletedAt));

    private async Task<bool> MarkRemindersAsCompletedAsync(
        DbConnection connection,
        DbTransaction? transaction,
        ILookup<(ReminderCompletionStatus Status, DateTimeOffset CompletedAt), CompletedReminder> groups,
        CancellationToken cancellationToken,
        bool activeOnly = false)
    {
        foreach (var group in groups)
        {
            foreach (var chunk in group.Chunk(MaxRemindersPerStatusUpdate))
            {
                await using var command = CreateCommand(connection, transaction);
                command.CommandText = _dialect.GetBatchMarkCompletedSql(chunk.Length, activeOnly);
                _dialect.AddParameter(command, "@CompletedAtUtc", group.Key.CompletedAt);
                _dialect.AddParameter(command, "@CompletionStatus", group.Key.Status.ToString());

                for (var i = 0; i < chunk.Length; i++)
                {
                    _dialect.AddParameter(command, Occurrence.Region[i], chunk[i].Entity.ShardRegionName);
                    _dialect.AddParameter(command, Occurrence.EntityId[i], chunk[i].Entity.EntityId);
                    _dialect.AddParameter(command, Occurrence.Key[i], chunk[i].Key.Name);
                    _dialect.AddParameter(command, Occurrence.Due[i], chunk[i].DueTimeUtc);
                }

                var updated = await command.ExecuteNonQueryAsync(cancellationToken);
                if (!activeOnly && updated != chunk.Length)
                    return false;
            }
        }

        return true;
    }

    private async Task<bool> MarkRemindersAsAwaitingAckAsync(
        DbConnection connection,
        DbTransaction? transaction,
        IReadOnlyList<AwaitingAckReminder> reminders,
        CancellationToken cancellationToken)
    {
        for (var offset = 0; offset < reminders.Count; offset += MaxRemindersPerStatusUpdate)
        {
            var count = Math.Min(MaxRemindersPerStatusUpdate, reminders.Count - offset);
            await using var command = CreateCommand(connection, transaction);
            command.CommandText = _dialect.GetBatchMarkAsAwaitingAckSql(count);

            for (var i = 0; i < count; i++)
            {
                var reminder = reminders[offset + i];
                _dialect.AddParameter(command, Occurrence.Region[i], reminder.Entity.ShardRegionName);
                _dialect.AddParameter(command, Occurrence.EntityId[i], reminder.Entity.EntityId);
                _dialect.AddParameter(command, Occurrence.Key[i], reminder.Key.Name);
                _dialect.AddParameter(command, Occurrence.Due[i], reminder.DueTimeUtc);
                _dialect.AddParameter(command, Occurrence.Delivered[i], reminder.DeliveredAt);
                _dialect.AddParameter(command, Occurrence.AckDeadline[i], reminder.AckDeadline);
            }

            var updated = await command.ExecuteNonQueryAsync(cancellationToken);
            if (updated != count)
                return false;
        }

        return true;
    }

    private DbConnection CreateConnection() => new MySqlConnection(_connectionString.Value);

    private DbCommand CreateCommand(
        DbConnection connection,
        DbTransaction? transaction)
    {
        var command = connection.CreateCommand();
        command.CommandTimeout = (int)Math.Ceiling(_settings.CommandTimeout.TotalSeconds);
        command.Transaction = transaction;
        return command;
    }

    private void BindReminderParameters(DbCommand command, int index, ScheduledReminder reminder)
    {
        var (serializerId, manifest, payload) = SerializeMessage(reminder.Message);

        _dialect.AddParameter(command, Occurrence.Region[index], reminder.Entity.ShardRegionName);
        _dialect.AddParameter(command, Occurrence.EntityId[index], reminder.Entity.EntityId);
        _dialect.AddParameter(command, Occurrence.Key[index], reminder.Key.Name);
        _dialect.AddParameter(command, Upsert.WhenUtc[index], reminder.When);
        _dialect.AddParameter(command, Occurrence.Due[index], reminder.DueTimeUtc);
        _dialect.AddParameter(command, Upsert.RepeatIntervalTicks[index], reminder.RepeatInterval?.Ticks ?? (object)DBNull.Value);
        _dialect.AddParameter(command, Upsert.SerializerId[index], serializerId);
        _dialect.AddParameter(command, Upsert.Manifest[index], manifest ?? (object)DBNull.Value);
        _dialect.AddParameter(command, Upsert.Payload[index], payload);
        _dialect.AddParameter(command, Upsert.AttemptCount[index], reminder.AttemptCount);
        _dialect.AddParameter(command, Upsert.RetryPolicy[index], (int)reminder.RetryPolicy);
        _dialect.AddParameter(command, Upsert.LastFailureReason[index], LimitFailureReason(reminder, reminder.LastFailureReason));
        _dialect.AddParameter(command, Upsert.MaxDeliveryWindowTicks[index], reminder.MaxDeliveryWindow?.Ticks ?? (object)DBNull.Value);
        _dialect.AddParameter(command, Upsert.DeliveryDeadlineUtc[index], reminder.DeliveryDeadlineUtc.HasValue ? reminder.DeliveryDeadlineUtc.Value : (object)DBNull.Value);
    }

    private (int serializerId, string? manifest, byte[] payload) SerializeMessage(object message)
    {
        var serializer = _serialization.FindSerializerFor(message);
        var manifest = Akka.Serialization.Serialization.ManifestFor(serializer, message);
        var payload = serializer.ToBinary(message);
        return (serializer.Identifier, manifest, payload);
    }

    private object DeserializeMessage(int serializerId, string? manifest, byte[] payload)
    {
        return _serialization.Deserialize(payload, serializerId, manifest ?? string.Empty);
    }

    // Resolve names once per result set. Only acknowledgement queries select ack_deadline_utc.
    private readonly struct ReminderColumns(IDataReader reader, bool includeAckDeadline = false)
    {
        public readonly int Region = reader.GetOrdinal("shard_region_name");
        public readonly int EntityId = reader.GetOrdinal("entity_id");
        public readonly int Key = reader.GetOrdinal("reminder_key");
        public readonly int When = reader.GetOrdinal("when_utc");
        public readonly int Due = reader.GetOrdinal("due_time_utc");
        public readonly int RepeatInterval = reader.GetOrdinal("repeat_interval_ticks");
        public readonly int SerializerId = reader.GetOrdinal("serializer_id");
        public readonly int Manifest = reader.GetOrdinal("manifest");
        public readonly int Payload = reader.GetOrdinal("payload");
        public readonly int AttemptCount = reader.GetOrdinal("attempt_count");
        public readonly int RetryPolicy = reader.GetOrdinal("retry_policy");
        public readonly int LastFailureReason = reader.GetOrdinal("last_failure_reason");
        public readonly int MaxWindow = reader.GetOrdinal("max_delivery_window_ticks");
        public readonly int DeliveryDeadline = reader.GetOrdinal("delivery_deadline_utc");
        public readonly int AckDeadline = includeAckDeadline ? reader.GetOrdinal("ack_deadline_utc") : -1;
    }

    private readonly record struct ReminderIdentity(
        ReminderEntity Entity,
        ReminderKey Key,
        DateTimeOffset DueTimeUtc);

    private static ReminderIdentity ReadIdentity(
        IDataReader reader, in ReminderColumns columns)
        => new(new ReminderEntity(reader.GetString(columns.Region), reader.GetString(columns.EntityId)),
            new ReminderKey(reader.GetString(columns.Key)),
            new DateTimeOffset(reader.GetInt64(columns.Due), TimeSpan.Zero));

    private ScheduledReminder ReadReminderFromReader(IDataReader reader, in ReminderColumns columns,
        in ReminderIdentity identity)
    {
        var serializerId = reader.GetInt32(columns.SerializerId);
        var manifest = reader.IsDBNull(columns.Manifest) ? null : reader.GetString(columns.Manifest);

        var payload = (byte[])reader.GetValue(columns.Payload);
        var deliveryDeadlineUtc = ReadUtc(reader, columns.DeliveryDeadline);

        object message;
        try
        {
            message = DeserializeMessage(serializerId, manifest, payload);
        }
        catch (Exception ex)
        {
            throw new UnreadablePayloadException(identity.Entity, identity.Key, identity.DueTimeUtc,
                deliveryDeadlineUtc, serializerId, manifest, ex);
        }

        return new ScheduledReminder(
            identity.Entity,
            identity.Key,
            new DateTimeOffset(reader.GetInt64(columns.When), TimeSpan.Zero),
            message,
            reader.IsDBNull(columns.RepeatInterval) ? null : TimeSpan.FromTicks(reader.GetInt64(columns.RepeatInterval)),
            reader.GetInt32(columns.AttemptCount),
            reader.IsDBNull(columns.LastFailureReason) ? null : reader.GetString(columns.LastFailureReason),
            reader.IsDBNull(columns.MaxWindow) ? null : TimeSpan.FromTicks(reader.GetInt64(columns.MaxWindow)),
            deliveryDeadlineUtc,
            identity.DueTimeUtc)
        {
            RetryPolicy = (ReminderRetryPolicy)reader.GetInt32(columns.RetryPolicy),
            AckDeadlineUtc = columns.AckDeadline >= 0 ? ReadUtc(reader, columns.AckDeadline) : null
        };
    }

    private sealed class UnreadablePayloadException(ReminderEntity entity, ReminderKey key, DateTimeOffset dueTimeUtc,
        DateTimeOffset? deliveryDeadlineUtc, int serializerId, string? manifest, Exception inner)
        : Exception($"Reminder payload could not be deserialized (serializer [{serializerId}], manifest [{manifest}]): {inner.Message}", inner)
    {
        public ReminderEntity Entity { get; } = entity;
        public ReminderKey Key { get; } = key;
        public DateTimeOffset DueTimeUtc { get; } = dueTimeUtc;
        public DateTimeOffset? DeliveryDeadlineUtc { get; } = deliveryDeadlineUtc;
    }
}
