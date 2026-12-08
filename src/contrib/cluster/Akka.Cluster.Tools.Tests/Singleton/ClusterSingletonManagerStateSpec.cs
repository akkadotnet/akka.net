// -----------------------------------------------------------------------
//  <copyright file="ClusterSingletonManagerStateSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//      Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Immutable;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Tools.Singleton;
using Akka.Configuration;
using Akka.TestKit;
using Akka.Util;
using Xunit;

namespace Akka.Cluster.Tools.Tests.Singleton;

/// <summary>
/// Drives a <see cref="ClusterSingletonManager"/> through specific state transitions by sending it the
/// internal messages it would get from the cluster. The node never joins, so no real membership event or
/// oldest-changed notification interferes.
/// </summary>
public class ClusterSingletonManagerStateSpec : AkkaSpec
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    public ClusterSingletonManagerStateSpec(ITestOutputHelper output) : base(ConfigurationFactory.ParseString("""
        akka.loglevel = INFO
        akka.actor.provider = cluster
        akka.remote.dot-netty.tcp.hostname = 127.0.0.1
        akka.remote.dot-netty.tcp.port = 0
        """), output)
    {
    }

    private sealed class LifecycleActor : ActorBase
    {
        private readonly IActorRef _probe;

        public LifecycleActor(IActorRef probe) => _probe = probe;

        protected override void PreStart() => _probe.Tell("preStart");

        protected override void PostStop() => _probe.Tell("postStop");

        protected override bool Receive(object message) => true;
    }

    private UniqueAddress SelfUniqueAddress => Cluster.Get(Sys).SelfUniqueAddress;

    private IActorRef StartManager(string name, TestProbe lifecycle, ClusterSingletonManagerSettings settings,
        ImmutableList<UniqueAddress> initialOldest, bool safeToBeOldest)
    {
        var manager = Sys.ActorOf(
            ClusterSingletonManager.Props(Props.Create(() => new LifecycleActor(lifecycle.Ref)), PoisonPill.Instance, settings),
            name);

        // what the manager gets once the node is up; the initial state is enqueued before the
        // OldestChangedBuffer exists, so it arrives ahead of the real one
        manager.Tell(StartOldestChangedBuffer.Instance);
        manager.Tell(new OldestChangedBuffer.InitialOldestState(initialOldest, safeToBeOldest));
        return manager;
    }

    [Fact(DisplayName = "Should_stop_manager_after_hand_over_When_self_removal_arrived_in_WasOldest_after_self_exited")]
    public async Task Should_stop_manager_after_hand_over_When_self_removal_arrived_in_WasOldest_after_self_exited()
    {
        var lifecycle = CreateTestProbe();
        // a long retry interval, so the TakeOverRetry path doesn't stop the manager on its own
        var settings = ClusterSingletonManagerSettings.Create(Sys)
            .WithSingletonName("singleton")
            .WithHandOverRetryInterval(TimeSpan.FromSeconds(10));

        var self = SelfUniqueAddress;
        var manager = StartManager("manager-was-oldest", lifecycle, settings, ImmutableList.Create(self), safeToBeOldest: true);
        await lifecycle.ExpectMsgAsync("preStart", Timeout);
        Watch(manager);

        // self is leaving: coordinated shutdown tells the manager it exited
        await manager.Ask<Done>(SelfExiting.Instance, Timeout);

        // a younger node (same address as self, so TakeOverFromMe reaches this manager and is ignored)
        // becomes the oldest: Oldest -> WasOldest
        var newOldest = new UniqueAddress(self.Address, self.Uid + 1);
        manager.Tell(new OldestChangedBuffer.OldestChanged(newOldest, self));

        // self removal arrives before the hand-over completes; it must be recorded
        var removedSelf = Member.Create(self, 1, MemberStatus.Removed, ImmutableHashSet<string>.Empty, AppVersion.Zero);
        manager.Tell(new ClusterEvent.MemberRemoved(removedSelf, MemberStatus.Exiting));

        var newOldestManager = CreateTestProbe();
        manager.Tell(HandOverToMe.Instance, newOldestManager.Ref);
        await newOldestManager.ExpectMsgAsync<HandOverInProgress>(Timeout);
        await lifecycle.ExpectMsgAsync("postStop", Timeout);
        await newOldestManager.ExpectMsgAsync<HandOverDone>(Timeout);

        // self was already removed, so the manager stops instead of waiting for a removal that won't come again
        await ExpectTerminatedAsync(manager, Timeout);
    }

    [Fact(DisplayName = "Should_become_oldest_after_hand_over_retries_When_BecomingOldest_has_no_previous_oldest")]
    public async Task Should_become_oldest_after_hand_over_retries_When_BecomingOldest_has_no_previous_oldest()
    {
        var lifecycle = CreateTestProbe();
        var settings = ClusterSingletonManagerSettings.Create(Sys)
            .WithSingletonName("singleton")
            // max hand-over retries = max(min-number-of-hand-over-retries (15), removal-margin / interval + 3)
            .WithRemovalMargin(TimeSpan.FromMilliseconds(500))
            .WithHandOverRetryInterval(TimeSpan.FromMilliseconds(100));

        // self is the only (oldest) node, but not yet safe to be oldest: BecomingOldest with no previous oldest
        await EventFilter.Exception<ClusterSingletonManagerIsStuckException>().ExpectAsync(0, async () =>
        {
            StartManager("manager-becoming-oldest", lifecycle, settings, ImmutableList.Create(SelfUniqueAddress),
                safeToBeOldest: false);

            // nobody to hand over from: after the hand-over retries (min-number-of-hand-over-retries, 15 by
            // default, at 100ms) the manager starts the singleton instead of failing as stuck
            await lifecycle.ExpectMsgAsync("preStart", TimeSpan.FromSeconds(10));
        });
    }
}
