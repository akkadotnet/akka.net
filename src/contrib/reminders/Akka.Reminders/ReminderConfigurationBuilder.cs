#nullable enable

using Akka.Actor;
using Akka.Configuration;
using Akka.Reminders.Sharding;
using Akka.Reminders.Storage;

namespace Akka.Reminders;

/// <summary>
/// Fluent builder for configuring the Akka.Reminders system.
/// </summary>
public sealed class ReminderConfigurationBuilder
{
    private Func<ActorSystem, IReminderStorage>? _storageFactory;
    private Func<ActorSystem, IShardRegionResolver>? _resolverFactory;
    private ReminderSettings _settings = new();
    private string? _role;

    internal List<RoleScheduler> Schedulers { get; } = [];
    internal bool HasStorage => _storageFactory != null;
    internal bool DistributedWritesEnabled { get; private set; }
    internal TimeSpan? DistributedWriteRefreshInterval { get; private set; }

    /// <summary>
    /// Persists scheduling and cancellation requests through one local writer. The singleton
    /// still handles delivery and acknowledgements.
    /// </summary>
    /// <remarks>
    /// Enable on every node that can host a scheduler singleton so polling and due-time
    /// hints continue to work after failover. Other nodes can omit this option to send
    /// writes through the singleton proxy. Requires <see cref="IDistributedReminderStorage"/>
    /// such as PostgreSQL, MySQL or SQL Server. SQLite and in-memory storage are unsupported.
    /// </remarks>
    /// <param name="refreshInterval">How often an idle scheduler checks for missed writes.
    /// Defaults to five seconds. Successful schedules also send a best-effort due-time hint.</param>
    public ReminderConfigurationBuilder WithDistributedWrites(TimeSpan? refreshInterval = null)
    {
        var interval = refreshInterval ?? TimeSpan.FromSeconds(5);
        if (interval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(refreshInterval), "The refresh interval must be positive.");
        DistributedWritesEnabled = true;
        DistributedWriteRefreshInterval = interval;
        return this;
    }

    /// <summary>
    /// Runs a singleton on nodes with the specified role for the given shard regions.
    /// The role is also the persisted scope. The value "default" is reserved for unmapped regions.
    /// All schedulers share the configured settings, resolver factory and storage factory.
    /// </summary>
    public ReminderConfigurationBuilder WithScheduler(string role, params string[] shardRegions)
    {
        if (string.IsNullOrWhiteSpace(role) || role.Length > 255 || !ActorPath.IsValidPathElement(role) || role.Contains('*'))
            throw new ConfigurationException($"Invalid reminder scheduler role '{role}'. Use a valid actor name of up to 255 characters without wildcards.");
        if (role == "default")
            throw new ConfigurationException("The scope 'default' is reserved for the default reminder scheduler.");
        if (Schedulers.Any(s => s.Role == role))
            throw new ConfigurationException($"Reminder scheduler role '{role}' is already registered.");
        ArgumentNullException.ThrowIfNull(shardRegions);
        if (shardRegions.Length == 0 || shardRegions.Any(string.IsNullOrWhiteSpace))
            throw new ConfigurationException("WithScheduler requires at least one shard region and no blank names.");

        var assigned = Schedulers.SelectMany(s => s.Regions).ToHashSet();
        foreach (var region in shardRegions)
        {
            if (!assigned.Add(region))
                throw new ConfigurationException($"Shard region '{region}' is assigned more than once.");
        }
        Schedulers.Add(new RoleScheduler(role, shardRegions.ToArray()));
        return this;
    }

    /// <summary>
    /// Configures the storage backend using a factory function.
    /// </summary>
    /// <param name="factory">Factory function to create the storage instance.</param>
    /// <returns>This builder for method chaining.</returns>
    public ReminderConfigurationBuilder WithStorage(Func<ActorSystem, IReminderStorage> factory)
    {
        _storageFactory = factory;
        return this;
    }

