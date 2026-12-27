#nullable enable

using System.Data.Common;
using Akka.Reminders.Storage;

namespace Akka.Reminders.Sql.Shared;

// Bound once per storage instance. Only the dialect knows the parameter names and timestamp types.
internal sealed class AcknowledgementWriter(
    int batchSize,
    int commandTimeout,
    Action<DbCommand, IReadOnlyList<ReminderAcknowledgement>, int, int> bindBatch,
    Action<DbCommand, ReminderAcknowledgement> bindSingle,
    Func<int, int, bool> matched,
    Func<DbCommand, CancellationToken, Task<int>>? executeUpdate = null)
{
    private readonly Func<DbCommand, CancellationToken, Task<int>> _executeUpdate =
        executeUpdate ?? (static (command, ct) => command.ExecuteNonQueryAsync(ct));

    internal async Task<IReadOnlyList<AckResult>> WriteAsync(DbConnection connection,
        IReadOnlyList<ReminderAcknowledgement> rows, CancellationToken cancellationToken)
    {
        var results = new AckResult[rows.Count];
        for (var offset = 0; offset < rows.Count; offset += batchSize)
        {
            var count = Math.Min(batchSize, rows.Count - offset);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandTimeout = commandTimeout;
                bindBatch(command, rows, offset, count);
                var updated = await _executeUpdate(command, cancellationToken);
                if (matched(updated, count))
                {
                    await transaction.CommitAsync(cancellationToken);
                    for (var i = offset; i < offset + count; i++)
                        results[i] = Success(rows[i]);
                    continue;
                }

                await transaction.RollbackAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                if (ex is OperationCanceledException || cancellationToken.IsCancellationRequested)
                    return Cancelled(offset, ex);

                for (var i = offset; i < offset + count; i++)
                    results[i] = Error(rows[i], ex);
                continue;
            }

            // A stale or duplicate occurrence rolled back this batch. Resolve only its rows.
            for (var i = offset; i < offset + count; i++)
            {
                var row = rows[i];
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await using var command = connection.CreateCommand();
                    command.CommandTimeout = commandTimeout;
                    bindSingle(command, row);
                    results[i] = matched(await _executeUpdate(command, cancellationToken), 1)
                        ? Success(row)
                        : new AckResult(row.Entity, row.Key, row.DueTimeUtc, ReminderAckStorageStatus.NotFound,
                            "Reminder occurrence was not awaiting acknowledgement or was already stale.");
                }
                catch (Exception ex)
                {
                    if (ex is OperationCanceledException || cancellationToken.IsCancellationRequested)
                        return Cancelled(i, ex);

                    results[i] = Error(row, ex);
                }
            }
        }

        return results;

        IReadOnlyList<AckResult> Cancelled(int index, Exception cause)
        {
            // SqlClient can report an interrupted statement as SqlException. Once a result
            // exists, throwing would cause the scheduler to report the entire flush as failed.
            var cancelled = new OperationCanceledException("Reminder acknowledgement cancelled.", cause, cancellationToken);
            if (index == 0 && results[0] is null)
                throw cancelled;

            for (var i = index; i < rows.Count; i++)
                results[i] ??= Error(rows[i], cancelled);
            return results;
        }
    }

    private static AckResult Success(ReminderAcknowledgement row)
        => new(row.Entity, row.Key, row.DueTimeUtc, ReminderAckStorageStatus.Success);

    private static AckResult Error(ReminderAcknowledgement row, Exception ex)
        => new(row.Entity, row.Key, row.DueTimeUtc, ReminderAckStorageStatus.Error, ex.Message);
}
