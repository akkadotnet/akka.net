//-----------------------------------------------------------------------
// <copyright file="ClusterLogSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.TestKit;
using Akka.Util.Internal;
using Xunit;

namespace Akka.Cluster.Tests
{
    public abstract class ClusterLogSpec : AkkaSpec
    {
        public const string Config = @"
            akka.cluster {
              auto-down-unreachable-after = 0s
              publish-stats-interval = 0s # always, when it happens
              run-coordinated-shutdown-when-down = off
            }
            akka.actor.provider = ""cluster""
            akka.remote.log-remote-lifecycle-events = off
            akka.remote.dot-netty.tcp.port = 0
            akka.loglevel = ""INFO""
            akka.loggers = [""Akka.TestKit.TestEventListener, Akka.TestKit""]";

        protected const string upLogMessage = " - event MemberUp";
        protected const string downLogMessage = " - event MemberDowned";
        protected static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
        protected readonly Address _selfAddress;
        protected readonly Cluster _cluster;

        internal ClusterReadView ClusterView { get { return _cluster.ReadView; } }

        protected ClusterLogSpec(ITestOutputHelper output, Config config = null)
            : base(config ?? Config, output)
        {
            _selfAddress = Sys.AsInstanceOf<ExtendedActorSystem>().Provider.DefaultAddress;
            _cluster = Cluster.Get(Sys);
        }

        /// <summary>
        /// Ensures the EventBusListener is ready by sending an Identify message and waiting for response.
        /// This prevents race conditions where cluster events are published before the listener is subscribed.
        /// </summary>
        protected async Task EnsureEventBusListenerReadyAsync()
        {
            var selection = Sys.ActorSelection("/system/clusterEventBusListener");
            selection.Tell(new Identify(1));
            var identity = await ExpectMsgAsync<ActorIdentity>(TimeSpan.FromSeconds(5));
            identity.Subject.ShouldNotBe(null);
        }

        protected async Task AwaitUpAsync()
        {
            await WithinAsync(Timeout, async() =>
            {
                await AwaitConditionAsync(() => Task.FromResult(ClusterView.IsSingletonCluster));
                ClusterView.Self.Address.ShouldBe(_selfAddress);
                ClusterView.Members.Select(m => m.Address).ShouldBe(new Address[] { _selfAddress });
                await AwaitAssertAsync(() => ClusterView.Status.ShouldBe(MemberStatus.Up));
            });
        }

        /// <summary>
        /// The expected log info pattern to intercept after a <see cref="Cluster.Join(Address)"/>.
        /// </summary>
        protected async Task JoinAsync(string expected)
        {
            await EventFilter
                .Info(contains: expected)
                .ExpectOneAsync(Timeout, async () => {
                    var tcs = new TaskCompletionSource<bool>();
                    _cluster.RegisterOnMemberUp(() =>
                    {
                        tcs.TrySetResult(true);
                    });
                    _cluster.Join(_selfAddress);
                    await tcs.Task.WaitAsync(Timeout);
                });
        }

        /// <summary>
        /// The expected log info pattern to intercept after a <see cref="Cluster.Down(Address)"/>.
        /// </summary>
        /// <param name="expected"></param>
        protected async Task DownAsync(string expected)
        {
            await EventFilter
                .Info(contains: expected)
                .ExpectOneAsync(Timeout, async () =>
                {
                    var events = CreateTestProbe();
                    Sys.EventStream.Subscribe(events.Ref, typeof(IClusterDiagnosticEvent));
                    _cluster.Down(_selfAddress, "maintenance");
                    var request = await events.ExpectMsgAsync<MembershipChangeRequested>(Timeout);
                    Assert.Equal(MembershipOperation.Down, request.Operation);
                    Assert.Equal(MembershipRequestSource.Api, request.Source);
                    Assert.Equal("maintenance", request.Reason);
                    Assert.Equal(_selfAddress, request.Target);
                    // IsTerminated is set at the start of Shutdown(), which is
                    // called by ShutdownSelfWhenDown() on the next LeaderActionsTick
                    // after the expected log message is emitted.
                    await AwaitConditionAsync(
                        () => Task.FromResult(_cluster.IsTerminated),
                        Timeout);
                });
        }
    }