    /// <summary>
    /// Configures the storage backend to use in-memory storage (this is the default if no storage is specified).
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    /// <remarks>
    /// In-memory storage is ideal for testing and development scenarios where persistence is not required.
    /// Note that in-memory storage is not distributed and state will be lost on restart.
    /// </remarks>
    public ReminderConfigurationBuilder WithInMemoryStorage()
    {
        return WithStorage(system => new InMemoryReminderStorage(system.Scheduler));
    }

    /// <summary>
    /// Configures the shard region resolver using a factory function.
    /// </summary>
    /// <param name="factory">Factory function to create the resolver instance.</param>
    /// <returns>This builder for method chaining.</returns>
    public ReminderConfigurationBuilder WithResolver(Func<ActorSystem, IShardRegionResolver> factory)
    {
        _resolverFactory = factory;
        return this;
    }

    /// <summary>
    /// Registers <typeparamref name="TMessage"/> as a reminder payload type, so the scheduler can build
    /// <see cref="ReminderEnvelope{T}"/> for it without reflection. Required under Native AOT for every
    /// message type you schedule, including reminders restored from storage after a restart.
    /// Optional, and harmless, under the JIT.
    /// </summary>
    /// <typeparam name="TMessage">The exact runtime type of the message you schedule.</typeparam>
    /// <returns>This builder for method chaining.</returns>
    /// <remarks>
    /// Native AOT also needs an Akka.NET serializer for <typeparamref name="TMessage"/> when you use
    /// durable storage; register one with <c>WithCustomSerializer</c>. See <see cref="ReminderMessageTypes"/>.
    /// </remarks>
    public ReminderConfigurationBuilder WithReminderMessage<TMessage>() where TMessage : notnull
    {
        ReminderMessageTypes.Register<TMessage>();
        return this;
    }

    /// <summary>
    /// Configures the reminder scheduler settings.
    /// </summary>
    /// <param name="settings">The settings to use.</param>
    /// <returns>This builder for method chaining.</returns>
    public ReminderConfigurationBuilder WithSettings(ReminderSettings settings)
    {
        _settings = settings;
        return this;
    }

    /// <summary>
    /// Invokes an action with the current reminder scheduler settings.
    /// </summary>
    /// <param name="configure">Action to invoke with the settings.</param>
    /// <returns>This builder for method chaining.</returns>
    [Obsolete("Obsolete since v1.6.0. ReminderSettings is immutable; use WithSettings(Func<ReminderSettings, ReminderSettings>) instead.")]
    public ReminderConfigurationBuilder WithSettings(Action<ReminderSettings> configure)
    {
        configure(_settings);
        return this;
    }

    /// <summary>
    /// Replaces the reminder scheduler settings with the result of transforming the current settings.
    /// </summary>
    /// <param name="configure">A function that receives the current settings and returns the settings to use.</param>
    /// <returns>This builder for method chaining.</returns>
    public ReminderConfigurationBuilder WithSettings(Func<ReminderSettings, ReminderSettings> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return WithSettings(configure(_settings));
    }

    /// <summary>
    /// Configures the cluster role where the reminder scheduler singleton should run.
    /// </summary>
    /// <param name="role">The cluster role name.</param>
    /// <returns>This builder for method chaining.</returns>
    public ReminderConfigurationBuilder WithRole(string role)
    {
        _role = role;
        return this;
    }

    /// <summary>
    /// Builds the internal <see cref="ReminderSetup"/> from the configured options.
    /// </summary>
    internal ReminderSetup Build()
    {
        var setup = new ReminderSetup();

        if (_storageFactory != null)
            setup = setup.WithStorage(_storageFactory);

        if (_resolverFactory != null)
            setup = setup.WithShardRegionResolver(_resolverFactory);

        setup = setup.WithSettings(_settings);

        if (_role != null)
            setup = setup.WithRole(_role);

        return setup;
    }
}
