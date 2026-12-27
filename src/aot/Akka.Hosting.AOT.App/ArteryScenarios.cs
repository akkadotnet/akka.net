//-----------------------------------------------------------------------
// <copyright file="ArteryScenarios.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2025 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using Akka.Actor;
using Akka.Cluster;
using Akka.Cluster.Metrics;
using Akka.Dispatch.SysMsg;
using Akka.Event;
using Akka.Remote;
using Akka.Serialization;
using Akka.Serialization.V2;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Akka.Hosting.AOT.App;

internal static class ArteryScenarios
{
    private const string Marker = "[artery-aot] checks complete";
    private const string ExperimentalWarning = "Artery TCP remoting is EXPERIMENTAL and under active development";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    public static async Task RunAsync()
    {
        var legacyLogs = new WatchdogLoggerProvider(Marker, ExperimentalWarning);
        var v2Logs = new WatchdogLoggerProvider(Marker, ExperimentalWarning);
        using var legacyHost = CreateHost("legacy", v2: false, legacyLogs);
        using var v2Host = CreateHost("v2", v2: true, v2Logs);
        using var deadline = new CancellationTokenSource(Timeout);
        var cancellationToken = deadline.Token;
        ActorSystem? legacySystem = null;
        ActorSystem? v2System = null;

        try
        {
            await legacyHost.StartAsync(cancellationToken);
            legacySystem = legacyHost.Services.GetRequiredService<ActorSystem>();
            await v2Host.StartAsync(cancellationToken);
            v2System = v2Host.Services.GetRequiredService<ActorSystem>();
            var legacy = Cluster.Cluster.Get(legacySystem);
            var v2 = Cluster.Cluster.Get(v2System);
            Require(legacy.SelfAddress.Port is > 0 && v2.SelfAddress.Port is > 0
                    && legacy.SelfAddress.Port != v2.SelfAddress.Port, "Artery must bind two distinct loopback ports.");

            Require(legacySystem.Serialization.FindSerializerForType(typeof(IClusterMessage)).Identifier == 5
                    && v2System.Serialization.FindSerializerForType(typeof(IClusterMessage)).Identifier == 45,
                "The two cluster nodes must use different wire formats for cluster messages.");
            Require(legacySystem.Serialization.FindSerializerForType(typeof(Watch)).Identifier == 22
                    && v2System.Serialization.FindSerializerForType(typeof(Watch)).Identifier == 62,
                "The two cluster nodes must use different wire formats for system messages.");

            var v2Removed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var legacyMembership = ObserveMembership(legacy, v2.SelfAddress, v2Removed);
            var v2Membership = ObserveMembership(v2, legacy.SelfAddress);
            await legacy.JoinAsync(legacy.SelfAddress, cancellationToken);
            await v2.JoinAsync(legacy.SelfAddress, cancellationToken);
            await Task.WhenAll(legacyMembership, v2Membership).WaitAsync(cancellationToken);

            // Exercise the default providers on a real cluster node with dynamic loading disabled.
            var metrics = ClusterMetrics.Get(legacySystem);
            Require(metrics.Strategy.MaxNumberOfRetries == metrics.Settings.SupervisorStrategyConfiguration.GetInt("maxNrOfRetries"),
                "The default metrics strategy did not use its configured retry limit.");
            using (var collector = new MetricsCollectorBuilder().Build(legacySystem))
            {
                Require(collector.Sample().Address.Equals(legacy.SelfAddress),
                    "The default metrics collector did not sample the local cluster node.");
            }

            Require(legacySystem.Serialization.FindSerializerForType(typeof(ActorSelectionMessage)).Identifier == 6
                    && v2System.Serialization.FindSerializerForType(typeof(ActorSelectionMessage)).Identifier == 46,
                "The two nodes must use different wire formats for actor selections.");
            await VerifyEchoAsync(v2System.ActorSelection($"{legacy.SelfAddress}/user/pr*"), "legacy", cancellationToken);
            await VerifyEchoAsync(legacySystem.ActorSelection($"{v2.SelfAddress}/user/pr*"), "v2", cancellationToken);

            var remoteLegacy = await ResolveProbeAsync(v2System, legacy.SelfAddress, cancellationToken);
            var remoteV2 = await ResolveProbeAsync(legacySystem, v2.SelfAddress, cancellationToken);
            await VerifyEchoAsync(remoteLegacy, "legacy", cancellationToken);
            await VerifyEchoAsync(remoteV2, "v2", cancellationToken);

            await VerifyDeathWatchAsync(legacySystem, remoteV2, cancellationToken);
            await VerifyDeathWatchAsync(v2System, remoteLegacy, cancellationToken);

            legacySystem.Log.Info(Marker);
            v2System.Log.Info(Marker);
            await Task.WhenAll(legacyLogs.WaitForMarkerAsync(Timeout), v2Logs.WaitForMarkerAsync(Timeout));
            v2Logs.ThrowIfAnyProblems("Artery V2");
            legacyLogs.ThrowIfAnyProblems("Artery legacy");

            await v2.LeaveAsync(cancellationToken);
            await v2Removed.Task.WaitAsync(cancellationToken);
            await legacy.LeaveAsync(cancellationToken);
        }
        finally
        {
            await Task.WhenAll(StopAsync(v2Host, v2System), StopAsync(legacyHost, legacySystem));
        }

        v2Logs.ThrowIfAnyProblems("Artery V2 shutdown");
        legacyLogs.ThrowIfAnyProblems("Artery legacy shutdown");
        Console.WriteLine("[artery-aot] OK members=2 round-trips=2 selection-round-trips=2 deathwatch=2");
    }

