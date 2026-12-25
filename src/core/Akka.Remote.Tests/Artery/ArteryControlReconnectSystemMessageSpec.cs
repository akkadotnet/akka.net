//-----------------------------------------------------------------------
// <copyright file="ArteryControlReconnectSystemMessageSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Configuration;
using Akka.Dispatch.SysMsg;
using Akka.Remote.Artery;
using Akka.TestKit;
using Akka.TestKit.Extensions;
using FluentAssertions;
using FluentAssertions.Extensions;
using Xunit;
// Akka.Remote.SysAck/SysNack (classic) would shadow the Artery types -- see SystemMessageAckerStageSpec.
using SysAck = Akka.Remote.Artery.Ack;
using SysNack = Akka.Remote.Artery.Nack;

namespace Akka.Remote.Tests.Artery
{
    /// <summary>
    /// Two live systems (same uids throughout) whose control connection is aborted and re-established:
    /// the sender's system-message sequence continues, so the receiver's expected sequence must too.
    /// </summary>
    public class ArteryControlReconnectSystemMessageSpec : AkkaSpec
    {
        public ArteryControlReconnectSystemMessageSpec(ITestOutputHelper output) : base(output)
        {
        }

        private static Config ArteryConfig(int port = 0) => ConfigurationFactory.ParseString($$"""
            akka.actor.provider = "Akka.Remote.RemoteActorRefProvider, Akka.Remote"
            akka.remote.artery.enabled = on
            akka.remote.artery.canonical.hostname = "127.0.0.1"
            akka.remote.artery.canonical.port = {{port}}
            akka.remote.artery.advanced.outbound-restart-backoff = 300ms
            akka.remote.artery.advanced.control-heartbeat-interval = 500ms
            """);

        private sealed class Echo : ReceiveActor
        {
            public Echo() => ReceiveAny(m => Sender.Tell(m));
        }

        /// <summary>One system: captures its control-connection abort switch and counts the Acks/Nacks it sends.</summary>
        private sealed class Node
        {
            private Action? _abort;
            private int _connections;
            private long _nacks;
            private long _acks;

            public volatile bool DropAcks;
            public ActorSystem System { get; private set; } = null!;
            public int Connections => Volatile.Read(ref _connections);
            public long Nacks => Interlocked.Read(ref _nacks);
            public long Acks => Interlocked.Read(ref _acks);
            public Address Address => RARP.For(System).Provider.DefaultAddress;
            public Association AssociationTo(Node other) => ((ArteryRemoting)RARP.For(System).Provider.Transport).Registry.AssociationFor(other.Address);

            public static Node Create(string name, int port = 0, bool flushOnShutdown = true, bool debugLog = false)
            {
                var node = new Node();
                var config = ArteryConfig(port);
                if (debugLog)
                    config = ConfigurationFactory.ParseString("akka.loglevel = DEBUG").WithFallback(config);
                if (!flushOnShutdown)
                    config = ConfigurationFactory.ParseString("akka.remote.artery.advanced.flush-wait-on-shutdown = 0s").WithFallback(config);
                var setup = ActorSystemSetup.Create(BootstrapSetup.Create().WithConfig(config))
                    .WithSetup(new ArteryTransportSetup(
                        dropOutboundControlMessage: node.OnControl,
                        onOutboundConnectionStarted: (_, streamId, abort) =>
                        {
                            if (streamId != ArteryStreamId.Control)
                                return;
                            Volatile.Write(ref node._abort, abort);
                            Interlocked.Increment(ref node._connections);
                        }));
                node.System = ActorSystem.Create(name, setup);
                return node;
            }

            private bool OnControl(object message)
            {
                switch (message)
                {
                    case SysAck:
                        Interlocked.Increment(ref _acks);
                        return DropAcks;
                    case SysNack:
                        Interlocked.Increment(ref _nacks);
                        break;
                }

                return false;
            }

            public void AbortControlConnection() => Volatile.Read(ref _abort)!.Invoke();
        }

        /// <summary>
        /// Aborts the control connection and waits for a new connection attempt. The hook fires when the attempt is
        /// materialized, not when it is established, so a following drop may hit an attempt that is still connecting.
        /// </summary>
        private async Task DropControlConnectionAsync(Node node)
        {
            var before = node.Connections;
            node.AbortControlConnection();
            await AwaitAssertAsync(() => node.Connections.Should().BeGreaterThan(before, "the control stream must reconnect"), 10.Seconds());
        }

        private async Task<(IActorRef Target, TestProbe Probe)> WatchAsync(Node watcher, Node host, string name)
        {
            var target = host.System.ActorOf(Props.Create(() => new Echo()), name);
            // The Identify can be lost on an ordinary stream that is reconnecting right after a drop; retry it.
            IActorRef remote = null!;
            await AwaitAssertAsync(async () =>
                remote = await watcher.System.ActorSelection($"{host.Address}/user/{name}").ResolveOne(2.Seconds()),
                20.Seconds(), 250.Milliseconds());
            var probe = CreateTestProbe(watcher.System);
            await probe.WatchAsync(remote);
            return (target, probe);
        }

