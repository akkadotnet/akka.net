#nullable enable

using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Configuration;
using Akka.Reminders.Storage;

namespace Akka.Reminders;

internal sealed record RoleScheduler(string Role, string[] Regions, bool IsDefault = false)
{
    public string ManagerName => IsDefault ? "reminder-scheduler" : $"reminder-scheduler-role-{Role}";
    public string ProxyName => IsDefault ? "reminder-scheduler-proxy" : $"reminder-scheduler-proxy-{Role}";
}

internal sealed class ReminderSchedulersSetup : Setup
{
    internal ReminderSetup Defaults { get; }
    internal IReadOnlyList<RoleScheduler> Schedulers { get; }
    internal bool DistributedWritesEnabled { get; }
    internal TimeSpan? RefreshInterval { get; }
    private readonly bool _hasStorage;

    internal ReminderSchedulersSetup(string role, ReminderConfigurationBuilder builder)
    {
        Defaults = builder.Build();
        _hasStorage = builder.HasStorage;
        DistributedWritesEnabled = builder.DistributedWritesEnabled;
        RefreshInterval = builder.DistributedWriteRefreshInterval;
        if (DistributedWritesEnabled && !_hasStorage)
            throw new ConfigurationException("WithDistributedWrites requires shared durable storage on this node.");
        if (builder.Schedulers.Count == 0)
        {
            Schedulers = [new RoleScheduler(Defaults.Role ?? "", [], IsDefault: true)];
            return;
        }
        if (string.IsNullOrWhiteSpace(role) || Defaults.Role != role)
            throw new ConfigurationException("Specify the default scheduler role in WithReminders.");
        if (builder.Schedulers.Any(s => s.Role == role))
            throw new ConfigurationException($"Reminder scheduler role '{role}' is already the default.");

        var mapped = builder.Schedulers.SelectMany(s => s.Regions).ToArray();
        Schedulers = [new RoleScheduler(role, mapped, IsDefault: true), .. builder.Schedulers];
    }

    internal Dictionary<string, IReminderStorage> CreateStores(ActorSystem system, bool forWriter = false)
    {
        var stores = new Dictionary<string, IReminderStorage>();
        var roles = system.Settings.Config.GetStringList("akka.cluster.roles");
        foreach (var scheduler in Schedulers)
        {
            if (!forWriter && scheduler.Role.Length != 0 && !roles.Contains(scheduler.Role))
                continue;
            if (!_hasStorage)
                throw new ConfigurationException($"Configure storage or WithInMemoryStorage() on hosts with role '{scheduler.Role}'.");

            var store = Defaults.StorageFactory(system);
            if (stores.Values.Contains(store, ReferenceEqualityComparer.Instance))
                throw new ConfigurationException("The reminder storage factory must return a fresh instance per scheduler.");
            if (DistributedWritesEnabled)
            {
                if (store is not IDistributedReminderStorage distributed)
                    throw new ConfigurationException($"WithDistributedWrites requires IDistributedReminderStorage. {store.GetType().Name} does not support distributed writes.");
                distributed.EnableDistributedWrites();
            }
            if (Schedulers.Count > 1)
            {
                if (store is IScopedReminderStorage scoped)
                    scoped.ConfigureScope(scheduler.IsDefault ? null : scheduler.Role, scheduler.Regions);
                else if (store is not InMemoryReminderStorage)
                    throw new ConfigurationException("WithScheduler requires an IScopedReminderStorage provider or WithInMemoryStorage().");
            }
            stores.Add(scheduler.Role, store);
        }
        return stores;
    }
}
