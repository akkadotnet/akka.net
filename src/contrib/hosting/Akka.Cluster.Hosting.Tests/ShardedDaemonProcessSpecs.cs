#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Event;
using Akka.Hosting;
using Akka.Remote.Hosting;
using Akka.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Xunit;


namespace Akka.Cluster.Hosting.Tests;

public class ShardedDaemonProcessSpecs: Akka.Hosting.TestKit.TestKit
{
    private const int ActorCount = 5;

    private sealed class Stop
    {
        public static Stop Instance { get; } = new();
        private Stop() { }
    }

    internal sealed class Started
    {
        public int Id { get; }
        public IActorRef SelfRef { get; }

        public Started(int id, IActorRef selfRef)
        {
            Id = id;
            SelfRef = selfRef;
        }
    }

    internal class MyDaemonActor : UntypedActor
    {
        private readonly int _id;
        private readonly IActorRef _probe;
        private readonly ILoggingAdapter _log;

        public MyDaemonActor(int id, IRequiredActor<TestProbe> probe)
        {
            _id = id;
            _probe = probe.ActorRef;
            _log = Context.GetLogger();
        }

        protected override void PreStart()
        {
            base.PreStart();
            _probe.Tell(new Started(_id, Context.Self));
            _log.Info("Actor {0} started", _id);
        }

        protected override void PostStop()
        {
            base.PostStop();
            _log.Info("Actor {0} stopped", _id);
        }

        protected override void OnReceive(object message)
        {
            switch (message)
            {
                case Stop:
                    Context.Stop(Self);
                    break;
                default:
                    Unhandled(message);
                    break;
            }
        }
    }

    internal enum ShardedDaemonRouter { }

    public ShardedDaemonProcessSpecs(ITestOutputHelper output) : base(nameof(ShardedDaemonProcessSpecs), output)
    {
    }
    
    protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
    {
        builder
            .WithRemoting(new RemoteOptions
            {
                Port = 0
            })
            .WithClustering()
            // Join the cluster before the daemon's actor starter runs.
            .WithActors(async (system, _) =>
            {
                var cluster = Cluster.Get(system);
                using var timeout = new CancellationTokenSource(StartupTimeout);
                await cluster.JoinAsync(cluster.SelfAddress, timeout.Token);
            })
            .WithShardedDaemonProcess<ShardedDaemonRouter>(
                name: "test", 
                numberOfInstances: ActorCount,
                entityPropsFactory: (_, _, resolver) => id => resolver.Props(typeof(MyDaemonActor), id),
                options: new ClusterDaemonOptions
                {
                    KeepAliveInterval = 500.Milliseconds()
                });
    }

    [Fact]
    public async Task ShardedDaemonProcess_must_start_N_actors_with_unique_ids()
    {
        await ReceiveStartedActorsAsync();
        await ExpectNoMsgAsync(1.Seconds());
    }

    [Fact]
    public async Task ShardedDaemonProcess_must_restart_actors_if_they_stop()
    {
        var started = await ReceiveStartedActorsAsync();
        foreach (var actor in started.Values)
            actor.Tell(Stop.Instance);

        var restarted = await ReceiveStartedActorsAsync();
        foreach (var (id, actor) in started)
            Assert.NotEqual(actor, restarted[id]);
    }

    private async Task<Dictionary<int, IActorRef>> ReceiveStartedActorsAsync()
    {
        var actors = new Dictionary<int, IActorRef>(ActorCount);
        await foreach (var message in ReceiveNAsync(ActorCount, 15.Seconds()))
        {
            var started = Assert.IsType<Started>(message);
            Assert.InRange(started.Id, 0, ActorCount - 1);
            Assert.True(actors.TryAdd(started.Id, started.SelfRef), $"Daemon actor {started.Id} started more than once.");
        }

        return actors;
    }
}

public class ShardedDaemonProcessFailureSpecs : Akka.Hosting.TestKit.TestKit
{
    public ShardedDaemonProcessFailureSpecs(ITestOutputHelper output) : base(output: output)
    {
    }

    protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
    {
        builder
            .WithRemoting()
            .WithClustering()
            // Join the cluster before the daemon's actor starter runs.
            .WithActors(async (system, _) =>
            {
                var cluster = Cluster.Get(system);
                using var timeout = new CancellationTokenSource(StartupTimeout);
                await cluster.JoinAsync(cluster.SelfAddress, timeout.Token);
            })
            .WithShardedDaemonProcess<ShardedDaemonProcessSpecs.ShardedDaemonRouter>(
                name: "test", 
                numberOfInstances: 5, 
                entityPropsFactory: (_, _, resolver) => id => resolver.Props(typeof(ShardedDaemonProcessSpecs.MyDaemonActor), id),
                options: new ClusterDaemonOptions
                {
                    KeepAliveInterval = 500.Milliseconds(),
                    Role = "DoNotExist"
                });
    }
    
    [Fact]
    public async Task ShardedDaemonProcess_must_not_run_if_the_role_does_not_match_node_role()
    {
        var registry = Host.Services.GetRequiredService<ActorRegistry>();
        Assert.False(registry.TryGet<ShardedDaemonProcessSpecs.ShardedDaemonRouter>(out _));

        await ExpectNoMsgAsync(1.Seconds());
    }
}
