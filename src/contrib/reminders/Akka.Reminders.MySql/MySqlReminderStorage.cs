#nullable enable

using System.Data;
using System.Data.Common;
using System.Text;
using Akka.Actor;
using Akka.Reminders.MySql.Configuration;
using Akka.Reminders.MySql.Internal;
using Akka.Reminders.Sql.Shared;
using Akka.Reminders.Storage;
using MySqlConnector;
using static Akka.Reminders.Sql.Shared.ReminderBatches;
using static Akka.Reminders.Sql.Shared.SqlBatchParameters;
using static Akka.Reminders.Sql.Shared.SqlBatchParameters.Unprefixed;

namespace Akka.Reminders.MySql;

/// <summary>
/// MySQL implementation of <see cref="IReminderStorage"/>.
/// </summary>
public sealed class MySqlReminderStorage : IConditionalReminderMutationStorage, IConditionalReminderRetryStorage, IReminderRetryPolicyStorage, IReminderKeyLimitStorage, IScopedReminderStorage, IDistributedReminderStorage
{
    void IDistributedReminderStorage.EnableDistributedWrites()
    {
        if (_initialized)
            throw new InvalidOperationException("Enable distributed writes before using the store.");
    }

    private SqlSchedulerScope? _configuredScope;
    private SqlSchedulerScope Scope => _configuredScope ?? SqlSchedulerScope.UnprefixedDefault;

    void IScopedReminderStorage.ConfigureScope(string? scope, IReadOnlyCollection<string> shardRegions)
    {
        if (_initialized || _configuredScope != null)
            throw new InvalidOperationException("Configure a fresh storage instance per scheduler.");
        _configuredScope = new SqlSchedulerScope(scope, shardRegions, bindWithoutPrefix: true);
    }

    private readonly MySqlReminderStorageSettings _settings;
    private readonly MySqlDialect _dialect;
    private readonly Lazy<string> _connectionString;
    private readonly MutationWriter _mutations;
    private readonly AcknowledgementWriter _acknowledgements;
    private readonly ITimeProvider _timeProvider;
    private readonly Akka.Serialization.Serialization _serialization;
    private readonly ReminderReader<MySqlValues> _reader;
    private readonly ILoggingAdapter _log;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _initialized;

    /// <summary>Creates reminder storage using the actor system's serializers.</summary>
    public MySqlReminderStorage(MySqlReminderStorageSettings settings, ActorSystem system)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _settings.Validate();

        _timeProvider = system.Scheduler;
        _serialization = system.Serialization;
        _log = Logging.GetLogger(system, GetType());
        _dialect = new MySqlDialect(settings.TableName);
        _reader = new ReminderReader<MySqlValues>(_serialization, _log,
            limit => _dialect.GetSelectDueRemindersSql(limit, Scope),
            limit => _dialect.GetTimedOutAckRemindersSql(limit, Scope),
            () => _dialect.GetOverviewAggregateSql(Scope),
            () => _dialect.GetNextReminderTimeSql(Scope),
            (command, skip) => _dialect.AddParameter(command, "@Skip", skip));
        _mutations = new MutationWriter(_log, UpsertReminderOccurrencesAsync, ApplyConditionalRetriesAsync,
            MarkRemindersAsCompletedAsync, MarkRemindersAsAwaitingAckAsync);
        _acknowledgements = new AcknowledgementWriter(MaxRemindersPerStatusUpdate, (int)Math.Ceiling(settings.CommandTimeout.TotalSeconds),
            BindAcknowledgements, BindAcknowledgement, MySqlDialect.Matched);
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
        => ReminderKeyLimits.ValidateCharacters("MySQL", entity, key);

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

