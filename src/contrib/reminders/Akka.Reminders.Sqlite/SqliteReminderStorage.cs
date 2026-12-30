#nullable enable

using System.Data;
using System.Data.Common;
using System.Globalization;
using Akka.Actor;
using Akka.Reminders.Sql.Shared;
using Akka.Reminders.Sqlite.Configuration;
using Akka.Reminders.Sqlite.Internal;
using Akka.Reminders.Storage;
using static Akka.Reminders.Sql.Shared.ReminderBatches;
using static Akka.Reminders.Sql.Shared.SqlBatchParameters.Prefixed;

namespace Akka.Reminders.Sqlite;

/// <summary>
/// SQLite implementation of <see cref="IReminderStorage"/>.
/// </summary>
public sealed class SqliteReminderStorage : IConditionalReminderMutationStorage, IConditionalReminderRetryStorage, IReminderRetryPolicyStorage, IScopedReminderStorage
{
    private SqlSchedulerScope? _scope;

    void IScopedReminderStorage.ConfigureScope(string? scope, IReadOnlyCollection<string> shardRegions)
    {
        if (_initialized || _scope != null)
            throw new InvalidOperationException("Configure a fresh storage instance per scheduler.");
        _scope = new SqlSchedulerScope(scope, shardRegions);
    }

    private readonly SqliteReminderStorageSettings _settings;
    private readonly SqliteDialect _dialect;
    private readonly MutationWriter _mutations;
    private readonly AcknowledgementWriter _acknowledgements;
    private readonly ITimeProvider _timeProvider;
    private readonly Akka.Serialization.Serialization _serialization;
    private readonly ReminderReader<SqliteValues> _reader;
    private readonly ILoggingAdapter _log;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _hasRetryPolicyColumn;
    private volatile bool _initialized;

    private const string RetryPolicyUpgradeInstructions =
        "The reminder retry-policy column is missing. Existing reminders use the configured attempt limit; " +
        "UntilAcknowledged requires a schema upgrade. With AutoInitialize disabled, run the SQL script for your " +
        "database and restart the provider. Procedure: " +
        "https://github.com/akkadotnet/akka.net/blob/dev/src/contrib/reminders/docs/migrations/retry-policy/README.md";

    private const int MaxUpsertedRemindersPerStatement = 60;
    private const int MaxRemindersPerStatusUpdate = 200;

    public SqliteReminderStorage(SqliteReminderStorageSettings settings, ActorSystem system)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _settings.Validate();

