#nullable enable

using System.Data.Common;

namespace Akka.Reminders.Sql.Shared;

internal static class ReminderTableSchema
{
    // Check manually managed tables once, without reading any reminder payloads.
    internal static async Task ValidateAsync(DbCommand command, string quotedTable, CancellationToken cancellationToken,
        bool pascalCase = false)
    {
        command.CommandText = $"SELECT * FROM {quotedTable} WHERE 1 = 0";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            pascalCase ? "RetryPolicy" : "retry_policy", "scope", "revision"
        };
        for (var i = 0; i < reader.FieldCount; i++)
            missing.Remove(reader.GetName(i));

        if (missing.Count > 0)
            throw new InvalidOperationException(
                $"Reminder table {quotedTable} is missing required columns ({string.Join(", ", missing)}). " +
                "Enable AutoInitialize or apply the SQL migrations in src/contrib/reminders/docs/migrations.");
    }
}