    public class ClusterLogDefaultSpec : ClusterLogSpec
    {
        public ClusterLogDefaultSpec(ITestOutputHelper output)
            : base(output)
        { }

        [Fact]
        public async Task A_cluster_must_log_a_message_when_becoming_and_stopping_being_a_leader()
        {
            _cluster.Settings.LogInfo.ShouldBeTrue();
            _cluster.Settings.LogInfoVerbose.ShouldBeFalse();

            // Ensure EventBusListener is ready before joining
            await EnsureEventBusListenerReadyAsync();

            await JoinAsync("is the new leader");
            await AwaitUpAsync();
            await DownAsync("is no longer leader");
        }
    }

    public class ClusterLogVerboseDefaultSpec : ClusterLogSpec
    {
        public ClusterLogVerboseDefaultSpec(ITestOutputHelper output)
            : base(output)
        { }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_cluster_must_not_log_verbose_cluster_events_by_default(bool staleIncarnation)
        {
            _cluster.Settings.LogInfoVerbose.ShouldBeFalse();

            // Ensure EventBusListener is ready before joining
            await EnsureEventBusListenerReadyAsync();

            // Join the cluster but verify verbose log messages are NOT emitted
            await EventFilter
                .Info(contains: upLogMessage)
                .ExpectAsync(0, async () => {
                    var tcs = new TaskCompletionSource<bool>();
                    _cluster.RegisterOnMemberUp(() =>
                    {
                        tcs.TrySetResult(true);
                    });
                    _cluster.Join(_selfAddress);
                    await tcs.Task.WaitAsync(Timeout);
                });

            await AwaitUpAsync();

            // Down the cluster but verify verbose log messages are NOT emitted
            await EventFilter
                .Info(contains: downLogMessage)
                .ExpectAsync(0, async () =>
                {
                    var events = CreateTestProbe();
                    Sys.EventStream.Subscribe(events.Ref, typeof(MembershipChangeRequested));
                    var self = _cluster.SelfUniqueAddress;
                    var target = staleIncarnation ? new UniqueAddress(self.Address, self.Uid ^ 1) : self;
                    _cluster.Down(target, MembershipRequestSource.SplitBrainResolver);
                    var request = await events.ExpectMsgAsync<MembershipChangeRequested>(Timeout);
                    Assert.Equal(MembershipRequestSource.SplitBrainResolver, request.Source);
                    Assert.Equal(staleIncarnation ? null : self, request.Member?.UniqueAddress);
                    Assert.Equal<MemberStatus?>(staleIncarnation ? null : MemberStatus.Up, request.Member?.Status);
                    Assert.Equal<bool?>(staleIncarnation ? null : true, request.IsReachable);

                    // Wait for the cluster to shut down, confirming that
                    // MemberDowned events have been published and the
                    // EventBusListener has had a chance to log them.
                    await AwaitConditionAsync(
                        () => Task.FromResult(_cluster.IsTerminated),
                        Timeout);
                });
        }
    }

    public class ClusterLogVerboseEnabledSpec : ClusterLogSpec
    {
        public ClusterLogVerboseEnabledSpec(ITestOutputHelper output)
            : base(output, ConfigurationFactory
                  .ParseString("akka.cluster.log-info-verbose = on")
                  .WithFallback(ConfigurationFactory.ParseString(Config)))
        { }

        [Fact]
        public async Task A_cluster_must_log_verbose_cluster_events_when_log_info_verbose_is_on()
        {
            _cluster.Settings.LogInfoVerbose.ShouldBeTrue();

            // Ensure EventBusListener is ready and subscribed before joining
            await EnsureEventBusListenerReadyAsync();

            await JoinAsync(upLogMessage);
            await AwaitUpAsync();
            await DownAsync(downLogMessage);
        }
    }
}
