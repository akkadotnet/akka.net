//-----------------------------------------------------------------------
// <copyright file="ArteryOutboundLifecycleSpec.cs" company="Akka.NET Project">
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
using SysAck = Akka.Remote.Artery.Ack;

namespace Akka.Remote.Tests.Artery
{
    /// <summary>
    /// The outbound stream lifecycle follows Pekko (design.md group 9): a queue survives connection
    /// retries inside a running stream, a stopped stream publishes what it queued and held as
    /// <see cref="Dropped"/>, and only a send starts the next run.
    /// </summary>
    public class ArteryOutboundLifecycleSpec : AkkaSpec
    {
        private const string PeerSystemName = "OutboundLifecyclePeer";
        private static readonly TimeSpan HandshakeTimeout = 1.Seconds();
        private static readonly TimeSpan Backoff = 200.Milliseconds();

        // A run lasts at most handshake-timeout before a handshake; after one, three restarts with
        // backoff growing to five times outbound-restart-backoff.
        private static readonly TimeSpan QuietWithin = HandshakeTimeout * 2 + Backoff * 20 + 5.Seconds();
        private static readonly TimeSpan QuietWindow = HandshakeTimeout + Backoff * 4;

        private static Config NodeConfig(int port, string extra = "") => ConfigurationFactory.ParseString($$"""
            akka.loglevel = INFO
            akka.loggers = ["Akka.TestKit.TestEventListener, Akka.TestKit"]
            akka.actor.provider = "Akka.Remote.RemoteActorRefProvider, Akka.Remote"
            akka.remote.artery.enabled = on
            akka.remote.artery.canonical.hostname = "127.0.0.1"
            akka.remote.artery.canonical.port = {{port}}
            akka.remote.artery.advanced {
              handshake-timeout = {{(int)HandshakeTimeout.TotalMilliseconds}}ms
              handshake-retry-interval = 200ms
              outbound-restart-backoff = {{(int)Backoff.TotalMilliseconds}}ms
              control-heartbeat-interval = 300ms
              stop-quarantined-after-idle = 300ms
              flush-wait-on-shutdown = 0s
            }
            akka.remote.watch-failure-detector {
              heartbeat-interval = 200ms
              acceptable-heartbeat-pause = 1s
              expected-response-after = 200ms
              unreachable-nodes-reaper-interval = 200ms
            }
            {{extra}}
            """);

        public ArteryOutboundLifecycleSpec(ITestOutputHelper output) : base(NodeConfig(0), output)
        {
        }

        private ArteryRemoting Transport => TransportOf(Sys);

        private TestProbe SubscribeDropped(ActorSystem? system = null)
        {
            var dropped = CreateTestProbe(system ?? Sys);
            (system ?? Sys).EventStream.Subscribe(dropped.Ref, typeof(Dropped));
            return dropped;
        }

        /// <summary>Waits until every one of <paramref name="messages"/> has been published as <see cref="Dropped"/>.</summary>
        private async Task ExpectDroppedAsync(TestProbe dropped, IEnumerable<object> messages)
        {
            var cancellation = TestContext.Current.CancellationToken;
            var missing = new HashSet<object>(messages);
            await AwaitAssertAsync(async () =>
            {
                while (dropped.HasMessages)
                    missing.Remove((await dropped.ExpectMsgAsync<Dropped>(cancellationToken: cancellation)).Message);
                missing.Should().BeEmpty("every message to an address that never answers must be published as Dropped");
            }, QuietWithin, cancellationToken: cancellation);
        }

        [Fact(DisplayName = "A send to an address that never answers is dropped after handshake-timeout, and nothing reconnects")]
        public async Task Should_Drop_A_Send_To_An_Address_That_Never_Answers_And_Go_Quiet()
        {
            var cancellation = TestContext.Current.CancellationToken;
            var silent = SilentAddress(PeerSystemName);
            var dropped = SubscribeDropped();
            var association = Transport.Registry.AssociationFor(silent);

            RARP.For(Sys).Provider.ResolveActorRef($"{silent}/user/target").Tell("never-answered");

            await ExpectDroppedAsync(dropped, new object[] { "never-answered" });
            await AwaitAssertAsync(() => AssertNothingPending(association), QuietWithin, cancellationToken: cancellation);
            await AssertStaysQuietAsync(this, association, QuietWindow);
        }

