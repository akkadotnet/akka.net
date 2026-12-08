//-----------------------------------------------------------------------
// <copyright file="ClusterSingletonProxySpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Tools.Singleton;
using Akka.Configuration;
using Akka.Event;
using Akka.TestKit;
using Xunit;
using FluentAssertions;
using FluentAssertions.Extensions;

namespace Akka.Cluster.Tools.Tests.Singleton
{
    public class ClusterSingletonProxySpec : TestKit.Xunit.TestKit
    {
        public ClusterSingletonProxySpec(ITestOutputHelper output): base(output: output)
        {
        }
        
        [Fact]
        public async Task ClusterSingletonProxy_must_correctly_identify_the_singleton()
        {
            var seed = new ActorSys();
            seed.Cluster.Join(seed.Cluster.SelfAddress);

            var testSystems = new List<ActorSys>();
            for (var i = 0; i < 4; i++)
                testSystems.Add(new ActorSys(joinTo: seed.Cluster.SelfAddress));
            testSystems.Add(seed);

            try
            {
                // Every node has to see the whole cluster Up before the oldest member - and therefore the
                // singleton's home - is settled. The explicit interval matters: AwaitCondition polls at
                // max/10, so a 30s bound would otherwise only look every 3s.
                await AwaitConditionAsync(
                    () => Task.FromResult(testSystems.All(s =>
                        s.Cluster.State.Members.Count(m => m.Status == MemberStatus.Up) == testSystems.Count)),
                    TimeSpan.FromSeconds(30),
                    TimeSpan.FromMilliseconds(200));

                // Then wait for each proxy to actually resolve it, rather than folding cluster formation,
                // singleton startup and identification into the 25s message timeout below.
                foreach (var s in testSystems)
                    await s.AwaitSingletonIdentifiedAsync(TimeSpan.FromSeconds(30));

                foreach (var s in testSystems)
                    await s.TestProxyAsync("Hello");
                foreach (var s in testSystems)
                    await s.TestProxyAsync("World");
            }
            finally
            {
                // force everything to cleanup - the old Wait(30s) discarded its result, so on a slow
                // agent five cluster systems could still be shutting down while the next test ran
                await Task.WhenAll(testSystems.Select(s => s.Sys.Terminate()));
            }
        }

        [Fact]
        public async Task ClusterSingletonProxy_with_zero_buffering_should_work()
        {
            var seed = new ActorSys();
            seed.Cluster.Join(seed.Cluster.SelfAddress);

            var testSystem = new ActorSys(joinTo: seed.Cluster.SelfAddress, bufferSize: 0);

            // Buffering is off here, so a message sent before the proxy has resolved the singleton is
            // dropped, not queued - and TestProxyAsync sends once and then waits out its full 25s. Wait
            // on the proxy's own result rather than on membership, which does not imply identification.
            await testSystem.AwaitSingletonIdentifiedAsync(TimeSpan.FromSeconds(30));

            try
            {
                await testSystem.TestProxyAsync("Hello");
            }
            finally
            {
                // force everything to cleanup - the seed was left running before, and this assembly runs
                // its tests sequentially in one process, so it kept gossiping through everything after it
                await Task.WhenAll(testSystem.Sys.Terminate(), seed.Sys.Terminate());
            }
        }

        [Fact(DisplayName = "ClusterSingletonProxy should detect if its associated singleton failed to start after a period")]
        public async Task ClusterSingletonProxySingletonTimeoutTest()
        {
            ActorSys seed = null;
            ActorSys testSystem = null;

            try
            {
                seed = new ActorSys(output: Output);
                seed.Cluster.Join(seed.Cluster.SelfAddress);

                // singleton proxy is waiting for a singleton in a non-existent role
                testSystem = new ActorSys(
                    config: """
                            akka.cluster.singleton-proxy {
                                role = "non-existent"
                                log-singleton-identification-failure = true
                                singleton-identification-failure-period = 500ms
                            }
                            """,
                    output: Output);

                testSystem.IgnoreMessages<ClusterSingletonProxy.IdentifySingletonResult>();
                testSystem.Sys.EventStream.Subscribe<ClusterSingletonProxy.IdentifySingletonResult>(testSystem
                    .TestActor);
                testSystem.Cluster.Join(seed.Cluster.SelfAddress);
                // explicit bound: with none this inherited akka.test.single-expect-default (3s) and
                // polled at a third of a second, which is not a lot of room for a two-node join
                await AwaitConditionAsync(
                    () => Task.FromResult(testSystem.Cluster.State.Members.Count(m => m.Status == MemberStatus.Up) == 2),
                    TimeSpan.FromSeconds(30),
                    TimeSpan.FromMilliseconds(200));
                testSystem.IgnoreNoMessages();
                
                // proxy will emit IdentifySingletonTimedOut event locally if it could not find its associated singleton
                // within the detection period
                await AssertTimeoutFired();

                // proxy will continue to emit IdentifySingletonTimedOut event locally if it could not find its
                // associated singleton within the detection period
                await AssertTimeoutFired();
                
                return;
                async Task AssertTimeoutFired()
                {
                    var msg = await testSystem.ExpectMsgAsync<ClusterSingletonProxy.IdentifySingletonResult>(1.Seconds());
                    msg.SingletonName.Should().Be("singleton");
                    msg.Role.Should().Be("non-existent");
                }
            }
            finally
            {
                var tasks = new List<Task>();
                
                if(seed is not null)
                    tasks.Add(seed.Sys.Terminate());
                if(testSystem is not null)
                    tasks.Add(testSystem.Sys.Terminate());
                
                if(tasks.Any())
                    await Task.WhenAll(tasks);
            }
        }

