#nullable enable

using System.Data;
using System.Data.Common;
using Akka.Actor;
using Akka.Reminders.SqlServer.Configuration;
using Akka.Reminders.SqlServer.Internal;
using Akka.Reminders.Storage;

namespace Akka.Reminders.SqlServer;

/// <summary>
/// SQL Server implementation of <see cref="IReminderStorage"/>.
/// </summary>
public sealed class SqlServerReminderStorage : IConditionalReminderMutationStorage, IConditionalReminderRetryStorage, IReminderRetryPolicyStorage, IReminderKeyLimitStorage
{
    private readonly SqlServerReminderStorageSettings _settings;
    private readonly ISqlDialect _dialect;
    private readonly Akka.Serialization.Serialization _serialization;
    private readonly ILoggingAdapter _log;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _hasRetryPolicyColumn;
    private volatile bool _initialized;

    private const string RetryPolicyUpgradeInstructions =
        "The reminder retry-policy column is missing. Existing reminders use the configured attempt limit; " +
        "UntilAcknowledged requires a schema upgrade. With AutoInitialize disabled, run the SQL script for your " +
        "database and restart the provider. Procedure: " +
        "https://github.com/akkadotnet/akka.net/blob/dev/src/contrib/reminders/docs/migrations/retry-policy/README.md";

    private const int MaxUpsertedRemindersPerStatement = 120;
    private const int MaxRemindersPerStatusUpdate = 300;
    private const int MaxKeyColumnLength = 255;
    private const int MaxClusteredKeyBytes = 900;
    private const int DueTimeBytes = 8; // DATETIME2 defaults to precision 7.
    private const int MaxCombinedKeyLength = (MaxClusteredKeyBytes - DueTimeBytes) / sizeof(char);

    public SqlServerReminderStorage(SqlServerReminderStorageSettings settings, ActorSystem system)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _settings.Validate();

