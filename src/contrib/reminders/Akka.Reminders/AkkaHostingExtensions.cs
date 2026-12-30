#nullable enable

using Akka.Actor;
using Akka.Cluster.Tools.Singleton;
using Akka.Event;
using Akka.Hosting;

namespace Akka.Reminders;

/// <summary>
/// Extension methods for configuring Akka.Reminders with Akka.Hosting.
/// </summary>
public static partial class AkkaHostingExtensions
{
    /// <summary>
    /// Registers the <see cref="Serialization.ReminderSerializer"/> for all
    /// <see cref="IReminderWireMessage"/> types using the Akka.Hosting serializer API.
    /// </summary>
    private static void RegisterReminderSerializer(AkkaConfigurationBuilder builder)
    {
        builder.WithCustomSerializer(
            "reminder-serializer",
            [typeof(IReminderWireMessage)],
            system => new Serialization.ReminderSerializer(system));
    }

    /// <summary>
    /// Adds the Akka.Reminders system to the actor system.
    /// </summary>
    /// <param name="builder">The Akka configuration builder.</param>
    /// <param name="role">The cluster role where the reminder scheduler singleton should run.</param>
    /// <param name="configure">Optional action to configure the reminders system using a fluent builder.</param>
    /// <returns>The builder for method chaining.</returns>
    /// <remarks>
    /// Use <see cref="ReminderConfigurationBuilder.WithScheduler"/> to register one scheduler per role.
    /// Configure the same mappings on every node. Unmapped regions use the default role.
    /// </remarks>
    /// <example>
    /// <code>
    /// builder.WithReminders("reminder-host", reminders => reminders
    ///     .WithStorage(sys => new SqlReminderStorage(connectionString))
    ///     .WithSettings(new ReminderSettings
    ///     {
    ///         MaxSlippage = TimeSpan.FromSeconds(10)
    ///     }));
    /// </code>
    /// </example>
    public static AkkaConfigurationBuilder WithReminders(
        this AkkaConfigurationBuilder builder,
        string role,
        Action<ReminderConfigurationBuilder>? configure = null)
    {
        var reminderBuilder = new ReminderConfigurationBuilder();
        reminderBuilder.WithRole(role);
        configure?.Invoke(reminderBuilder);

        if (reminderBuilder.Schedulers.Count != 0 || reminderBuilder.DistributedWritesEnabled)
            return AddRoleSchedulers(builder, role, reminderBuilder);

        EnsureNoRoleSchedulers(builder);
        var setup = reminderBuilder.Build();

        // Register the reminder serializer for all IReminderWireMessage types.
        RegisterReminderSerializer(builder);

        // Add the setup to the actor system
        builder.AddSetup(setup);

        // Start the singleton manager (if this node has the role) and proxy as /system actors
        builder.WithActors((system, registry) =>
        {
            var extendedSystem = (ExtendedActorSystem)system;
            var log = Logging.GetLogger(system, typeof(AkkaHostingExtensions));

            // Check if this node has the required role to host the singleton
            var nodeRoles = system.Settings.Config.GetStringList("akka.cluster.roles");
            var canHostSingleton = string.IsNullOrEmpty(setup.Role) || nodeRoles.Contains(setup.Role);

            if (canHostSingleton)
            {
                // Create the storage and resolver instances
                var storage = setup.StorageFactory(system);
                var resolver = setup.ShardRegionResolverFactory(system);

                // Create singleton settings
                var singletonSettings = ClusterSingletonManagerSettings.Create(system);
                if (!string.IsNullOrEmpty(setup.Role))
                {
                    singletonSettings = singletonSettings.WithRole(setup.Role);
                }

                // Create and start the singleton manager as a /system actor
                var singletonProps = ClusterSingletonManager.Props(
                    singletonProps: Props.Create(() => new ReminderScheduler(setup.Settings, resolver, storage, system.Scheduler)),
                    terminationMessage: ReminderScheduler.StopScheduler.Instance,
                    settings: singletonSettings);

                extendedSystem.SystemActorOf(singletonProps, "reminder-scheduler");
                log.Info("Reminder scheduler singleton manager started - this node can host the reminder scheduler.");
            }
            else
            {
                log.Info(
                    "Node does not have role '{0}' - reminder scheduler proxy will forward messages to singleton host. " +
                    "This node cannot host the reminder scheduler but can still schedule and cancel reminders.",
                    setup.Role);
            }

            // Create proxy settings
            // NOTE: The proxy is created on ALL nodes, but needs to know which role hosts the singleton
            // WithRole() here specifies where to FIND the singleton manager, not a restriction on the proxy itself
            var proxySettings = ClusterSingletonProxySettings.Create(system);
            if (!string.IsNullOrEmpty(setup.Role))
            {
                proxySettings = proxySettings.WithRole(setup.Role);
            }

            // Create and start the singleton proxy as a /system actor
            var proxyProps = ClusterSingletonProxy.Props(
                singletonManagerPath: "/system/reminder-scheduler",
                settings: proxySettings);

            var proxy = extendedSystem.SystemActorOf(proxyProps, "reminder-scheduler-proxy");

            // Register the proxy in the actor registry for easy access
            registry.Register<ReminderSchedulerProxy>(proxy);
        });

        return builder;
    }

