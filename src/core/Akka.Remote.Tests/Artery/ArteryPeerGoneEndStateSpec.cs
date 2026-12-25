//-----------------------------------------------------------------------
// <copyright file="ArteryPeerGoneEndStateSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Event;
using Akka.Remote.Artery;
using Akka.TestKit;
using Akka.TestKit.Extensions;
using FluentAssertions;
using FluentAssertions.Extensions;
using Xunit;
using static Akka.Remote.Tests.Artery.ArteryTestSystems;

namespace Akka.Remote.Tests.Artery
{
    /// <summary>
    /// A system goes away while this system has work pending for its address. Whatever the case, this
    /// system must end up quiet toward that address: nothing queued or awaiting acknowledgement, no
    /// outbound stream running, no connection attempts. A new system at the same address must then be
    /// able to exchange messages with it both ways, and must not receive what was pending for the system
    /// that went away.
    /// </summary>
    public class ArteryPeerGoneEndStateSpec : AkkaSpec
    {
        private const string PeerSystemName = "PeerGoneEndStatePeer";
        private static readonly TimeSpan HandshakeTimeout = 500.Milliseconds();
        private static readonly TimeSpan Backoff = 100.Milliseconds();

        // A pending Watch to a peer that just stops keeps the control stream retrying until
        // give-up-system-message-after has passed. Short, so that row ends within the test.
        private static readonly TimeSpan GiveUp = 1500.Milliseconds();

        // Long enough to see a restart loop of any stream: a run lasts at most handshake-timeout.
        private static readonly TimeSpan QuietWindow = HandshakeTimeout + Backoff * 4;

        // Every row ends within the give-up, the quarantine stop, a handshake-timeout and two runs
        // that use up their restart budget (one stopping run can start the next), plus slack.
        private static readonly TimeSpan QuietWithin =
            GiveUp + HandshakeTimeout * 2 + BudgetUsedWithin(Backoff, ConnectTimeout) * 2 + 5.Seconds();

        public enum Handshake
        {
            Never,
            Completed
        }

        public enum Departure
        {
            /// <summary>The cluster closes the uid, as it does for a removed member.</summary>
            Close,

            /// <summary>The uid is quarantined, as the cluster does for a downed member.</summary>
            Quarantine,

            /// <summary>The peer terminates and tells this system so.</summary>
            ShutdownNotice,

            /// <summary>The peer terminates and nothing tells this system; plain remoting.</summary>
            JustStops
        }

        public enum Pending
        {
            Nothing,

            /// <summary>Ordinary messages, sent both to an actor reference and through a selection.</summary>
            Ordinary,
            Watch,
            Large
        }

        // Several of each, so the queue holds some behind the one a stage holds.
        private const int PendingCount = 3;

        // A close stops the pending stream at once, long before its handshake-timeout or restart
        // budget could. The messages it drops carry the close as their reason.
        private static readonly TimeSpan CloseStopsWithin = 1400.Milliseconds();

        /// <summary>
        /// A pairwise set, not every case: each handshake meets each departure, and each departure each
        /// pending kind, at least once. A system that never completed a handshake with this one cannot
        /// send it a shutdown notice, and quarantine acts only on the uid of a completed handshake, so
        /// those pairs do not exist; nor does no handshake with nothing pending, where no stream starts.
        /// A close with messages pending appears with and without a handshake, and the large-message
        /// stream with a close and with no handshake, where every drop must be reported.
        /// </summary>
        public static TheoryData<Handshake, Departure, Pending> Cases() => new()
        {
            { Handshake.Never, Departure.Close, Pending.Ordinary },
            { Handshake.Completed, Departure.Close, Pending.Nothing },
            { Handshake.Completed, Departure.Close, Pending.Watch },
            { Handshake.Completed, Departure.Close, Pending.Large },
            { Handshake.Completed, Departure.Quarantine, Pending.Nothing },
            { Handshake.Completed, Departure.Quarantine, Pending.Ordinary },
            { Handshake.Completed, Departure.Quarantine, Pending.Watch },
            { Handshake.Completed, Departure.Quarantine, Pending.Large },
            { Handshake.Completed, Departure.ShutdownNotice, Pending.Nothing },
            { Handshake.Completed, Departure.ShutdownNotice, Pending.Ordinary },
            { Handshake.Completed, Departure.ShutdownNotice, Pending.Watch },
            { Handshake.Completed, Departure.ShutdownNotice, Pending.Large },
            { Handshake.Completed, Departure.JustStops, Pending.Nothing },
            { Handshake.Never, Departure.JustStops, Pending.Ordinary },
            { Handshake.Never, Departure.JustStops, Pending.Watch },
            { Handshake.Never, Departure.JustStops, Pending.Large },
        };

