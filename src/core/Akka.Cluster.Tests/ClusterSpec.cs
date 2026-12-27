//-----------------------------------------------------------------------
// <copyright file="ClusterSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Event;
using Akka.TestKit;
using Akka.TestKit.Extensions;
using Akka.Util.Internal;
using Xunit;
using FluentAssertions;
using Akka.Util;
using FluentAssertions.Extensions;
using static FluentAssertions.FluentActions;

namespace Akka.Cluster.Tests
{
    public class ClusterSpec : AkkaSpec
    {

        /*
         * Portability note: all of the _cluster.Join(selfAddress) calls are necessary here, whereas they are not in the JVM
         * because the JVM test suite relies on side-effects from one test to another, whereas all of our tests are fully isolated.
         */

        private static readonly Config Config = ConfigurationFactory.ParseString(@"    
            akka.loglevel = DEBUG
            akka.cluster {
              auto-down-unreachable-after = 0s
              periodic-tasks-initial-delay = 120 s
              publish-stats-interval = 0 s # always, when it happens
              run-coordinated-shutdown-when-down = off
              app-version = ""1.2.3""
            }
            akka.actor.serialize-messages = on
            akka.actor.provider = ""Akka.Cluster.ClusterActorRefProvider, Akka.Cluster""
            akka.coordinated-shutdown.terminate-actor-system = off
            akka.coordinated-shutdown.run-by-actor-system-terminate = off
            akka.remote.log-remote-lifecycle-events = off
            akka.remote.dot-netty.tcp.port = 0");

        public IActorRef Self { get { return TestActor; } }

        readonly Address _selfAddress;
        readonly Cluster _cluster;

        internal ClusterReadView ClusterView { get { return _cluster.ReadView; } }

        public ClusterSpec(ITestOutputHelper output)
            : base(Config, output)
        {
            _selfAddress = Sys.AsInstanceOf<ExtendedActorSystem>().Provider.DefaultAddress;
            _cluster = Cluster.Get(Sys);
        }

        internal void LeaderActions()
        {
            _cluster.ClusterCore.Tell(InternalClusterAction.LeaderActionsTick.Instance);
        }

        [Fact]
        public void A_cluster_must_use_the_address_of_the_remote_transport()
        {
            _cluster.SelfAddress.Should().Be(_selfAddress);
        }

        [Fact]
        public async Task A_cluster_must_initially_become_singleton_cluster_when_joining_itself_and_reach_convergence()
        {
            ClusterView.Members.Count.Should().Be(0);
            _cluster.Join(_selfAddress);
            LeaderActions(); // Joining -> Up
            await AwaitConditionAsync(() => Task.FromResult(ClusterView.IsSingletonCluster));
            ClusterView.Self.Address.Should().Be(_selfAddress);
            ClusterView.Members.Select(m => m.Address).ToImmutableHashSet()
                .Should().BeEquivalentTo(ImmutableHashSet.Create(_selfAddress));
            await AwaitAssertAsync(() => ClusterView.Status.Should().Be(MemberStatus.Up));
            ClusterView.Self.AppVersion.Should().Be(AppVersion.Create("1.2.3"));
            ClusterView.Members.First(i => i.Address == _selfAddress).AppVersion.Should().Be(AppVersion.Create("1.2.3"));
            ClusterView.State.HasMoreThanOneAppVersion.Should().BeFalse();
        }

        [Fact]
        public async Task A_cluster_must_publish_initial_state_as_snapshot_to_subscribers()
        {
            try
            {
                _cluster.Subscribe(TestActor, ClusterEvent.InitialStateAsSnapshot, typeof(ClusterEvent.IMemberEvent));
                await ExpectMsgAsync<ClusterEvent.CurrentClusterState>();
            }
            finally
            {
                _cluster.Unsubscribe(TestActor);
            }
        }

        [Fact]
        public async Task A_cluster_must_publish_initial_state_as_events_to_subscribers()
        {
            try
            {
                _cluster.Join(_selfAddress);
                LeaderActions(); // Joining -> Up

                _cluster.Subscribe(TestActor, ClusterEvent.InitialStateAsEvents, typeof(ClusterEvent.IMemberEvent));
                await ExpectMsgAsync<ClusterEvent.MemberUp>();
            }
            finally
            {
                _cluster.Unsubscribe(TestActor);
            }
        }

        [Fact]
        public async Task A_cluster_must_send_current_cluster_state_to_one_receiver_when_requested()
        {
            _cluster.SendCurrentClusterState(TestActor);
            await ExpectMsgAsync<ClusterEvent.CurrentClusterState>();
        }

        [Fact]
        public async Task A_cluster_must_publish_member_removed_when_shutdown()
        {
            var callbackProbe = CreateTestProbe();
            _cluster.RegisterOnMemberRemoved(() =>
            {
                callbackProbe.Tell("OnMemberRemoved");
            });

            _cluster.RegisterOnMemberUp(() =>
            {
                callbackProbe.Tell("OnMemberUp");
            });

            _cluster.Join(_selfAddress);
            LeaderActions(); // Joining -> Up
            await callbackProbe.ExpectMsgAsync("OnMemberUp"); // verify that callback hooks are registered


            _cluster.Subscribe(TestActor, new[] { typeof(ClusterEvent.MemberRemoved) });
            // first, is in response to the subscription
            await ExpectMsgAsync<ClusterEvent.CurrentClusterState>();

            _cluster.Shutdown();
            (await ExpectMsgAsync<ClusterEvent.MemberRemoved>()).Member.Address.Should().Be(_selfAddress);

            await callbackProbe.ExpectMsgAsync("OnMemberRemoved");
        }

        /// <summary>
        /// https://github.com/akkadotnet/akka.net/issues/2442
        /// </summary>
        [Fact]
        public async Task BugFix_2442_RegisterOnMemberUp_should_fire_if_node_already_up()
        {
            _cluster.Join(_selfAddress);
            LeaderActions(); // Joining -> Up

            // Member should already be up
            _cluster.Subscribe(TestActor, ClusterEvent.InitialStateAsEvents, new[] { typeof(ClusterEvent.IMemberEvent) });
            await ExpectMsgAsync<ClusterEvent.MemberUp>();

            var callbackProbe = CreateTestProbe();
            _cluster.RegisterOnMemberUp(() =>
            {
                callbackProbe.Tell("RegisterOnMemberUp");
            });
            await callbackProbe.ExpectMsgAsync("RegisterOnMemberUp");
        }

        [Fact]
        public async Task A_cluster_must_complete_LeaveAsync_task_upon_being_removed()
        {
            var sys2 = ActorSystem.Create("ClusterSpec2", ConfigurationFactory.ParseString(@"
                akka.actor.provider = ""cluster""
                akka.remote.dot-netty.tcp.port = 0
                akka.coordinated-shutdown.run-by-clr-shutdown-hook = off
                akka.coordinated-shutdown.terminate-actor-system = off
                akka.coordinated-shutdown.run-by-actor-system-terminate = off
                akka.cluster.run-coordinated-shutdown-when-down = off
            ").WithFallback(TestKit.Configs.TestConfigs.DefaultConfig));
            InitializeLogger(sys2);

            var probe = CreateTestProbe(sys2);
            Cluster.Get(sys2).Subscribe(probe.Ref, typeof(ClusterEvent.IMemberEvent));
            await probe.ExpectMsgAsync<ClusterEvent.CurrentClusterState>();

            Cluster.Get(sys2).Join(Cluster.Get(sys2).SelfAddress);
            await probe.ExpectMsgAsync<ClusterEvent.MemberUp>();

            var leaveTask = Cluster.Get(sys2).LeaveAsync();

            leaveTask.IsCompleted.Should().BeFalse();
            await probe.ExpectMsgAsync<ClusterEvent.MemberLeft>();
            // MemberExited might not be published before MemberRemoved
            var removed = (ClusterEvent.MemberRemoved)await probe.FishForMessageAsync(m => m is ClusterEvent.MemberRemoved);
            removed.PreviousStatus.Should().BeEquivalentTo(MemberStatus.Exiting);

            await leaveTask.WaitAsync(RemainingOrDefault);

            // A second call for LeaveAsync should complete immediately (should be the same task as before)
            Cluster.Get(sys2).LeaveAsync().IsCompleted.Should().BeTrue();
        }

        [Fact]
        public async Task A_cluster_must_return_completed_LeaveAsync_task_if_member_already_removed()
        {
            // Subscribe before joining and await the snapshot, so the publisher has registered the
            // subscription before any membership event can be published.
            _cluster.Subscribe(TestActor, typeof(ClusterEvent.MemberUp), typeof(ClusterEvent.MemberRemoved));
            await ExpectMsgAsync<ClusterEvent.CurrentClusterState>();

            // Join cluster. Awaiting MemberUp before issuing any further command orders everything
            // behind the join, guaranteeing the daemon has already processed it. Cluster.ClusterCore
            // always targets /system/cluster for the life of the extension, so two commands from the
            // same sender are already delivered in order without this wait; the MemberUp wait is
            // still the stronger barrier, since it proves the join was processed, not merely
            // enqueued, before Leave is sent.
            _cluster.Join(_selfAddress);
            await ExpectMsgAsync<ClusterEvent.MemberUp>(TimeSpan.FromSeconds(10));

            // Leave the cluster prior to calling LeaveAsync()
            _cluster.Leave(_selfAddress);

            // Leaving to Exiting takes exactly one leader pass, and removal follows from the
            // coordinated-shutdown round trip that pass starts, so no further tick is needed.
            LeaderActions();
            (await ExpectMsgAsync<ClusterEvent.MemberRemoved>(TimeSpan.FromSeconds(10))).Member.Address.Should().Be(_selfAddress);

            // LeaveAsync() task expected to complete immediately
            await _cluster.LeaveAsync().WaitAsync(RemainingOrDefault);
        }

        [Fact]
        public async Task A_cluster_must_cancel_LeaveAsync_task_if_CancellationToken_fired_before_node_left()
        {
            // See the sibling already-removed fact above for why the MemberUp wait below is a
            // barrier: subscribe before joining and await the snapshot, so the publisher has
            // registered the subscription before any membership event can be published.
            _cluster.Subscribe(TestActor, typeof(ClusterEvent.MemberUp), typeof(ClusterEvent.MemberRemoved));
            await ExpectMsgAsync<ClusterEvent.CurrentClusterState>();

            _cluster.Join(_selfAddress);
            await ExpectMsgAsync<ClusterEvent.MemberUp>(TimeSpan.FromSeconds(10));

            // Requesting leave with cancellation token
            var cts = new CancellationTokenSource();
            var task1 = _cluster.LeaveAsync(cts.Token);

            // Requesting another leave without cancellation
            var task2 = _cluster.LeaveAsync(default);

            // Cancelling the first task
            cts.Cancel();
            await AwaitConditionAsync(() => task1.IsCanceled, TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(100), "Task should be cancelled");

            // Second task should continue awaiting for cluster leave
            task2.IsCompleted.Should().BeFalse();

            // Leaving to Exiting takes exactly one leader pass, and removal follows from the
            // coordinated-shutdown round trip that pass starts, so no further tick is needed.
            LeaderActions();
            (await ExpectMsgAsync<ClusterEvent.MemberRemoved>(TimeSpan.FromSeconds(10))).Member.Address.Should().Be(_selfAddress);

            // Second task should complete (not cancelled)
            await AwaitConditionAsync(() => task2.IsCompleted && !task2.IsCanceled, TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(100), "Task should be completed, but not cancelled.");

            // Subsequent LeaveAsync() tasks expected to complete immediately (not cancelled)
            var task3 = _cluster.LeaveAsync();
            await AwaitConditionAsync(() => task3.IsCompleted && !task3.IsCanceled, TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(100), "Task should be completed, but not cancelled.");
        }

        [Fact]
        public async Task A_cluster_must_process_a_Leave_issued_immediately_after_Join_from_the_same_thread()
        {
            // Ordering-contract regression test for Cluster.ClusterCore (see the XML doc on that
            // property in Cluster.cs for the full mechanism). ClusterCore used to switch from the
            // /system/cluster supervisor to a direct reference to the resolved core daemon the
            // instant that ref was published, mid-startup. Akka's FIFO delivery guarantee holds only
            // per (sender, receiver) pair, so a Join and a Leave issued back-to-back by the same
            // caller -- one on each side of that switch, with no await between them -- could ride
            // different mailboxes for part of the trip and arrive at the core daemon reordered. A
            // Leave that overtook its own JoinTo was dead-lettered by ClusterCoreDaemon's
            // Uninitialized behavior (it does not handle ClusterUserAction.Leave), and because
            // LeaveSelf used to send its Leave message only once, that loss was permanent: the
            // member never left the cluster and every later LeaveAsync() call returned the same
            // memoized, never-completing task.
            //
            // This test does not try to land inside that (sub-millisecond) window -- the point of
            // the fix is that it no longer matters whether it does. Subscribe first so no
            // MemberRemoved can be missed, then issue Join immediately followed by Leave with no
            // await between them, exactly as described above, then drive the leader until the
            // member is removed. LeaderActionsTick is an at-most-once drive (nothing on the periodic
            // schedule ever fires here -- see periodic-tasks-initial-delay = 120s on the class-level
            // Config -- so LeaderActions() is the only thing that ever advances the member), and
            // re-ticking is required rather than firing a fixed number of times: Exiting -> Removed
            // runs through a CoordinatedShutdown round-trip, so the number of ticks it takes is not
            // fixed. Over-ticking is free -- Leaving(address) is a no-op once the member is not
            // Joining/WeaklyUp/Up, and a tick that finds nothing to do logs nothing.
            var probe = CreateTestProbe();
            _cluster.Subscribe(probe.Ref, typeof(ClusterEvent.MemberRemoved));
            await probe.ExpectMsgAsync<ClusterEvent.CurrentClusterState>();

            _cluster.Join(_selfAddress);
            _cluster.Leave(_selfAddress); // <-- no await between this and the Join above

            // Settings-derived bound: ten leader-action intervals is generous headroom for the
            // handful of ticks a real periodic scheduler would need to walk this member through
            // Joining -> Up -> Leaving -> Exiting -> Removed, while still failing promptly -- rather
            // than hanging for the test-runner's own timeout -- if the Leave was lost.
            var bound = TimeSpan.FromTicks(_cluster.Settings.LeaderActionsInterval.Ticks * 10);

            ClusterEvent.MemberRemoved removed = null;
            await AwaitConditionAsync(
                async () =>
                {
                    LeaderActions();
                    removed = await probe.ReceiveOneAsync(TimeSpan.FromMilliseconds(200)) as ClusterEvent.MemberRemoved;
                    return removed != null;
                },
                bound,
                TimeSpan.FromMilliseconds(50),
                "Leave issued immediately after Join (same thread, no await between them) must still remove the member");

            removed.Member.Address.Should().Be(_selfAddress);
        }

        [Fact]
        public async Task A_cluster_must_resend_Leave_on_a_later_LeaveAsync_call_after_an_earlier_send_was_lost()
        {
            // Discriminates the LeaveSelf re-send fix directly (the sibling test above does not).
            // Calling LeaveAsync() before any Join sends a ClusterUserAction.Leave to ClusterCore
            // (always /system/cluster -- see the XML doc on that property in Cluster.cs). Any
            // traffic that arrives before ClusterDaemon has processed its own Init is stashed there
            // and forwarded once initialized (see ClusterDaemon.Uninitialized), so the Leave still
            // reaches the core daemon even if it beats Init -- but since no Join has happened yet,
            // it lands on ClusterCoreDaemon's own Uninitialized behavior, which has no case for
            // ClusterUserAction.Leave: the command is unhandled and dropped. LeaveSelf() has already
            // memoized a Task tied to MemberRemoved by this point. Pre-fix, LeaveSelf() sent Leave
            // only on the call that won the CAS, so that lost send was the only one that would ever
            // go out: every later LeaveAsync() call for the life of the process returned the same
            // never-completing memoized task. Post-fix, the Leave send repeats on every call, so the
            // second call below actually reaches the now-joined member and the memoized task
            // completes.
            // Assert the premise instead of merely assuming it: ClusterCoreDaemon.Uninitialized
            // (see the default case there) has no branch for ClusterUserAction.Leave, so it falls
            // through to ReceiveExitingCompleted (false for a Leave) and then Unhandled, whose
            // ClusterCoreDaemon override only special-cases ITick/Gossip*/ExitingConfirmed -- so it
            // calls the base ActorBase.Unhandled, which publishes an UnhandledMessage to the
            // EventStream. Subscribing a dedicated probe for that lets this fact fail here, instead
            // of silently no longer discriminating, if ClusterCoreDaemon.Uninitialized ever grows a
            // case for Leave.
            var unhandledProbe = CreateTestProbe();
            Sys.EventStream.Subscribe(unhandledProbe.Ref, typeof(UnhandledMessage));

            var leaveBeforeJoin = _cluster.LeaveAsync();

            // Other unhandled messages can reach the EventStream during startup; skip them and log
            // them so a stray is visible in test output if it ever shows up.
            var strays = new ArrayList();
            await unhandledProbe.FishForMessageAsync<UnhandledMessage>(
                u => u.Message is ClusterUserAction.Leave
                     && u.Recipient.Path.ToStringWithoutAddress().EndsWith("/system/cluster/core/daemon"),
                strays,
                RemainingOrDefault,
                hint: "the pre-Join Leave should be dropped by ClusterCoreDaemon.Uninitialized and published as an UnhandledMessage");
            foreach (var stray in strays)
                Log.Info("Skipped unrelated UnhandledMessage while waiting for pre-Join Leave: {0}", stray);
            Sys.EventStream.Unsubscribe(unhandledProbe.Ref, typeof(UnhandledMessage));

            _cluster.Subscribe(TestActor, typeof(ClusterEvent.MemberUp));
            await ExpectMsgAsync<ClusterEvent.CurrentClusterState>();

            _cluster.Join(_selfAddress);
            LeaderActions(); // Joining -> Up
            await ExpectMsgAsync<ClusterEvent.MemberUp>(TimeSpan.FromSeconds(10));

            // Not completed yet: nothing has driven Leaving -> Exiting -> Removed at this point.
            leaveBeforeJoin.IsCompleted.Should().BeFalse();

            // Same memoized task as the first call -- only the Leave send itself repeats.
            var leaveAfterJoin = _cluster.LeaveAsync();
            leaveAfterJoin.Should().BeSameAs(leaveBeforeJoin);

            // Leaving to Exiting takes exactly one leader pass, and removal follows from the
            // coordinated-shutdown round trip that pass starts, so no further tick is needed.
            LeaderActions();

            // Dilated, consistent with the sibling facts above (RemainingOrDefault / dilated
            // ExpectMsgAsync) -- equivalent to the raw 10s today (this spec sets no timefactor),
            // but scales correctly if one is ever introduced.
            await leaveAfterJoin.WaitAsync(Dilated(TimeSpan.FromSeconds(10)));
            leaveAfterJoin.IsCompleted.Should().BeTrue();
        }

        [Fact]
        public async Task A_cluster_must_be_allowed_to_join_and_leave_with_local_address()
        {
            var sys2 = ActorSystem.Create("ClusterSpec2", ConfigurationFactory.ParseString(@"akka.actor.provider = ""Akka.Cluster.ClusterActorRefProvider, Akka.Cluster""
        akka.remote.dot-netty.tcp.port = 0"));
            InitializeLogger(sys2);

            try
            {
                var @ref = sys2.ActorOf(Props.Empty);
                Cluster.Get(sys2).Join(@ref.Path.Address); // address doesn't contain full address information
                await WithinAsync(5.Seconds(), async () =>
                {
                    await AwaitAssertAsync(() =>
                    {
                        Cluster.Get(sys2).State.Members.Count.Should().Be(1);
                        Cluster.Get(sys2).State.Members.First().Status.Should().Be(MemberStatus.Up);
                    });
                });

                Cluster.Get(sys2).Leave(@ref.Path.Address);

                await WithinAsync(5.Seconds(), async () =>
                {
                    await AwaitAssertAsync(() =>
                    {
                        Cluster.Get(sys2).IsTerminated.Should().BeTrue();
                    });
                });
            }
            finally
            {
                await ShutdownAsync(sys2);
            }
        }

        [Fact]
        public async Task A_cluster_must_be_able_to_JoinAsync()
        {
            var timeout = TimeSpan.FromSeconds(15);

            try
            {
                await _cluster.JoinAsync(_selfAddress).WaitAsync(timeout);
                LeaderActions();
                // Member should already be up
                _cluster.Subscribe(TestActor, ClusterEvent.InitialStateAsEvents, typeof(ClusterEvent.IMemberEvent));
                await ExpectMsgAsync<ClusterEvent.MemberUp>();

                // join second time - response should be immediate success
                await _cluster.JoinAsync(_selfAddress).WaitAsync(100.Milliseconds());
            }
            finally
            {
                _cluster.Shutdown();
            }

            // JoinAsync should fail after cluster has been shutdown - a manual actor system restart is required
            await Awaiting(async () =>
                {
                    var task = _cluster.JoinAsync(_selfAddress);
                    LeaderActions();
                    await task;
                })
                .Should().ThrowAsync<ClusterJoinFailedException>()
                .WaitAsync(timeout);
        }

        [Fact]
        public async Task A_cluster_JoinAsync_must_fail_if_could_not_connect_to_cluster()
        {
            var config = ConfigurationFactory.ParseString("akka.actor.serialize-messages = off")
                .WithFallback(Config);
            var sys = ActorSystem.Create(nameof(ClusterSpec), config);
            InitializeLogger(sys);
            var cluster = Cluster.Get(sys);
            var selfAddress = sys.AsInstanceOf<ExtendedActorSystem>().Provider.DefaultAddress;
            
            try
            {
                await Awaiting(async () =>
                    {
                        using var cts = new CancellationTokenSource(10.Seconds());
                        var nonExisting = Address.Parse($"akka.tcp://{selfAddress.System}@127.0.0.1:9999/");
                        var task = cluster.JoinAsync(nonExisting, cts.Token);
                        LeaderActions();
                        await task;
                    })
                    .Should().ThrowAsync<ClusterJoinFailedException>()
                    .WaitAsync(15.Seconds());
            }
            finally
            {
                await ShutdownAsync(sys);
            }
        }

        [Fact]
        public async Task A_cluster_must_be_able_to_join_async_to_seed_nodes()
        {
            var timeout = TimeSpan.FromSeconds(10);

            try
            {
                await _cluster.JoinSeedNodesAsync(new[] { _selfAddress }).WaitAsync(timeout);
                LeaderActions();
                // Member should already be up
                _cluster.Subscribe(TestActor, ClusterEvent.InitialStateAsEvents, typeof(ClusterEvent.IMemberEvent));
                await ExpectMsgAsync<ClusterEvent.MemberUp>();

                // join second time - response should be immediate success
                await _cluster.JoinSeedNodesAsync(new[] { _selfAddress }).WaitAsync(100.Milliseconds());
            }
            finally
            {
                _cluster.Shutdown();
            }

            // JoinSeedNodesAsync should fail after cluster has been shutdown - a manual actor system restart is required
            await Awaiting(async () =>
                {
                    await _cluster.JoinSeedNodesAsync(new[] { _selfAddress });
                    LeaderActions();
                    await ExpectMsgAsync<ClusterEvent.MemberRemoved>();
                })
                .Should().ThrowAsync<ClusterJoinFailedException>()
                .WaitAsync(timeout);
        }

        [Fact]
        public async Task A_cluster_JoinSeedNodesAsync_must_fail_if_could_not_connect_to_cluster()
        {
            var config = ConfigurationFactory.ParseString("akka.actor.serialize-messages = off")
                .WithFallback(Config);
            var sys = ActorSystem.Create(nameof(ClusterSpec), config);
            InitializeLogger(sys);
            var cluster = Cluster.Get(sys);
            var selfAddress = sys.AsInstanceOf<ExtendedActorSystem>().Provider.DefaultAddress;
            
            try
            {
                await Awaiting(async () =>
                    {
                        using var cts = new CancellationTokenSource(10.Seconds());
                        var nonExisting = Address.Parse($"akka.tcp://{selfAddress.System}@127.0.0.1:9999/");
                        var task = cluster.JoinSeedNodesAsync(new[] { nonExisting }, cts.Token);
                        LeaderActions();
                        await task;
                    })
                    .Should().ThrowAsync<ClusterJoinFailedException>()
                    .WaitAsync(15.Seconds());
            }
            finally
            {
                await ShutdownAsync(sys);
            }
        }

        [Fact]
        public void A_cluster_must_allow_to_resolve_RemotePathOf_any_actor()
        {
            var remotePath = _cluster.RemotePathOf(TestActor);

            TestActor.Path.Address.Host.Should().BeNull();
            _cluster.RemotePathOf(TestActor).Uid.Should().Be(TestActor.Path.Uid);
            _cluster.RemotePathOf(TestActor).Address.Should().Be(_selfAddress);
        }

        [Fact]
        public async Task A_cluster_must_leave_via_CoordinatedShutdownRun()
        {
            var sys2 = ActorSystem.Create("ClusterSpec2", ConfigurationFactory.ParseString(@"
                akka.actor.provider = ""cluster""
                akka.remote.dot-netty.tcp.port = 0
                akka.coordinated-shutdown.run-by-clr-shutdown-hook = off
                akka.coordinated-shutdown.terminate-actor-system = off
                akka.coordinated-shutdown.run-by-actor-system-terminate = off
                akka.cluster.run-coordinated-shutdown-when-down = off
            ").WithFallback(TestKit.Configs.TestConfigs.DefaultConfig));
            InitializeLogger(sys2);

            try
            {
                var probe = CreateTestProbe(sys2);
                Cluster.Get(sys2).Subscribe(probe.Ref, typeof(ClusterEvent.IMemberEvent));
                await probe.ExpectMsgAsync<ClusterEvent.CurrentClusterState>();
                Cluster.Get(sys2).Join(Cluster.Get(sys2).SelfAddress);
                await probe.ExpectMsgAsync<ClusterEvent.MemberUp>();

                var requests = CreateTestProbe(sys2);
                sys2.EventStream.Subscribe(requests.Ref, typeof(MembershipChangeRequested));
                var task = CoordinatedShutdown.Get(sys2).Run(CoordinatedShutdown.UnknownReason.Instance);
                var request = await requests.ExpectMsgAsync<MembershipChangeRequested>();
                request.Operation.Should().Be(MembershipOperation.Leave);
                request.Source.Should().Be(MembershipRequestSource.CoordinatedShutdown);

                await probe.ExpectMsgAsync<ClusterEvent.MemberLeft>();
                // MemberExited might not be published before MemberRemoved
                var removed = (ClusterEvent.MemberRemoved)await probe.FishForMessageAsync(m => m is ClusterEvent.MemberRemoved);
                new [] {MemberStatus.Exiting, MemberStatus.Leaving}.Should().Contain(removed.PreviousStatus);
                
                await task.WaitAsync(3.Seconds());
            }
            finally
            {
                await ShutdownAsync(sys2);
            }
        }

        [Fact]
        public async Task A_cluster_must_leave_via_CoordinatedShutdownRun_when_member_status_is_Joining()
        {
            var sys2 = ActorSystem.Create("ClusterSpec2", ConfigurationFactory.ParseString(@"
                akka.loglevel = DEBUG
                akka.actor.provider = ""cluster""
                akka.remote.dot-netty.tcp.port = 0
                akka.coordinated-shutdown.run-by-clr-shutdown-hook = off
                akka.coordinated-shutdown.terminate-actor-system = off
                akka.coordinated-shutdown.run-by-actor-system-terminate = off
                akka.cluster.run-coordinated-shutdown-when-down = off
                akka.cluster.min-nr-of-members = 2
            ").WithFallback(TestKit.Configs.TestConfigs.DefaultConfig));
            InitializeLogger(sys2);
            
            try
            {
                var probe = CreateTestProbe(sys2);
                Cluster.Get(sys2).Subscribe(probe.Ref, typeof(ClusterEvent.IMemberEvent));
                await probe.ExpectMsgAsync<ClusterEvent.CurrentClusterState>();
                Cluster.Get(sys2).Join(Cluster.Get(sys2).SelfAddress);
                await probe.ExpectMsgAsync<ClusterEvent.MemberJoined>();

                // Intentional detached task
                var task = CoordinatedShutdown.Get(sys2).Run(CoordinatedShutdown.UnknownReason.Instance);

                await probe.ExpectMsgAsync<ClusterEvent.MemberLeft>();
                // MemberExited might not be published before MemberRemoved
                var removed = (ClusterEvent.MemberRemoved)await probe.FishForMessageAsync(m => m is ClusterEvent.MemberRemoved);
                new [] {MemberStatus.Exiting, MemberStatus.Leaving}.Should().Contain(removed.PreviousStatus);
            }
            finally
            {
                await ShutdownAsync(sys2);
            }
        }

        [Fact]
        public async Task A_cluster_must_terminate_ActorSystem_via_leave_CoordinatedShutdown()
        {
            var sys2 = ActorSystem.Create("ClusterSpec2", ConfigurationFactory.ParseString(@"
                akka.actor.provider = ""cluster""
                akka.remote.dot-netty.tcp.port = 0
                akka.coordinated-shutdown.terminate-actor-system = on
            ").WithFallback(TestKit.Configs.TestConfigs.DefaultConfig));
            InitializeLogger(sys2);

            try
            {
                var probe = CreateTestProbe(sys2);
                Cluster.Get(sys2).Subscribe(probe.Ref, typeof(ClusterEvent.IMemberEvent));
                await probe.ExpectMsgAsync<ClusterEvent.CurrentClusterState>();
                await Cluster.Get(sys2).JoinAsync(Cluster.Get(sys2).SelfAddress).WaitAsync(10.Seconds());
                await probe.ExpectMsgAsync<ClusterEvent.MemberUp>();

                Cluster.Get(sys2).Leave(Cluster.Get(sys2).SelfAddress);

                await probe.ExpectMsgAsync<ClusterEvent.MemberLeft>();
                // MemberExited might not be published before MemberRemoved
                var removed = (ClusterEvent.MemberRemoved)await probe.FishForMessageAsync(m => m is ClusterEvent.MemberRemoved);
                removed.PreviousStatus.Should().BeEquivalentTo(MemberStatus.Exiting);
                await sys2.WhenTerminated.WaitAsync(10.Seconds());
                Cluster.Get(sys2).IsTerminated.Should().BeTrue();
                CoordinatedShutdown.Get(sys2).ShutdownReason.Should().BeOfType<CoordinatedShutdown.ClusterLeavingReason>();
            }
            finally
            {
                await ShutdownAsync(sys2);
            }
        }

        [Fact]
        public async Task A_cluster_must_terminate_ActorSystem_via_Down_CoordinatedShutdown()
        {
            var sys3 = ActorSystem.Create("ClusterSpec3", ConfigurationFactory.ParseString(@"
                akka.actor.provider = ""cluster""
                akka.remote.dot-netty.tcp.port = 0
                akka.coordinated-shutdown.terminate-actor-system = on
                akka.cluster.run-coordinated-shutdown-when-down = on
                akka.loglevel=DEBUG
            ").WithFallback(Akka.TestKit.Configs.TestConfigs.DefaultConfig));

            try
            {
                var probe = CreateTestProbe(sys3);
                Cluster.Get(sys3).Subscribe(probe.Ref, typeof(ClusterEvent.IMemberEvent));
                await probe.ExpectMsgAsync<ClusterEvent.CurrentClusterState>();
                await Cluster.Get(sys3).JoinAsync(Cluster.Get(sys3).SelfAddress).WaitAsync(10.Seconds());
                await probe.ExpectMsgAsync<ClusterEvent.MemberUp>();

                Cluster.Get(sys3).Down(Cluster.Get(sys3).SelfAddress);

                await probe.ExpectMsgAsync<ClusterEvent.MemberDowned>();
                await probe.ExpectMsgAsync<ClusterEvent.MemberRemoved>();
                await sys3.WhenTerminated.WaitAsync(10.Seconds());
                Cluster.Get(sys3).IsTerminated.Should().BeTrue();
                CoordinatedShutdown.Get(sys3).ShutdownReason.Should().BeOfType<CoordinatedShutdown.ClusterDowningReason>();
            }
            finally
            {
                await ShutdownAsync(sys3);
            }
        }
    }
}