        [Fact(DisplayName = "A Watch of an actor at an address that never answers ends: the watcher is told and nothing stays pending")]
        public async Task Should_End_A_Watch_Of_An_Address_That_Never_Answers()
        {
            var cancellation = TestContext.Current.CancellationToken;
            var silent = SilentAddress(PeerSystemName);
            var association = Transport.Registry.AssociationFor(silent);
            var target = RARP.For(Sys).Provider.ResolveActorRef($"{silent}/user/target");
            var watcher = CreateTestProbe();

            await watcher.WatchAsync(target);
            target.Tell("never-answered");

            // The remote watcher gives up on the address and the watcher is told; then nothing may
            // stay pending and nothing may reconnect, though the remote watcher heartbeated the address.
            await watcher.ExpectTerminatedAsync(target, QuietWithin, cancellationToken: cancellation);
            await AwaitAssertAsync(() => AssertNothingPending(association), QuietWithin, cancellationToken: cancellation);
            await AssertStaysQuietAsync(this, association, QuietWindow);
        }

        [Fact(DisplayName = "Every send to an address that never answers is dropped exactly once, including sends racing a stream stop")]
        public async Task Should_Account_For_Every_Send_Racing_The_Stop()
        {
            var cancellation = TestContext.Current.CancellationToken;
            var silent = SilentAddress(PeerSystemName);
            var dropped = SubscribeDropped();
            var association = Transport.Registry.AssociationFor(silent);
            var target = RARP.For(Sys).Provider.ResolveActorRef($"{silent}/user/target");

            // Keep sending across the first stream stop, so some sends land while it drains: batches of
            // sends until the first drop shows, then a few more batches.
            var sent = new List<object>();
            void SendBatch()
            {
                for (var i = 0; i < 20; i++)
                {
                    var message = $"racing-{sent.Count}";
                    target.Tell(message);
                    sent.Add(message);
                }
            }

            for (var batch = 0; batch < 100 && !dropped.HasMessages; batch++)
            {
                SendBatch();
                await AwaitConditionNoThrowAsync(() => dropped.HasMessages, 50.Milliseconds(), cancellationToken: cancellation);
            }

            for (var batch = 0; batch < 5; batch++)
                SendBatch();

            var seen = new Dictionary<object, int>();
            await AwaitAssertAsync(async () =>
            {
                while (dropped.HasMessages)
                {
                    var message = (await dropped.ExpectMsgAsync<Dropped>(cancellationToken: cancellation)).Message;
                    seen[message] = seen.TryGetValue(message, out var count) ? count + 1 : 1;
                }

                seen.Keys.Should().BeEquivalentTo(sent, "every send must be published as Dropped");
            }, QuietWithin, cancellationToken: cancellation);
            seen.Values.Should().OnlyContain(count => count == 1, "a send is dropped exactly once");
            await AwaitAssertAsync(() => AssertNothingPending(association), QuietWithin, cancellationToken: cancellation);
            await AssertStaysQuietAsync(this, association, QuietWindow);
        }

        [Fact(DisplayName = "Sends from several threads racing many stream stops are each dropped exactly once; none is left in the queue")]
        public async Task Should_Account_For_Every_Concurrent_Send_Across_Many_Stops()
        {
            const int rounds = 25;
            const int senders = 4;
            const int perSender = 50;
            var cancellation = TestContext.Current.CancellationToken;
            var silent = SilentAddress(PeerSystemName);
            var dropped = SubscribeDropped();
            var association = Transport.Registry.AssociationFor(silent);
            var target = RARP.For(Sys).Provider.ResolveActorRef($"{silent}/user/target");
            var reason = new OutboundStreamStoppedException("stopped by the test");

            // Nothing ever connects, so nothing is written: every send must come back as Dropped. Each
            // stop drains the queue, releases the gate and checks the queue again while senders keep
            // writing, which is the race the re-check exists for.
            var stops = 0;
            for (var round = 0; round < rounds; round++)
            {
                var sending = Enumerable.Range(0, senders).Select(sender => Task.Run(async () =>
                {
                    for (var i = 0; i < perSender; i++)
                    {
                        target.Tell($"r{round}-s{sender}-{i}");
                        if (i % 5 == 0)
                            await Task.Yield();
                    }
                }, cancellation)).ToArray();

                var all = Task.WhenAll(sending);
                while (!all.IsCompleted)
                {
                    if (association.StopRun(ArteryStreamId.Ordinary, reason))
                        stops++;
                    await Task.Yield();
                }

                await all;
            }

            stops.Should().BeGreaterThan(rounds, "the test must stop runs while senders write");
            var expected = rounds * senders * perSender;
            var seen = new Dictionary<object, int>();
            await AwaitAssertAsync(async () =>
            {
                while (dropped.HasMessages)
                {
                    var message = (await dropped.ExpectMsgAsync<Dropped>(cancellationToken: cancellation)).Message;
                    seen[message] = seen.TryGetValue(message, out var count) ? count + 1 : 1;
                }

                seen.Count.Should().Be(expected, "every send must be published as Dropped");
            }, QuietWithin, cancellationToken: cancellation);
            seen.Values.Should().OnlyContain(count => count == 1, "a send is dropped exactly once");
            await AwaitAssertAsync(() => AssertNothingPending(association), QuietWithin, cancellationToken: cancellation);
        }