        private static Config NodeConfig(int port, TimeSpan flushWaitOnShutdown) =>
            ConfigurationFactory.ParseString($$"""
            akka.loglevel = INFO
            akka.loggers = ["Akka.TestKit.TestEventListener, Akka.TestKit"]
            akka.actor.provider = "Akka.Remote.RemoteActorRefProvider, Akka.Remote"
            akka.remote.artery.enabled = on
            akka.remote.artery.canonical.hostname = "127.0.0.1"
            akka.remote.artery.canonical.port = {{port}}
            akka.remote.artery.large-message-destinations = ["/user/large"]
            akka.remote.artery.advanced {
              handshake-timeout = {{(int)HandshakeTimeout.TotalMilliseconds}}ms
              handshake-retry-interval = 200ms
              outbound-restart-backoff = {{(int)Backoff.TotalMilliseconds}}ms
              control-heartbeat-interval = 300ms
              give-up-system-message-after = {{(int)GiveUp.TotalMilliseconds}}ms
              stop-quarantined-after-idle = 300ms
              flush-wait-on-shutdown = {{(int)flushWaitOnShutdown.TotalMilliseconds}}ms
              tcp.connection-timeout = {{(int)ConnectTimeout.TotalMilliseconds}}ms
            }
            akka.remote.watch-failure-detector {
              heartbeat-interval = 200ms
              acceptable-heartbeat-pause = 1s
              expected-response-after = 200ms
              unreachable-nodes-reaper-interval = 200ms
            }
            """);

        public ArteryPeerGoneEndStateSpec(ITestOutputHelper output) : base(NodeConfig(0, 500.Milliseconds()), output)
        {
        }

        [Theory(DisplayName = "A system that goes away leaves this system quiet toward its address, and a new system there is reachable")]
        [MemberData(nameof(Cases))]
        public async Task Should_Leave_Survivor_Quiet_And_Reachable(Handshake handshake, Departure departure, Pending pending)
        {
            var survivor = Sys;
            var cancellation = TestContext.Current.CancellationToken;

            // The shutdown notice is sent only when the departing system flushes on shutdown.
            var peer = await CreateOnFreePortAsync(this, PeerSystemName,
                port => NodeConfig(port, departure == Departure.ShutdownNotice ? 300.Milliseconds() : TimeSpan.Zero));
            var gone = AddressOf(peer);
            var uid = AddressUidExtension.Uid(peer);
            if (handshake == Handshake.Completed)
            {
                peer.ActorOf(Props.Create(() => new Echo()), "echo");
                survivor.ActorOf(Props.Create(() => new Echo()), "echo");
                await ExchangeAsync(this, survivor, gone);
                await ExchangeAsync(this, peer, AddressOf(survivor));
            }

            await peer.Terminate().AwaitWithTimeout(10.Seconds());

            var association = TransportOf(survivor).Registry.AssociationFor(gone);

            // Until this system notices, a send can go into the dead connection and be lost there, so
            // nothing would be pending. Wait until its streams to the peer have stopped.
            if (handshake == Handshake.Completed)
                await AwaitAssertAsync(() => AssertNoStream(association), QuietWithin, cancellationToken: cancellation);

            var watcher = CreateTestProbe(survivor);
            var dropped = CreateTestProbe(survivor);
            survivor.EventStream.Subscribe(dropped.Ref, typeof(Dropped));
            var target = RARP.For(survivor).Provider.ResolveActorRef($"{gone}/user/target");
            var sent = new List<string>();
            if (pending is Pending.Ordinary or Pending.Large)
            {
                for (var i = 0; i < PendingCount; i++)
                    sent.Add($"pending-{pending}-{i}".ToLowerInvariant());
            }
            switch (pending)
            {
                case Pending.Ordinary:
                    sent.ForEach(m => target.Tell(m));
                    // The same stream, through a selection, so a dropped selection is reported by its message.
                    for (var i = 0; i < PendingCount; i++)
                    {
                        var viaSelection = $"pending-selection-{i}";
                        sent.Add(viaSelection);
                        survivor.ActorSelection($"{gone}/user/target").Tell(viaSelection);
                    }
                    break;
                case Pending.Watch:
                    await watcher.WatchAsync(target);
                    break;
                case Pending.Large:
                    var large = RARP.For(survivor).Provider.ResolveActorRef($"{gone}/user/large");
                    sent.ForEach(m => large.Tell(m));
                    break;
            }

            switch (departure)
            {
                case Departure.Close:
                    TransportOf(survivor).CloseAssociation(gone, uid, "the cluster member was removed");
                    await AwaitAssertAsync(() => AssertPendingStreamStopped(association, pending), CloseStopsWithin,
                        cancellationToken: cancellation);
                    break;
                case Departure.Quarantine:
                    TransportOf(survivor).Quarantine(gone, uid);
                    break;
            }

            if (pending == Pending.Watch)
                await watcher.ExpectTerminatedAsync(target, QuietWithin, cancellationToken: cancellation);

            await AwaitAssertAsync(() => AssertNothingPending(association), QuietWithin, cancellationToken: cancellation);
            await AssertStaysQuietAsync(this, association, QuietWindow);
            await AssertDroppedAsync(dropped, sent, exactlyOnce: handshake == Handshake.Never,
                closedBy: departure == Departure.Close ? $"uid [{uid}] was closed" : null, cancellation);

            // Alternate who speaks first across the table, so both orders are covered.
            var survivorSendsFirst = ((int)handshake + (int)departure + (int)pending) % 2 == 0;
            var newcomer = await CreateOnPortAsync(this, PeerSystemName, NodeConfig(gone.Port!.Value, TimeSpan.Zero));
            try
            {
                var stale = CreateTestProbe(newcomer);
                newcomer.ActorOf(Props.Create(() => new Forward(stale.Ref)), "target");
                newcomer.ActorOf(Props.Create(() => new Forward(stale.Ref)), "large");
                newcomer.ActorOf(Props.Create(() => new Echo()), "echo");
                if (handshake == Handshake.Never)
                    survivor.ActorOf(Props.Create(() => new Echo()), "echo");
                var survivorAddress = AddressOf(survivor);

                if (survivorSendsFirst)
                {
                    await ExchangeAsync(this, survivor, gone);
                    await ExchangeAsync(this, newcomer, survivorAddress);
                }
                else
                {
                    await ExchangeAsync(this, newcomer, survivorAddress);
                    await ExchangeAsync(this, survivor, gone);
                }

                association.CurrentState.UniqueRemoteAddress!.Value.Uid.Should().Be(AddressUidExtension.Uid(newcomer));

                // Dropped work belongs to the system that went away, not to the one now at its address.
                await stale.ExpectNoMsgAsync(300.Milliseconds(), cancellation);
            }
            finally
            {
                await newcomer.Terminate().AwaitWithTimeout(10.Seconds());
            }
        }

