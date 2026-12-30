#nullable enable

namespace Akka.Reminders.Storage;

/// <summary>Storage that can isolate scheduler work within a shared store.</summary>
public interface IScopedReminderStorage : IReminderStorage
{
    /// <summary>
    /// Called once before first use. A named scheduler writes its scope and scans its regions,
    /// including legacy rows with a null scope. The default scheduler writes null and excludes
    /// the listed regions. Apply this ownership rule to polling, retries, expiry and cleanup.
    /// </summary>
    void ConfigureScope(string? scope, IReadOnlyCollection<string> shardRegions);
}