        [Fact(DisplayName = "A send made after a late system starts is delivered; a send made before it started is not")]
        public async Task Should_Deliver_Sends_Made_After_A_Late_System_Starts()
        {
            var cancellation = TestContext.Current.CancellationToken;
            var port = PortOutsideEphemeralRange();
            var address = new Address("akka", PeerSystemName, "127.0.0.1", port);
            var dropped = SubscribeDropped();
            var target = RARP.For(Sys).Provider.ResolveActorRef($"{address}/user/target");

            target.Tell("before-start");
            await ExpectDroppedAsync(dropped, new object[] { "before-start" });

            var late = await CreateOnPortAsync(this, PeerSystemName, NodeConfig(port));
            try
            {
                var received = CreateTestProbe(late);
                late.ActorOf(Props.Create(() => new Forward(received.Ref)), "target");
                late.ActorOf(Props.Create(() => new Echo()), "echo");
                await ExchangeAsync(this, Sys, address);

                target.Tell("after-start");
                await received.ExpectMsgAsync("after-start", 10.Seconds(), cancellationToken: cancellation);
                await received.ExpectNoMsgAsync(300.Milliseconds(), cancellation);
            }
            finally
            {
                await late.Terminate().AwaitWithTimeout(10.Seconds());
            }
        }

        [Fact(DisplayName = "A peer restarted at the same address never receives what was queued for its previous incarnation")]
        public async Task Should_Not_Deliver_Messages_Queued_For_A_Previous_Incarnation()
        {
            var cancellation = TestContext.Current.CancellationToken;
            Sys.ActorOf(Props.Create(() => new Echo()), "echo");
            var old = await CreateOnFreePortAsync(this, PeerSystemName, port => NodeConfig(port));
            var address = AddressOf(old);
            old.ActorOf(Props.Create(() => new Echo()), "echo");
            await ExchangeAsync(this, Sys, address);
            var association = Transport.Registry.AssociationFor(address);
            var oldUid = association.CurrentState.UniqueRemoteAddress!.Value.Uid;

            await old.Terminate().AwaitWithTimeout(10.Seconds());
            await AwaitAssertAsync(() => AssertNoStream(association), QuietWithin, cancellationToken: cancellation);

            // Queued for the incarnation that just stopped: dropped, never kept for the next one.
            var dropped = SubscribeDropped();
            var target = RARP.For(Sys).Provider.ResolveActorRef($"{address}/user/target");
            var stale = new object[] { "old-1", "old-2", "old-3" };
            foreach (var message in stale)
                target.Tell(message);
            await ExpectDroppedAsync(dropped, stale);

            var replacement = await CreateOnPortAsync(this, PeerSystemName, NodeConfig(address.Port!.Value));
            try
            {
                var received = CreateTestProbe(replacement);
                replacement.ActorOf(Props.Create(() => new Forward(received.Ref)), "target");
                replacement.ActorOf(Props.Create(() => new Echo()), "echo");
                await ExchangeAsync(this, Sys, address);
                association.CurrentState.UniqueRemoteAddress!.Value.Uid.Should().NotBe(oldUid);

                target.Tell("new-1");
                await received.ExpectMsgAsync("new-1", 10.Seconds(), cancellationToken: cancellation);
                await received.ExpectNoMsgAsync(300.Milliseconds(), cancellation);

                // System messages are numbered again from 1 for the new incarnation: its acker accepts them.
                var watched = replacement.ActorOf(Props.Create(() => new Echo()), "watched");
                var remoteWatched = await Sys.ActorSelection($"{address}/user/watched").ResolveOne(5.Seconds(), cancellation);
                var watcher = CreateTestProbe();
                await watcher.WatchAsync(remoteWatched);
                watched.Tell(PoisonPill.Instance);
                var terminated = await watcher.ExpectMsgAsync<Terminated>(10.Seconds(), cancellationToken: cancellation);
                terminated.AddressTerminated.Should().BeFalse("the Watch must reach the new incarnation and be answered");
            }
            finally
            {
                await replacement.Terminate().AwaitWithTimeout(10.Seconds());
            }
        }