    /// <summary>
    /// Adds a local (non-clustered) reminder system to the actor system.
    /// </summary>
    /// <param name="builder">The Akka configuration builder.</param>
    /// <param name="configure">Optional action to configure the local reminders system using a fluent builder.</param>
    /// <returns>The builder for method chaining.</returns>
    /// <remarks>
    /// This method creates a reminder scheduler as a regular actor instead of a ClusterSingleton,
    /// providing instant startup with no bootstrap delays. Use it for single-node, non-sharded applications
    /// and for tests. Do not use it on several nodes that share storage, because each would run its own
    /// scheduler. Storage is in-memory, and therefore not durable, unless you configure it.
    /// Reminders are only delivered to shard region names the resolver knows. Start your actors before this call, and
    /// look them up in <see cref="LocalReminderConfigurationBuilder.WithResolver"/>, as in the example.
    /// </remarks>
    /// <example>
    /// <code>
    /// builder
    ///     .WithActors((system, registry) =>
    ///         registry.Register&lt;BillingActor&gt;(system.ActorOf(Props.Create&lt;BillingActor&gt;(), "billing")))
    ///     .WithLocalReminders(reminders => reminders
    ///         .WithResolver(system => new TestShardRegionResolver(new Dictionary&lt;string, IActorRef&gt;
    ///         {
    ///             ["billing-shard"] = ActorRegistry.For(system).Get&lt;BillingActor&gt;()
    ///         })));
    /// </code>
    /// </example>
    public static AkkaConfigurationBuilder WithLocalReminders(
        this AkkaConfigurationBuilder builder,
        Action<LocalReminderConfigurationBuilder>? configure = null)
    {
        EnsureNoRoleSchedulers(builder);

        var localBuilder = new LocalReminderConfigurationBuilder();
        configure?.Invoke(localBuilder);
        builder.AddSetup(new LocalReminderSetup());

        // Register the reminder serializer for all IReminderWireMessage types.
        RegisterReminderSerializer(builder);

        builder.WithActors((system, registry) =>
        {
            var extendedSystem = (ExtendedActorSystem)system;

            // Create the storage and resolver instances from the local builder
            var storage = localBuilder.GetStorageFactory()(system);
            var resolver = localBuilder.GetResolver()(system);
            var settings = localBuilder.GetSettings();

            // Create the reminder scheduler as a regular /system actor (NOT a singleton)
            var schedulerProps = Props.Create(() => new ReminderScheduler(settings, resolver, storage, system.Scheduler));
            var scheduler = extendedSystem.SystemActorOf(schedulerProps, "reminder-scheduler");

            // Register the scheduler directly as the proxy (since there's no singleton indirection)
            registry.Register<ReminderSchedulerProxy>(scheduler);

            // Register the ReminderClient extension
            system.WithExtension<ReminderClientExtension, ReminderClientProvider>();
        });

        return builder;
    }
}

/// <summary>
/// Marker type for registering the reminder scheduler proxy in the actor registry.
/// </summary>
public sealed class ReminderSchedulerProxy { }
