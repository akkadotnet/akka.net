//-----------------------------------------------------------------------
// <copyright file="ShardedDaemonProcessProxySpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Tools.Singleton;
using Akka.Configuration;
using Akka.Routing;
using Akka.TestKit;
using Xunit;
using FluentAssertions;

namespace Akka.Cluster.Sharding.Tests;

public class ShardedDaemonProcessProxySpec : AkkaSpec
{
    private static Config GetConfig()
    {
        return ConfigurationFactory.ParseString(@"
                akka.loglevel = DEBUG
                akka.actor.provider = cluster
                akka.remote.dot-netty.tcp.port = 0
                akka.remote.dot-netty.tcp.hostname = localhost

                # ping often/start fast for test
                akka.cluster.sharded-daemon-process.keep-alive-interval = 1s
                akka.cluster.roles = [workers]
                akka.coordinated-shutdown.terminate-actor-system = off
                akka.coordinated-shutdown.run-by-actor-system-terminate = off")
            .WithFallback(ClusterSharding.DefaultConfig())
            .WithFallback(ClusterSingletonProxy.DefaultConfig())
            .WithFallback(DistributedData.DistributedData.DefaultConfig());
    }

    private readonly ActorSystem _proxySystem;

    public ShardedDaemonProcessProxySpec(ITestOutputHelper output)
        : base(GetConfig(), output: output)
    {
        _proxySystem = ActorSystem.Create(Sys.Name,
            ConfigurationFactory
                .ParseString("akka.cluster.roles=[proxy]").WithFallback(Sys.Settings.Config));
        InitializeLogger(_proxySystem, "PROXY");
    }
    
    private class EchoActor : ReceiveActor
    {
        public static Props EchoProps(int i) => Props.Create(() => new EchoActor());
        
        public EchoActor()
        {
            ReceiveAny(msg => Sender.Tell(msg));
        }
    }
    
    [Fact]
    public async Task ShardedDaemonProcessProxy_must_start_daemon_process_on_proxy()
    {
        // form a cluster with one node
        Cluster.Get(Sys).Join(Cluster.Get(Sys).SelfAddress);
        Cluster.Get(_proxySystem).Join(Cluster.Get(Sys).SelfAddress);
        
        // validate that we have a 2 node cluster with both members marked as up; joining plus gossip
        // convergence can take longer than the default 3 s assertion budget on a busy CI agent
        await AwaitAssertAsync(() =>
        {
            Cluster.Get(Sys).State.Members.Count(x => x.Status == MemberStatus.Up).Should().Be(2);
            Cluster.Get(_proxySystem).State.Members.Count(x => x.Status == MemberStatus.Up).Should().Be(2);
        }, TimeSpan.FromSeconds(30));
        
        var askTimeout = Dilated(TimeSpan.FromSeconds(30));

        // <PushDaemon>
        // start the daemon process on the host
        var name = "daemonTest";
        var targetRole = "workers";
        var numWorkers = 10;
        var settings = ShardedDaemonProcessSettings.Create(Sys).WithRole(targetRole);
        var host = ShardedDaemonProcess.Get(Sys).Init(name, numWorkers, EchoActor.EchoProps, settings, PoisonPill.Instance);
        Assert.NotNull(host);
        
        // Send one message per worker without waiting for each shard to start in turn.
        var messages = Enumerable.Range(0, numWorkers).ToArray();
        var hostReplies = await Task.WhenAll(messages.Select(message => host.Ask<int>(message, askTimeout)));
        hostReplies.Should().Equal(messages);
        // </PushDaemon>
        
        // <PushDaemonProxy>
        // start the proxy on the proxy system, which runs on a different role not capable of hosting workers
        IActorRef proxy = ShardedDaemonProcess.Get(_proxySystem).InitProxy(name, numWorkers, targetRole);
        // </PushDaemonProxy>

        // Each worker is its own shard, so the first message to each one makes the proxy ask the
        // coordinator where that shard lives. Broadcast once so every shard home is resolved in one
        // wave, and check that every worker answers through the proxy before testing ordinary messages.
        var probe = CreateTestProbe(_proxySystem);
        proxy.Tell(new Broadcast("ready"), probe.Ref);
        var workers = new HashSet<IActorRef>();
        await foreach (var reply in probe.ReceiveNAsync(numWorkers, TimeSpan.FromSeconds(60)))
        {
            reply.Should().Be("ready");
            workers.Add(probe.LastSender);
        }
        workers.Count.Should().Be(numWorkers);

        // <PushDaemonProxyAsk>
        // Each Ask has its own reply address. WhenAll returns results in request order.
        var proxyReplies = await Task.WhenAll(messages.Select(message => proxy.Ask<int>(message, askTimeout)));
        proxyReplies.Should().Equal(messages);
        // </PushDaemonProxyAsk>
    }

    protected override void AfterAll()
    {
        Shutdown(_proxySystem);
        base.AfterAll();
    }
}