        _timeProvider = system.Scheduler;
        _serialization = system.Serialization;
        _log = Logging.GetLogger(system, GetType());
        _dialect = SqliteDialect.Instance;
        _reader = new ReminderReader<SqliteValues>(_serialization, _log,
            limit => _dialect.GetSelectDueRemindersSql(_settings.TableName, limit, _hasRetryPolicyColumn, _scope),
            limit => _dialect.GetTimedOutAckRemindersSql(_settings.TableName, limit, _hasRetryPolicyColumn, _scope),
            () => _dialect.GetOverviewAggregateSql(_settings.TableName, _scope),
            () => _dialect.GetNextReminderTimeSql(_settings.TableName, _scope),
            (command, skip) => _dialect.AddParameter(command, "@Skip", skip));
        _mutations = new MutationWriter(_log, UpsertReminderOccurrencesAsync, ApplyConditionalRetriesAsync,
            MarkRemindersAsCompletedAsync, MarkRemindersAsAwaitingAckAsync);
        _acknowledgements = new AcknowledgementWriter(MaxRemindersPerStatusUpdate, (int)settings.CommandTimeout.TotalSeconds,
            BindAcknowledgements, BindAcknowledgement, SqliteDialect.Matched);
    }

    public async Task<ReminderProtocol.ReminderScheduled> ScheduleReminderAsync(
        ScheduledReminder reminder,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        if (!_hasRetryPolicyColumn && reminder.RetryPolicy != ReminderRetryPolicy.UseConfiguredAttemptLimit)
            return new ReminderProtocol.ReminderScheduled(reminder.ToScheduleReminder(),
                ReminderScheduleResponseCode.Error, RetryPolicyUpgradeInstructions);

        try
        {
            await using var connection = _dialect.CreateConnection(_settings.ConnectionString);
            await connection.OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

            await using (var cancelCommand = CreateCommand(connection, transaction))
            {
                cancelCommand.CommandText = _dialect.GetCancelReminderSql(_settings.TableName);
                cancelCommand.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
                _dialect.AddParameter(cancelCommand, "@ShardRegionName", reminder.Entity.ShardRegionName);
                _dialect.AddParameter(cancelCommand, "@EntityId", reminder.Entity.EntityId);
                _dialect.AddParameter(cancelCommand, "@ReminderKey", reminder.Key.Name);
                _dialect.AddParameter(cancelCommand, "@CompletedAtUtc", _timeProvider.Now);
                await cancelCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            if (!await UpsertReminderOccurrencesAsync(connection, transaction, [reminder], cancellationToken))
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return new ReminderProtocol.ReminderScheduled(
                    reminder.ToScheduleReminder(),
                    ReminderScheduleResponseCode.Error,
                    "Failed to persist reminder occurrence");
            }

            await transaction.CommitAsync(cancellationToken);

            return new ReminderProtocol.ReminderScheduled(
                reminder.ToScheduleReminder(),
                ReminderScheduleResponseCode.Success);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ReminderProtocol.ReminderScheduled(
                reminder.ToScheduleReminder(),
                ReminderScheduleResponseCode.Error,
                ex.Message);
        }
    }

    public async Task<bool> UpsertReminderOccurrencesAsync(
        IEnumerable<ScheduledReminder> reminders,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        await using var connection = _dialect.CreateConnection(_settings.ConnectionString);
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

        await using var connection = _dialect.CreateConnection(_settings.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        return await _mutations.CommitAsync(connection, mutationBatch, cancellationToken);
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
            command.CommandText = _dialect.GetBatchConditionalRetriesSql(_settings.TableName, count);
            command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;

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
                _dialect.AddParameter(command, Retry.Reason[i], retry.FailureReason);
                _dialect.AddParameter(command, Retry.Status[i], retry.Status.ToString());
                _dialect.AddParameter(command, Retry.Completed[i], (object?)retry.CompletedAt?.ToUniversalTime() ?? DBNull.Value);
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
        var remindersList = AsReadOnlyList(reminders);
        if (remindersList.Count == 0)
            return true;
        if (!_hasRetryPolicyColumn && remindersList.Any(r => r.RetryPolicy != ReminderRetryPolicy.UseConfiguredAttemptLimit))
            return false;

        try
        {
            for (var offset = 0; offset < remindersList.Count; offset += MaxUpsertedRemindersPerStatement)
            {
                var count = Math.Min(MaxUpsertedRemindersPerStatement, remindersList.Count - offset);
                await using var command = CreateCommand(connection, transaction);
                _scope?.BindWrite(command);
                command.CommandText = _dialect.GetBatchUpsertRemindersSql(_settings.TableName, count, insertIfAbsent, _hasRetryPolicyColumn, _scope?.IsNamed == true);
                command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;

                for (var i = 0; i < count; i++)
                {
                    BindReminderParameters(command, i, remindersList[offset + i]);
                }

                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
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

        await using var connection = _dialect.CreateConnection(_settings.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
        _dialect.AddParameter(command, "@UntilDeadline", untilDeadline.UtcDateTime);
        _dialect.AddParameter(command, "@Now", now.UtcDateTime);
        _scope?.BindScan(command);
        var page = await _reader.ReadBatchAsync(command, ReminderScan.Due, maxCount.Value, now,
            _hasRetryPolicyColumn, cancellationToken);
        if (page.Failed is not null)
            await MarkRemindersAsCompletedAsync(connection, null, GroupCompletions(page.Failed), cancellationToken);

        return await _reader.ReadRemainingAsync(command, page, now, cancellationToken);
    }

    public async Task<bool> MarkRemindersAsCompletedAsync(
        IEnumerable<CompletedReminder> completedReminders,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        var groups = GroupCompletions(completedReminders);
        if (groups.Count == 0)
            return true;

        try
        {
            await using var connection = _dialect.CreateConnection(_settings.ConnectionString);
            await connection.OpenAsync(cancellationToken);
            return await MarkRemindersAsCompletedAsync(connection, null, groups, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
    }

    public async Task<int> ExpireRemindersAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        await using var connection = _dialect.CreateConnection(_settings.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        await using var command = connection.CreateCommand();
        _scope?.BindScan(command);
        command.CommandText = _dialect.GetExpireRemindersSql(_settings.TableName, _scope);
        command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
        _dialect.AddParameter(command, "@Now", now.UtcDateTime);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<ReminderOverview> GetRemindersOverviewAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        await using var connection = _dialect.CreateConnection(_settings.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        await using var command = connection.CreateCommand();
        _scope?.BindScan(command);
        command.CommandText = _dialect.GetOverviewAggregateSql(_settings.TableName, _scope);
        command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
        _dialect.AddParameter(command, "@Now", now.UtcDateTime);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        if (await reader.ReadAsync(cancellationToken))
        {
            var totalCount = Convert.ToInt64(reader.GetValue(reader.GetOrdinal("total_count")), CultureInfo.InvariantCulture);
            var nextWhenUtcOrdinal = reader.GetOrdinal("next_when_utc");

            if (totalCount == 0 || reader.IsDBNull(nextWhenUtcOrdinal))
                return ReminderOverview.Empty;

            var nextWhenUtc = ParseDateTimeOffset(reader.GetValue(nextWhenUtcOrdinal));
            return new ReminderOverview
            {
                TotalPendingReminders = totalCount,
                TimeUntilNext = nextWhenUtc - now
            };
        }

        return ReminderOverview.Empty;
    }

    public async Task<bool> CleanUpCompletedRemindersAsync(
        DateTimeOffset olderThan,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        try
        {
            await using var connection = _dialect.CreateConnection(_settings.ConnectionString);
            await connection.OpenAsync(cancellationToken);

            await using var command = connection.CreateCommand();
            _scope?.BindScan(command);
            command.CommandText = _dialect.GetCleanupSql(_settings.TableName, _scope);
            command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
            _dialect.AddParameter(command, "@OlderThan", olderThan.UtcDateTime);
            await command.ExecuteNonQueryAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
    }

    public async Task<ReminderProtocol.RemindersCancelled> CancelReminderAsync(
        ReminderEntity entity,
        ReminderKey key,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        try
        {
            await using var connection = _dialect.CreateConnection(_settings.ConnectionString);
            await connection.OpenAsync(cancellationToken);

            await using var command = connection.CreateCommand();
            command.CommandText = _dialect.GetCancelReminderSql(_settings.TableName);
            command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
            _dialect.AddParameter(command, "@ShardRegionName", entity.ShardRegionName);
            _dialect.AddParameter(command, "@EntityId", entity.EntityId);
            _dialect.AddParameter(command, "@ReminderKey", key.Name);
            _dialect.AddParameter(command, "@CompletedAtUtc", _timeProvider.Now);

            var count = await command.ExecuteNonQueryAsync(cancellationToken);
            return count > 0
                ? new ReminderProtocol.RemindersCancelled(entity, ReminderCancelResponseCode.Success, [key])
                : new ReminderProtocol.RemindersCancelled(entity, ReminderCancelResponseCode.NotFound, []);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ReminderProtocol.RemindersCancelled(entity, ReminderCancelResponseCode.Error, [], ex.Message);
        }
    }

    public async Task<ReminderProtocol.RemindersCancelled> CancelAllRemindersForEntityAsync(
        ReminderEntity entity,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        try
        {
            await using var connection = _dialect.CreateConnection(_settings.ConnectionString);
            await connection.OpenAsync(cancellationToken);

            var cancelledKeys = new HashSet<ReminderKey>();

            await using (var selectCommand = connection.CreateCommand())
            {
                selectCommand.CommandText = _dialect.GetFetchRemindersSql(_settings.TableName, _hasRetryPolicyColumn, paged: false);
                selectCommand.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
                _dialect.AddParameter(selectCommand, "@ShardRegionName", entity.ShardRegionName);
                _dialect.AddParameter(selectCommand, "@EntityId", entity.EntityId);
                _dialect.AddParameter(selectCommand, "@Now", _timeProvider.Now);

                await using var reader = await selectCommand.ExecuteReaderAsync(cancellationToken);
                var keyOrdinal = reader.GetOrdinal("reminder_key");
                while (await reader.ReadAsync(cancellationToken))
                {
                    cancelledKeys.Add(new ReminderKey(reader.GetString(keyOrdinal)));
                }
            }

            if (cancelledKeys.Count == 0)
            {
                return new ReminderProtocol.RemindersCancelled(entity, ReminderCancelResponseCode.NotFound, []);
            }

            await using var command = connection.CreateCommand();
            command.CommandText = _dialect.GetCancelAllRemindersSql(_settings.TableName);
            command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
            _dialect.AddParameter(command, "@ShardRegionName", entity.ShardRegionName);
            _dialect.AddParameter(command, "@EntityId", entity.EntityId);
            _dialect.AddParameter(command, "@CompletedAtUtc", _timeProvider.Now);
            await command.ExecuteNonQueryAsync(cancellationToken);

            return new ReminderProtocol.RemindersCancelled(entity, ReminderCancelResponseCode.Success, cancelledKeys.ToList());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ReminderProtocol.RemindersCancelled(entity, ReminderCancelResponseCode.Error, [], ex.Message);
        }
    }

    public async Task<IReadOnlyList<ScheduledReminder>> GetRemindersForEntityAsync(
        ReminderEntity entity,
        int take = 10,
        int skip = 0,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        if (take <= 0)
            return [];

        await using var connection = _dialect.CreateConnection(_settings.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        await using var command = connection.CreateCommand();
        command.CommandText = _dialect.GetFetchRemindersSql(_settings.TableName, _hasRetryPolicyColumn);
        command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
        _dialect.AddParameter(command, "@ShardRegionName", entity.ShardRegionName);
        _dialect.AddParameter(command, "@EntityId", entity.EntityId);
        _dialect.AddParameter(command, "@Now", _timeProvider.Now);

        return await _reader.ReadListingAsync(command, take, skip, _hasRetryPolicyColumn, cancellationToken);
    }

    public async Task<bool> MarkRemindersAsAwaitingAckAsync(
        IEnumerable<AwaitingAckReminder> reminders,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        var remindersList = AsReadOnlyList(reminders);
        if (remindersList.Count == 0)
            return true;

        try
        {
            await using var connection = _dialect.CreateConnection(_settings.ConnectionString);
            await connection.OpenAsync(cancellationToken);
            return await MarkRemindersAsAwaitingAckAsync(connection, null, remindersList, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
    }

    public async Task<IReadOnlyList<ScheduledReminder>> GetTimedOutAckRemindersAsync(
        DateTimeOffset now,
        ReminderBatchSize maxCount,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        await using var connection = _dialect.CreateConnection(_settings.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
        _dialect.AddParameter(command, "@Now", now.UtcDateTime);
        _scope?.BindScan(command);
        var page = await _reader.ReadBatchAsync(command, ReminderScan.TimedOut, maxCount.Value, now,
            _hasRetryPolicyColumn, cancellationToken);
        return page.Reminders;
    }

    public async Task<ScheduledReminder?> GetAwaitingAckReminderAsync(
        ReminderEntity entity,
        ReminderKey key,
        DateTimeOffset dueTimeUtc,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = _dialect.CreateConnection(_settings.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT *
            FROM {SqliteDialect.QuoteIdentifier(_settings.TableName)}
            WHERE shard_region_name = @ShardRegionName
              AND entity_id = @EntityId
              AND reminder_key = @ReminderKey
              AND due_time_utc = @DueTimeUtc
              AND completion_status = 'AwaitingAck'
              AND is_completed = 0
            LIMIT 1;
            """;
        command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
        _dialect.AddParameter(command, "@ShardRegionName", entity.ShardRegionName);
        _dialect.AddParameter(command, "@EntityId", entity.EntityId);
        _dialect.AddParameter(command, "@ReminderKey", key.Name);
        _dialect.AddParameter(command, "@DueTimeUtc", dueTimeUtc.ToUniversalTime().UtcDateTime);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        return _reader.ReadAwaitingAck(reader, _hasRetryPolicyColumn);
    }

    public async Task<DateTimeOffset?> GetNextAwaitingAckDeadlineAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        await using var connection = _dialect.CreateConnection(_settings.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        await using var command = connection.CreateCommand();
        _scope?.BindScan(command);
        command.CommandText = $"SELECT MIN(ack_deadline_utc) FROM {SqliteDialect.QuoteIdentifier(_settings.TableName)} WHERE {_scope?.Predicate}completion_status = 'AwaitingAck' AND is_completed = 0;";
        command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is null || result == DBNull.Value ? null : ParseDateTimeOffset(result);
    }

    public async Task<AckResult> AcknowledgeReminderAsync(
        ReminderEntity entity,
        ReminderKey key,
        DateTimeOffset dueTimeUtc,
        DateTimeOffset ackedAt,
        CancellationToken cancellationToken = default)
        => (await AcknowledgeRemindersAsync([new ReminderAcknowledgement(entity, key, dueTimeUtc, ackedAt)], cancellationToken))[0];

    public async Task<IReadOnlyList<AckResult>> AcknowledgeRemindersAsync(
        IEnumerable<ReminderAcknowledgement> acknowledgements,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        var rows = AsReadOnlyList(acknowledgements);
        if (rows.Count == 0)
            return [];

        await using var connection = _dialect.CreateConnection(_settings.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        return await _acknowledgements.WriteAsync(connection, rows, cancellationToken);
    }

    public async Task<ReminderOccurrenceStatus?> GetReminderOccurrenceStatusAsync(
        ReminderEntity entity,
        ReminderKey key,
        DateTimeOffset dueTimeUtc,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = _dialect.CreateConnection(_settings.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT when_utc, attempt_count, last_failure_reason, completion_status,
                   delivery_deadline_utc, delivered_at_utc, ack_deadline_utc, completed_at_utc
            FROM {SqliteDialect.QuoteIdentifier(_settings.TableName)}
            WHERE shard_region_name = @ShardRegionName
              AND entity_id = @EntityId
              AND reminder_key = @ReminderKey
              AND due_time_utc = @DueTimeUtc
            LIMIT 1;
            """;
        command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
        _dialect.AddParameter(command, "@ShardRegionName", entity.ShardRegionName);
        _dialect.AddParameter(command, "@EntityId", entity.EntityId);
        _dialect.AddParameter(command, "@ReminderKey", key.Name);
        _dialect.AddParameter(command, "@DueTimeUtc", dueTimeUtc.ToUniversalTime().UtcDateTime);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        return ReadOccurrenceStatus(reader, entity, key, dueTimeUtc);
    }

    private static ReminderOccurrenceStatus ReadOccurrenceStatus(
        IDataReader reader,
        ReminderEntity entity,
        ReminderKey key,
        DateTimeOffset dueTimeUtc)
    {
        var statusText = reader.GetString(reader.GetOrdinal("completion_status"));
        if (!Enum.TryParse<ReminderCompletionStatus>(statusText, out var completionStatus))
            throw new InvalidOperationException($"Unknown reminder completion status '{statusText}'.");

        return new ReminderOccurrenceStatus(
            entity,
            key,
            dueTimeUtc.ToUniversalTime(),
            completionStatus == ReminderCompletionStatus.Pending
                ? ParseDateTimeOffset(reader.GetValue(reader.GetOrdinal("when_utc")))
                : null,
            Convert.ToInt32(reader.GetValue(reader.GetOrdinal("attempt_count")), CultureInfo.InvariantCulture),
            ReadNullableString(reader, "last_failure_reason"),
            completionStatus,
            ReadNullableDateTimeOffset(reader, "delivery_deadline_utc"),
            ReadNullableDateTimeOffset(reader, "delivered_at_utc"),
            ReadNullableDateTimeOffset(reader, "ack_deadline_utc"),
            ReadNullableDateTimeOffset(reader, "completed_at_utc"));
    }

    private static string? ReadNullableString(IDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static DateTimeOffset? ReadNullableDateTimeOffset(IDataReader reader, string name)
        => ReminderReader<SqliteValues>.ReadNullableTimestamp(reader, reader.GetOrdinal(name));

    private void BindAcknowledgements(DbCommand command, IReadOnlyList<ReminderAcknowledgement> acknowledgements,
        int offset, int count)
    {
        command.CommandText = _dialect.GetBatchAcknowledgeRemindersSql(_settings.TableName, count);
        BindAcknowledgementParameters(command, acknowledgements, offset, count);
    }

    internal void BindAcknowledgementParameters(DbCommand command, IReadOnlyList<ReminderAcknowledgement> acknowledgements,
        int offset, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var acknowledgement = acknowledgements[offset + i];
            _dialect.AddParameter(command, Occurrence.Region[i], acknowledgement.Entity.ShardRegionName);
            _dialect.AddParameter(command, Occurrence.EntityId[i], acknowledgement.Entity.EntityId);
            _dialect.AddParameter(command, Occurrence.Key[i], acknowledgement.Key.Name);
            _dialect.AddParameter(command, Occurrence.Due[i], acknowledgement.DueTimeUtc.UtcDateTime);
            _dialect.AddParameter(command, Occurrence.Acked[i], acknowledgement.AckedAt.UtcDateTime);
        }
    }

    private void BindAcknowledgement(DbCommand command, ReminderAcknowledgement acknowledgement)
    {
        command.CommandText = _dialect.GetAcknowledgeReminderSql(_settings.TableName);

        _dialect.AddParameter(command, "@ShardRegionName", acknowledgement.Entity.ShardRegionName);
        _dialect.AddParameter(command, "@EntityId", acknowledgement.Entity.EntityId);
        _dialect.AddParameter(command, "@ReminderKey", acknowledgement.Key.Name);
        _dialect.AddParameter(command, "@DueTimeUtc", acknowledgement.DueTimeUtc.UtcDateTime);
        _dialect.AddParameter(command, "@AckedAtUtc", acknowledgement.AckedAt.UtcDateTime);
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_initialized)
            return;

        await _initLock.WaitAsync(cancellationToken);
        try
        {
            if (_initialized)
                return;

            await using var connection = _dialect.CreateConnection(_settings.ConnectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
            if (_settings.AutoInitialize)
            {
                command.CommandText = _dialect.GetCreateTableSql(_settings.TableName);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            await using var transaction = ((Microsoft.Data.Sqlite.SqliteConnection)connection).BeginTransaction(deferred: !_settings.AutoInitialize);
            command.Transaction = transaction;
            var tableName = SqliteDialect.QuoteIdentifier(_settings.TableName);
            command.CommandText = $"PRAGMA table_info({tableName});";
            var hasScope = false;
            var hasRetryPolicyColumn = false;
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    var column = reader.GetString(1);
                    hasRetryPolicyColumn |= column.Equals("retry_policy", StringComparison.OrdinalIgnoreCase);
                    hasScope |= column.Equals("scope", StringComparison.OrdinalIgnoreCase);
                }
            }
            if (!hasRetryPolicyColumn && _settings.AutoInitialize)
            {
                command.CommandText = $"ALTER TABLE {tableName} ADD COLUMN retry_policy INTEGER NOT NULL DEFAULT 0;";
                await command.ExecuteNonQueryAsync(cancellationToken);
                hasRetryPolicyColumn = true;
            }
            if (_settings.AutoInitialize)
            {
                if (!hasScope)
                {
                    command.CommandText = $"ALTER TABLE {tableName} ADD COLUMN scope TEXT NULL;";
                    await command.ExecuteNonQueryAsync(cancellationToken);
                    hasScope = true;
                }
                var index = SqliteDialect.QuoteIdentifier($"ix_{_settings.TableName}_scope_due");
                command.CommandText = $"""
                    CREATE INDEX IF NOT EXISTS {index} ON {tableName} (scope, when_utc)
                    WHERE is_completed = 0 AND completion_status = 'Pending';
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
            _scope = SqlSchedulerScope.Resolve(_scope, hasScope);
            _hasRetryPolicyColumn = hasRetryPolicyColumn;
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
        var (serializerId, manifest, payload) = ReminderPayload.Serialize(_serialization, reminder.Message);

        _dialect.AddParameter(command, Occurrence.Region[index], reminder.Entity.ShardRegionName);
        _dialect.AddParameter(command, Occurrence.EntityId[index], reminder.Entity.EntityId);
        _dialect.AddParameter(command, Occurrence.Key[index], reminder.Key.Name);
        _dialect.AddParameter(command, Upsert.WhenUtc[index], reminder.When.UtcDateTime);
        _dialect.AddParameter(command, Occurrence.Due[index], reminder.DueTimeUtc.UtcDateTime);
        _dialect.AddParameter(command, Upsert.RepeatIntervalTicks[index], reminder.RepeatInterval?.Ticks ?? (object)DBNull.Value);
        _dialect.AddParameter(command, Upsert.SerializerId[index], serializerId);
        _dialect.AddParameter(command, Upsert.Manifest[index], manifest ?? (object)DBNull.Value);
        _dialect.AddParameter(command, Upsert.Payload[index], payload);
        _dialect.AddParameter(command, Upsert.AttemptCount[index], reminder.AttemptCount);
        if (_hasRetryPolicyColumn)
            _dialect.AddParameter(command, Upsert.RetryPolicy[index], (int)reminder.RetryPolicy);
        _dialect.AddParameter(command, Upsert.LastFailureReason[index], reminder.LastFailureReason ?? (object)DBNull.Value);
        _dialect.AddParameter(command, Upsert.MaxDeliveryWindowTicks[index], reminder.MaxDeliveryWindow?.Ticks ?? (object)DBNull.Value);
        _dialect.AddParameter(command, Upsert.DeliveryDeadlineUtc[index], reminder.DeliveryDeadlineUtc?.UtcDateTime ?? (object)DBNull.Value);
    }

    private async Task<bool> MarkRemindersAsCompletedAsync(
        System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction? transaction,
        ILookup<(ReminderCompletionStatus Status, DateTimeOffset CompletedAt), CompletedReminder> groups,
        CancellationToken cancellationToken,
        bool activeOnly = false)
    {
        foreach (var group in groups)
        {
            foreach (var chunk in group.Chunk(MaxRemindersPerStatusUpdate))
            {
                await using var command = CreateCommand(connection, transaction);
                command.CommandText = _dialect.GetBatchMarkCompletedSql(_settings.TableName, chunk.Length, activeOnly);
                command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;
                _dialect.AddParameter(command, "@CompletedAtUtc", group.Key.CompletedAt.UtcDateTime);
                _dialect.AddParameter(command, "@CompletionStatus", group.Key.Status.ToString());

                for (var i = 0; i < chunk.Length; i++)
                {
                    _dialect.AddParameter(command, Occurrence.Region[i], chunk[i].Entity.ShardRegionName);
                    _dialect.AddParameter(command, Occurrence.EntityId[i], chunk[i].Entity.EntityId);
                    _dialect.AddParameter(command, Occurrence.Key[i], chunk[i].Key.Name);
                    _dialect.AddParameter(command, Occurrence.Due[i], chunk[i].DueTimeUtc.UtcDateTime);
                }

                var updated = await command.ExecuteNonQueryAsync(cancellationToken);
                if (!activeOnly && !SqliteDialect.Matched(updated, chunk.Length))
                    return false;
            }
        }

        return true;
    }

    private async Task<bool> MarkRemindersAsAwaitingAckAsync(
        System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction? transaction,
        IReadOnlyList<AwaitingAckReminder> reminders,
        CancellationToken cancellationToken)
    {
        for (var offset = 0; offset < reminders.Count; offset += MaxRemindersPerStatusUpdate)
        {
            var count = Math.Min(MaxRemindersPerStatusUpdate, reminders.Count - offset);
            await using var command = CreateCommand(connection, transaction);
            command.CommandText = _dialect.GetBatchMarkAsAwaitingAckSql(_settings.TableName, count);
            command.CommandTimeout = (int)_settings.CommandTimeout.TotalSeconds;

            for (var i = 0; i < count; i++)
            {
                var reminder = reminders[offset + i];
                _dialect.AddParameter(command, Occurrence.Region[i], reminder.Entity.ShardRegionName);
                _dialect.AddParameter(command, Occurrence.EntityId[i], reminder.Entity.EntityId);
                _dialect.AddParameter(command, Occurrence.Key[i], reminder.Key.Name);
                _dialect.AddParameter(command, Occurrence.Due[i], reminder.DueTimeUtc.UtcDateTime);
                _dialect.AddParameter(command, Occurrence.Delivered[i], reminder.DeliveredAt.UtcDateTime);
                _dialect.AddParameter(command, Occurrence.AckDeadline[i], reminder.AckDeadline.UtcDateTime);
            }

            var updated = await command.ExecuteNonQueryAsync(cancellationToken);
            if (!SqliteDialect.Matched(updated, count))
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

    private static DateTimeOffset ParseDateTimeOffset(object value)
    {
        return value switch
        {
            DateTimeOffset dto => dto,
            DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
            string s => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            _ => throw new InvalidOperationException($"Unexpected datetime value type '{value.GetType()}'.")
        };
    }

    private readonly struct SqliteValues : IReminderValues
    {
        public static DateTimeOffset ReadTimestamp(IDataRecord reader, int ordinal)
            => ParseDateTimeOffset(reader.GetValue(ordinal));

        public static int ReadInt32(IDataRecord reader, int ordinal)
            => Convert.ToInt32(reader.GetValue(ordinal), CultureInfo.InvariantCulture);

        public static long ReadInt64(IDataRecord reader, int ordinal)
            => Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    }
}