        _serialization = system.Serialization;
        _log = Logging.GetLogger(system, GetType());
        _dialect = SqlServerDialect.Instance;
    }

    string? IReminderKeyLimitStorage.ValidateKey(ReminderEntity entity, ReminderKey key) => ValidateKey(entity, key);

    private static string? ValidateKey(ReminderEntity entity, ReminderKey key)
    {
        var regionLength = entity.ShardRegionName?.Length ?? 0;
        var entityIdLength = entity.EntityId?.Length ?? 0;
        var keyLength = key.Name?.Length ?? 0;
        if (regionLength > MaxKeyColumnLength || entityIdLength > MaxKeyColumnLength || keyLength > MaxKeyColumnLength)
            return $"SQL Server storage limits the shard region name, entity ID, and reminder key to {MaxKeyColumnLength} UTF-16 code units each. " +
                   $"Measured lengths were {DescribeLength("shard region name", regionLength)}, " +
                   $"{DescribeLength("entity ID", entityIdLength)}, and {DescribeLength("reminder key", keyLength)}.";

        var combinedLength = regionLength + entityIdLength + keyLength;
        if (combinedLength > MaxCombinedKeyLength)
            return $"SQL Server storage limits the shard region name, entity ID, and reminder key to {MaxCombinedKeyLength} UTF-16 code units combined. " +
                   $"Shard region name ({regionLength}) + entity ID ({entityIdLength}) + reminder key ({keyLength}) = {combinedLength} UTF-16 code units.";

        return null;

        static string DescribeLength(string field, int length)
            => length > MaxKeyColumnLength ? $"{field} ({length}, over the limit)" : $"{field} ({length})";
    }

    public async Task<ReminderProtocol.ReminderScheduled> ScheduleReminderAsync(
        ScheduledReminder reminder,
        CancellationToken cancellationToken = default)
    {
        if (ValidateKey(reminder.Entity, reminder.Key) is { } validationError)
            return new ReminderProtocol.ReminderScheduled(reminder.ToScheduleReminder(), ReminderScheduleResponseCode.InvalidKey, validationError);

        await EnsureInitializedAsync(cancellationToken);
        if (!_hasRetryPolicyColumn && reminder.RetryPolicy != ReminderRetryPolicy.UseConfiguredAttemptLimit)
            return new ReminderProtocol.ReminderScheduled(reminder.ToScheduleReminder(),
                ReminderScheduleResponseCode.Error, RetryPolicyUpgradeInstructions);

        try
        {
            await using var connection = await CreateConnectionAsync(cancellationToken);
            await connection.OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

            await using (var cancelCommand = CreateCommand(connection, transaction))
            {
                cancelCommand.CommandText = _dialect.GetCancelReminderSql(_settings.SchemaName, _settings.TableName);
                cancelCommand.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
                _dialect.AddParameter(cancelCommand, "@ShardRegionName", reminder.Entity.ShardRegionName);
                _dialect.AddParameter(cancelCommand, "@EntityId", reminder.Entity.EntityId);
                _dialect.AddParameter(cancelCommand, "@ReminderKey", reminder.Key.Name);
                _dialect.AddParameter(cancelCommand, "@CompletedAtUtc", DateTimeOffset.UtcNow.UtcDateTime);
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
        catch (Exception ex)
        {
            return new ReminderProtocol.ReminderScheduled(reminder.ToScheduleReminder(), ReminderScheduleResponseCode.Error, ex.Message);
        }
    }

    public async Task<bool> UpsertReminderOccurrencesAsync(
        IEnumerable<ScheduledReminder> reminders,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        await using var connection = await CreateConnectionAsync(cancellationToken);
        await connection.OpenAsync(cancellationToken);
        return await UpsertReminderOccurrencesAsync(connection, null, reminders, cancellationToken);
    }

    public async Task<bool> CommitReminderMutationsAsync(ReminderMutationBatch mutationBatch, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        if (mutationBatch.IsEmpty)
            return true;
        if (!_hasRetryPolicyColumn && mutationBatch.PendingUpserts.Concat(mutationBatch.PendingInserts)
                .Any(r => r.RetryPolicy != ReminderRetryPolicy.UseConfiguredAttemptLimit))
            return false;

        await using var connection = await CreateConnectionAsync(cancellationToken);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        try
        {
            if (!await UpsertReminderOccurrencesAsync(connection, transaction, mutationBatch.PendingInserts, cancellationToken, insertIfAbsent: true))
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            if (!await UpsertReminderOccurrencesAsync(connection, transaction, mutationBatch.PendingUpserts, cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            await ApplyConditionalRetriesAsync(connection, transaction, mutationBatch.ConditionalRetries, cancellationToken);

            if (!await MarkRemindersAsCompletedAsync(connection, transaction, mutationBatch.CompletedReminders, cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            if (!await MarkRemindersAsCompletedAsync(connection, transaction, mutationBatch.ActiveCompletions, cancellationToken, activeOnly: true))
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            if (!await MarkRemindersAsAwaitingAckAsync(connection, transaction, mutationBatch.AwaitingAckReminders, cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }
    }

    private async Task ApplyConditionalRetriesAsync(
        System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction transaction,
        IReadOnlyList<ConditionalReminderRetry> retries,
        CancellationToken cancellationToken)
    {
        for (var offset = 0; offset < retries.Count; offset += MaxUpsertedRemindersPerStatement)
        {
            var count = Math.Min(MaxUpsertedRemindersPerStatement, retries.Count - offset);
            await using var command = CreateCommand(connection, transaction);
            command.CommandText = _dialect.GetBatchConditionalRetriesSql(_settings.SchemaName, _settings.TableName, count);
            command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;

            for (var i = 0; i < count; i++)
            {
                var retry = retries[offset + i];
                var observed = retry.Observed;
                _dialect.AddParameter(command, $"@sr{i}", observed.Entity.ShardRegionName);
                _dialect.AddParameter(command, $"@eid{i}", observed.Entity.EntityId);
                _dialect.AddParameter(command, $"@rk{i}", observed.Key.Name);
                _dialect.AddParameter(command, $"@due{i}", observed.DueTimeUtc);
                _dialect.AddParameter(command, $"@expectedWhen{i}", observed.When.ToUniversalTime());
                _dialect.AddParameter(command, $"@expectedAttempt{i}", observed.AttemptCount);
                _dialect.AddParameter(command, $"@expectedAck{i}", (object?)observed.AckDeadlineUtc?.ToUniversalTime() ?? DBNull.Value);
                _dialect.AddParameter(command, $"@when{i}", retry.When.ToUniversalTime());
                _dialect.AddParameter(command, $"@attempt{i}", retry.AttemptCount);
                _dialect.AddParameter(command, $"@reason{i}", retry.FailureReason);
                _dialect.AddParameter(command, $"@status{i}", retry.Status.ToString());
                _dialect.AddParameter(command, $"@completed{i}", (object?)retry.CompletedAt?.ToUniversalTime() ?? DBNull.Value);
            }

            // Zero affected rows means the observed attempt changed before the write.
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private async Task<bool> UpsertReminderOccurrencesAsync(
        System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction? transaction,
        IEnumerable<ScheduledReminder> reminders,
        CancellationToken cancellationToken,
        bool insertIfAbsent = false)
    {
        var remindersList = reminders.ToList();
        if (remindersList.Count == 0)
            return true;
        if (!_hasRetryPolicyColumn && remindersList.Any(r => r.RetryPolicy != ReminderRetryPolicy.UseConfiguredAttemptLimit))
            return false;

        try
        {
            for (var offset = 0; offset < remindersList.Count; offset += MaxUpsertedRemindersPerStatement)
            {
                var chunk = remindersList.Skip(offset).Take(MaxUpsertedRemindersPerStatement).ToList();
                await using var command = CreateCommand(connection, transaction);
                command.CommandText = _dialect.GetBatchUpsertRemindersSql(_settings.SchemaName, _settings.TableName, chunk.Count, insertIfAbsent, _hasRetryPolicyColumn);
                command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;

                for (var i = 0; i < chunk.Count; i++)
                {
                    BindReminderParameters(command, i, chunk[i]);
                }

                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<PendingRemindersWithSummary> GetNextRemindersAsync(
        DateTimeOffset untilDeadline,
        DateTimeOffset now,
        ReminderBatchSize maxCount,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        var reminders = new List<ScheduledReminder>();

        await using var connection = await CreateConnectionAsync(cancellationToken);
        await connection.OpenAsync(cancellationToken);

        var unreadable = new List<CompletedReminder>();
        var skipped = 0;
        var reachedRetryBackoff = false;
        UnreadablePayloadException? firstSkipped = null;
        var seen = new HashSet<(ReminderEntity, ReminderKey, DateTimeOffset)>();

        // A live row whose payload cannot be read is skipped and stays Pending, so the page is
        // widened past such rows until it holds maxCount readable rows or no more rows are due.
        // The limit doubles each pass, and rows already seen are skipped before their payload is read.
        for (var limit = maxCount.Value; ; limit = (int)Math.Min(int.MaxValue, Math.Max(limit * 2L, (long)maxCount.Value + skipped + unreadable.Count)))
        {
            var unusable = skipped + unreadable.Count;
            var rows = 0;
            await using var command = connection.CreateCommand();
            command.CommandText = _dialect.GetSelectDueRemindersSql(_settings.SchemaName, _settings.TableName, limit, _hasRetryPolicyColumn);
            command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
            _dialect.AddParameter(command, "@UntilDeadline", untilDeadline.UtcDateTime);
            _dialect.AddParameter(command, "@Now", now.UtcDateTime);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows++;
                if (!seen.Add(ReadKeyFromReader(reader)))
                    continue;

                try
                {
                    var reminder = ReadReminderFromReader(reader);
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
            }

            if (reachedRetryBackoff || reminders.Count >= maxCount.Value || skipped + unreadable.Count == unusable || rows < limit)
                break;
        }

        if (firstSkipped is not null)
            _log.Error(firstSkipped, "Skipped [{0}] pending reminder occurrence(s) whose payload could not be deserialized; they stay Pending. First: [{1}] / [{2}] due at [{3}]",
                skipped, firstSkipped.Entity, firstSkipped.Key, firstSkipped.DueTimeUtc);

        if (unreadable.Count > 0)
            await MarkRemindersAsCompletedAsync(connection, null, unreadable, cancellationToken);

        await using var conn2 = await CreateConnectionAsync(cancellationToken);
        await conn2.OpenAsync(cancellationToken);

        long totalPending = 0;
        await using (var cmd2 = conn2.CreateCommand())
        {
            cmd2.CommandText = _dialect.GetOverviewAggregateSql(_settings.SchemaName, _settings.TableName);
            cmd2.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
            _dialect.AddParameter(cmd2, "@Now", now.UtcDateTime);
            await using var reader2 = await cmd2.ExecuteReaderAsync(cancellationToken);
            if (await reader2.ReadAsync(cancellationToken))
                totalPending = reader2.GetInt32(reader2.GetOrdinal("TotalCount"));
        }

        // Skipped rows stay Pending ahead of the rest. Leave them out of the count and the next due
        // time, or an overdue skipped row would arm an immediate tick after every fetch.
        var consumed = reminders.Count + skipped;
        var remainingCount = totalPending - consumed;
        var timeUntilNext = TimeSpan.MaxValue;

        if (remainingCount > 0)
        {
            await using var cmd3 = conn2.CreateCommand();
            cmd3.CommandText = _dialect.GetNextReminderTimeSql(_settings.SchemaName, _settings.TableName);
            cmd3.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
            _dialect.AddParameter(cmd3, "@Skip", consumed);
            _dialect.AddParameter(cmd3, "@Now", now.UtcDateTime);

            var result = await cmd3.ExecuteScalarAsync(cancellationToken);
            if (result is DateTime nextWhenUtc)
            {
                timeUntilNext = new DateTimeOffset(DateTime.SpecifyKind(nextWhenUtc, DateTimeKind.Utc)) - now;
            }
        }

        return new PendingRemindersWithSummary(reminders, new ReminderOverview
        {
            TimeUntilNext = timeUntilNext,
            TotalPendingReminders = remainingCount
        });
    }

    public async Task<bool> MarkRemindersAsCompletedAsync(
        IEnumerable<CompletedReminder> completedReminders,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        var remindersList = completedReminders.ToList();
        if (remindersList.Count == 0)
            return true;

        try
        {
            await using var connection = await CreateConnectionAsync(cancellationToken);
            await connection.OpenAsync(cancellationToken);
            return await MarkRemindersAsCompletedAsync(connection, null, completedReminders, cancellationToken);
        }
        catch
        {
            return false;
        }
    }

    public async Task<int> ExpireRemindersAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await CreateConnectionAsync(cancellationToken);
        await connection.OpenAsync(cancellationToken);

        await using var command = connection.CreateCommand();
        command.CommandText = _dialect.GetExpireRemindersSql(_settings.SchemaName, _settings.TableName);
        command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
        _dialect.AddParameter(command, "@Now", now.UtcDateTime);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<ReminderOverview> GetRemindersOverviewAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await CreateConnectionAsync(cancellationToken);
        await connection.OpenAsync(cancellationToken);

        await using var command = connection.CreateCommand();
        command.CommandText = _dialect.GetOverviewAggregateSql(_settings.SchemaName, _settings.TableName);
        command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
        _dialect.AddParameter(command, "@Now", now.UtcDateTime);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            var totalCount = reader.GetInt32(reader.GetOrdinal("TotalCount"));
            var nextWhenUtcOrdinal = reader.GetOrdinal("NextWhenUtc");
            if (totalCount == 0 || reader.IsDBNull(nextWhenUtcOrdinal))
                return ReminderOverview.Empty;

            var nextWhenUtc = reader.GetDateTime(nextWhenUtcOrdinal);
            return new ReminderOverview
            {
                TotalPendingReminders = totalCount,
                TimeUntilNext = new DateTimeOffset(DateTime.SpecifyKind(nextWhenUtc, DateTimeKind.Utc)) - now
            };
        }

        return ReminderOverview.Empty;
    }

    public async Task<bool> CleanUpCompletedRemindersAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        try
        {
            await using var connection = await CreateConnectionAsync(cancellationToken);
            await connection.OpenAsync(cancellationToken);

            await using var command = connection.CreateCommand();
            command.CommandText = _dialect.GetCleanupSql(_settings.SchemaName, _settings.TableName);
            command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
            _dialect.AddParameter(command, "@OlderThan", olderThan.UtcDateTime);
            await command.ExecuteNonQueryAsync(cancellationToken);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<ReminderProtocol.RemindersCancelled> CancelReminderAsync(ReminderEntity entity, ReminderKey key, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        try
        {
            await using var connection = await CreateConnectionAsync(cancellationToken);
            await connection.OpenAsync(cancellationToken);

            await using var command = connection.CreateCommand();
            command.CommandText = _dialect.GetCancelReminderSql(_settings.SchemaName, _settings.TableName);
            command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
            _dialect.AddParameter(command, "@ShardRegionName", entity.ShardRegionName);
            _dialect.AddParameter(command, "@EntityId", entity.EntityId);
            _dialect.AddParameter(command, "@ReminderKey", key.Name);
            _dialect.AddParameter(command, "@CompletedAtUtc", DateTimeOffset.UtcNow.UtcDateTime);
            var count = await command.ExecuteNonQueryAsync(cancellationToken);
            return count > 0
                ? new ReminderProtocol.RemindersCancelled(entity, ReminderCancelResponseCode.Success, [key])
                : new ReminderProtocol.RemindersCancelled(entity, ReminderCancelResponseCode.NotFound, []);
        }
        catch (Exception ex)
        {
            return new ReminderProtocol.RemindersCancelled(entity, ReminderCancelResponseCode.Error, [], ex.Message);
        }
    }

    public async Task<ReminderProtocol.RemindersCancelled> CancelAllRemindersForEntityAsync(ReminderEntity entity, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        try
        {
            await using var connection = await CreateConnectionAsync(cancellationToken);
            await connection.OpenAsync(cancellationToken);

            var cancelledKeys = new HashSet<ReminderKey>();
            await using (var selectCommand = connection.CreateCommand())
            {
                selectCommand.CommandText = _dialect.GetFetchRemindersSql(_settings.SchemaName, _settings.TableName, _hasRetryPolicyColumn);
                selectCommand.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
                _dialect.AddParameter(selectCommand, "@ShardRegionName", entity.ShardRegionName);
                _dialect.AddParameter(selectCommand, "@EntityId", entity.EntityId);
                _dialect.AddParameter(selectCommand, "@Now", DateTimeOffset.UtcNow.UtcDateTime);
                await using var reader = await selectCommand.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    cancelledKeys.Add(new ReminderKey(reader.GetString(reader.GetOrdinal("ReminderKey"))));
                }
            }

            if (cancelledKeys.Count == 0)
                return new ReminderProtocol.RemindersCancelled(entity, ReminderCancelResponseCode.NotFound, []);

            await using var command = connection.CreateCommand();
            command.CommandText = _dialect.GetCancelAllRemindersSql(_settings.SchemaName, _settings.TableName);
            command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
            _dialect.AddParameter(command, "@ShardRegionName", entity.ShardRegionName);
            _dialect.AddParameter(command, "@EntityId", entity.EntityId);
            _dialect.AddParameter(command, "@CompletedAtUtc", DateTimeOffset.UtcNow.UtcDateTime);
            await command.ExecuteNonQueryAsync(cancellationToken);

            return new ReminderProtocol.RemindersCancelled(entity, ReminderCancelResponseCode.Success, cancelledKeys.ToList());
        }
        catch (Exception ex)
        {
            return new ReminderProtocol.RemindersCancelled(entity, ReminderCancelResponseCode.Error, [], ex.Message);
        }
    }

    public async Task<IReadOnlyList<ScheduledReminder>> GetRemindersForEntityAsync(ReminderEntity entity, int take = 10, int skip = 0, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        var reminders = new List<ScheduledReminder>();

        await using var connection = await CreateConnectionAsync(cancellationToken);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = _dialect.GetFetchRemindersSql(_settings.SchemaName, _settings.TableName, _hasRetryPolicyColumn);
        command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
        _dialect.AddParameter(command, "@ShardRegionName", entity.ShardRegionName);
        _dialect.AddParameter(command, "@EntityId", entity.EntityId);
        _dialect.AddParameter(command, "@Now", DateTimeOffset.UtcNow.UtcDateTime);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            try
            {
                reminders.Add(ReadReminderFromReader(reader));
            }
            catch (UnreadablePayloadException ex)
            {
                _log.Error(ex, "Skipping reminder [{0}] / [{1}] due at [{2}] in listing: payload could not be deserialized", ex.Entity, ex.Key, ex.DueTimeUtc);
            }
        }

        return reminders.Skip(skip).Take(take).ToList();
    }

    public async Task<bool> MarkRemindersAsAwaitingAckAsync(IEnumerable<AwaitingAckReminder> reminders, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        var remindersList = reminders.ToList();
        if (remindersList.Count == 0)
            return true;

        try
        {
            await using var connection = await CreateConnectionAsync(cancellationToken);
            await connection.OpenAsync(cancellationToken);
            return await MarkRemindersAsAwaitingAckAsync(connection, null, reminders, cancellationToken);
        }
        catch
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<ScheduledReminder>> GetTimedOutAckRemindersAsync(DateTimeOffset now, ReminderBatchSize maxCount, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        var reminders = new List<ScheduledReminder>();
        await using var connection = await CreateConnectionAsync(cancellationToken);
        await connection.OpenAsync(cancellationToken);

        var skipped = 0;
        UnreadablePayloadException? firstSkipped = null;
        var seen = new HashSet<(ReminderEntity, ReminderKey, DateTimeOffset)>();

        // Skip rows whose payload can't be read and leave them AwaitingAck; widen the page past them,
        // as GetNextRemindersAsync does, so they can't block the other timed-out deliveries.
        for (var limit = maxCount.Value; ; limit = (int)Math.Min(int.MaxValue, Math.Max(limit * 2L, (long)maxCount.Value + skipped)))
        {
            var skippedBefore = skipped;
            var rows = 0;
            await using var command = connection.CreateCommand();
            command.CommandText = _dialect.GetTimedOutAckRemindersSql(_settings.SchemaName, _settings.TableName, limit, _hasRetryPolicyColumn);
            command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
            _dialect.AddParameter(command, "@Now", now.UtcDateTime);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows++;
                if (!seen.Add(ReadKeyFromReader(reader)))
                    continue;

                try
                {
                    reminders.Add(ReadReminderFromReader(reader, includeAckDeadline: true));
                    if (reminders.Count >= maxCount.Value)
                        break;
                }
                catch (UnreadablePayloadException ex)
                {
                    skipped++;
                    firstSkipped ??= ex;
                }
            }

            if (reminders.Count >= maxCount.Value || skipped == skippedBefore || rows < limit)
                break;
        }

        if (firstSkipped is not null)
            _log.Error(firstSkipped, "Skipped [{0}] timed-out reminder occurrence(s) whose payload could not be deserialized; they stay AwaitingAck. First: [{1}] / [{2}] due at [{3}]",
                skipped, firstSkipped.Entity, firstSkipped.Key, firstSkipped.DueTimeUtc);

        return reminders;
    }

    public async Task<ScheduledReminder?> GetAwaitingAckReminderAsync(
        ReminderEntity entity,
        ReminderKey key,
        DateTimeOffset dueTimeUtc,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await CreateConnectionAsync(cancellationToken);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT TOP (1) *
            FROM {SqlServerDialect.QualifyTableName(_settings.SchemaName, _settings.TableName)}
            WHERE ShardRegionName = @ShardRegionName
              AND EntityId = @EntityId
              AND ReminderKey = @ReminderKey
              AND DueTimeUtc = @DueTimeUtc
              AND CompletionStatus = 'AwaitingAck'
              AND IsCompleted = 0;
            """;
        command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
        _dialect.AddParameter(command, "@ShardRegionName", entity.ShardRegionName);
        _dialect.AddParameter(command, "@EntityId", entity.EntityId);
        _dialect.AddParameter(command, "@ReminderKey", key.Name);
        _dialect.AddParameter(command, "@DueTimeUtc", dueTimeUtc.ToUniversalTime().UtcDateTime);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadReminderFromReader(reader, includeAckDeadline: true) : null;
    }

    public async Task<DateTimeOffset?> GetNextAwaitingAckDeadlineAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await CreateConnectionAsync(cancellationToken);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT MIN(AckDeadlineUtc) FROM {SqlServerDialect.QualifyTableName(_settings.SchemaName, _settings.TableName)} WHERE CompletionStatus = 'AwaitingAck' AND IsCompleted = 0;";
        command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
        var result = await command.ExecuteScalarAsync(cancellationToken);

        return result is DateTime next
            ? new DateTimeOffset(DateTime.SpecifyKind(next, DateTimeKind.Utc))
            : (DateTimeOffset?)null;
    }

    public async Task<AckResult> AcknowledgeReminderAsync(ReminderEntity entity, ReminderKey key, DateTimeOffset dueTimeUtc, DateTimeOffset ackedAt, CancellationToken cancellationToken = default)
        => (await AcknowledgeRemindersAsync([new ReminderAcknowledgement(entity, key, dueTimeUtc, ackedAt)], cancellationToken))[0];

    public async Task<IReadOnlyList<AckResult>> AcknowledgeRemindersAsync(
        IEnumerable<ReminderAcknowledgement> acknowledgements,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        var acknowledgementList = acknowledgements.ToList();
        var results = new List<AckResult>(acknowledgementList.Count);

        if (acknowledgementList.Count == 0)
            return results;

        await using var connection = await CreateConnectionAsync(cancellationToken);
        await connection.OpenAsync(cancellationToken);

        for (var offset = 0; offset < acknowledgementList.Count; offset += MaxRemindersPerStatusUpdate)
        {
            var chunk = acknowledgementList.Skip(offset).Take(MaxRemindersPerStatusUpdate).ToList();
            results.AddRange(await AcknowledgeReminderChunkAsync(connection, chunk, cancellationToken));
        }

        return results;
    }

    public async Task<ReminderOccurrenceStatus?> GetReminderOccurrenceStatusAsync(
        ReminderEntity entity,
        ReminderKey key,
        DateTimeOffset dueTimeUtc,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await CreateConnectionAsync(cancellationToken);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT TOP (1) WhenUtc, AttemptCount, LastFailureReason, CompletionStatus,
                   DeliveryDeadlineUtc, DeliveredAtUtc, AckDeadlineUtc, CompletedAtUtc
            FROM {SqlServerDialect.QualifyTableName(_settings.SchemaName, _settings.TableName)}
            WHERE ShardRegionName = @ShardRegionName
              AND EntityId = @EntityId
              AND ReminderKey = @ReminderKey
              AND DueTimeUtc = @DueTimeUtc;
            """;
        command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
        _dialect.AddParameter(command, "@ShardRegionName", entity.ShardRegionName);
        _dialect.AddParameter(command, "@EntityId", entity.EntityId);
        _dialect.AddParameter(command, "@ReminderKey", key.Name);
        _dialect.AddParameter(command, "@DueTimeUtc", dueTimeUtc.ToUniversalTime().UtcDateTime);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        var statusText = reader.GetString(reader.GetOrdinal("CompletionStatus"));
        if (!Enum.TryParse<ReminderCompletionStatus>(statusText, out var completionStatus))
            throw new InvalidOperationException($"Unknown reminder completion status '{statusText}'.");

        return new ReminderOccurrenceStatus(
            entity,
            key,
            dueTimeUtc.ToUniversalTime(),
            completionStatus == ReminderCompletionStatus.Pending ? ReadUtc(reader, "WhenUtc") : null,
            reader.GetInt32(reader.GetOrdinal("AttemptCount")),
            ReadString(reader, "LastFailureReason"),
            completionStatus,
            ReadUtc(reader, "DeliveryDeadlineUtc"),
            ReadUtc(reader, "DeliveredAtUtc"),
            ReadUtc(reader, "AckDeadlineUtc"),
            ReadUtc(reader, "CompletedAtUtc"));
    }

    private static string? ReadString(IDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static DateTimeOffset? ReadUtc(IDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal)
            ? null
            : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc));
    }

    private async Task<IReadOnlyList<AckResult>> AcknowledgeReminderChunkAsync(
        System.Data.Common.DbConnection connection,
        IReadOnlyList<ReminderAcknowledgement> acknowledgements,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using var command = CreateCommand(connection, transaction);
            command.CommandText = _dialect.GetBatchAcknowledgeRemindersSql(_settings.SchemaName, _settings.TableName, acknowledgements.Count);
            command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;

            for (var i = 0; i < acknowledgements.Count; i++)
            {
                var acknowledgement = acknowledgements[i];
                _dialect.AddParameter(command, $"@sr{i}", acknowledgement.Entity.ShardRegionName);
                _dialect.AddParameter(command, $"@eid{i}", acknowledgement.Entity.EntityId);
                _dialect.AddParameter(command, $"@rk{i}", acknowledgement.Key.Name);
                _dialect.AddParameter(command, $"@due{i}", acknowledgement.DueTimeUtc.UtcDateTime);
                _dialect.AddParameter(command, $"@acked{i}", acknowledgement.AckedAt.UtcDateTime);
            }

            var updated = await command.ExecuteNonQueryAsync(cancellationToken);
            if (updated == acknowledgements.Count)
            {
                await transaction.CommitAsync(cancellationToken);
                return acknowledgements.Select(ToSuccessfulAckResult).ToList();
            }

            await transaction.RollbackAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            return acknowledgements.Select(a => new AckResult(
                a.Entity,
                a.Key,
                a.DueTimeUtc,
                ReminderAckStorageStatus.Error,
                ex.Message)).ToList();
        }

        return await AcknowledgeRemindersIndividuallyAsync(connection, acknowledgements, cancellationToken);
    }

    private async Task<IReadOnlyList<AckResult>> AcknowledgeRemindersIndividuallyAsync(
        System.Data.Common.DbConnection connection,
        IReadOnlyList<ReminderAcknowledgement> acknowledgements,
        CancellationToken cancellationToken)
    {
        var results = new List<AckResult>(acknowledgements.Count);

        foreach (var acknowledgement in acknowledgements)
        {
            try
            {
                await using var command = CreateCommand(connection, null);
                command.CommandText = _dialect.GetAcknowledgeReminderSql(_settings.SchemaName, _settings.TableName);
                command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
                _dialect.AddParameter(command, "@ShardRegionName", acknowledgement.Entity.ShardRegionName);
                _dialect.AddParameter(command, "@EntityId", acknowledgement.Entity.EntityId);
                _dialect.AddParameter(command, "@ReminderKey", acknowledgement.Key.Name);
                _dialect.AddParameter(command, "@DueTimeUtc", acknowledgement.DueTimeUtc.UtcDateTime);
                _dialect.AddParameter(command, "@AckedAtUtc", acknowledgement.AckedAt.UtcDateTime);
                var count = await command.ExecuteNonQueryAsync(cancellationToken);
                results.Add(count > 0
                    ? ToSuccessfulAckResult(acknowledgement)
                    : ToMissingAckResult(acknowledgement));
            }
            catch (Exception ex)
            {
                results.Add(new AckResult(
                    acknowledgement.Entity,
                    acknowledgement.Key,
                    acknowledgement.DueTimeUtc,
                    ReminderAckStorageStatus.Error,
                    ex.Message));
            }
        }

        return results;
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

    /// <summary>
    /// Creates an unopened connection for one storage operation. Every operation, including
    /// auto-initialization, gets its connection here: from <see cref="SqlServerReminderStorageSettings.ConnectionFactory"/>
    /// when it is set, otherwise from <see cref="SqlServerReminderStorageSettings.ConnectionString"/>.
    /// The caller opens and disposes the connection.
    /// </summary>
    private async ValueTask<DbConnection> CreateConnectionAsync(CancellationToken cancellationToken)
    {
        if (_settings.ConnectionFactory is not { } connectionFactory)
            return _dialect.CreateConnection(_settings.ConnectionString);

        return await connectionFactory(cancellationToken)
            ?? throw new InvalidOperationException(
                $"{nameof(SqlServerReminderStorageSettings)}.{nameof(SqlServerReminderStorageSettings.ConnectionFactory)} returned null.");
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
            return;

        await _initLock.WaitAsync(cancellationToken);
        try
        {
            if (_initialized)
                return;

            await using var connection = await CreateConnectionAsync(cancellationToken);
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
            if (_settings.AutoInitialize)
            {
                command.CommandText = _dialect.GetCreateTableSql(_settings.SchemaName, _settings.TableName);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            command.CommandText = "SELECT COL_LENGTH(@TableName, 'RetryPolicy');";
            _dialect.AddParameter(command, "@TableName", SqlServerDialect.QualifyTableName(_settings.SchemaName, _settings.TableName));
            var columnLength = await command.ExecuteScalarAsync(cancellationToken);
            _hasRetryPolicyColumn = columnLength is not null and not DBNull;
            if (!_hasRetryPolicyColumn)
                _log.Warning(RetryPolicyUpgradeInstructions);
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private void BindReminderParameters(System.Data.Common.DbCommand command, int index, ScheduledReminder reminder)
    {
        var (serializerId, manifest, payload) = SerializeMessage(reminder.Message);

        _dialect.AddParameter(command, $"@ShardRegionName{index}", reminder.Entity.ShardRegionName);
        _dialect.AddParameter(command, $"@EntityId{index}", reminder.Entity.EntityId);
        _dialect.AddParameter(command, $"@ReminderKey{index}", reminder.Key.Name);
        _dialect.AddParameter(command, $"@WhenUtc{index}", reminder.When.UtcDateTime);
        _dialect.AddParameter(command, $"@DueTimeUtc{index}", reminder.DueTimeUtc.UtcDateTime);
        _dialect.AddParameter(command, $"@RepeatIntervalTicks{index}", reminder.RepeatInterval?.Ticks ?? (object)DBNull.Value);
        _dialect.AddParameter(command, $"@SerializerId{index}", serializerId);
        _dialect.AddParameter(command, $"@Manifest{index}", manifest ?? (object)DBNull.Value);
        _dialect.AddParameter(command, $"@Payload{index}", payload);
        _dialect.AddParameter(command, $"@AttemptCount{index}", reminder.AttemptCount);
        if (_hasRetryPolicyColumn)
            _dialect.AddParameter(command, $"@RetryPolicy{index}", (int)reminder.RetryPolicy);
        _dialect.AddParameter(command, $"@LastFailureReason{index}", reminder.LastFailureReason ?? (object)DBNull.Value);
        _dialect.AddParameter(command, $"@MaxDeliveryWindowTicks{index}", reminder.MaxDeliveryWindow?.Ticks ?? (object)DBNull.Value);
        _dialect.AddParameter(command, $"@DeliveryDeadlineUtc{index}", reminder.DeliveryDeadlineUtc?.UtcDateTime ?? (object)DBNull.Value);
    }

    private async Task<bool> MarkRemindersAsCompletedAsync(
        System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction? transaction,
        IEnumerable<CompletedReminder> completedReminders,
        CancellationToken cancellationToken,
        bool activeOnly = false)
    {
        var remindersList = completedReminders.ToList();
        if (remindersList.Count == 0)
            return true;

        var groups = remindersList.GroupBy(r => (r.Status, r.CompletedAt));
        foreach (var group in groups)
        {
            var items = group.ToList();
            for (var offset = 0; offset < items.Count; offset += MaxRemindersPerStatusUpdate)
            {
                var chunk = items.Skip(offset).Take(MaxRemindersPerStatusUpdate).ToList();
                await using var command = CreateCommand(connection, transaction);
                command.CommandText = _dialect.GetBatchMarkCompletedSql(_settings.SchemaName, _settings.TableName, chunk.Count, activeOnly);
                command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
                _dialect.AddParameter(command, "@CompletedAtUtc", group.Key.CompletedAt.UtcDateTime);
                _dialect.AddParameter(command, "@CompletionStatus", group.Key.Status.ToString());

                for (var i = 0; i < chunk.Count; i++)
                {
                    _dialect.AddParameter(command, $"@sr{i}", chunk[i].Entity.ShardRegionName);
                    _dialect.AddParameter(command, $"@eid{i}", chunk[i].Entity.EntityId);
                    _dialect.AddParameter(command, $"@rk{i}", chunk[i].Key.Name);
                    _dialect.AddParameter(command, $"@due{i}", chunk[i].DueTimeUtc.UtcDateTime);
                }

                var updated = await command.ExecuteNonQueryAsync(cancellationToken);
                if (!activeOnly && updated != chunk.Count)
                    return false;
            }
        }

        return true;
    }

    private async Task<bool> MarkRemindersAsAwaitingAckAsync(
        System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction? transaction,
        IEnumerable<AwaitingAckReminder> reminders,
        CancellationToken cancellationToken)
    {
        var remindersList = reminders.ToList();
        if (remindersList.Count == 0)
            return true;

        for (var offset = 0; offset < remindersList.Count; offset += MaxRemindersPerStatusUpdate)
        {
            var chunk = remindersList.Skip(offset).Take(MaxRemindersPerStatusUpdate).ToList();
            await using var command = CreateCommand(connection, transaction);
            command.CommandText = _dialect.GetBatchMarkAsAwaitingAckSql(_settings.SchemaName, _settings.TableName, chunk.Count);
            command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;

            for (var i = 0; i < chunk.Count; i++)
            {
                _dialect.AddParameter(command, $"@sr{i}", chunk[i].Entity.ShardRegionName);
                _dialect.AddParameter(command, $"@eid{i}", chunk[i].Entity.EntityId);
                _dialect.AddParameter(command, $"@rk{i}", chunk[i].Key.Name);
                _dialect.AddParameter(command, $"@due{i}", chunk[i].DueTimeUtc.UtcDateTime);
                _dialect.AddParameter(command, $"@del{i}", chunk[i].DeliveredAt.UtcDateTime);
                _dialect.AddParameter(command, $"@ack{i}", chunk[i].AckDeadline.UtcDateTime);
            }

            var updated = await command.ExecuteNonQueryAsync(cancellationToken);
            if (updated != chunk.Count)
                return false;
        }

        return true;
    }

    private static System.Data.Common.DbCommand CreateCommand(
        System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction? transaction)
    {
        var command = connection.CreateCommand();
        if (transaction is not null)
            command.Transaction = transaction;
        return command;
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

    private static (ReminderEntity, ReminderKey, DateTimeOffset) ReadKeyFromReader(IDataReader reader)
        => (new ReminderEntity(reader.GetString(reader.GetOrdinal("ShardRegionName")), reader.GetString(reader.GetOrdinal("EntityId"))),
            new ReminderKey(reader.GetString(reader.GetOrdinal("ReminderKey"))),
            new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(reader.GetOrdinal("DueTimeUtc")), DateTimeKind.Utc)));

    private ScheduledReminder ReadReminderFromReader(IDataReader reader, bool includeAckDeadline = false)
    {
        var shardRegionName = reader.GetString(reader.GetOrdinal("ShardRegionName"));
        var entityId = reader.GetString(reader.GetOrdinal("EntityId"));
        var reminderKey = reader.GetString(reader.GetOrdinal("ReminderKey"));
        var whenUtc = reader.GetDateTime(reader.GetOrdinal("WhenUtc"));
        var dueTimeUtc = reader.GetDateTime(reader.GetOrdinal("DueTimeUtc"));

        var repeatIntervalTicksOrdinal = reader.GetOrdinal("RepeatIntervalTicks");
        var repeatInterval = reader.IsDBNull(repeatIntervalTicksOrdinal)
            ? (TimeSpan?)null
            : TimeSpan.FromTicks(reader.GetInt64(repeatIntervalTicksOrdinal));

        var serializerId = reader.GetInt32(reader.GetOrdinal("SerializerId"));
        var manifestOrdinal = reader.GetOrdinal("Manifest");
        var manifest = reader.IsDBNull(manifestOrdinal) ? null : reader.GetString(manifestOrdinal);
        var payload = (byte[])reader.GetValue(reader.GetOrdinal("Payload"));
        var attemptCount = reader.GetInt32(reader.GetOrdinal("AttemptCount"));

        var lastFailureReasonOrdinal = reader.GetOrdinal("LastFailureReason");
        var lastFailureReason = reader.IsDBNull(lastFailureReasonOrdinal) ? null : reader.GetString(lastFailureReasonOrdinal);

        var maxWindowOrdinal = reader.GetOrdinal("MaxDeliveryWindowTicks");
        var maxDeliveryWindow = reader.IsDBNull(maxWindowOrdinal)
            ? (TimeSpan?)null
            : TimeSpan.FromTicks(reader.GetInt64(maxWindowOrdinal));

        var deadlineOrdinal = reader.GetOrdinal("DeliveryDeadlineUtc");
        var deliveryDeadlineUtc = reader.IsDBNull(deadlineOrdinal)
            ? (DateTimeOffset?)null
            : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(deadlineOrdinal), DateTimeKind.Utc));

        object message;
        try
        {
            message = DeserializeMessage(serializerId, manifest, payload);
        }
        catch (Exception ex)
        {
            throw new UnreadablePayloadException(new ReminderEntity(shardRegionName, entityId), new ReminderKey(reminderKey),
                new DateTimeOffset(DateTime.SpecifyKind(dueTimeUtc, DateTimeKind.Utc)), deliveryDeadlineUtc, serializerId, manifest, ex);
        }

        return new ScheduledReminder(
            new ReminderEntity(shardRegionName, entityId),
            new ReminderKey(reminderKey),
            new DateTimeOffset(DateTime.SpecifyKind(whenUtc, DateTimeKind.Utc)),
            message,
            repeatInterval,
            attemptCount,
            lastFailureReason,
            maxDeliveryWindow,
            deliveryDeadlineUtc,
            new DateTimeOffset(DateTime.SpecifyKind(dueTimeUtc, DateTimeKind.Utc)))
        {
            RetryPolicy = _hasRetryPolicyColumn ? (ReminderRetryPolicy)reader.GetInt32(reader.GetOrdinal("RetryPolicy")) : default,
            AckDeadlineUtc = includeAckDeadline ? ReadUtc(reader, "AckDeadlineUtc") : null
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