        [Fact(DisplayName = "Should_not_report_identification_timeout_When_failure_period_has_not_elapsed")]
        public async Task Should_not_report_identification_timeout_When_failure_period_has_not_elapsed()
        {
            ActorSys testSystem = null;
            try
            {
                // the node never joins, so the proxy can't identify the singleton
                testSystem = new ActorSys(
                    config: """
                            akka.cluster.singleton-proxy {
                                log-singleton-identification-failure = true
                                singleton-identification-failure-period = 2s
                            }
                            """,
                    startSingleton: false,
                    output: Output);

                // nothing is reported while the failure period hasn't passed since the proxy started
                await testSystem.IdentifyProbe.ExpectNoMsgAsync(TimeSpan.FromSeconds(1.5));

                var result = await testSystem.IdentifyProbe.ExpectMsgAsync<ClusterSingletonProxy.IdentifySingletonResult>(
                    TimeSpan.FromSeconds(3));
                result.Result.Should().Be(ClusterSingletonProxy.IdentifyResult.Timeout);
            }
            finally
            {
                if (testSystem is not null)
                    await testSystem.Sys.Terminate();
            }
        }

        [Fact(DisplayName = "ClusterSingletonProxy should not start singleton identify detection if a singleton reference already found")]
        public async Task ClusterSingletonProxySingletonTimeoutTest2()
        {
            const string seedConfig = """
                                      akka.cluster {
                                          roles = [seed] # only start singletons on seed role
                                          min-nr-of-members = 1
                                          singleton.role = seed # only start singletons on seed role
                                          singleton-proxy.role = seed # only start singletons on seed role
                                      }
                                      """;
            
            ActorSys seed = null;
            ActorSys seed2 = null;
            ActorSys testSystem = null;

            try
            {
                seed = new ActorSys(config: seedConfig, output: Output);
                seed.Cluster.Join(seed.Cluster.SelfAddress);

                // need to make sure that cluster member age is correct. seed node should be oldest.
                await AwaitConditionAsync(
                    () => Task.FromResult(Cluster.Get(seed.Sys).State.Members.Count(m => m.Status == MemberStatus.Up) == 1),
                    TimeSpan.FromSeconds(30));

                seed2 = new ActorSys(config: seedConfig, output: Output);
                seed2.Cluster.Join(seed.Cluster.SelfAddress);

                // singleton proxy is waiting for a singleton in seed role
                testSystem = new ActorSys(
                    config: """
                            akka.cluster {
                                roles = [proxy]
                                singleton.role = seed # only start singletons on seed role
                                singleton-proxy {
                                    role = seed # only start singletons on seed role
                                    log-singleton-identification-failure = true
                                    singleton-identification-failure-period = 500ms
                                }
                            }
                            """,
                    startSingleton: false,
                    output: Output);

                testSystem.Sys.EventStream.Subscribe<ClusterSingletonProxy.IdentifySingletonResult>(testSystem.TestActor);
                testSystem.Cluster.Join(seed.Cluster.SelfAddress);

                // Fish rather than read-and-retry. This proxy publishes a Timeout result every 500ms until
                // it resolves the singleton, so the queue holds Timeouts ahead of the Success; the retry
                // loop that used to be here consumed one per attempt and got roughly one attempt anyway,
                // because AwaitAssertAsync with no bound and testSystem.ExpectMsgAsync with no bound each
                // resolved to the same 3s default and they belong to different TestKit instances, so the
                // budgets do not nest.
                await testSystem.FishForMessageAsync<ClusterSingletonProxy.IdentifySingletonResult>(
                    r => r.Result == ClusterSingletonProxy.IdentifyResult.Success,
                    TimeSpan.FromSeconds(30),
                    "waiting for the singleton proxy to identify the singleton");

                await testSystem.TestProxyAsync("hello");

                // timeout event should not fire
                await testSystem.ExpectNoMsgAsync(1.Seconds());

                // Second seed node left the cluster, no timeout should be fired because singleton is homed in the first seed
                await seed2.Sys.Terminate();
                
                // wait until MemberRemoved is triggered
                await AwaitConditionAsync(
                    () => Task.FromResult(Cluster.Get(seed.Sys).State.Members.Count(m => m.Status == MemberStatus.Up) == 2),
                    TimeSpan.FromSeconds(30));

                // timeout event should not fire
                await testSystem.ExpectNoMsgAsync(1.Seconds());

                // First seed node which homed the singleton left the cluster
                await seed.Sys.Terminate();
                
                await testSystem.FishForMessageAsync<ClusterSingletonProxy.IdentifySingletonResult>(
                    r => r.Result == ClusterSingletonProxy.IdentifyResult.Timeout,
                    TimeSpan.FromSeconds(30),
                    "waiting for the singleton proxy to report the lost singleton");

                // Proxy will emit IdentifySingletonTimedOut event locally because it lost the singleton reference
                // and no nodes are eligible to home the singleton
                await testSystem.ExpectMsgAsync<ClusterSingletonProxy.IdentifySingletonResult>(3.Seconds());
            }
            finally
            {
                var tasks = new List<Task>();
                
                if(seed is not null)
                    tasks.Add(seed.Sys.Terminate());
                if(seed2 is not null)
                    tasks.Add(seed2.Sys.Terminate());
                if(testSystem is not null)
                    tasks.Add(testSystem.Sys.Terminate());
                
                if(tasks.Any())
                    await Task.WhenAll(tasks);
            }
        }
        