        [Fact(DisplayName = "A connection lost inside the retry budget keeps the queue: every message sent across the blip arrives, in order")]
        public async Task Should_Keep_The_Queue_When_A_Connection_Is_Lost_Inside_The_Budget()
        {
            var cancellation = TestContext.Current.CancellationToken;
            var a = Node.Create(this, "OutboundLifecycleA");
            var b = Node.Create(this, "OutboundLifecycleB");
            try
            {
                var received = CreateTestProbe(b.System);
                b.System.ActorOf(Props.Create(() => new Forward(received.Ref)), "sink");
                var sink = await a.System.ActorSelection($"{b.Address}/user/sink").ResolveOne(5.Seconds(), cancellation);
                sink.Tell("before");
                await received.ExpectMsgAsync("before", 5.Seconds(), cancellationToken: cancellation);
                var dropped = SubscribeDropped(a.System);

                a.AbortOrdinaryConnection();
                var across = Enumerable.Range(0, 50).Select(i => $"across-{i}").ToList();
                foreach (var message in across)
                    sink.Tell(message);

                foreach (var message in across)
                    await received.ExpectMsgAsync(message, 10.Seconds(), cancellationToken: cancellation);
                await dropped.ExpectNoMsgAsync(Backoff * 2, cancellation);
                a.AssociationTo(b).IsOutboundMaterialized.Should().BeTrue("the run went on across the blip");
            }
            finally
            {
                await a.System.Terminate().AwaitWithTimeout(10.Seconds());
                await b.System.Terminate().AwaitWithTimeout(10.Seconds());
            }
        }

        [Fact(DisplayName = "Give-up quarantines a peer whose connections fail faster than system-message-resend-interval")]
        public async Task Should_Give_Up_When_Connections_Fail_Faster_Than_The_Resend_Interval()
        {
            var cancellation = TestContext.Current.CancellationToken;
            var watcherSide = Node.Create(this, "OutboundLifecycleWatcher", 0, """
                akka.remote.artery.advanced.outbound-restart-backoff = 100ms
                akka.remote.artery.advanced.system-message-resend-interval = 2s
                akka.remote.artery.advanced.give-up-system-message-after = 3s
                """);
            var peer = await Node.CreateOnFreePortAsync(this, PeerSystemName);
            try
            {
                peer.DropAcks = true;
                var (_, watcher, remote) = await peer.WatchedByAsync(this, watcherSide, "target");
                var association = watcherSide.AssociationTo(peer);
                var uid = association.CurrentState.UniqueRemoteAddress!.Value.Uid;
                await AwaitAssertAsync(() => association.SystemMessageDeliveryState.Buffer.Count.Should().BeGreaterThan(0),
                    5.Seconds(), cancellationToken: cancellation);

                var quarantined = CreateTestProbe(watcherSide.System);
                watcherSide.System.EventStream.Subscribe(quarantined.Ref, typeof(QuarantinedEvent));
                await peer.System.Terminate().AwaitWithTimeout(10.Seconds());

                var quarantine = await quarantined.ExpectMsgAsync<QuarantinedEvent>(20.Seconds(), cancellationToken: cancellation);
                quarantine.Uid.Should().Be(uid);

                // The remote watcher's heartbeats pierce the quarantine until it gives up on the node.
                await watcher.ExpectTerminatedAsync(remote, QuietWithin, cancellationToken: cancellation);
                await AwaitAssertAsync(() => AssertNothingPending(association), QuietWithin, cancellationToken: cancellation);
                await AssertStaysQuietAsync(this, association, QuietWindow);
            }
            finally
            {
                await watcherSide.System.Terminate().AwaitWithTimeout(10.Seconds());
                await peer.System.Terminate().AwaitWithTimeout(10.Seconds());
            }
        }