        /// <summary>
        /// Each of <paramref name="sent"/> is published as <see cref="Dropped"/> at most once, and exactly
        /// once when <paramref name="exactlyOnce"/>. Without a handshake the stop sees every one of them:
        /// the handshake stage holds the first and the queue the rest. Once the uid is known, a frame can
        /// wait in the restart stage for a connection that never comes, and that one is lost unreported
        /// (design.md, "In flight at a stop"). When <paramref name="closedBy"/> is given, the close
        /// stopped the stream: the messages its queue held are dropped with the close as their reason.
        /// </summary>
        private static async Task AssertDroppedAsync(TestProbe dropped, List<string> sent, bool exactlyOnce,
            string? closedBy, CancellationToken cancellation)
        {
            var seen = new Dictionary<string, int>();
            var droppedByClose = 0;
            while (await dropped.ReceiveOneAsync(200.Milliseconds(), cancellation) is Dropped d)
            {
                var message = d.Message is ActorSelectionMessage selection ? selection.Message : d.Message;
                if (message is not string text || !sent.Contains(text))
                    continue;
                seen[text] = seen.TryGetValue(text, out var count) ? count + 1 : 1;
                if (closedBy is not null && d.Reason.Contains(closedBy))
                    droppedByClose++;
            }

            seen.Where(entry => entry.Value != 1).Should().BeEmpty("a message is dropped at most once");
            if (exactlyOnce)
                seen.Keys.Should().BeEquivalentTo(sent, "every message the stop can see is published as Dropped");
            if (closedBy is not null && sent.Count > 0)
                droppedByClose.Should().BePositive("the close stops the stream, and its queue is dropped for the close");
        }

        /// <summary>The stream that held the pending messages has stopped and its queue is empty.</summary>
        private static void AssertPendingStreamStopped(Association association, Pending pending)
        {
            switch (pending)
            {
                case Pending.Ordinary:
                    association.IsOutboundMaterialized.Should().BeFalse("the close stops the ordinary stream");
                    for (var lane = 0; lane < association.OutboundLanes; lane++)
                        association.LaneQueueCount(lane).Should().Be(0, "the close drops the ordinary queue");
                    break;
                case Pending.Large:
                    association.IsLargeOutboundMaterialized.Should().BeFalse("the close stops the large-message stream");
                    association.LargeQueueCount.Should().Be(0, "the close drops the large-message queue");
                    break;
                case Pending.Watch:
                    // The remote watcher's heartbeats may start control again at once, so only the Watch counts.
                    association.SystemMessageDeliveryState.Buffer.Count.Should().Be(0, "the close drops the Watch");
                    break;
            }
        }
    }
}
