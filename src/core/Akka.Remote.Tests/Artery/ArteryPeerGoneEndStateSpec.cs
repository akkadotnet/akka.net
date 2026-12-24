//-----------------------------------------------------------------------
// <copyright file="ArteryPeerGoneEndStateSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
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
        private static readonly TimeSpan HandshakeTimeout = 1.Seconds();
        private static readonly TimeSpan Backoff = 200.Milliseconds();

        // A pending Watch to a peer that just stops keeps the control stream retrying until the
        // delivery stage gives up, which quarantines the peer. Short, so that row ends within the test.
        private static readonly TimeSpan GiveUp = 3.Seconds();

        // Long enough to see a restart loop of any stream: a run lasts at most handshake-timeout.
        private static readonly TimeSpan QuietWindow = HandshakeTimeout + Backoff * 4;

        // Every row ends within the give-up, the quarantine stop and a handshake-timeout, plus slack.
        private static readonly TimeSpan QuietWithin = GiveUp + HandshakeTimeout * 2 + 10.Seconds();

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
            Ordinary,
            Selection,
            Watch,
            Large
        }

        /// <summary>
        /// Every case. A system that never completed a handshake with this one cannot send it a shutdown
        /// notice, and quarantine acts only on the uid of a completed handshake, so those rows are left out.
        /// </summary>
        public static IEnumerable<object[]> Cases()
        {
            foreach (var handshake in Enum.GetValues<Handshake>())
            foreach (var departure in Enum.GetValues<Departure>())
            foreach (var pending in Enum.GetValues<Pending>())
            {
                if (handshake == Handshake.Never && departure is Departure.ShutdownNotice or Departure.Quarantine)
                    continue;

                yield return new object[] { handshake, departure, pending };
            }
        }

        private static Config NodeConfig(int port, TimeSpan flushWaitOnShutdown) => ConfigurationFactory.ParseString($$"""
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
            var cancellation = TestContext.Current.CancellationToken;
            var survivor = Sys;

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
            var target = RARP.For(survivor).Provider.ResolveActorRef($"{gone}/user/target");
            switch (pending)
            {
                case Pending.Ordinary:
                    target.Tell("pending-ordinary");
                    break;
                case Pending.Selection:
                    survivor.ActorSelection($"{gone}/user/target").Tell("pending-selection");
                    break;
                case Pending.Watch:
                    await watcher.WatchAsync(target);
                    break;
                case Pending.Large:
                    RARP.For(survivor).Provider.ResolveActorRef($"{gone}/user/large").Tell("pending-large");
                    break;
            }

            switch (departure)
            {
                case Departure.Close:
                    TransportOf(survivor).CloseAssociation(gone, uid, "the cluster member was removed");
                    break;
                case Departure.Quarantine:
                    TransportOf(survivor).Quarantine(gone, uid);
                    break;
            }

            if (pending == Pending.Watch)
                await watcher.ExpectTerminatedAsync(target, QuietWithin, cancellationToken: cancellation);

            await AwaitAssertAsync(() => AssertNothingPending(association), QuietWithin, cancellationToken: cancellation);
            await AssertStaysQuietAsync(this, association, QuietWindow);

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
                await stale.ExpectNoMsgAsync(500.Milliseconds(), cancellation);
            }
            finally
            {
                await newcomer.Terminate().AwaitWithTimeout(10.Seconds());
            }
        }
    }
}
