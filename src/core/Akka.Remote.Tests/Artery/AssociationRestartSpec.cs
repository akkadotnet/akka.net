//-----------------------------------------------------------------------
// <copyright file="AssociationRestartSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using Akka.Actor;
using Akka.Dispatch.SysMsg;
using Akka.Remote.Artery;
using Akka.Streams;
using FluentAssertions;
using Xunit;

namespace Akka.Remote.Tests.Artery
{
    /// <summary>
    /// Pure state rules of the outbound stream lifecycle (design.md group 9) that live on
    /// <see cref="Association"/>, <see cref="AssociationRegistry"/> and <see cref="OutboundRun"/>: the
    /// connection retry budget, which close stops a run, the materialize-once gate and the last
    /// control check. No actor system, TCP or streams; the end-to-end outcomes are in
    /// <c>ArteryOutboundLifecycleSpec</c> and <c>ArteryPeerGoneEndStateSpec</c>.
    /// </summary>
    public class AssociationRestartSpec
    {
        private static Address NewRemote() => new("akka", "remote-sys", "remote-host", 2552);

        private static OutboundRun NewRun(ArteryStreamId streamId, TimeSpan? budgetReset = null, TimeSpan? unlimitedFor = null) =>
            new(streamId, KillSwitches.Shared($"test-{streamId}"), budgetReset ?? TimeSpan.FromHours(1), unlimitedFor ?? TimeSpan.FromHours(1));

        private static readonly Exception Reason = new OutboundStreamStoppedException("test");

        [Theory(DisplayName = "A run may reconnect three times in a row once the peer's uid is known, and without limit while it is not")]
        [InlineData(false, 4)]
        [InlineData(true, 50)]
        public void Should_Limit_Reconnects_Only_After_The_Uid_Is_Known(bool unlimited, int allowed)
        {
            var run = NewRun(ArteryStreamId.Ordinary);

            for (var connection = 1; connection <= allowed; connection++)
                run.TryStartConnection(unlimited).Should().BeTrue($"connection {connection} is within the budget");

            if (!unlimited)
                run.TryStartConnection(unlimited).Should().BeFalse("the fourth loss in a row stops the run");
        }

        [Fact(DisplayName = "Unlimited retry ends once an outage outlasts give-up-system-message-after; then the normal budget applies")]
        public void Should_Apply_The_Budget_When_An_Unlimited_Outage_Outlasts_The_Give_Up()
        {
            var run = NewRun(ArteryStreamId.Control, unlimitedFor: TimeSpan.Zero);
            run.TryStartConnection(true).Should().BeTrue("the first connection of a run is always made");
            for (var restart = 0; restart < OutboundRun.MaxRestartsAfterHandshake; restart++)
                run.TryStartConnection(true).Should().BeTrue();

            run.TryStartConnection(true).Should().BeFalse("an owed system message cannot keep a connectionless run going for ever");
        }

        [Fact(DisplayName = "A connection that stayed up longer than the reset window starts a fresh budget")]
        public void Should_Reset_The_Budget_After_An_Established_Connection()
        {
            var run = NewRun(ArteryStreamId.Ordinary, budgetReset: TimeSpan.Zero);
            run.TryStartConnection(false).Should().BeTrue();
            for (var restart = 0; restart < OutboundRun.MaxRestartsAfterHandshake; restart++)
                run.TryStartConnection(false).Should().BeTrue();

            run.ConnectionEstablished();
            run.ConnectionLost();

            run.TryStartConnection(false).Should().BeTrue("the last connection was up for the whole window");
        }

