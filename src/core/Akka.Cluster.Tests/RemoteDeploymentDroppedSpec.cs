//-----------------------------------------------------------------------
// <copyright file="RemoteDeploymentDroppedSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Routing;
using Akka.Cluster.Tests.Serialization;
using Akka.Configuration;
using Akka.Event;
using Akka.Remote.Routing;
using Akka.Routing;
using Akka.TestKit;
using FluentAssertions;
using Xunit;

namespace Akka.Cluster.Tests
{
    /// <summary>
    /// With <c>Akka.DynamicTypeLoading</c> off a remote deployment is dropped and logged on the deploying node. Nothing
    /// throws, and a router does not keep recreating the routee.
    /// </summary>
    [Collection(DynamicTypeLoadingCollection.Name)]
    public sealed class RemoteDeploymentDroppedSpec : AkkaSpec
    {
        private const string SwitchName = "Akka.DynamicTypeLoading";

        // a router that recreated its routee would pass this long before the quiet window ends
        private const int HardCap = 20;

        public RemoteDeploymentDroppedSpec(ITestOutputHelper output) : base(output)
        {
        }

        private sealed class Echo : ReceiveActor
        {
            public Echo() => ReceiveAny(m => Sender.Tell(m));
        }

        public sealed class DropLogger : ReceiveActor
        {
            public DropLogger()
            {
                var drops = 0;
                Receive<InitializeLogger>(_ => Sender.Tell(new LoggerInitialized()));
                Receive<Error>(e => e.LogSource.Contains("ActorRefProvider"), _ =>
                {
                    if (++drops > HardCap)
                        Context.System.Terminate();
                    Context.System.EventStream.Publish(new Dropped());
                });
                ReceiveAny(_ => { });
            }
        }

        public sealed record Dropped;

        [Theory(DisplayName = "Should_DropAndLogWithoutThrowing_When_DeployingRemotelyWithDynamicTypeLoadingOff")]
        [InlineData("plain")]
        [InlineData("remote-pool")]
        [InlineData("cluster-pool")]
        [InlineData("cluster-join")]
        [InlineData("remote-pool-resizer")]
        public async Task Should_DropAndLogWithoutThrowing_When_DeployingRemotelyWithDynamicTypeLoadingOff(string kind)
        {
            var config = ConfigurationFactory.ParseString($@"
                akka.actor.provider = cluster
                akka.loggers = [""{typeof(DropLogger).AssemblyQualifiedName}""]
                akka.remote.dot-netty.tcp {{ hostname = 127.0.0.1, port = 0 }}");
            var hadSwitch = AppContext.TryGetSwitch(SwitchName, out var previous);
            var local = ActorSystem.Create("dropped", config);
            var peer = ActorSystem.Create("dropped", config);
            try
            {
                var cluster = Cluster.Get(local);
                await cluster.JoinAsync(cluster.SelfAddress);
                // cluster-join: the pool works on one node, then a second node joins
                var join = kind == "cluster-join";
                if (!join)
                    await JoinPeerAsync(cluster, peer);

                var probe = new TestProbe(local, Assertions);
                local.EventStream.Subscribe(probe.Ref, typeof(Dropped));
                var bystander = local.ActorOf(Props.Create(() => new Echo()), "bystander");

                var echo = Props.Create(() => new Echo());
                var node = Cluster.Get(peer).SelfAddress;
                var props = kind switch
                {
                    "plain" => echo.WithDeploy(new Deploy(new RemoteScope(node))),
                    "remote-pool" => new RemoteRouterConfig(new RoundRobinPool(1), [node]).Props(echo),
                    "remote-pool-resizer" => new RemoteRouterConfig(new RoundRobinPool(1, new DefaultResizer(1, 3, messagesPerResize: 1)), [node]).Props(echo),
                    _ => new ClusterRouterPool(new RoundRobinPool(2), new ClusterRouterPoolSettings(2, 1, join)).Props(echo)
                };

                if (!join)
                    AppContext.SetSwitch(SwitchName, false);
                var subject = local.ActorOf(props, "subject");
                if (join)
                {
                    await AwaitAssertAsync(async () => (await subject.Ask<Routees>(new GetRoutees(), TimeSpan.FromSeconds(3))).Members.Count().Should().Be(1), TimeSpan.FromSeconds(10));
                    AppContext.SetSwitch(SwitchName, false);
                    await JoinPeerAsync(cluster, peer);
                }

                // one error per deployment; a routee recreated after its Terminated would log again
                await probe.ExpectMsgAsync<Dropped>(TimeSpan.FromSeconds(15));
                await probe.ExpectNoMsgAsync(TimeSpan.FromSeconds(10));

                (await bystander.Ask<string>("alive", TimeSpan.FromSeconds(5))).Should().Be("alive");
                local.WhenTerminated.IsCompleted.Should().BeFalse();

                // the dropped routee terminated and was not replaced
                if (kind == "remote-pool-resizer")
                {
                    // a resizer redeploys the missing routee on each resize, so the drops follow the message rate. A tick that
                    // arrives while the previous resize is still running starts no resize, so each one is retried until it logs.
                    for (var i = 0; i < 3; i++)
                    {
                        await AwaitAssertAsync(async () =>
                        {
                            subject.Tell("tick");
                            await probe.ExpectMsgAsync<Dropped>(TimeSpan.FromSeconds(1));
                        }, TimeSpan.FromSeconds(15));
                    }
                }
                else if (kind is "cluster-pool" or "cluster-join")
                    (await subject.Ask<Routees>(new GetRoutees(), TimeSpan.FromSeconds(5))).Members.Count().Should().Be(join ? 1 : 0);
                else
                {
                    probe.Watch(subject);
                    await probe.ExpectTerminatedAsync(subject, TimeSpan.FromSeconds(10));
                }

                if (join)
                    (await subject.Ask<string>("routed", TimeSpan.FromSeconds(5))).Should().Be("routed");
            }
            finally
            {
                AppContext.SetSwitch(SwitchName, !hadSwitch || previous);
                await ShutdownAsync(local);
                await ShutdownAsync(peer);
            }
        }

        private async Task JoinPeerAsync(Cluster cluster, ActorSystem peer)
        {
            await Cluster.Get(peer).JoinAsync(cluster.SelfAddress);
            await AwaitAssertAsync(() => cluster.State.Members.Count(m => m.Status == MemberStatus.Up).Should().Be(2), TimeSpan.FromSeconds(15));
        }
    }
}