        private async Task ExpectRealTerminatedAsync(Node watcher, Node host, string name)
        {
            var (target, probe) = await WatchAsync(watcher, host, name);
            target.Tell(PoisonPill.Instance);
            var terminated = await probe.ExpectMsgAsync<Terminated>(5.Seconds());
            terminated.AddressTerminated.Should().BeFalse("the Watch must be delivered, not synthesised by quarantine");
        }

        private async Task AwaitDrainedAsync(Node sender, Node receiver) =>
            await AwaitAssertAsync(() => sender.AssociationTo(receiver).SystemMessageDeliveryState.Buffer.Count.Should().Be(0), 10.Seconds());

        [Fact(DisplayName = "Closing a departed association retires pending reconnects and allows a replacement on the same port")]
        public async Task Should_Stop_Reconnecting_When_Association_Is_Closed()
        {
            var cancellation = TestContext.Current.CancellationToken;
            var a = Node.Create("QuarantineReconnectA");
            var b = Node.Create("QuarantineReconnectB", flushOnShutdown: false);
            Node? replacement = null;
            try
            {
                b.DropAcks = true;
                var (_, probe) = await WatchAsync(a, b, "old");
                var old = await a.System.ActorSelection($"{b.Address}/user/old").ResolveOne(5.Seconds(), cancellation);
                var association = a.AssociationTo(b);
                var uid = association.CurrentState.UniqueRemoteAddress!.Value.Uid;
                await AwaitAssertAsync(() => association.SystemMessageDeliveryState.Buffer.Count.Should().BeGreaterThan(0),
                    5.Seconds(), cancellationToken: cancellation);
                var port = b.Address.Port!.Value;
                await b.System.Terminate().WaitAsync(10.Seconds(), cancellation);
                var attempts = a.Connections;
                await AwaitAssertAsync(() => a.Connections.Should().BeGreaterThan(attempts),
                    5.Seconds(), cancellationToken: cancellation);

                // Leave work in both channel queues while the previous peer is gone.
                old.Tell("old ordinary traffic", probe.Ref);
                association.TryEnqueueControl(new OutboundEnvelope(new Terminate(), null, old.Path.ToString())).Should().BeTrue();
                var retiredStreams = new List<Task>();
                association.CollectOutboundStreamCompletions(retiredStreams);
                association.Close(uid, new OutboundStreamStoppedException("closed by the test")).Should().NotBeNull();
                association.IsClosed(uid).Should().BeTrue();
                association.IsQuarantined(uid).Should().BeFalse();

                await AwaitAssertAsync(() =>
                {
                    retiredStreams.Should().OnlyContain(stream => stream.IsCompleted);
                    association.IsControlOutboundMaterialized.Should().BeFalse();
                    association.IsOutboundMaterialized.Should().BeFalse();
                    association.SystemMessageDeliveryState.Buffer.Count.Should().Be(0);
                    association.ControlQueueCount.Should().Be(0);
                    association.HasQueued(ArteryStreamId.Ordinary).Should().BeFalse();
                }, 5.Seconds(), cancellationToken: cancellation);
                attempts = a.Connections;
                a.System.ActorSelection($"{b.Address}/system/remote-watcher").Tell(RemoteWatcher.Heartbeat.Instance);
                var backoff = a.System.Settings.Config.GetTimeSpan("akka.remote.artery.advanced.outbound-restart-backoff");
                var reconnected = await AwaitConditionNoThrowAsync(() => a.Connections != attempts,
                    3 * backoff, cancellationToken: cancellation);
                reconnected.Should().BeFalse("a remote-watch heartbeat must not reopen the closed association");
                a.Connections.Should().Be(attempts);
                association.IsOutboundMaterialized.Should().BeFalse();

                replacement = Node.Create("QuarantineReconnectB", port);
                await ExpectRealTerminatedAsync(a, replacement, "new");
                var replacementAddress = association.CurrentState.UniqueRemoteAddress!.Value;
                replacementAddress.Uid.Should().NotBe(uid);
                association.Close(uid, new OutboundStreamStoppedException("closed by the test")).Should().BeNull("repeating a close must leave the replacement alone");
                association.CompleteOutboundHandshake(new UniqueAddress(b.Address, uid))
                    .Updated.UniqueRemoteAddress.Should().Be(replacementAddress, "a late handshake from the old UID must not revive it");
            }
            finally
            {
                await a.System.Terminate().AwaitWithTimeout(10.Seconds());
                if (replacement is not null) await replacement.System.Terminate().AwaitWithTimeout(10.Seconds());
                await b.System.Terminate().AwaitWithTimeout(10.Seconds());
            }
        }

