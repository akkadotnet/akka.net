#nullable enable

using System.Data.Common;

namespace Akka.Reminders.Migration.Tests;

internal static class MigrationScripts
{
    // Apply the published scripts in order after the 0.5.x to 0.6.0 migration.
    internal static async Task ApplyAsync(DbConnection connection, string fileName, CancellationToken ct)
    {
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        foreach (var migration in new[] { "retry-policy", "scope", "revision" })
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Migrations", migration, fileName);
            command.CommandText = await File.ReadAllTextAsync(path, ct);
            await command.ExecuteNonQueryAsync(ct);
        }
    }
}
