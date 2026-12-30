#nullable enable

namespace Akka.Reminders.Storage;

/// <summary>Storage that can isolate scheduler work within a shared store.</summary>
public interface IScopedReminderStorage : IReminderStorage
{
    /// <summary>
    /// Called once before first use. A named scheduler writes its role on new occurrences.
    /// A null scope selects the default scheduler, which stores "default". The regions describe
    /// routing for new commands. Polling, retries, expiry and cleanup follow the stored scope.
    /// Configuring a scheduler must preserve ownership of existing occurrences.
    /// </summary>
    void ConfigureScope(string? scope, IReadOnlyCollection<string> shardRegions);
}
