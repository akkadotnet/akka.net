//-----------------------------------------------------------------------
// <copyright file="ArteryReturnUndeliveredOutboundElementSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Channels;
using System.Reflection;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Event;
using Akka.Remote.Artery;
using Akka.Streams;
using Akka.Streams.Dsl;
using Akka.TestKit;
using Akka.TestKit.Extensions;
using FluentAssertions;
using FluentAssertions.Extensions;
using Xunit;

namespace Akka.Remote.Tests.Artery
{
    /// <summary>
    /// P2 follow-up: <c>ArteryHandshakeSpec</c>'s "return pending element to channel on PostStop"
    /// test wires <see cref="OutboundHandshakeStage"/>'s <c>returnUndelivered</c> delegate BY HAND
    /// (<c>envelope =&gt; association.TryEnqueueControl(envelope)</c>) rather than going through the
    /// actual production delegate <see cref="ArteryRemoting.MaterializeOutboundStream"/> /
    /// <c>MaterializeOrdinaryOutboundWithLanes</c> wire in --
    /// <see cref="ArteryRemoting"/>'s private <c>ReturnUndeliveredOutboundElement</c>. That leaves
    /// the stream-id switch, the per-lane routing (the <c>lane</c> argument), and the full-channel
    /// <see cref="Dropped"/> path all untested by anything.
    ///
    /// <para>
    /// This spec reaches the private production method directly via reflection -- the same
    /// technique <see cref="ArteryOutboundRestartBackoffSpec"/> uses for
    /// <c>ScheduleOutboundRestart</c> -- on a live (but otherwise idle) <see cref="ArteryRemoting"/>
    /// instance, for the ORDINARY stream: the case with a real <c>lane</c> argument to get wrong.
    /// </para>
    /// </summary>
    public class ArteryReturnUndeliveredOutboundElementSpec : AkkaSpec
    {
        // outbound-lanes = 2 so a lane argument other than the 0 default is reachable and its
        // routing is actually exercised; outbound-message-queue-size = 1 so a single filler send
        // is enough to reproduce the full-channel Dropped path deterministically, with no flooding
        // loop needed.
        private static readonly Config SpecConfig = ConfigurationFactory.ParseString("""
            akka.actor.provider = "Akka.Remote.RemoteActorRefProvider, Akka.Remote"
            akka.remote.artery.enabled = on
            akka.remote.artery.canonical.hostname = "127.0.0.1"
            akka.remote.artery.canonical.port = 0
            akka.remote.artery.advanced.outbound-lanes = 2
            akka.remote.artery.advanced.outbound-message-queue-size = 1
            """);

        public ArteryReturnUndeliveredOutboundElementSpec(ITestOutputHelper output) : base(SpecConfig, output)
        {
        }

        private static Address DeadPeerAddress() => new("akka", "peer-does-not-exist", "127.0.0.1", 1);