        [Theory(DisplayName = "Should_DeliverTerminated_When_ControlConnectionIsDropped")]
        [InlineData(1)]
        [InlineData(2)]
        public async Task Should_DeliverTerminated_When_ControlConnectionIsDropped(int drops)
        {
            var (a, b) = (Node.Create("ReconnectDropA"), Node.Create("ReconnectDropB"));
            try
            {
                // Both senders have used sequence numbers before the drop.
                await ExpectRealTerminatedAsync(a, b, "warm-ab");
                await ExpectRealTerminatedAsync(b, a, "warm-ba");
                await AwaitDrainedAsync(a, b);
                await AwaitDrainedAsync(b, a);

                for (var i = 0; i < drops; i++)
                {
                    await DropControlConnectionAsync(a);
                    await DropControlConnectionAsync(b);
                }

                await ExpectRealTerminatedAsync(a, b, "after-ab");
                await ExpectRealTerminatedAsync(b, a, "after-ba");
                (a.Nacks + b.Nacks).Should().Be(0);
            }
            finally
            {
                await a.System.Terminate().AwaitWithTimeout(10.Seconds());
                await b.System.Terminate().AwaitWithTimeout(10.Seconds());
            }
        }

        [Fact(DisplayName = "Should_DrainWindowWithoutNacks_When_SystemMessageIsUnackedAtControlDrop")]
        public async Task Should_DrainWindowWithoutNacks_When_SystemMessageIsUnackedAtControlDrop()
        {
            var (a, b) = (Node.Create("ReconnectUnackedA"), Node.Create("ReconnectUnackedB"));
            try
            {
                await ExpectRealTerminatedAsync(a, b, "warm");
                await AwaitDrainedAsync(a, b);

                // B receives the Watch but its Ack is lost, so the Watch is still in A's window at the drop.
                b.DropAcks = true;
                var acksBefore = b.Acks;
                var (target, probe) = await WatchAsync(a, b, "unacked");
                await AwaitAssertAsync(() => b.Acks.Should().BeGreaterThan(acksBefore), 5.Seconds());
                a.AssociationTo(b).SystemMessageDeliveryState.Buffer.Count.Should().BeGreaterThan(0);

                await DropControlConnectionAsync(a);
                b.DropAcks = false;

                // The replayed window is recognised as already delivered: acknowledged, never Nacked.
                await AwaitDrainedAsync(a, b);
                b.Nacks.Should().Be(0);

                target.Tell(PoisonPill.Instance);
                (await probe.ExpectMsgAsync<Terminated>(5.Seconds())).AddressTerminated.Should().BeFalse();
            }
            finally
            {
                await a.System.Terminate().AwaitWithTimeout(10.Seconds());
                await b.System.Terminate().AwaitWithTimeout(10.Seconds());
            }
        }

        [Theory(DisplayName = "Should_StopRemoteActor_When_PeerRestartedAndFirstSystemMessageToNewIncarnationIsSent")]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Should_StopRemoteActor_When_PeerRestartedAndFirstSystemMessageToNewIncarnationIsSent(bool leaveUnacked)
        {
            // All three systems log to the test output, so a failure shows what each side saw.
            var a = Node.Create("RestartUnackedA", debugLog: true);
            var b1 = Node.Create("RestartUnackedB", debugLog: true);
            InitializeLogger(a.System, "A: ");
            InitializeLogger(b1.System, "B1: ");
            Node? b2 = null;
            try
            {
                // The restart reuses the port the first system actually bound.
                var port = b1.Address.Port!.Value;
                b1.System.ActorOf(Props.Create(() => new Echo()), "old");
                var oldRef = (IInternalActorRef)await a.System.ActorSelection($"{b1.Address}/user/old").ResolveOne(5.Seconds());

                // A's first system message to B1 gets sequence 1. With leaveUnacked, B1's Ack is lost, so the
                // message is still in A's window when B1 dies; the control case lets it be acknowledged.
                b1.DropAcks = leaveUnacked;
                oldRef.Stop();
                if (leaveUnacked)
                    await AwaitAssertAsync(() => a.AssociationTo(b1).SystemMessageDeliveryState.Buffer.Count.Should().Be(1), 5.Seconds());
                else
                    await AwaitDrainedAsync(a, b1);

                await b1.System.Terminate().AwaitWithTimeout(10.Seconds());

                // Same address, new uid.
                b2 = Node.Create("RestartUnackedB", port, debugLog: true);
                InitializeLogger(b2.System, "B2: ");
                var target = b2.System.ActorOf(Props.Create(() => new Echo()), "new");
                var targetProbe = CreateTestProbe(b2.System);
                await targetProbe.WatchAsync(target);

                IInternalActorRef newRef = null!;
                await AwaitAssertAsync(async () =>
                    newRef = (IInternalActorRef)await a.System.ActorSelection($"{b2.Address}/user/new").ResolveOne(2.Seconds()),
                    20.Seconds(), 250.Milliseconds());

                // The first system message A sends to the new incarnation.
                newRef.Stop();
                await targetProbe.ExpectMsgAsync<Terminated>(10.Seconds());
            }
            finally
            {
                await a.System.Terminate().AwaitWithTimeout(10.Seconds());
                if (b2 != null) await b2.System.Terminate().AwaitWithTimeout(10.Seconds());
                await b1.System.Terminate().AwaitWithTimeout(10.Seconds());
            }
        }
    }
}