        [Fact(DisplayName = "A live peer behind a blip longer than the retry budget gets an unacknowledged system message and is not quarantined")]
        public async Task Should_Keep_Retrying_Control_While_An_Acknowledgement_Is_Owed()
        {
            var cancellation = TestContext.Current.CancellationToken;
            var a = Node.Create(this, "OutboundLifecycleA");
            var b = Node.Create(this, "OutboundLifecycleB");
            try
            {
                b.DropAcks = true;
                var (target, probe, _) = await b.WatchedByAsync(this, a, "target");
                var association = a.AssociationTo(b);
                var uid = association.CurrentState.UniqueRemoteAddress!.Value.Uid;
                await AwaitAssertAsync(() => association.SystemMessageDeliveryState.Buffer.Count.Should().BeGreaterThan(0),
                    5.Seconds(), cancellationToken: cancellation);

                // Fail every control connection for longer than three restarts.
                var before = a.Connections;
                a.Blip = true;
                a.AbortControlConnection();
                await AwaitAssertAsync(() => a.Connections.Should().BeGreaterThan(before + 4),
                    QuietWithin, cancellationToken: cancellation);
                association.IsQuarantined(uid).Should().BeFalse("an owed acknowledgement keeps control retrying");
                association.SystemMessageDeliveryState.Buffer.Count.Should().BeGreaterThan(0);

                b.DropAcks = false;
                a.Blip = false;
                await AwaitAssertAsync(() => association.SystemMessageDeliveryState.Buffer.Count.Should().Be(0),
                    QuietWithin, cancellationToken: cancellation);
                association.IsQuarantined(uid).Should().BeFalse();

                target.Tell(PoisonPill.Instance);
                var terminated = await probe.ExpectMsgAsync<Terminated>(10.Seconds(), cancellationToken: cancellation);
                terminated.AddressTerminated.Should().BeFalse("the Watch must be delivered, not synthesised by quarantine");
            }
            finally
            {
                await a.System.Terminate().AwaitWithTimeout(10.Seconds());
                await b.System.Terminate().AwaitWithTimeout(10.Seconds());
            }
        }

        [Fact(DisplayName = "With only housekeeping to send, control stops after its budget; the next system message is still delivered")]
        public async Task Should_Stop_Control_With_Only_Housekeeping_And_Keep_Numbering()
        {
            var cancellation = TestContext.Current.CancellationToken;
            var a = Node.Create(this, "OutboundLifecycleA");
            // The peer sends no heartbeats or liveness handshake requests of its own, so it gives this
            // side nothing to answer: any reconnect would come from this side's housekeeping alone.
            var b = Node.Create(this, "OutboundLifecycleB", extra: """
                akka.remote.artery.advanced.control-heartbeat-interval = 1h
                akka.remote.artery.advanced.inject-handshake-interval = 1h
                """);
            try
            {
                // A Watch and an Unwatch, acknowledged: the peer's acker now expects the next number, and
                // the remote watcher no longer heartbeats the peer, so nothing real is left to send.
                var (_, firstProbe, first) = await b.WatchedByAsync(this, a, "first");
                await firstProbe.UnwatchAsync(first);
                var association = a.AssociationTo(b);
                var uid = association.CurrentState.UniqueRemoteAddress!.Value.Uid;

                // The remote watcher sends its own Unwatch once it has no watcher left. Wait for that,
                // then for both Unwatches to be acknowledged.
                var remoteWatcher = RARP.For(a.System).Provider.RemoteWatcher;
                await AwaitAssertAsync(async () =>
                {
                    var stats = await remoteWatcher.Ask<RemoteWatcher.Stats>(RemoteWatcher.Stats.Empty, 3.Seconds(), cancellation);
                    stats.Should().Be(RemoteWatcher.Stats.Empty);
                }, 5.Seconds(), cancellationToken: cancellation);
                await AwaitAssertAsync(() => association.SystemMessageDeliveryState.Buffer.Count.Should().Be(0),
                    5.Seconds(), cancellationToken: cancellation);

                a.Blip = true;
                a.AbortControlConnection();
                await AwaitAssertAsync(() => association.IsControlOutboundMaterialized.Should().BeFalse(
                    "heartbeats alone must not keep a failing control stream retrying"), QuietWithin, cancellationToken: cancellation);
                var attempts = a.Connections;
                var reconnected = await AwaitConditionNoThrowAsync(() => a.Connections != attempts || association.IsControlOutboundMaterialized,
                    QuietWindow, cancellationToken: cancellation);
                reconnected.Should().BeFalse("nothing but housekeeping is left to send");
                association.IsQuarantined(uid).Should().BeFalse("nothing was owed");

                // The next run to the same incarnation continues the numbering, so the acker accepts it.
                a.Blip = false;
                var (target, probe, _) = await b.WatchedByAsync(this, a, "second");
                target.Tell(PoisonPill.Instance);
                var terminated = await probe.ExpectMsgAsync<Terminated>(10.Seconds(), cancellationToken: cancellation);
                terminated.AddressTerminated.Should().BeFalse("the Watch must be delivered, not dropped as a duplicate");
            }
            finally
            {
                await a.System.Terminate().AwaitWithTimeout(10.Seconds());
                await b.System.Terminate().AwaitWithTimeout(10.Seconds());
            }
        }

