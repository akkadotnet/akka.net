//-----------------------------------------------------------------------
// <copyright file="ShardedDaemonProcessSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Tools.Singleton;
using Akka.Configuration;
using Akka.Event;
using Akka.TestKit;
using Xunit;

namespace Akka.Cluster.Sharding.Tests
{
    public class ShardedDaemonProcessSpec : AkkaSpec
    {
        private sealed class Stop
        {
            public static Stop Instance { get; } = new();

            private Stop()
            {
            }
        }

        private sealed class Started
        {
            public int Id { get; }
            public IActorRef SelfRef { get; }

            public Started(int id, IActorRef selfRef)
            {
                Id = id;
                SelfRef = selfRef;
            }
        }

        private class MyActor : UntypedActor
        {
            public int Id { get; }
            public IActorRef Probe { get; }

            public static Props Props(int id, IActorRef probe) =>
                Actor.Props.Create(() => new MyActor(id, probe));

            public MyActor(int id, IActorRef probe)
            {
                Id = id;
                Probe = probe;
            }

            protected override void PreStart()
            {
                base.PreStart();
                Probe.Tell(new Started(Id, Context.Self));
            }

            protected override void OnReceive(object message)
            {
                if (message is Stop _)
                    Context.Stop(Self);
            }
        }

        private static Config GetConfig()
        {
            return ConfigurationFactory.ParseString(@"
                akka.actor.provider = cluster
                akka.remote.dot-netty.tcp.port = 0
                akka.remote.dot-netty.tcp.hostname = 127.0.0.1

                # ping often/start fast for test
                akka.cluster.sharded-daemon-process.keep-alive-interval = 1s

                akka.coordinated-shutdown.terminate-actor-system = off
                akka.coordinated-shutdown.run-by-actor-system-terminate = off")
                .WithFallback(ClusterSharding.DefaultConfig())
                .WithFallback(ClusterSingletonProxy.DefaultConfig());
        }

        public ShardedDaemonProcessSpec(ITestOutputHelper output)
            : base(GetConfig(), output)
        {
        }

        [Fact]
        public async Task ShardedDaemonProcess_must_have_a_single_node_cluster_running_first()
        {
            await JoinClusterAsync();

            // The cluster read view can observe MemberUp after the join callback completes.
            await AwaitAssertAsync(() => Assert.Equal(MemberStatus.Up, Cluster.Get(Sys).SelfMember.Status),
                TimeSpan.FromSeconds(30));
        }

        [Fact]
        public async Task ShardedDaemonProcess_must_start_N_actors_with_unique_ids()
        {
            await JoinClusterAsync();

            const int actorCount = 5;
            var probe = CreateTestProbe();
            ShardedDaemonProcess.Get(Sys).Init("a", actorCount, id => MyActor.Props(id, probe.Ref));

            await ReceiveStartedActorsAsync(probe, actorCount);
            await probe.ExpectNoMsgAsync(TimeSpan.FromSeconds(3));
        }

        [Fact]
        public async Task ShardedDaemonProcess_must_restart_actors_if_they_stop()
        {
            await JoinClusterAsync();

            const int actorCount = 2;
            var probe = CreateTestProbe();
            ShardedDaemonProcess.Get(Sys).Init("stop", actorCount, id => MyActor.Props(id, probe.Ref));

            var started = await ReceiveStartedActorsAsync(probe, actorCount);
            foreach (var actor in started.Values)
                actor.Tell(Stop.Instance);

            var restarted = await ReceiveStartedActorsAsync(probe, actorCount);
            foreach (var (id, actor) in started)
                Assert.NotEqual(actor, restarted[id]);
        }

        [Fact]
        public async Task ShardedDaemonProcess_must_not_run_if_the_role_does_not_match_node_role()
        {
            await JoinClusterAsync();

            var probe = CreateTestProbe();
            var settings = ShardedDaemonProcessSettings.Create(Sys).WithRole("workers");
            var actorRef = ShardedDaemonProcess.Get(Sys).Init("roles", 3, id => MyActor.Props(id, probe.Ref), settings,
                PoisonPill.Instance);
            Assert.Null(actorRef);

            await probe.ExpectNoMsgAsync(TimeSpan.FromSeconds(3));
        }

        private async Task JoinClusterAsync()
        {
            var cluster = Cluster.Get(Sys);
            using var timeout = new CancellationTokenSource(Dilated(TimeSpan.FromSeconds(30)));
            await cluster.JoinAsync(cluster.SelfAddress, timeout.Token);
        }

        private static async Task<Dictionary<int, IActorRef>> ReceiveStartedActorsAsync(TestProbe probe, int actorCount)
        {
            var actors = new Dictionary<int, IActorRef>(actorCount);
            await foreach (var message in probe.ReceiveNAsync(actorCount, TimeSpan.FromSeconds(15)))
            {
                var started = Assert.IsType<Started>(message);
                Assert.InRange(started.Id, 0, actorCount - 1);
                Assert.True(actors.TryAdd(started.Id, started.SelfRef), $"Daemon actor {started.Id} started more than once.");
            }

            return actors;
        }

        // only used in documentation
        private class TagProcessor : ReceiveActor
        {
            public string Tag { get; }

            public static Props Props(string tag) =>
                Actor.Props.Create(() => new TagProcessor(tag));

            public TagProcessor(string tag) => Tag = tag;

            protected override void PreStart()
            {
                // start the processing ...
                base.PreStart();
                Context.System.Log.Debug("Starting processor for tag {0}", Tag);
            }
        }

        private void DocExample()
        {
            #region tag-processing

            var tags = new[] { "tag-1", "tag-2", "tag-3" };
            ShardedDaemonProcess.Get(Sys).Init("TagProcessors", tags.Length, id => TagProcessor.Props(tags[id]));

            #endregion
        }
    }
}