            return new ReminderProtocol.ReminderScheduled(reminder.ToScheduleReminder(), ReminderScheduleResponseCode.Success);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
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
        return await _mutations.CommitAsync(connection, mutationBatch, cancellationToken);
    }

    private async Task<bool> ApplyConditionalRetriesAsync(
        DbConnection connection,
        DbTransaction transaction,
        IReadOnlyList<ConditionalReminderRetry> retries,
        CancellationToken cancellationToken)
    {
        for (var offset = 0; offset < retries.Count;)
        {
            var (count, guard, requireMatch) = NextRetryBatch(retries, offset, MaxUpsertedRemindersPerStatement);
            await using var command = CreateCommand(connection, transaction);
            command.CommandText = _dialect.GetBatchConditionalRetriesSql(count, guard);

            for (var i = 0; i < count; i++)
            {
                var retry = retries[offset + i];
                var observed = retry.Observed;
                _dialect.AddParameter(command, Occurrence.Region[i], observed.Entity.ShardRegionName);
                _dialect.AddParameter(command, Occurrence.EntityId[i], observed.Entity.EntityId);
                _dialect.AddParameter(command, Occurrence.Key[i], observed.Key.Name);
                _dialect.AddParameter(command, Occurrence.Due[i], observed.DueTimeUtc);
                if (BatchSql.UsesRevision(guard))
                    _dialect.AddParameter(command, Occurrence.Revision[i], observed.Revision!.Value);
                else
                {
                    _dialect.AddParameter(command, Retry.ExpectedWhen[i], observed.When.ToUniversalTime());
                    _dialect.AddParameter(command, Retry.ExpectedAttempt[i], observed.AttemptCount);
                    _dialect.AddParameter(command, Retry.ExpectedAck[i], (object?)observed.AckDeadlineUtc?.ToUniversalTime() ?? DBNull.Value);
                }
                _dialect.AddParameter(command, Retry.When[i], retry.When.ToUniversalTime());
                _dialect.AddParameter(command, Retry.Attempt[i], retry.AttemptCount);
                _dialect.AddParameter(command, Retry.Reason[i], LimitFailureReason(observed, retry.FailureReason));
                _dialect.AddParameter(command, Retry.Status[i], retry.Status.ToString());
                _dialect.AddParameter(command, Retry.Completed[i], (object?)retry.CompletedAt?.ToUniversalTime() ?? DBNull.Value);
            }

            // A stale pending retry must also roll back its successor. Ack retries remain conditional no-ops.
            var updated = await command.ExecuteNonQueryAsync(cancellationToken);
            if (requireMatch && updated != count)
                return false;
            offset += count;
        }

        return true;
    }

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
                Scope.BindInsert(command);
                command.CommandText = _dialect.GetBatchUpsertRemindersSql(count, insertIfAbsent);

                for (var i = 0; i < count; i++)
                {
                    BindReminderParameters(command, i, reminders[offset + i]);
                }

                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            return true;
        }
        catch (Exception ex) when (transaction is null && ex is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _log.Error(ex, "MySQL reminder operation failed");
            return false;
        }
    }

    /// <inheritdoc/>
    public async Task<PendingRemindersWithSummary> GetNextRemindersAsync(DateTimeOffset untilDeadline, DateTimeOffset now, ReminderBatchSize maxCount, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = CreateCommand(connection, null);
        _dialect.AddParameter(command, "@UntilDeadline", untilDeadline);
        _dialect.AddParameter(command, "@Now", now);
        Scope.Bind(command);
        var page = await _reader.ReadBatchAsync(command, ReminderScan.Due, maxCount.Value, now, cancellationToken);
        if (page.Failed is not null)
            await MarkRemindersAsCompletedAsync(connection, null, GroupCompletions(page.Failed), cancellationToken);

        return await _reader.ReadRemainingAsync(command, page, now, cancellationToken);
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
            cancellationToken.ThrowIfCancellationRequested();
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
        Scope.Bind(command);
        command.CommandText = _dialect.GetExpireRemindersSql(Scope);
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
        Scope.Bind(command);
        command.CommandText = _dialect.GetOverviewAggregateSql(Scope);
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
            Scope.Bind(command);
            command.CommandText = _dialect.GetCleanupSql(Scope);
            _dialect.AddParameter(command, "@OlderThan", olderThan);
            await command.ExecuteNonQueryAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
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
                var keyOrdinal = reader.GetOrdinal("reminder_key");
                while (await reader.ReadAsync(cancellationToken))
                {
                    cancelledKeys.Add(new ReminderKey(reader.GetString(keyOrdinal)));
                }
            }

            if (cancelledKeys.Count == 0)
                return new ReminderProtocol.RemindersCancelled(entity, ReminderCancelResponseCode.NotFound, []);

            await using var command = CreateCommand(connection, transaction);
            command.CommandText = _dialect.GetCancelAllRemindersSql();
            _dialect.AddParameter(command, "@ShardRegionName", entity.ShardRegionName);
            _dialect.AddParameter(command, "@EntityId", entity.EntityId);
            _dialect.AddParameter(command, "@CompletedAtUtc", _timeProvider.Now);
            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return new ReminderProtocol.RemindersCancelled(entity, ReminderCancelResponseCode.Success, cancelledKeys.ToList());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ReminderProtocol.RemindersCancelled(entity, ReminderCancelResponseCode.Error, [], ex.Message);
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ScheduledReminder>> GetRemindersForEntityAsync(ReminderEntity entity, int take = 10, int skip = 0, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        if (take <= 0)
            return [];

        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = CreateCommand(connection, null);
        command.CommandText = _dialect.GetFetchRemindersSql();
        _dialect.AddParameter(command, "@ShardRegionName", entity.ShardRegionName);
        _dialect.AddParameter(command, "@EntityId", entity.EntityId);
        _dialect.AddParameter(command, "@Now", _timeProvider.Now);

        return await _reader.ReadListingAsync(command, take, skip, cancellationToken);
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
            cancellationToken.ThrowIfCancellationRequested();
            _log.Error(ex, "MySQL reminder operation failed");
            return false;
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ScheduledReminder>> GetTimedOutAckRemindersAsync(DateTimeOffset now, ReminderBatchSize maxCount, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = CreateCommand(connection, null);
        _dialect.AddParameter(command, "@Now", now);
        Scope.Bind(command);
        var page = await _reader.ReadBatchAsync(command, ReminderScan.TimedOut, maxCount.Value, now, cancellationToken);
        return page.Reminders;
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

        return _reader.ReadAwaitingAck(reader);
    }

    /// <inheritdoc/>
    public async Task<DateTimeOffset?> GetNextAwaitingAckDeadlineAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = CreateCommand(connection, null);
        Scope.Bind(command);
        command.CommandText = $"SELECT MIN(ack_deadline_utc) FROM {_dialect.Table} WHERE {Scope.Predicate}completion_status = 'AwaitingAck' AND is_completed = FALSE;";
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
        var rows = AsReadOnlyList(acknowledgements);
        if (rows.Count == 0)
            return [];

        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        return await _acknowledgements.WriteAsync(connection, rows, cancellationToken);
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
        => ReminderReader<MySqlValues>.ReadNullableTimestamp(reader, reader.GetOrdinal(name));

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

            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken);
            await using var command = CreateCommand(connection, null);
            if (_settings.AutoInitialize)
            {
                command.CommandText = _dialect.GetCreateTableSql();
                await command.ExecuteNonQueryAsync(cancellationToken);

                command.CommandText = ColumnProbe;
                _dialect.AddParameter(command, "@TableName", _settings.TableName);
                bool hasRetryPolicy, hasScope, hasRevision;
                await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
                {
                    if (!await reader.ReadAsync(cancellationToken))
                        throw new InvalidOperationException("The reminder schema probe returned no result.");
                    hasRetryPolicy = reader.GetInt64(reader.GetOrdinal("retry_policy")) > 0;
                    hasScope = reader.GetInt64(reader.GetOrdinal("scope")) > 0;
                    hasRevision = reader.GetInt64(reader.GetOrdinal("revision")) > 0;
                }

                if (!hasRetryPolicy)
                    await AddColumnAsync(command, "retry_policy", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
                if (!hasScope)
                {
                    await AddColumnAsync(command, "scope", """
                        VARCHAR(255) NOT NULL DEFAULT 'default',
                        ADD INDEX ix_scope_due (scope, is_completed, completion_status, when_utc)
                        """, cancellationToken);
                }
                if (!hasRevision)
                    await AddColumnAsync(command, "revision", "BIGINT NOT NULL DEFAULT 0", cancellationToken);
            }
            else
            {
                await ReminderTableSchema.ValidateAsync(command, _dialect.Table, cancellationToken);
            }
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private const string ColumnProbe = """
        SELECT COUNT(CASE WHEN column_name = 'retry_policy' THEN 1 END) AS `retry_policy`,
               COUNT(CASE WHEN column_name = 'scope' THEN 1 END) AS `scope`,
               COUNT(CASE WHEN column_name = 'revision' THEN 1 END) AS `revision`
        FROM information_schema.columns
        WHERE table_schema = DATABASE() AND table_name = @TableName;
        """;

    private async Task AddColumnAsync(DbCommand command, string column, string definition, CancellationToken ct)
    {
        command.CommandText = $"ALTER TABLE {_dialect.Table} ADD COLUMN `{column}` {definition};";
        try
        {
            await command.ExecuteNonQueryAsync(ct);
        }
        catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.DuplicateFieldName)
        {
            // Another scheduler may have added the column after our first probe.
            command.CommandText = ColumnProbe;
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct) || reader.GetInt64(reader.GetOrdinal(column)) == 0)
                throw;
        }
    }

    private void BindAcknowledgements(DbCommand command, IReadOnlyList<ReminderAcknowledgement> acknowledgements,
        int offset, int count)
    {
        command.CommandText = _dialect.GetBatchAcknowledgeRemindersSql(count);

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
            _dialect.AddParameter(command, Occurrence.Due[i], acknowledgement.DueTimeUtc);
            _dialect.AddParameter(command, Occurrence.Acked[i], acknowledgement.AckedAt);
        }
    }

    private void BindAcknowledgement(DbCommand command, ReminderAcknowledgement acknowledgement)
    {
        command.CommandText = _dialect.GetAcknowledgeReminderSql();
        _dialect.AddParameter(command, "@ShardRegionName", acknowledgement.Entity.ShardRegionName);
        _dialect.AddParameter(command, "@EntityId", acknowledgement.Entity.EntityId);
        _dialect.AddParameter(command, "@ReminderKey", acknowledgement.Key.Name);
        _dialect.AddParameter(command, "@DueTimeUtc", acknowledgement.DueTimeUtc);
        _dialect.AddParameter(command, "@AckedAtUtc", acknowledgement.AckedAt);
    }

    private async Task<bool> MarkRemindersAsCompletedAsync(
        DbConnection connection,
        DbTransaction? transaction,
        ILookup<(ReminderCompletionStatus Status, DateTimeOffset CompletedAt, bool Versioned), CompletedReminder> groups,
        CancellationToken cancellationToken,
        bool activeOnly = false)
    {
        foreach (var group in groups)
        {
            foreach (var chunk in group.Chunk(MaxRemindersPerStatusUpdate))
            {
                await using var command = CreateCommand(connection, transaction);
                var checkRevision = !activeOnly && group.Key.Versioned;
                command.CommandText = _dialect.GetBatchMarkCompletedSql(chunk.Length, activeOnly, checkRevision);
                _dialect.AddParameter(command, "@CompletedAtUtc", group.Key.CompletedAt);
                _dialect.AddParameter(command, "@CompletionStatus", group.Key.Status.ToString());

                for (var i = 0; i < chunk.Length; i++)
                {
                    _dialect.AddParameter(command, Occurrence.Region[i], chunk[i].Entity.ShardRegionName);
                    _dialect.AddParameter(command, Occurrence.EntityId[i], chunk[i].Entity.EntityId);
                    _dialect.AddParameter(command, Occurrence.Key[i], chunk[i].Key.Name);
                    _dialect.AddParameter(command, Occurrence.Due[i], chunk[i].DueTimeUtc);
                    if (checkRevision)
                        _dialect.AddParameter(command, Occurrence.Revision[i], chunk[i].ExpectedRevision!.Value);
                }

                var updated = await command.ExecuteNonQueryAsync(cancellationToken);
                if (!activeOnly && !MySqlDialect.Matched(updated, chunk.Length))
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
        for (var offset = 0; offset < reminders.Count;)
        {
            var checkRevision = reminders[offset].ExpectedRevision.HasValue;
            var count = DeliveryBatchSize(reminders, offset, MaxRemindersPerStatusUpdate);
            await using var command = CreateCommand(connection, transaction);
            command.CommandText = _dialect.GetBatchMarkAsAwaitingAckSql(count, checkRevision);

            for (var i = 0; i < count; i++)
            {
                var reminder = reminders[offset + i];
                if (checkRevision)
                    _dialect.AddParameter(command, Occurrence.Revision[i], reminder.ExpectedRevision!.Value);
                _dialect.AddParameter(command, Occurrence.Region[i], reminder.Entity.ShardRegionName);
                _dialect.AddParameter(command, Occurrence.EntityId[i], reminder.Entity.EntityId);
                _dialect.AddParameter(command, Occurrence.Key[i], reminder.Key.Name);
                _dialect.AddParameter(command, Occurrence.Due[i], reminder.DueTimeUtc);
                _dialect.AddParameter(command, Occurrence.Delivered[i], reminder.DeliveredAt);
                _dialect.AddParameter(command, Occurrence.AckDeadline[i], reminder.AckDeadline);
            }

            var updated = await command.ExecuteNonQueryAsync(cancellationToken);
            if (!MySqlDialect.Matched(updated, count))
                return false;
            offset += count;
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
        var (serializerId, manifest, payload) = ReminderPayload.Serialize(_serialization, reminder.Message);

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

    private readonly struct MySqlValues : IReminderValues
    {
        public static DateTimeOffset ReadTimestamp(IDataRecord reader, int ordinal)
            => new(reader.GetInt64(ordinal), TimeSpan.Zero);
    }
}