        private class ActorSys : TestKit.Xunit.TestKit
        {
            private readonly TestProbe _identifyProbe;

            public Cluster Cluster { get; }

            public ActorSys(string name = "ClusterSingletonProxySystem", Address joinTo = null, int bufferSize = 1000, string config = null, bool startSingleton = true, ITestOutputHelper output = null)
                : base(ActorSystem.Create(
                    name: name, 
                    config: config is null 
                        ? ConfigurationFactory.ParseString(_cfg).WithFallback(DefaultConfig)
                        : ConfigurationFactory.ParseString(config).WithFallback(_cfg).WithFallback(DefaultConfig)), 
                    output: output)
            {
                Cluster = Cluster.Get(Sys);
                if (joinTo != null)
                {
                    Cluster.Join(joinTo);
                }

                if (startSingleton)
                {
                    Cluster.RegisterOnMemberUp(() =>
                    {
                        Sys.ActorOf(ClusterSingletonManager.Props(Props.Create(() => new Singleton()), PoisonPill.Instance,
                            ClusterSingletonManagerSettings.Create(Sys)
                                .WithRemovalMargin(TimeSpan.FromSeconds(5))), "singletonmanager");
                    });
                }

                // Subscribe before the proxy exists so its first result cannot be missed - the proxy
                // publishes on the event stream from PreStart onwards.
                _identifyProbe = CreateTestProbe("singleton-identify");
                Sys.EventStream.Subscribe<ClusterSingletonProxy.IdentifySingletonResult>(_identifyProbe.Ref);

                Proxy =
                    Sys.ActorOf(
                        ClusterSingletonProxy.Props(
                            "user/singletonmanager",
                            ClusterSingletonProxySettings.Create(Sys).WithBufferSize(bufferSize)),
                        $"singletonProxy-{Cluster.SelfAddress.Port ?? 0}");
            }

            public IActorRef Proxy { get; private set; }

            /// <summary>
            /// Receives every <see cref="ClusterSingletonProxy.IdentifySingletonResult"/> published since
            /// before the proxy was created.
            /// </summary>
            public TestProbe IdentifyProbe => _identifyProbe;

            /// <summary>
            /// Waits until this node's proxy has resolved the singleton. Membership alone does not prove
            /// that: a proxy with no singleton reference buffers what it is sent, and with BufferSize 0
            /// it drops it outright, so a send before this point can be lost with no trace.
            /// The proxy also publishes a Timeout result each failure period until it resolves the
            /// singleton, so fish for the Success rather than reading the first result off the queue.
            /// </summary>
            public async Task AwaitSingletonIdentifiedAsync(TimeSpan max)
            {
                await _identifyProbe.FishForMessageAsync<ClusterSingletonProxy.IdentifySingletonResult>(
                    r => r.Result == ClusterSingletonProxy.IdentifyResult.Success,
                    max,
                    "waiting for the singleton proxy to identify the singleton");
            }

            public async Task TestProxyAsync(string msg)
            {
                var probe = CreateTestProbe();
                probe.Send(Proxy, msg);

                // 25 seconds to make sure the singleton was started up
                await probe.ExpectMsgAsync("Got " + msg, TimeSpan.FromSeconds(25));
            }

            private static readonly string _cfg = @"
                akka {
                  loglevel = INFO
                  cluster {
                    auto-down-unreachable-after = 10s
                    min-nr-of-members = 2
                  }
                  actor.provider = ""cluster""
                  remote {
                    log-remote-lifecycle-events = off
                    dot-netty.tcp
                        {
                            hostname = ""127.0.0.1""
                            port = 0
                        }
                 }
              }";
        }

        private class Singleton : UntypedActor
        {
            private readonly ILoggingAdapter _log = Context.GetLogger();

            protected override void PreStart()
            {
                _log.Info("Singleton created on {0}", Cluster.Get(Context.System).SelfAddress);
            }

            protected override void OnReceive(object message)
            {
                Sender.Tell("Got " + message);
            }
        }
    }
}
