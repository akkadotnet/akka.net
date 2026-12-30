#nullable enable

using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Cluster.Tools.Singleton;
using Akka.Configuration;
using Akka.Hosting;
using Akka.Reminders.Storage;

namespace Akka.Reminders;

public static partial class AkkaHostingExtensions
{
    private static AkkaConfigurationBuilder AddRoleSchedulers(
        AkkaConfigurationBuilder builder, string role, ReminderConfigurationBuilder reminders)
    {
        if (builder.Setups.Any(s => s is ReminderSetup or LocalReminderSetup))
            throw new ConfigurationException("Configure all schedulers in a single WithReminders call.");

        var setup = new ReminderSchedulersSetup(role, reminders);
        builder.AddSetup(setup.Defaults);
        builder.AddSetup(setup);
        RegisterReminderSerializer(builder);
        return builder.WithActors((system, registry) =>
        {
            var stores = setup.CreateStores(system);
            var extended = (ExtendedActorSystem)system;
            var routes = ReminderSchedulerRoutes.GetOrCreate(system, setup);
            registry.Register<ReminderSchedulerProxy>(routes.Default);

            foreach (var scheduler in setup.Schedulers)
            {
                if (stores.TryGetValue(scheduler.Role, out var storage))
                    StartRoleManager(extended, scheduler, setup.Defaults, storage, routes);
            }
        });
    }

    private sealed class LocalReminderSetup : Setup { }

    private static void EnsureNoRoleSchedulers(AkkaConfigurationBuilder builder)
    {
        if (builder.Setups.Any(s => s is ReminderSchedulersSetup))
            throw new ConfigurationException("Configure all schedulers in a single WithReminders call.");
    }

    private static void StartRoleManager(ExtendedActorSystem system, RoleScheduler scheduler,
        ReminderSetup setup, IReminderStorage storage, ReminderSchedulerRoutes routes)
    {
        var forwarding = scheduler.IsDefault ? routes.ByRegion : null;
        var resolver = setup.ShardRegionResolverFactory(system);
        var settings = ClusterSingletonManagerSettings.Create(system).WithRole(scheduler.Role);
        var props = ClusterSingletonManager.Props(
            singletonProps: Props.Create(() => new ReminderScheduler(setup.Settings, resolver, storage, system.Scheduler, forwarding)),
            terminationMessage: ReminderScheduler.StopScheduler.Instance,
            settings: settings);

        system.SystemActorOf(props, scheduler.ManagerName);
        Logging.GetLogger(system, typeof(AkkaHostingExtensions)).Info("Started reminder scheduler manager /system/{0}", scheduler.ManagerName);
    }
}

/// <summary>One local proxy per scheduler role, indexed by the regions it owns.</summary>
internal sealed class ReminderSchedulerRoutes : IExtension
{
    private ReminderSchedulerRoutes(ExtendedActorSystem system, IReadOnlyCollection<RoleScheduler> schedulers)
    {
        var routes = new Dictionary<string, IActorRef>();
        foreach (var scheduler in schedulers)
        {
            var settings = ClusterSingletonProxySettings.Create(system).WithRole(scheduler.Role);
            var props = ClusterSingletonProxy.Props($"/system/{scheduler.ManagerName}", settings);
            var proxy = system.SystemActorOf(props, scheduler.ProxyName);
            if (scheduler.IsDefault)
            {
                Default = proxy;
                continue;
            }
            foreach (var region in scheduler.Regions)
                routes.Add(region, proxy);
        }

        ByRegion = routes;
    }

    internal IActorRef Default { get; } = ActorRefs.Nobody;
    internal IReadOnlyDictionary<string, IActorRef> ByRegion { get; }

    // An earlier WithActors callback can create a reminder client before the managers start.
    internal static ReminderSchedulerRoutes GetOrCreate(ActorSystem system, ReminderSchedulersSetup setup)
        => new Provider(setup.Schedulers).Apply(system);

    private sealed class Provider(IReadOnlyCollection<RoleScheduler> schedulers) : ExtensionIdProvider<ReminderSchedulerRoutes>
    {
        public override ReminderSchedulerRoutes CreateExtension(ExtendedActorSystem system) => new(system, schedulers);
    }
}