        /// <summary>A system whose control connections can be failed on demand and whose Acks can be dropped.</summary>
        private sealed class Node
        {
            private Action? _abort;
            private Action? _abortOrdinary;
            private int _connections;

            public volatile bool DropAcks;
            public volatile bool Blip;
            public ActorSystem System { get; private set; } = null!;
            public int Connections => Volatile.Read(ref _connections);
            public Address Address => AddressOf(System);
            public Association AssociationTo(Node other) => TransportOf(System).Registry.AssociationFor(other.Address);

            public static Node Create(TestKitBase kit, string name, int port = 0, string extra = "")
            {
                var node = new Node();
                node.System = ActorSystem.Create(name, Akka.Actor.Setup.ActorSystemSetup
                    .Create(Akka.Actor.BootstrapSetup.Create().WithConfig(NodeConfig(port, extra)))
                    .WithSetup(node.Setup()));
                return node;
            }

            public static async Task<Node> CreateOnFreePortAsync(TestKitBase kit, string name)
            {
                var node = new Node();
                node.System = await ArteryTestSystems.CreateOnFreePortAsync(kit, name, port => NodeConfig(port), node.Setup());
                return node;
            }

            private ArteryTransportSetup Setup() => new(
                dropOutboundControlMessage: message => message is SysAck && DropAcks,
                onOutboundConnectionStarted: (_, streamId, abort) =>
                {
                    if (streamId == ArteryStreamId.Ordinary)
                        Volatile.Write(ref _abortOrdinary, abort);
                    if (streamId != ArteryStreamId.Control)
                        return;
                    Volatile.Write(ref _abort, abort);
                    Interlocked.Increment(ref _connections);
                    if (Blip)
                        abort();
                });

            public void AbortControlConnection() => Volatile.Read(ref _abort)?.Invoke();

            public void AbortOrdinaryConnection() => Volatile.Read(ref _abortOrdinary)?.Invoke();

            /// <summary>Starts an actor here and has <paramref name="watcher"/> watch it through a probe.</summary>
            public async Task<(IActorRef Target, TestProbe Probe, IActorRef Remote)> WatchedByAsync(TestKitBase kit, Node watcher, string name)
            {
                var target = System.ActorOf(Props.Create(() => new Echo()), name);
                IActorRef remote = null!;
                await kit.AwaitAssertAsync(async () =>
                        remote = await watcher.System.ActorSelection($"{Address}/user/{name}").ResolveOne(2.Seconds()),
                    20.Seconds(), 250.Milliseconds(), TestContext.Current.CancellationToken);
                var probe = kit.CreateTestProbe(watcher.System);
                await probe.WatchAsync(remote);
                return (target, probe, remote);
            }
        }
    }
}