        [Fact(DisplayName = "Closing the current uid, or any uid before the first handshake, stops the running streams")]
        public void Should_Stop_Runs_When_The_Closed_Uid_Is_Current_Or_None_Is_Known()
        {
            var registry = new AssociationRegistry();
            var remote = NewRemote();
            var association = registry.AssociationFor(remote);
            var beforeHandshake = NewRun(ArteryStreamId.Ordinary);
            association.SetRun(beforeHandshake);

            association.Close(42L, Reason).Should().BeTrue("no handshake has said whom the queued work is for");
            beforeHandshake.IsStopping.Should().BeTrue("the close stops the run, not only reports it");
            association.IsClosed(42L).Should().BeTrue();
            association.Close(42L, Reason).Should().BeNull("a repeated close changes nothing");
            registry.CompleteHandshake(remote, new UniqueAddress(remote, 42L)).UniqueRemoteAddress.Should().BeNull(
                "a closed uid may not come back");

            registry.CompleteHandshake(remote, new UniqueAddress(remote, 43L));
            var control = NewRun(ArteryStreamId.Control);
            association.SetRun(control);
            association.Close(43L, Reason).Should().BeTrue();
            control.IsStopping.Should().BeTrue("closing the current uid stops its streams");
            association.CurrentState.OutboundHandshakeCompleted.Should().BeFalse();
        }

        [Fact(DisplayName = "Closing an old uid leaves the streams of a newer incarnation running")]
        public void Should_Leave_A_Newer_Incarnation_Alone_When_An_Old_Uid_Is_Closed()
        {
            var registry = new AssociationRegistry();
            var remote = NewRemote();
            var association = registry.AssociationFor(remote);
            registry.CompleteHandshake(remote, new UniqueAddress(remote, 43L));
            var newer = NewRun(ArteryStreamId.Ordinary);
            association.SetRun(newer);

            association.Close(42L, Reason).Should().BeFalse();
            newer.IsStopping.Should().BeFalse("the run serves uid 43");
            association.IsClosed(42L).Should().BeTrue();
            association.CurrentState.UniqueRemoteAddress!.Value.Uid.Should().Be(43L);
        }

        [Fact(DisplayName = "A stopped run is forgotten only by itself, never by a run that replaced it")]
        public void Should_Clear_Only_The_Current_Run()
        {
            var association = new AssociationRegistry().AssociationFor(NewRemote());
            var old = NewRun(ArteryStreamId.Large);
            var current = NewRun(ArteryStreamId.Large);
            association.SetRun(old);
            association.SetRun(current);

            association.ClearRun(old);
            association.StopRun(ArteryStreamId.Large, Reason).Should().BeTrue("the current run is still published");

            association.ClearRun(current);
            association.StopRun(ArteryStreamId.Large, Reason).Should().BeFalse();
        }

        [Fact(DisplayName = "MaterializeOnceGate.Reset allows EnsureStarted to materialize again")]
        public void Gate_reset_allows_remateralization()
        {
            var registry = new AssociationRegistry();
            var association = registry.AssociationFor(NewRemote());

            association.IsOutboundMaterialized.Should().BeFalse();
            var callCount = 0;
            association.EnsureOutboundMaterialized(_ => callCount++);
            association.IsOutboundMaterialized.Should().BeTrue();

            // A second EnsureOutboundMaterialized call, without a Reset in between, must NOT
            // materialize again (the whole point of the once-only latch).
            association.EnsureOutboundMaterialized(_ => callCount++);
            callCount.Should().Be(1);

            association.ResetOutboundGate();
            association.IsOutboundMaterialized.Should().BeFalse("reset must clear the latch so the NEXT call materializes again");

            association.EnsureOutboundMaterialized(_ => callCount++);
            callCount.Should().Be(2, "after a reset, the next EnsureOutboundMaterialized call must run the callback again");
            association.IsOutboundMaterialized.Should().BeTrue();
        }

        [Fact(DisplayName = "SystemMessageDeliveryState is the same instance across lookups, so the next sequence number outlives a run")]
        public void SystemMessageDeliveryState_is_stable_per_association()
        {
            var registry = new AssociationRegistry();
            var remote = NewRemote();

            var first = registry.AssociationFor(remote).SystemMessageDeliveryState;
            var second = registry.AssociationFor(remote).SystemMessageDeliveryState;

            second.Should().BeSameAs(first);
        }

