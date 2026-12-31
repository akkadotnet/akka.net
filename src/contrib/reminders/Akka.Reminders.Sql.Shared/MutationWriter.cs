#nullable enable

using System.Data.Common;
using Akka.Event;
using Akka.Reminders.Storage;
using static Akka.Reminders.Sql.Shared.ReminderBatches;

namespace Akka.Reminders.Sql.Shared;

internal delegate Task<bool> WritePending(DbConnection connection, DbTransaction transaction,
    IReadOnlyList<ScheduledReminder> reminders, CancellationToken cancellationToken, bool insertIfAbsent);

internal delegate Task<bool> WriteCompletions(DbConnection connection, DbTransaction transaction,
    ILookup<(ReminderCompletionStatus Status, DateTimeOffset CompletedAt, bool Versioned), CompletedReminder> groups,
    CancellationToken cancellationToken, bool activeOnly);

// Bind provider operations once. Each operation can issue multiple statements but must use
// the transaction supplied here and report whether all required occurrences matched.
internal sealed class MutationWriter(
    ILoggingAdapter log,
    WritePending writePending,
    Func<DbConnection, DbTransaction, IReadOnlyList<ConditionalReminderRetry>, CancellationToken, Task<bool>> retry,
    WriteCompletions complete,
    Func<DbConnection, DbTransaction, IReadOnlyList<AwaitingAckReminder>, CancellationToken, Task<bool>> awaitAck,
    Func<CompletedReminder, CompletedReminder>? normalizeCompletion = null)
{
    internal async Task<bool> CommitAsync(DbConnection connection, ReminderMutationBatch batch,
        CancellationToken cancellationToken)
    {
        // Disposal rolls back an unfinished transaction even when the caller cancelled.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            if (!await ApplyAsync(connection, transaction, batch, cancellationToken))
                return false;

            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        // For versioned pending writes, false means a stale batch. Let storage errors reach the circuit breaker.
        catch (Exception ex) when (ex is not OperationCanceledException && !batch.ChecksPendingRevision)
        {
            cancellationToken.ThrowIfCancellationRequested();
            log.Error(ex, "Failed to commit reminder mutations using [{0}]", connection.GetType().Name);
            return false;
        }
    }

    private async Task<bool> ApplyAsync(DbConnection connection, DbTransaction transaction,
        ReminderMutationBatch batch, CancellationToken cancellationToken)
    {
        // Insert missing successors before upserts so an existing occurrence retains its state.
        if (batch.PendingInserts.Count > 0 && !await writePending(connection, transaction,
                batch.PendingInserts, cancellationToken, insertIfAbsent: true))
            return false;

        if (batch.PendingUpserts.Count > 0 && !await writePending(connection, transaction,
                batch.PendingUpserts, cancellationToken, insertIfAbsent: false))
            return false;

        if (batch.ConditionalRetries.Count > 0 && !await retry(connection, transaction,
                batch.ConditionalRetries, cancellationToken))
            return false;

        if (batch.CompletedReminders.Count > 0 && !await complete(connection, transaction,
                GroupCompletions(Normalize(batch.CompletedReminders)), cancellationToken, activeOnly: false))
            return false;

        if (batch.ActiveCompletions.Count > 0 && !await complete(connection, transaction,
                GroupCompletions(Normalize(batch.ActiveCompletions)), cancellationToken, activeOnly: true))
            return false;

        return batch.AwaitingAckReminders.Count == 0 ||
               await awaitAck(connection, transaction, batch.AwaitingAckReminders, cancellationToken);
    }

    private IEnumerable<CompletedReminder> Normalize(IReadOnlyList<CompletedReminder> rows)
        => normalizeCompletion is null ? rows : rows.Select(normalizeCompletion);
}