    private static async Task StopAsync(IHost host, ActorSystem? system)
    {
        try
        {
            await host.StopAsync(Timeout).WaitAsync(Timeout);
        }
        finally
        {
            if (system is not null)
                await system.Terminate().WaitAsync(Timeout);
        }
    }

    private static IHost CreateHost(string node, bool v2, WatchdogLoggerProvider watchdog)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(watchdog);
        builder.Services.AddAkka("artery-aot", akka =>
        {
            // Keep the transports alive until both members have left, then terminate the two systems together.
            akka.AddHocon($$"""
                akka.actor.provider = cluster
                akka.actor.serialization-v2 = {{(v2 ? "on" : "off")}}
                akka.coordinated-shutdown {
                    terminate-actor-system = off
                    run-by-actor-system-terminate = off
                }
                akka.remote.artery {
                    enabled = on
                    canonical.hostname = "127.0.0.1"
                    canonical.port = 0
                    advanced.inbound-lanes = 4
                }
                """, HoconAddMode.Prepend);
            akka.WithCustomSerializer(ArteryProbeSerializer.CreateSerializerDetails);
            akka.ConfigureLoggers(logger =>
            {
                logger.ClearLoggers();
                logger.AddLoggerFactory();
                logger.LogLevel = Akka.Event.LogLevel.InfoLevel;
            });
            akka.WithActors((system, _) => system.ActorOf(Props.Create(() => new ProbeActor(node)), "probe"));
        });
        return builder.Build();
    }

    private static Task ObserveMembership(Cluster.Cluster cluster, Address peer, TaskCompletionSource? removed = null)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = cluster.System.ActorOf(Props.Create(() => new MembershipObserver(cluster, peer, ready, removed)));
        cluster.Subscribe(observer, ClusterEvent.SubscriptionInitialStateMode.InitialStateAsEvents,
            typeof(ClusterEvent.MemberUp), typeof(ClusterEvent.MemberRemoved));
        return ready.Task;
    }

    private static async Task<IActorRef> ResolveProbeAsync(ActorSystem system, Address peer, CancellationToken cancellationToken)
    {
        var remote = await system.ActorSelection($"{peer}/user/probe").ResolveOne(Timeout, cancellationToken);
        Require(remote.Path.Address.Equals(peer), $"Expected a remote probe at {peer}, got {remote.Path}.");
        return remote;
    }

    private static async Task VerifyEchoAsync(ICanTell remote, string peer, CancellationToken cancellationToken)
    {
        var nonce = Guid.NewGuid().ToString("N");
        var response = await remote.Ask<ProbeReply>(new ProbeRequest(nonce), Timeout, cancellationToken);
        Require(response == new ProbeReply(peer, nonce), $"Unexpected response from {peer}: {response}.");
    }

    private static async Task VerifyDeathWatchAsync(ActorSystem system, IActorRef remote,
        CancellationToken cancellationToken)
    {
        var terminated = new TaskCompletionSource<Terminated>(TaskCreationOptions.RunContinuationsAsynchronously);
        system.ActorOf(Props.Create(() => new WatchAndStopActor(remote, terminated)));
        var result = await terminated.Task.WaitAsync(cancellationToken);
        Require(result.ActorRef.Equals(remote) && result.ExistenceConfirmed && !result.AddressTerminated,
            $"Remote DeathWatch reported {result} for {remote}, address terminated: {result.AddressTerminated}.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class MembershipObserver : ReceiveActor
    {
        private readonly HashSet<Address> _up = [];

        public MembershipObserver(Cluster.Cluster cluster, Address peer, TaskCompletionSource ready,
            TaskCompletionSource? removed)
        {
            Receive<ClusterEvent.MemberUp>(message =>
            {
                _up.Add(message.Member.Address);
                if (_up.Contains(cluster.SelfAddress) && _up.Contains(peer))
                {
                    ready.TrySetResult();
                    if (removed is null)
                        Context.Stop(Self);
                }
            });
            Receive<ClusterEvent.MemberRemoved>(_ =>
            {
                removed?.TrySetResult();
                Context.Stop(Self);
            }, message => message.Member.Address.Equals(peer));
        }
    }

    private sealed class WatchAndStopActor : ReceiveActor
    {
        private readonly IActorRef _target;

        public WatchAndStopActor(IActorRef target, TaskCompletionSource<Terminated> terminated)
        {
            _target = target;
            Receive<RemoteWatcher.Stats>(stats =>
            {
                if (!stats.WatchingRefs.Contains((_target, Self)))
                {
                    terminated.TrySetException(new InvalidOperationException("RemoteWatcher did not register the live watch."));
                    return;
                }

                // Watch and Terminate travel on the same ordered Artery control stream.
                // An ordinary stop request could overtake the Watch on a different stream.
                ((IInternalActorRef)_target).Stop();
            });
            Receive<Terminated>(message => terminated.TrySetResult(message));
        }

        protected override void PreStart()
        {
            Context.Watch(_target);
            var provider = (IRemoteActorRefProvider)((ExtendedActorSystem)Context.System).Provider;
            provider.RemoteWatcher.Tell(RemoteWatcher.Stats.Empty, Self);
        }
    }

    private sealed class ProbeActor : ReceiveActor
    {
        public ProbeActor(string node)
        {
            Receive<ProbeRequest>(request => Sender.Tell(new ProbeReply(node, request.Nonce)));
        }
    }
}

internal interface IArteryProbe;

[AkkaSerializable(Manifest = "request")]
internal sealed record ProbeRequest([property: AkkaField(1)] string Nonce) : IArteryProbe;

[AkkaSerializable(Manifest = "reply")]
internal sealed record ProbeReply([property: AkkaField(1)] string Node, [property: AkkaField(2)] string Nonce) : IArteryProbe;

[AkkaSerializer<IArteryProbe>("native-artery-probe", 18311)]
internal sealed partial class ArteryProbeSerializer : AkkaSerializer
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}
