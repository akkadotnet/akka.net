//-----------------------------------------------------------------------
// <copyright file="ArteryOutboundLifecycleSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Dispatch.SysMsg;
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

        // A run lasts at most handshake-timeout before a handshake; after one, until its restart
        // budget is used up.
        private static readonly TimeSpan QuietWithin =
            HandshakeTimeout * 2 + BudgetUsedWithin(Backoff, ConnectTimeout) + 5.Seconds();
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
              tcp.connection-timeout = {{(int)ConnectTimeout.TotalMilliseconds}}ms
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

        [Fact(DisplayName = "A send made while a stopped run drains, into a lane it has already drained, starts the next run and is dropped")]
        public async Task Should_Start_The_Next_Run_For_A_Send_That_Lands_In_A_Drained_Lane()
        {
            var cancellation = TestContext.Current.CancellationToken;
            var a = Node.Create(this, "OutboundLifecycleA", extra: "akka.remote.artery.advanced.outbound-lanes = 2");
            try
            {
                var silent = SilentAddress(PeerSystemName);
                var association = TransportOf(a.System).Registry.AssociationFor(silent);

                // A message without a sender takes its recipient's lane, which the recipient's uid decides.
                // Each send names no sender: on the test's own thread the implicit sender is the test
                // actor, and a message with a sender takes its sender-recipient pair's lane instead.
                long UidOnLane(int lane) => Enumerable.Range(1, 1000).First(uid => Association.SelectLane(uid, 2) == lane);
                IActorRef On(int lane) => RARP.For(a.System).Provider.ResolveActorRef($"{silent}/user/target#{UidOnLane(lane)}");
                var laneZero = On(0);
                var laneOne = On(1);

                // Lane 1's handshake stage holds its first message; the second waits in lane 1's queue.
                // The stop drains lane 0, then lane 1. When it reports that second message, a send lands
                // in lane 0 while the run's gate is still closed: only the check after the gate opens
                // can start a run for it.
                var dropped = SubscribeDropped(a.System);
                var sentLate = 0;
                a.System.EventStream.Subscribe(new SynchronousSubscriber(a.System, message =>
                {
                    if (message is Dropped { Message: "queued-on-lane-one" } && Interlocked.Exchange(ref sentLate, 1) == 0)
                        laneZero.Tell("on-lane-zero", ActorRefs.NoSender);
                }), typeof(Dropped));

                laneOne.Tell("held-on-lane-one", ActorRefs.NoSender);
                laneOne.Tell("queued-on-lane-one", ActorRefs.NoSender);
                await ExpectDroppedAsync(dropped, new object[] { "held-on-lane-one", "queued-on-lane-one", "on-lane-zero" });
                await AwaitAssertAsync(() => AssertNothingPending(association), QuietWithin, cancellationToken: cancellation);
            }
            finally
            {
                await a.System.Terminate().AwaitWithTimeout(10.Seconds());
            }
        }

        [Fact(DisplayName = "A stopped run is not kept reachable by the association's queues, however often runs stop and start")]
        public async Task Should_Not_Keep_A_Stopped_Run_Reachable_Through_The_Queues()
        {
            var cancellation = TestContext.Current.CancellationToken;
            var a = Node.Create(this, "OutboundLifecycleA", extra: "akka.remote.artery.advanced.outbound-lanes = 2");
            try
            {
                var silent = SilentAddress(PeerSystemName);
                var association = TransportOf(a.System).Registry.AssociationFor(silent);

                // Every send goes to lane 0, so lane 1's head waits on a queue nobody writes to. Each run
                // ends at handshake-timeout; the queues live as long as the association. The newest
                // stopped run may stay reachable through the stream's actors until the next run starts,
                // so one more run follows the tracked ones.
                var target = RARP.For(a.System).Provider.ResolveActorRef(
                    $"{silent}/user/target#{Enumerable.Range(1, 1000).First(uid => Association.SelectLane(uid, 2) == 0)}");
                var runs = new List<WeakReference>();
                for (var round = 0; round < 6; round++)
                {
                    target.Tell($"round-{round}", ActorRefs.NoSender);
                    await AwaitConditionAsync(() => Task.FromResult(association.CurrentRun(ArteryStreamId.Ordinary) is not null),
                        QuietWithin, cancellationToken: cancellation);
                    if (round < 5 && TrackCurrentRun(association) is { } run)
                        runs.Add(run);
                    await AwaitConditionAsync(() => Task.FromResult(association.CurrentRun(ArteryStreamId.Ordinary) is null),
                        QuietWithin, cancellationToken: cancellation);
                }

                runs.Should().NotBeEmpty();
                await AwaitAssertAsync(() =>
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    runs.Count(run => run.IsAlive).Should().Be(0, "nothing may keep a stopped run's stages reachable");
                }, QuietWithin, 200.Milliseconds(), cancellationToken: cancellation);
            }
            finally
            {
                await a.System.Terminate().AwaitWithTimeout(10.Seconds());
            }
        }

        // Not inlined, so no local of the test method keeps the run alive.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static WeakReference? TrackCurrentRun(Association association) =>
            association.CurrentRun(ArteryStreamId.Ordinary) is { } run ? new WeakReference(run) : null;

        /// <summary>Handles each event on the publishing thread, inside the publisher's own call.</summary>
        private sealed class SynchronousSubscriber : MinimalActorRef
        {
            private readonly Action<object> _onEvent;

            public SynchronousSubscriber(ActorSystem system, Action<object> onEvent)
            {
                Provider = RARP.For(system).Provider;
                Path = new RootActorPath(Provider.DefaultAddress) / "temp" / $"synchronous-{Guid.NewGuid():N}";
                _onEvent = onEvent;
            }

            public override ActorPath Path { get; }

            public override IActorRefProvider Provider { get; }

            protected override void TellInternal(object message, IActorRef sender) => _onEvent(message);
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

                // A send that raced the round's last stop must have been drained by it or have started
                // a run. One more stop, with no send racing it, then nothing may be left: a message
                // stranded in the queue with no run would stay there.
                association.StopRun(ArteryStreamId.Ordinary, reason);
                await AwaitAssertAsync(() => AssertNothingPending(association, streamsMayRun: true), QuietWindow,
                    cancellationToken: cancellation);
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

        [Fact(DisplayName = "A stream started from an actor's async handler still frees the next send after that actor has stopped")]
        public async Task Should_Not_Strand_The_Next_Send_When_The_Actor_That_Started_The_Stream_Has_Stopped()
        {
            var cancellation = TestContext.Current.CancellationToken;
            var silent = SilentAddress(PeerSystemName);
            var dropped = SubscribeDropped();
            var association = Transport.Registry.AssociationFor(silent);
            var target = RARP.For(Sys).Provider.ResolveActorRef($"{silent}/user/target");
            var done = CreateTestProbe();

            // The send that starts the stream runs on the actor's own task scheduler, and the actor
            // stops before the stream does.
            var sender = Sys.ActorOf(Props.Create(() => new AsyncSender(target)));
            await done.WatchAsync(sender);
            sender.Tell("send", done.Ref);
            await done.ExpectMsgAsync("sent", cancellationToken: cancellation);
            await done.ExpectTerminatedAsync(sender, cancellationToken: cancellation);
            await ExpectDroppedAsync(dropped, new object[] { "from-async-handler" });

            target.Tell("after-the-actor-stopped");
            await ExpectDroppedAsync(dropped, new object[] { "after-the-actor-stopped" });
            await AwaitAssertAsync(() => AssertNothingPending(association), QuietWithin, cancellationToken: cancellation);
        }

        [Fact(DisplayName = "A peer restarted at the same address while the streams still run never receives what was queued for the old one")]
        public async Task Should_Stop_The_Message_Streams_When_The_Peer_Restarts_Under_Them()
        {
            var cancellation = TestContext.Current.CancellationToken;
            // Slow retries, so the streams still run when the new system comes up: control's three
            // reconnects wait 4 + 8 + 16 seconds, far longer than a system takes to start.
            var a = Node.Create(this, "OutboundLifecycleA", extra: "akka.remote.artery.advanced.outbound-restart-backoff = 4s");
            var old = await Node.CreateOnFreePortAsync(this, PeerSystemName);
            var address = old.Address;
            ActorSystem? replacement = null;
            using var hold = new ManualResetEventSlim(false);
            try
            {
                old.System.ActorOf(Props.Create(() => new Echo()), "echo");
                await ExchangeAsync(this, a.System, address);
                var association = a.AssociationTo(old);
                var oldUid = association.CurrentState.UniqueRemoteAddress!.Value.Uid;
                var target = RARP.For(a.System).Provider.ResolveActorRef($"{address}/user/target");
                var control = association.CurrentRun(ArteryStreamId.Control);
                control.Should().NotBeNull();

                // The ordinary stream loses its connection and waits to open the next one, still sure
                // of the old peer.
                a.HoldOrdinary = hold;
                await old.System.Terminate().AwaitWithTimeout(10.Seconds());
                a.AbortOrdinaryConnection();
                await a.OrdinaryHeld.Task.WaitAsync(20.Seconds(), cancellation);
                foreach (var message in new[] { "old-1", "old-2", "old-3" })
                    target.Tell(message);

                // The control stream reconnects to the new system first and learns its uid.
                replacement = await CreateOnPortAsync(this, PeerSystemName, NodeConfig(address.Port!.Value));
                var received = CreateTestProbe(replacement);
                replacement.ActorOf(Props.Create(() => new Forward(received.Ref)), "target");
                replacement.ActorOf(Props.Create(() => new Echo()), "echo");
                await AwaitAssertAsync(() =>
                {
                    var state = association.CurrentState;
                    state.UniqueRemoteAddress!.Value.Uid.Should().NotBe(oldUid);
                    state.OutboundHandshakeCompleted.Should().BeTrue();
                }, 50.Seconds(), cancellationToken: cancellation);

                // A send that races the old stream's stop is dropped with it, so the exchange may need a retry.
                hold.Set();
                await AwaitAssertAsync(() => ExchangeAsync(this, a.System, address), 30.Seconds(), cancellationToken: cancellation);
                target.Tell("new-1");
                await received.ExpectMsgAsync("new-1", 10.Seconds(), cancellationToken: cancellation);
                await received.ExpectNoMsgAsync(300.Milliseconds(), cancellation);

                // Control reconnected within its run, so a control stop did not stop the ordinary run:
                // the uid change did.
                association.CurrentRun(ArteryStreamId.Control).Should().BeSameAs(control);
            }
            finally
            {
                hold.Set();
                await a.System.Terminate().AwaitWithTimeout(10.Seconds());
                await old.System.Terminate().AwaitWithTimeout(10.Seconds());
                if (replacement is not null)
                    await replacement.Terminate().AwaitWithTimeout(10.Seconds());
            }
        }

        [Fact(DisplayName = "A Watch sent while the control connection is down never reaches a new system at the same address before it answers")]
        public async Task Should_Not_Send_A_Watch_Left_From_The_Lost_Connection_To_A_New_Incarnation()
        {
            var cancellation = TestContext.Current.CancellationToken;
            // Nothing but the Watch moves on control while the connection is down, and the remote
            // watcher does not watch again on its own.
            var a = Node.Create(this, "OutboundLifecycleA", extra: """
                akka.remote.artery.advanced.outbound-restart-backoff = 5s
                akka.remote.artery.advanced.control-heartbeat-interval = 1h
                akka.remote.artery.advanced.inject-handshake-interval = 1h
                akka.remote.watch-failure-detector.heartbeat-interval = 1h
                """);
            var old = await Node.CreateOnFreePortAsync(this, PeerSystemName);
            var address = old.Address;
            ActorSystem? replacement = null;
            try
            {
                old.System.ActorOf(Props.Create(() => new Echo()), "echo");
                old.System.ActorOf(Props.Create(() => new Echo()), "target");
                await ExchangeAsync(this, a.System, address);
                var association = a.AssociationTo(old);
                var oldUid = association.CurrentState.UniqueRemoteAddress!.Value.Uid;
                var oldTarget = await a.System.ActorSelection($"{address}/user/target").ResolveOne(5.Seconds(), cancellation);

                await old.System.Terminate().AwaitWithTimeout(10.Seconds());
                a.AbortControlConnection();
                var watcher = CreateTestProbe(a.System);
                await watcher.WatchAsync(oldTarget);

                replacement = await CreateOnPortAsync(this, PeerSystemName, NodeConfig(address.Port!.Value));
                replacement.ActorOf(Props.Create(() => new Echo()), "echo");
                var watched = replacement.ActorOf(Props.Create(() => new Echo()), "watched");
                await AwaitAssertAsync(() => association.CurrentState.UniqueRemoteAddress!.Value.Uid.Should().NotBe(oldUid),
                    30.Seconds(), cancellationToken: cancellation);

                // The new system's acker must take this Watch as the first one of this system.
                IActorRef remoteWatched = null!;
                await AwaitAssertAsync(async () =>
                        remoteWatched = await a.System.ActorSelection($"{address}/user/watched").ResolveOne(2.Seconds(), cancellation),
                    20.Seconds(), 250.Milliseconds(), cancellation);
                await watcher.WatchAsync(remoteWatched);
                watched.Tell(PoisonPill.Instance);
                var terminated = await watcher.FishForMessageAsync<Terminated>(t => t.ActorRef.Equals(remoteWatched),
                    10.Seconds(), cancellationToken: cancellation);
                terminated.AddressTerminated.Should().BeFalse("the Watch must be delivered, not dropped as a duplicate");
            }
            finally
            {
                await a.System.Terminate().AwaitWithTimeout(10.Seconds());
                await old.System.Terminate().AwaitWithTimeout(10.Seconds());
                if (replacement is not null)
                    await replacement.Terminate().AwaitWithTimeout(10.Seconds());
            }
        }

        [Fact(DisplayName = "A Watch still in the control queue when control to a dead peer stops is dropped, and the peer is quarantined")]
        public async Task Should_Quarantine_When_Control_Stops_With_A_Watch_The_Delivery_Stage_Never_Took()
        {
            var cancellation = TestContext.Current.CancellationToken;
            // No remote-watch heartbeats: the remote watcher must not quarantine the dead peer itself.
            var a = Node.Create(this, "OutboundLifecycleA", extra: """
                akka.remote.artery.advanced.give-up-system-message-after = 2s
                akka.remote.watch-failure-detector.heartbeat-interval = 1h
                """);
            var b = Node.Create(this, "OutboundLifecycleB");
            try
            {
                a.System.ActorOf(Props.Create(() => new Echo()), "echo");
                b.System.ActorOf(Props.Create(() => new Echo()), "echo");
                b.System.ActorOf(Props.Create(() => new Echo()), "target");
                await ExchangeAsync(this, a.System, b.Address);
                await ExchangeAsync(this, b.System, a.Address);
                var remoteTarget = await a.System.ActorSelection($"{b.Address}/user/target").ResolveOne(5.Seconds(), cancellation);
                var association = a.AssociationTo(b);
                var uid = association.CurrentState.UniqueRemoteAddress!.Value.Uid;

                await b.System.Terminate().AwaitWithTimeout(10.Seconds());
                await AwaitAssertAsync(() => AssertNoStream(association), QuietWithin, cancellationToken: cancellation);

                var quarantined = CreateTestProbe(a.System);
                a.System.EventStream.Subscribe(quarantined.Ref, typeof(QuarantinedEvent));
                var dropped = SubscribeDropped(a.System);

                // Housekeeping ahead of the Watch fills what the stages after the delivery stage hold
                // while no connection takes anything, so the delivery stage never takes the Watch and
                // never gives up on it. Only the stop can see it is lost.
                for (var i = 0; i < 64; i++)
                    SendControlHeartbeat(a.System, b.Address);
                var watcher = CreateTestProbe(a.System);
                await watcher.WatchAsync(remoteTarget);

                var notice = await quarantined.ExpectMsgAsync<QuarantinedEvent>(QuietWithin, cancellationToken: cancellation);
                notice.Uid.Should().Be(uid);
                await dropped.FishForMessageAsync<Dropped>(d => d.Message is Watch, QuietWithin, cancellationToken: cancellation);
                await AwaitAssertAsync(() => AssertNothingPending(association), QuietWithin, cancellationToken: cancellation);
            }
            finally
            {
                await a.System.Terminate().AwaitWithTimeout(10.Seconds());
                await b.System.Terminate().AwaitWithTimeout(10.Seconds());
            }
        }

        [Fact(DisplayName = "A send whose handshake answer comes too late is dropped; once answers flow again the next send is delivered and nothing loops")]
        public async Task Should_Deliver_The_Next_Send_After_A_Handshake_Answer_Came_Too_Late()
        {
            var cancellation = TestContext.Current.CancellationToken;
            var a = Node.Create(this, "OutboundLifecycleA");
            var b = Node.Create(this, "OutboundLifecycleB");
            try
            {
                var received = CreateTestProbe(b.System);
                b.System.ActorOf(Props.Create(() => new Forward(received.Ref)), "sink");
                var sink = RARP.For(a.System).Provider.ResolveActorRef($"{b.Address}/user/sink");
                var association = a.AssociationTo(b);
                var dropped = SubscribeDropped(a.System);

                // B answers no handshake request for longer than handshake-timeout.
                b.DropHandshakeReplies = true;
                sink.Tell("before-the-answer");
                await ExpectDroppedAsync(dropped, new object[] { "before-the-answer" });
                await AwaitAssertAsync(() => AssertNothingPending(association), QuietWithin, cancellationToken: cancellation);
                await AssertStaysQuietAsync(this, association, QuietWindow);

                b.DropHandshakeReplies = false;
                sink.Tell("after-the-answer");
                await received.ExpectMsgAsync("after-the-answer", QuietWithin, cancellationToken: cancellation);

                // The healed association is stable: no connection is lost and opened again.
                var faults = TotalFaults(association);
                (await AwaitConditionNoThrowAsync(() => TotalFaults(association) != faults, QuietWindow,
                        cancellationToken: cancellation))
                    .Should().BeFalse("nothing reconnects once the peer answers");
                received.HasMessages.Should().BeFalse("the dropped send must not arrive after all");
            }
            finally
            {
                await a.System.Terminate().AwaitWithTimeout(10.Seconds());
                await b.System.Terminate().AwaitWithTimeout(10.Seconds());
            }
        }

        [Fact(DisplayName = "A stream that fails to start drops what was queued, and a later send is handled the same way, not left in the queue")]
        public async Task Should_Drop_Queued_Messages_When_A_Stream_Fails_To_Start()
        {
            var cancellation = TestContext.Current.CancellationToken;
            // No port: the stream cannot open a connection, so it fails to start. The provider resolves
            // such a path locally, so the test builds the remote reference itself.
            var address = new Address("akka", PeerSystemName, "127.0.0.1");
            var dropped = SubscribeDropped();
            var association = Transport.Registry.AssociationFor(address);
            var target = new RemoteActorRef(Transport, AddressOf(Sys), new RootActorPath(address) / "user" / "target",
                ActorRefs.Nobody, null, null);

            target.Tell("first");
            await ExpectDroppedAsync(dropped, new object[] { "first" });
            await AwaitAssertAsync(() => AssertNothingPending(association), QuietWithin, cancellationToken: cancellation);

            target.Tell("second");
            await ExpectDroppedAsync(dropped, new object[] { "second" });
            await AwaitAssertAsync(() => AssertNothingPending(association), QuietWithin, cancellationToken: cancellation);
            await AssertStaysQuietAsync(this, association, QuietWindow);
        }

        [Fact(DisplayName = "After a quarantine, a large message reaches the new system at the same address")]
        public async Task Should_Deliver_A_Large_Message_To_A_New_Incarnation_After_A_Quarantine()
        {
            var cancellation = TestContext.Current.CancellationToken;
            const string large = """akka.remote.artery.large-message-destinations = ["/user/large"]""";
            var a = Node.Create(this, "OutboundLifecycleA", extra: large);
            var old = await Node.CreateOnFreePortAsync(this, PeerSystemName, large);
            var address = old.Address;
            ActorSystem? replacement = null;
            try
            {
                a.System.ActorOf(Props.Create(() => new Echo()), "echo");
                var oldReceived = CreateTestProbe(old.System);
                old.System.ActorOf(Props.Create(() => new Forward(oldReceived.Ref)), "large");
                old.System.ActorOf(Props.Create(() => new Echo()), "echo");
                var toLarge = RARP.For(a.System).Provider.ResolveActorRef($"{address}/user/large");
                toLarge.Tell("to-the-old-system");
                await oldReceived.ExpectMsgAsync("to-the-old-system", QuietWithin, cancellationToken: cancellation);

                var association = a.AssociationTo(old);
                TransportOf(a.System).Quarantine(address, association.CurrentState.UniqueRemoteAddress!.Value.Uid);
                await old.System.Terminate().AwaitWithTimeout(10.Seconds());

                replacement = await CreateOnPortAsync(this, PeerSystemName, NodeConfig(address.Port!.Value, large));
                var newReceived = CreateTestProbe(replacement);
                replacement.ActorOf(Props.Create(() => new Forward(newReceived.Ref)), "large");
                // The new system speaks first, so this side learns its uid.
                await ExchangeAsync(this, replacement, a.Address);

                toLarge.Tell("to-the-new-system");
                await newReceived.ExpectMsgAsync("to-the-new-system", QuietWithin, cancellationToken: cancellation);
            }
            finally
            {
                await a.System.Terminate().AwaitWithTimeout(10.Seconds());
                await old.System.Terminate().AwaitWithTimeout(10.Seconds());
                if (replacement is not null)
                    await replacement.Terminate().AwaitWithTimeout(10.Seconds());
            }
        }

        [Fact(DisplayName = "A quarantined peer that sends one heartbeat after the streams to it stopped is told it is quarantined, and the streams stop again")]
        public async Task Should_Tell_A_Quarantined_Peer_That_Only_Heartbeats_After_The_Streams_Stopped()
        {
            var cancellation = TestContext.Current.CancellationToken;
            var a = Node.Create(this, "OutboundLifecycleA");
            // The peer sends nothing on its own and answers none of this side's heartbeats, so this
            // side's streams to it stop (#9010's node, back from a long cut, before its first
            // heartbeat). Nor does it put a handshake request before that heartbeat, whose reply would
            // start control without the notice.
            var b = Node.Create(this, "OutboundLifecycleB", extra: """
                akka.remote.artery.advanced.control-heartbeat-interval = 1h
                akka.remote.artery.advanced.inject-handshake-interval = 1h
                """);
            b.DropHeartbeatReplies = true;
            try
            {
                a.System.ActorOf(Props.Create(() => new Echo()), "echo");
                b.System.ActorOf(Props.Create(() => new Echo()), "echo");
                await ExchangeAsync(this, a.System, b.Address);
                await ExchangeAsync(this, b.System, a.Address);
                var association = a.AssociationTo(b);
                var told = CreateTestProbe(b.System);
                b.System.EventStream.Subscribe(told.Ref, typeof(ThisActorSystemQuarantinedEvent));

                TransportOf(a.System).Quarantine(b.Address, association.CurrentState.UniqueRemoteAddress!.Value.Uid);
                await told.ExpectMsgAsync<ThisActorSystemQuarantinedEvent>(QuietWithin, cancellationToken: cancellation);
                await AwaitAssertAsync(() => AssertNoStream(association), QuietWithin, cancellationToken: cancellation);

                // Nothing starts while the peer is silent. The window is also longer than the one
                // second between two notices that heartbeats draw, so the notice below is not held
                // back by one that this side's last heartbeat replies drew.
                await AssertStaysQuietAsync(this, association, QuietWindow);
                SendControlHeartbeat(b.System, a.Address);
                var notice = await told.ExpectMsgAsync<ThisActorSystemQuarantinedEvent>(QuietWithin, cancellationToken: cancellation);
                notice.RemoteAddress.Should().Be(a.Address);

                // This side's heartbeats on the control run the notice started draw no answer, so they
                // do not hold the stop off.
                await AwaitAssertAsync(() => AssertNoStream(association), QuietWithin, cancellationToken: cancellation);
                await AssertStaysQuietAsync(this, association, QuietWindow * 2);
            }
            finally
            {
                await a.System.Terminate().AwaitWithTimeout(10.Seconds());
                await b.System.Terminate().AwaitWithTimeout(10.Seconds());
            }
        }

        [Fact(DisplayName = "A live quarantined peer whose only traffic is heartbeats keeps one control connection when stop-quarantined-after-idle is shorter than the heartbeat interval; its streams stop once it dies")]
        public async Task Should_Keep_One_Control_Connection_To_A_Live_Quarantined_Peer_That_Only_Heartbeats()
        {
            var cancellation = TestContext.Current.CancellationToken;
            // The default ratio: the stop setting is shorter than the heartbeat interval, so the wait is
            // three heartbeat intervals. The slack is one interval because a live peer is heard from at
            // least every two intervals and the rule waits three, so a stall of more than about a second
            // here would fail the test.
            var heartbeat = 1.Seconds();
            var settings = $"""
                akka.remote.artery.advanced.control-heartbeat-interval = {(int)heartbeat.TotalMilliseconds}ms
                akka.remote.artery.advanced.stop-quarantined-after-idle = 300ms
                """;
            var a = Node.Create(this, "OutboundLifecycleA", extra: settings);
            var b = Node.Create(this, "OutboundLifecycleB", extra: settings);
            try
            {
                a.System.ActorOf(Props.Create(() => new Echo()), "echo");
                b.System.ActorOf(Props.Create(() => new Echo()), "echo");
                await ExchangeAsync(this, a.System, b.Address);
                await ExchangeAsync(this, b.System, a.Address);
                var association = a.AssociationTo(b);
                TransportOf(a.System).Quarantine(b.Address, association.CurrentState.UniqueRemoteAddress!.Value.Uid);

                // Eight heartbeat intervals, so no line-up of the two sides' heartbeat timers hides a gap.
                var attempts = a.Connections;
                var churned = await AwaitConditionNoThrowAsync(() => a.Connections != attempts, heartbeat * 8,
                    cancellationToken: cancellation);
                churned.Should().BeFalse("one control connection serves a live quarantined peer");
                association.CurrentRun(ArteryStreamId.Control).Should().NotBeNull("the peer is alive");

                // The peer dies. The control run spends its reconnect budget, the streams stop, and
                // nothing starts again.
                var atDeath = a.Connections;
                await b.System.Terminate().AwaitWithTimeout(10.Seconds());
                await AwaitAssertAsync(() => AssertNoStream(association), QuietWithin + heartbeat * 3,
                    cancellationToken: cancellation);
                await AssertStaysQuietAsync(this, association, QuietWindow * 2);
                (a.Connections - atDeath).Should().BeLessOrEqualTo(3, "a run reconnects at most three times after its handshake");
            }
            finally
            {
                await a.System.Terminate().AwaitWithTimeout(10.Seconds());
                await b.System.Terminate().AwaitWithTimeout(10.Seconds());
            }
        }

        [Fact(DisplayName = "A Watch queued behind handshake requests keeps control retrying through a long outage; the live peer is not quarantined")]
        public async Task Should_Keep_Retrying_Control_While_A_Watch_Waits_In_Its_Queue()
        {
            var cancellation = TestContext.Current.CancellationToken;
            // Ordinary traffic puts a handshake request in the control queue every 100 ms.
            var a = Node.Create(this, "OutboundLifecycleA", extra: "akka.remote.artery.advanced.inject-handshake-interval = 100ms");
            var b = Node.Create(this, "OutboundLifecycleB");
            ICancelable? traffic = null;
            try
            {
                var received = CreateTestProbe(b.System);
                b.System.ActorOf(Props.Create(() => new Forward(received.Ref)), "sink");
                var target = b.System.ActorOf(Props.Create(() => new Echo()), "target");
                var sink = await a.System.ActorSelection($"{b.Address}/user/sink").ResolveOne(5.Seconds(), cancellation);
                var remoteTarget = await a.System.ActorSelection($"{b.Address}/user/target").ResolveOne(5.Seconds(), cancellation);
                var association = a.AssociationTo(b);
                var uid = association.CurrentState.UniqueRemoteAddress!.Value.Uid;

                a.Blip = true;
                a.AbortControlConnection();
                traffic = a.System.Scheduler.ScheduleTellRepeatedlyCancelable(
                    TimeSpan.Zero, 50.Milliseconds(), sink, "traffic", ActorRefs.NoSender);
                await AwaitConditionAsync(() => association.ControlQueueCount > 0, QuietWithin, "a handshake request waits in the control queue", cancellation);
                var watcher = CreateTestProbe(a.System);
                await watcher.WatchAsync(remoteTarget);

                // More connection attempts than the three restarts of the budget.
                var before = a.Connections;
                await AwaitAssertAsync(() => a.Connections.Should().BeGreaterThan(before + 4),
                    QuietWithin, cancellationToken: cancellation);
                association.IsQuarantined(uid).Should().BeFalse("a Watch is owed, so control keeps retrying");

                traffic.Cancel();
                a.Blip = false;
                target.Tell(PoisonPill.Instance);
                var terminated = await watcher.ExpectMsgAsync<Terminated>(10.Seconds(), cancellationToken: cancellation);
                terminated.AddressTerminated.Should().BeFalse("the Watch must be delivered, not lost with the stream");
            }
            finally
            {
                traffic?.Cancel();
                await a.System.Terminate().AwaitWithTimeout(10.Seconds());
                await b.System.Terminate().AwaitWithTimeout(10.Seconds());
            }
        }

        [Fact(DisplayName = "A Watch sent before an address ever answered waits with nothing running, and is delivered once it answers")]
        public async Task Should_Deliver_A_Watch_Sent_Before_The_Address_First_Answered()
        {
            var cancellation = TestContext.Current.CancellationToken;
            // The remote watcher does not watch again on its own, as for a cluster member.
            // A short give-up: the Watch waits longer than that before the address first answers.
            var giveUp = 2.Seconds();
            var a = Node.Create(this, "OutboundLifecycleA", extra: $"""
                akka.remote.watch-failure-detector.heartbeat-interval = 1h
                akka.remote.artery.advanced.give-up-system-message-after = {(int)giveUp.TotalMilliseconds}ms
                """);
            var port = PortOutsideEphemeralRange();
            var address = new Address("akka", PeerSystemName, "127.0.0.1", port);
            ActorSystem? late = null;
            try
            {
                var association = TransportOf(a.System).Registry.AssociationFor(address);
                var remoteTarget = RARP.For(a.System).Provider.ResolveActorRef($"{address}/user/target");
                var watcher = CreateTestProbe(a.System);
                await watcher.WatchAsync(remoteTarget);

                // The Watch reaches the transport through the remote watcher, so first wait for it to be kept.
                await AwaitAssertAsync(() =>
                {
                    association.SystemMessageDeliveryState.Buffer.Count.Should().Be(1, "the Watch waits for the address");
                    AssertNoStream(association);
                }, QuietWithin, cancellationToken: cancellation);
                await AssertStaysQuietAsync(this, association, QuietWindow);
                // Nothing owns the waiting buffer while nothing runs, so the test may read it.
                await AwaitConditionAsync(() => DateTime.UtcNow - association.SystemMessageDeliveryState.Buffer.Peek().SentAt > giveUp,
                    giveUp * 2, "the Watch has waited longer than give-up-system-message-after", cancellation);

                late = await CreateOnPortAsync(this, PeerSystemName, NodeConfig(port));
                var target = late.ActorOf(Props.Create(() => new Echo()), "target");
                late.ActorOf(Props.Create(() => new Echo()), "echo");
                await ExchangeAsync(this, a.System, address);

                target.Tell(PoisonPill.Instance);
                var terminated = await watcher.ExpectMsgAsync<Terminated>(10.Seconds(), cancellationToken: cancellation);
                terminated.AddressTerminated.Should().BeFalse("the Watch must be delivered once the address answers");
                var state = association.CurrentState;
                state.IsQuarantined(state.UniqueRemoteAddress!.Value.Uid).Should().BeFalse(
                    "the wait before the address answered does not count toward give-up-system-message-after");
            }
            finally
            {
                await a.System.Terminate().AwaitWithTimeout(10.Seconds());
                if (late is not null)
                    await late.Terminate().AwaitWithTimeout(10.Seconds());
            }
        }

        [Fact(DisplayName = "Connects to a gone peer's address that never complete each fail at connection-timeout, so the stream stops after its budget")]
        public async Task Should_Stop_After_The_Budget_When_Connects_Never_Complete()
        {
            Assert.SkipUnless(OperatingSystem.IsLinux(),
                "Only Linux drops a connect to a listener whose queue is full; Windows refuses it.");
            var cancellation = TestContext.Current.CancellationToken;
            var backoff = 100.Milliseconds();
            // A new run waits for the gone peer to answer its handshake. With a long handshake-timeout
            // only the restart budget, of this run or of the control run it starts, can end it.
            var a = Node.Create(this, "OutboundLifecycleA", extra: $"""
                akka.remote.watch-failure-detector.heartbeat-interval = 1h
                akka.remote.artery.advanced.outbound-restart-backoff = {(int)backoff.TotalMilliseconds}ms
                akka.remote.artery.advanced.handshake-timeout = 30s
                """);
            var b = await Node.CreateOnFreePortAsync(this, "OutboundLifecycleB");
            var held = new List<Socket>();
            try
            {
                a.System.ActorOf(Props.Create(() => new Echo()), "echo");
                b.System.ActorOf(Props.Create(() => new Echo()), "echo");
                await ExchangeAsync(this, a.System, b.Address);
                await ExchangeAsync(this, b.System, a.Address);
                var association = a.AssociationTo(b);
                var port = b.Address.Port!.Value;

                await b.System.Terminate().AwaitWithTimeout(10.Seconds());
                await AwaitAssertAsync(() => AssertNoStream(association), QuietWithin, cancellationToken: cancellation);

                // A listener that never accepts, its queue filled, so that every further connect to the
                // address waits for an answer that never comes.
                var endpoint = new IPEndPoint(IPAddress.Loopback, port);
                var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                held.Add(listener);
                listener.Bind(endpoint);
                listener.Listen(0);
                var stalled = false;
                for (var i = 0; i < 8 && !stalled; i++)
                {
                    var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    held.Add(client);
                    using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                    stall.CancelAfter(500.Milliseconds());
                    try
                    {
                        await client.ConnectAsync(endpoint, stall.Token);
                    }
                    catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
                    {
                        stalled = true;
                    }
                }
                stalled.Should().BeTrue("a connect to a listener whose queue is full waits on Linux");

                var dropped = SubscribeDropped(a.System);
                var elapsed = Stopwatch.StartNew();
                RARP.For(a.System).Provider.ResolveActorRef($"{b.Address}/user/target").Tell("into-the-void");
                await dropped.FishForMessageAsync<Dropped>(d => "into-the-void".Equals(d.Message),
                    BudgetUsedWithin(backoff, ConnectTimeout) + 3.Seconds(), cancellationToken: cancellation);
                await AwaitConditionAsync(() => !association.IsOutboundMaterialized, 3.Seconds(),
                    "the ordinary stream has stopped", cancellation);

                // Every connect waited for its deadline: the budget allows one plus the restarts.
                elapsed.Elapsed.Should().BeGreaterOrEqualTo(
                    ConnectTimeout * (OutboundRun.MaxRestartsAfterHandshake + 1) * 0.9,
                    "each connect waits until connection-timeout before it fails");
            }
            finally
            {
                held.ForEach(socket => socket.Dispose());
                await a.System.Terminate().AwaitWithTimeout(10.Seconds());
                await b.System.Terminate().AwaitWithTimeout(10.Seconds());
            }
        }

        /// <summary>Sends from inside an async handler, after an await, then stops.</summary>
        private sealed class AsyncSender : ReceiveActor
        {
            public AsyncSender(IActorRef target)
            {
                ReceiveAsync<string>(async _ =>
                {
                    var replyTo = Sender;
                    await Task.Yield();
                    target.Tell("from-async-handler");
                    replyTo.Tell("sent");
                    Context.Stop(Self);
                });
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

            /// <summary>While set, this system answers no handshake request.</summary>
            public volatile bool DropHandshakeReplies;

            /// <summary>While set, this system answers no control heartbeat.</summary>
            public volatile bool DropHeartbeatReplies;

            /// <summary>While set and not signalled, a new ordinary connection waits for it before it opens.</summary>
            public volatile ManualResetEventSlim? HoldOrdinary;

            /// <summary>Completes when an ordinary connection starts waiting on <see cref="HoldOrdinary"/>.</summary>
            public TaskCompletionSource OrdinaryHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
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

            public static async Task<Node> CreateOnFreePortAsync(TestKitBase kit, string name, string extra = "")
            {
                var node = new Node();
                node.System = await ArteryTestSystems.CreateOnFreePortAsync(kit, name, port => NodeConfig(port, extra), node.Setup());
                return node;
            }

            private ArteryTransportSetup Setup() => new(
                dropOutboundControlMessage: message => message is SysAck && DropAcks || message is HandshakeRsp && DropHandshakeReplies ||
                                                    message is ArteryHeartbeatRsp && DropHeartbeatReplies,
                onOutboundConnectionStarted: (_, streamId, abort) =>
                {
                    if (streamId == ArteryStreamId.Ordinary)
                    {
                        Volatile.Write(ref _abortOrdinary, abort);
                        if (HoldOrdinary is { } hold)
                        {
                            OrdinaryHeld.TrySetResult();
                            // Longer than control's three reconnects in the peer-restart test
                            // (4 + 8 + 16 seconds) by more than 15 s, so a slow new system still
                            // installs its uid while the ordinary connection is held.
                            hold.Wait(TimeSpan.FromSeconds(60));
                        }
                    }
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