        private static MethodInfo ReturnUndeliveredOutboundElementMethod { get; } =
            typeof(ArteryRemoting).GetMethod("ReturnUndeliveredOutboundElement", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("ArteryRemoting.ReturnUndeliveredOutboundElement not found -- has it been renamed?");

        [Fact(DisplayName = "8857: quarantine notifications held during handshake must survive stream failure")]
        public void Should_Return_Undelivered_Quarantine_Notification()
        {
            var transport = (ArteryRemoting)RARP.For(Sys).Provider.Transport;
            var remote = DeadPeerAddress();
            var association = transport.Registry.AssociationFor(remote);
            association.EnsureControlOutboundMaterialized(_ => { });
            var notification = new OutboundEnvelope(new ArteryQuarantined(new UniqueAddress(remote, 99L), 42L), null, null);

            ReturnUndeliveredOutboundElementMethod.Invoke(transport,
                new object[] { remote, association, ArteryStreamId.Control, notification, 0 });

            association.TakeCarryOver(association.ControlCarrySlot).Should().BeSameAs(notification);
        }

        [Fact(DisplayName = "Expired quarantine notice returned after backoff must not wake a dormant consumer")]
        public void Should_Not_Return_Expired_Quarantine_Notification()
        {
            var transport = (ArteryRemoting)RARP.For(Sys).Provider.Transport;
            var remote = DeadPeerAddress();
            var now = TimeSpan.Zero;
            var association = new Association(remote, quarantineNotificationTimeout: TimeSpan.FromSeconds(20), monotonicClock: () => now);
            var notification = new OutboundEnvelope(new ArteryQuarantined(new UniqueAddress(remote, 99L), 42L), null, null);
            association.TryEnqueueControl(notification).Should().BeTrue();
            association.ControlReader.TryRead(out _).Should().BeTrue();
            now = TimeSpan.FromSeconds(20);

            ReturnUndeliveredOutboundElementMethod.Invoke(transport,
                new object[] { remote, association, ArteryStreamId.Control, notification, 0 });

            association.ControlQueueCount.Should().Be(0);
            association.IsControlOutboundMaterialized.Should().BeFalse();
        }

        [Fact(DisplayName = "An expired last quarantine notice releases the restart gate instead of reconnecting")]
        public async Task Should_Stop_Retrying_When_Last_Quarantine_Notification_Expires()
        {
            var transport = (ArteryRemoting)RARP.For(Sys).Provider.Transport;
            var remote = DeadPeerAddress();
            var now = TimeSpan.Zero;
            var association = new Association(remote, quarantineNotificationTimeout: TimeSpan.FromSeconds(20), monotonicClock: () => now);
            association.EnsureControlOutboundMaterialized(_ => { });
            association.TryEnqueueControl(new OutboundEnvelope(
                new ArteryQuarantined(new UniqueAddress(remote, 99L), 42L), null, null)).Should().BeTrue();
            now = TimeSpan.FromSeconds(20);

            typeof(ArteryRemoting).GetMethod("ScheduleOutboundRestart", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(transport, new object[] { remote, association, ArteryStreamId.Control });

            await AwaitAssertAsync(() =>
            {
                association.ControlQueueCount.Should().Be(0);
                association.IsControlOutboundMaterialized.Should().BeFalse();
            }, TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
            association.IsControlShutDown.Should().BeFalse("expiry only makes the association dormant");
        }

        private static bool TryEnqueue(Association association, ArteryStreamId streamId, IOutboundEnvelope envelope) => streamId switch
        {
            ArteryStreamId.Control => association.TryEnqueueControl(envelope),
            ArteryStreamId.Large => association.TryEnqueueLarge(envelope),
            _ => association.TryEnqueueOutbound(envelope, 1)
        };

        private static int SlotOf(Association association, ArteryStreamId streamId) => streamId switch
        {
            ArteryStreamId.Control => association.ControlCarrySlot,
            ArteryStreamId.Large => association.LargeCarrySlot,
            _ => 1
        };

        private static ChannelReader<IOutboundEnvelope> ReaderOf(Association association, ArteryStreamId streamId) => streamId switch
        {
            ArteryStreamId.Control => association.ControlReader,
            ArteryStreamId.Large => association.LargeReader,
            _ => association.LaneReader(1)
        };

        private static void EnsureMaterialized(Association association, ArteryStreamId streamId)
        {
            // A real PostStop return comes from a materialized stream whose gate remains held
            // until its backoff expires; keep that consumer inert for these queue-only assertions.
            switch (streamId)
            {
                case ArteryStreamId.Control: association.EnsureControlOutboundMaterialized(_ => { }); break;
                case ArteryStreamId.Large: association.EnsureLargeOutboundMaterialized(_ => { }); break;
                default: association.EnsureOutboundMaterialized(_ => { }); break;
            }
        }

        [Theory(DisplayName = "Should_Return_Held_Element_Ahead_Of_Its_Channel_When_The_Handshake_Stage_Stops")]
        [InlineData("Ordinary")]
        [InlineData("Control")]
        [InlineData("Large")]
        public void Should_Return_Held_Element_Ahead_Of_Its_Channel_When_The_Handshake_Stage_Stops(string stream)
        {
            var streamId = Enum.Parse<ArteryStreamId>(stream);
            var transport = (ArteryRemoting)RARP.For(Sys).Provider.Transport;
            var remoteAddress = DeadPeerAddress();
            var association = transport.Registry.AssociationFor(remoteAddress);
            EnsureMaterialized(association, streamId);

            // A newer message, sent after the held one was pulled, is already in the channel.
            TryEnqueue(association, streamId, new OutboundEnvelope("newer", null, null)).Should().BeTrue();
            var held = new OutboundEnvelope("held", null, null);

            // The ordinary case uses lane 1, deliberately not the lane-0 default.
            ReturnUndeliveredOutboundElementMethod.Invoke(
                transport, new object[] { remoteAddress, association, streamId, held, 1 });

            association.TakeCarryOver(SlotOf(association, streamId)).Should().BeSameAs(held,
                "the held element is older than everything in its channel, so the next materialization sends it first");
            ReaderOf(association, streamId).TryRead(out var newer).Should().BeTrue();
            newer!.Message.Should().Be("newer");
            association.TakeCarryOver(0).Should().BeNull("the element belongs to the one stream it was held in");
        }

        [Theory(DisplayName = "Should_Emit_Carried_Over_Element_Before_The_Channel_When_The_Stream_Starts")]
        [InlineData("Ordinary")]
        [InlineData("Control")]
        [InlineData("Large")]
        public async Task Should_Emit_Carried_Over_Element_Before_The_Channel_When_The_Stream_Starts(string stream)
        {
            var streamId = Enum.Parse<ArteryStreamId>(stream);
            var association = new Association(DeadPeerAddress(), outboundLanes: 2);
            TryEnqueue(association, streamId, new OutboundEnvelope("newer", null, null)).Should().BeTrue();
            association.TryCarryOver(SlotOf(association, streamId),
                new Queue<IOutboundEnvelope>(new IOutboundEnvelope[] { new OutboundEnvelope("held", null, null) })).Should().BeTrue();

            var emitted = await ArteryRemoting.CarryOverSource(association, SlotOf(association, streamId), ReaderOf(association, streamId))
                .Take(2)
                .RunWith(Sink.Seq<IOutboundEnvelope>(), Sys.Materializer())
                .WaitAsync(TimeSpan.FromSeconds(10));

            emitted.Select(e => e.Message).Should().Equal("held", "newer");
        }

        [Theory(DisplayName = "Should_Report_Carried_Over_Element_First_When_The_Stream_Is_Drained_At_Shutdown")]
        [InlineData("Control")]
        [InlineData("Large")]
        public async Task Should_Report_Carried_Over_Element_First_When_The_Stream_Is_Drained_At_Shutdown(string stream)
        {
            var streamId = Enum.Parse<ArteryStreamId>(stream);
            var transport = (ArteryRemoting)RARP.For(Sys).Provider.Transport;
            var remoteAddress = DeadPeerAddress();
            var association = transport.Registry.AssociationFor(remoteAddress);
            EnsureMaterialized(association, streamId);
            TryEnqueue(association, streamId, new OutboundEnvelope("newer", null, null)).Should().BeTrue();
            association.TryCarryOver(SlotOf(association, streamId),
                new Queue<IOutboundEnvelope>(new IOutboundEnvelope[] { new OutboundEnvelope("held", null, null) })).Should().BeTrue();

            var drained = new List<object>();
            if (streamId == ArteryStreamId.Control)
            {
                association.CompleteControlOutbound();
                association.DrainControlToDropped(e => drained.Add(e.Message));
            }
            else
            {
                association.CompleteLargeOutbound();
                association.DrainLargeToDropped(e => drained.Add(e.Message));
            }

            drained.Should().Equal("held", "newer");

            // After shutdown a late return cannot be carried over; it is reported as dropped instead.
            Sys.EventStream.Subscribe(TestActor, typeof(Dropped));
            ReturnUndeliveredOutboundElementMethod.Invoke(
                transport, new object[] { remoteAddress, association, streamId, new OutboundEnvelope("late", null, null), 0 });
            (await ExpectMsgAsync<Dropped>(TimeSpan.FromSeconds(3))).Message.Should().Be("late");
            association.HasCarryOver(SlotOf(association, streamId)).Should().BeFalse();
        }
    }
}
