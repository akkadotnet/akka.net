#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Sharding;
using Akka.Hosting;
using Akka.Remote.Hosting;
using Akka.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;


namespace Akka.Cluster.Hosting.Tests;

public class ShardedDaemonProcessProxySpecs: Akka.Hosting.TestKit.TestKit
{
    private class EchoActor : ReceiveActor
    {
        public static Props EchoProps(int i) => Props.Create(() => new EchoActor());
        
        public EchoActor()
        {
            ReceiveAny(msg => Sender.Tell(msg));
        }
    }

    internal enum ShardedDaemonRouter { }

    public const int NumWorkers = 10;
    public const string Name = "daemonTest";
    public const string Role = "workers";
    
    protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
    {
        builder
            .WithRemoting(new RemoteOptions
            {
                Port = 0
            })
            .WithClustering(new ClusterOptions
            {
                Roles = [Role]
            })
            // Join cluster via WithActors (not AddStartup) so it runs before
            // WithShardedDaemonProcess, which needs a formed cluster.
            .WithActors((system, _) =>
            {
                var cluster = Cluster.Get(system);
                cluster.Join(cluster.SelfAddress);
            })
            .WithShardedDaemonProcess<ShardedDaemonRouter>(
                name: Name,
                numberOfInstances: NumWorkers,
                entityPropsFactory: (_, _, _) => EchoActor.EchoProps,
                options: new ClusterDaemonOptions
                {
                    KeepAliveInterval = 500.Milliseconds(),
                    Role = Role,
                    HandoffStopMessage = PoisonPill.Instance
                });
    }

    public ShardedDaemonProcessProxySpecs(ITestOutputHelper output) : base(nameof(ShardedDaemonProcessProxySpecs), output)
    { }

    [Fact]
    public async Task ShardedDaemonProcessProxy_must_start_daemon_process_on_proxy()
    {
        // validate that we have a cluster
        await AwaitAssertAsync(() =>
        {
            Assert.Equal(1, Cluster.Get(Sys).State.Members.Count(x => x.Status == MemberStatus.Up));
        }, TimeSpan.FromSeconds(30));
        
        var askTimeout = Dilated(TimeSpan.FromSeconds(30));

        // <PushDaemon>
        var host = await Host.Services.GetRequiredService<ActorRegistry>().GetAsync<ShardedDaemonRouter>();
        
        // Send one message per worker without waiting for each shard to start in turn.
        var messages = Enumerable.Range(0, NumWorkers).ToArray();
        var hostReplies = await Task.WhenAll(messages.Select(message => host.Ask<int>(message, askTimeout)));
        Assert.Equal(messages, hostReplies);
        // </PushDaemon>
        
        // <PushDaemonProxy>
        // start the proxy on the proxy system, which runs on a different role not capable of hosting workers
        ProxySystem? proxySystem = null;
        try
        {
            proxySystem = new ProxySystem(Output, Sys);
            await proxySystem.InitializeAsync();
            
            // validate that we have a 2 node cluster with both members marked as up.
            // Joining plus gossip convergence to Up regularly takes longer than the TestKit's
            // default 3 s assertion budget on CI (akkadotnet/Akka.Hosting#663), so give it room.
            await AwaitAssertAsync(() =>
            {
                Assert.Equal(2, Cluster.Get(Sys).State.Members.Count(x => x.Status == MemberStatus.Up));
                Assert.Equal(2, Cluster.Get(proxySystem.Sys).State.Members.Count(x => x.Status == MemberStatus.Up));
            }, TimeSpan.FromSeconds(30));
            
            var proxyRouter = await proxySystem.Host.Services
                .GetRequiredService<ActorRegistry>().GetAsync<ShardedDaemonRouter>();

            // Each worker is its own shard, so the first message to each one makes the proxy ask the
            // coordinator where that shard lives. Broadcast once so every shard home is resolved in one
            // wave, and check that every worker answers through the proxy before testing ordinary messages.
            var probe = proxySystem.CreateTestProbe();
            proxyRouter.Tell(new Broadcast("ready"), probe.Ref);
            var workers = new HashSet<IActorRef>();
            await foreach (var reply in probe.ReceiveNAsync(NumWorkers, TimeSpan.FromSeconds(60)))
            {
                Assert.Equal("ready", reply);
                workers.Add(probe.LastSender);
            }
            Assert.Equal(NumWorkers, workers.Count);

            // Each Ask has its own reply address. WhenAll returns results in request order.
            var proxyReplies = await Task.WhenAll(messages.Select(message => proxyRouter.Ask<int>(message, askTimeout)));
            Assert.Equal(messages, proxyReplies);
        }
        finally
        {
            if (proxySystem is not null)
                await proxySystem.DisposeAsync();
        }
        // </PushDaemonProxy>
    }

}

public class ProxySystem: Akka.Hosting.TestKit.TestKit
{
    private readonly Cluster _remoteCluster;

    public ProxySystem(ITestOutputHelper? output, ActorSystem remoteSystem)
        : base(nameof(ShardedDaemonProcessProxySpecs), output)
    {
        _remoteCluster = Cluster.Get(remoteSystem);
    }
    
    protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
    {
        builder
            .WithRemoting(new RemoteOptions
            {
                Port = 0
            })
            .WithClustering(new ClusterOptions
            {
                Roles = new[]{ "proxy" }
            })
            // Join cluster via WithActors (not AddStartup) so it runs before
            // WithShardedDaemonProcessProxy, which needs a formed cluster.
            .WithActors((system, _) =>
            {
                var cluster = Cluster.Get(system);
                cluster.Join(_remoteCluster.SelfAddress);
            })
            .WithShardedDaemonProcessProxy<ShardedDaemonProcessProxySpecs.ShardedDaemonRouter>(
                name: ShardedDaemonProcessProxySpecs.Name,
                numberOfInstances: ShardedDaemonProcessProxySpecs.NumWorkers,
                role: ShardedDaemonProcessProxySpecs.Role);
    }
}