        [Fact(DisplayName = "Quarantine notice target UID, rather than originating UID, controls retirement")]
        public void Should_Retire_Notification_When_Target_Uid_Is_Replaced()
        {
            var remote = NewRemote();
            var registry = new AssociationRegistry();
            var association = registry.AssociationFor(remote);
            registry.CompleteHandshake(remote, new UniqueAddress(remote, 42L));
            var notification = new OutboundEnvelope(new ArteryQuarantined(new UniqueAddress(NewRemote(), 99L), 42L), null, null);
            association.TryEnqueueControl(notification).Should().BeTrue();
            association.ShouldSendControl(notification).Should().BeTrue();

            registry.CompleteHandshake(remote, new UniqueAddress(remote, 43L));
            association.ShouldSendControl(notification).Should().BeFalse("the notice concerns the previous incarnation");
        }

        [Fact(DisplayName = "The final control gate rejects reliable replay already held downstream when quarantined")]
        public void Should_Filter_Handshake_Held_Reliable_Replay_After_Quarantine()
        {
            var remote = NewRemote();
            var local = new UniqueAddress(new Address("akka", "local", "localhost", 2551), 99L);
            var registry = new AssociationRegistry();
            var association = registry.AssociationFor(remote);
            registry.CompleteHandshake(remote, new UniqueAddress(remote, 42L));
            var held = new OutboundEnvelope(new SystemMessageEnvelope(
                new Watch(ActorRefs.Nobody, ActorRefs.Nobody), 1L, local, "/user/target"), null, null);
            association.ShouldSendControl(held).Should().BeTrue();
            association.Quarantine(42L).Should().BeTrue();

            association.ShouldSendControl(held).Should().BeFalse();
            association.ShouldSendControl(new OutboundEnvelope(new ArteryQuarantined(local, 42L), null, null)).Should().BeTrue();
            association.ShouldSendControl(new OutboundEnvelope(new ArteryHeartbeat(), null, null)).Should().BeTrue();
        }

        [Fact(DisplayName = "Queued traffic in any ordinary lane counts, so a stopping run restarts for it")]
        public void Should_Find_Pending_Traffic_In_All_Ordinary_Lanes()
        {
            var association = new AssociationRegistry(outboundLanes: 3).AssociationFor(NewRemote());
            association.HasQueued(ArteryStreamId.Ordinary).Should().BeFalse();
            association.TryEnqueueOutbound(new OutboundEnvelope("last-lane", null, null), 2).Should().BeTrue();
            association.HasQueued(ArteryStreamId.Ordinary).Should().BeTrue();
            association.LaneReader(2).TryRead(out _).Should().BeTrue();
            association.HasQueued(ArteryStreamId.Ordinary).Should().BeFalse();
        }

        [Fact(DisplayName = "Control retries without limit while a system message waits anywhere in its queue, not only at the head")]
        public void Should_See_A_System_Message_Anywhere_In_The_Control_Queue()
        {
            var association = new AssociationRegistry().AssociationFor(NewRemote());
            association.IsSystemMessageOwed.Should().BeFalse();
            association.TryEnqueueControl(new OutboundEnvelope(new ArteryHeartbeat(), null, null)).Should().BeTrue();
            association.IsSystemMessageOwed.Should().BeFalse("a heartbeat is housekeeping");

            association.TryEnqueueControl(new OutboundEnvelope(new Watch(ActorRefs.Nobody, ActorRefs.Nobody), null, "/user/target")).Should().BeTrue();
            association.IsSystemMessageOwed.Should().BeTrue("a Watch waits behind the heartbeat");

            association.DrainControlToDropped(_ => { });
            association.IsSystemMessageOwed.Should().BeFalse("the drain took the Watch");
        }

        [Fact(DisplayName = "A system message read from the control queue is no longer owed, even if the run loses it before the delivery stage")]
        public void Should_Stop_Owing_A_System_Message_Once_It_Is_Read()
        {
            var association = new AssociationRegistry().AssociationFor(NewRemote());
            association.TryEnqueueControl(new OutboundEnvelope(new Watch(ActorRefs.Nobody, ActorRefs.Nobody), null, "/user/target")).Should().BeTrue();

            // What the stream's source does; the run may then be aborted with the element in flight.
            association.ControlReader.TryRead(out _).Should().BeTrue();

            association.IsSystemMessageOwed.Should().BeFalse("it is in flight, not owed");
            association.SystemMessageDeliveryState.QueuedForControl.Should().Be(0);
        }
    }
}
