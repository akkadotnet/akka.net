//-----------------------------------------------------------------------
// <copyright file="SystemMessageDeliveryQuarantineRestartSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Dispatch.SysMsg;
using Akka.Remote.Artery;
using Akka.Streams;
using Akka.Streams.Dsl;
using Akka.Streams.TestKit;
using Akka.TestKit;
using FluentAssertions;
using Xunit;
using SysAck = Akka.Remote.Artery.Ack;
using SysNack = Akka.Remote.Artery.Nack;

namespace Akka.Remote.Tests.Artery
{
    /// <summary>
    /// How the system-message delivery stage ends a run (design.md group 9 rules 3 and 5): what it
    /// still owes is reported as dropped, the peer is quarantined when something was owed, and the
    /// next sequence number carries over to a new run to the same incarnation when nothing was.
    /// </summary>
    public sealed class SystemMessageDeliveryQuarantineRestartSpec : AkkaSpec
    {
        public SystemMessageDeliveryQuarantineRestartSpec(ITestOutputHelper output) : base(output)
        {
        }

        private static readonly UniqueAddress Local = new(new Address("akka", "local", "127.0.0.1", 2551), 11L);
        private static readonly Address Remote = new("akka", "remote", "127.0.0.1", 2552);
        private static readonly UniqueAddress Peer = new(Remote, 42L);

        /// <summary>Records what the stage reports, and lets a test wait for a state read.</summary>
        private sealed class ObservingContext(IOutboundContext inner) : IOutboundContext
        {
            private TaskCompletionSource<bool>? _nextRead;
            private int _quarantines;
            public TaskCompletionSource<IControlMessageSubscriber> Subscriber { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            public ConcurrentQueue<IOutboundEnvelope> DroppedEnvelopes { get; } = new();
            public int Quarantines => Volatile.Read(ref _quarantines);
            public bool IsTransportTerminating { get; set; }
            public void HandshakeCompleted(long uid) { }

            public Task ObserveNextRead()
            {
                var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Interlocked.Exchange(ref _nextRead, signal);
                return signal.Task;
            }

            public AssociationState AssociationState
            {
                get
                {
                    var state = inner.AssociationState;
                    Interlocked.Exchange(ref _nextRead, null)?.TrySetResult(true);
                    return state;
                }
            }

            public UniqueAddress LocalAddress => inner.LocalAddress;
            public Address RemoteAddress => inner.RemoteAddress;
            public AssociationState CompleteHandshake(UniqueAddress peer) => inner.CompleteHandshake(peer);
            public void SubscribeHandshakeStateChanged(object subscriber, Action listener) => inner.SubscribeHandshakeStateChanged(subscriber, listener);
            public void UnsubscribeHandshakeStateChanged(object subscriber) => inner.UnsubscribeHandshakeStateChanged(subscriber);
            public void SendControl(object message) => inner.SendControl(message);
            public void SubscribeControl(IControlMessageSubscriber subscriber) => Subscriber.TrySetResult(subscriber);
            public void UnsubscribeControl(IControlMessageSubscriber subscriber) { }
            public void Quarantine() => Interlocked.Increment(ref _quarantines);
            public void Dropped(IOutboundEnvelope envelope) => DroppedEnvelopes.Enqueue(envelope);
        }

        private (AssociationRegistry Registry, Association Association, ObservingContext Context) Handshaked()
        {
            var registry = new AssociationRegistry();
            registry.CompleteHandshake(Remote, Peer);
            var context = new ObservingContext(new AssociationRegistryOutboundContext(registry, Local, Remote, _ => { }));
            return (registry, registry.AssociationFor(Remote), context);
        }

        private OutboundEnvelope RawWatch() => new(new Watch(
            (IInternalActorRef)CreateTestProbe().Ref, (IInternalActorRef)TestActor), null, "/user/target");

        private static SystemMessageDeliveryStage Stage(IOutboundContext context, SystemMessageDeliveryState state) =>
            new(context, state, 20_000, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1));

        [Theory(DisplayName = "After a control reconnect, system messages wait for the peer to answer: the same peer gets them again, a new incarnation never does")]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Should_Hold_System_Messages_After_A_Reconnect_Until_The_Peer_Answers(bool newIncarnation)
        {
            var cancellation = TestContext.Current.CancellationToken;
            var (registry, association, context) = Handshaked();
            registry.CompleteOutboundHandshake(Remote, Peer);
            var stage = Stage(context, association.SystemMessageDeliveryState);
            var (pub, sub) = this.SourceProbe<IOutboundEnvelope>()
                .Via(Flow.FromGraph(stage))
                .ToMaterialized(this.SinkProbe<IOutboundEnvelope>(), Keep.Both)
                .Run(ActorMaterializer.Create(Sys));

            await sub.RequestAsync(1);
            await pub.SendNextAsync(RawWatch());
            (await sub.ExpectNextAsync(TimeSpan.FromSeconds(3), cancellation)).Message.Should().BeOfType<SystemMessageEnvelope>();

            // The control connection reconnects: nothing says the peer at the address is the same one.
            association.ResetOutboundHandshake();
            await sub.RequestAsync(1);
            (await sub.ExpectNextAsync(TimeSpan.FromSeconds(3), cancellation)).Message.Should().BeOfType<HandshakeReq>(
                "the stage asks the peer who it is before it resends anything");

            await sub.RequestAsync(1);
            await pub.SendNextAsync(RawWatch());
            await sub.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(300), cancellation);

            var answer = newIncarnation ? new UniqueAddress(Remote, Peer.Uid + 1) : Peer;
            registry.CompleteOutboundHandshake(Remote, answer);

            if (newIncarnation)
            {
                await sub.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(300), cancellation);
                context.DroppedEnvelopes.Should().HaveCount(2, "both Watches were numbered for the old incarnation");
                association.SystemMessageDeliveryState.NextSeq.Should().Be(1, "the new incarnation starts numbering again");
                return;
            }

            var resent = (SystemMessageEnvelope)(await sub.ExpectNextAsync(TimeSpan.FromSeconds(3), cancellation)).Message;
            resent.SeqNo.Should().Be(1, "the same peer gets the buffer again, in order");
            await sub.RequestAsync(1);
            ((SystemMessageEnvelope)(await sub.ExpectNextAsync(TimeSpan.FromSeconds(3), cancellation)).Message).SeqNo.Should().Be(2);
            context.DroppedEnvelopes.Should().BeEmpty();
        }

        [Fact(DisplayName = "A run that stops with an unacknowledged Watch reports it as dropped and quarantines the peer")]
        public async Task Should_Drop_And_Quarantine_When_A_Run_Stops_Owing_A_Watch()
        {
            var cancellation = TestContext.Current.CancellationToken;
            var (_, association, context) = Handshaked();
            var stage = Stage(context, association.SystemMessageDeliveryState);
            var (pub, sub) = this.SourceProbe<IOutboundEnvelope>()
                .Via(Flow.FromGraph(stage))
                .ToMaterialized(this.SinkProbe<IOutboundEnvelope>(), Keep.Both)
                .Run(ActorMaterializer.Create(Sys));

            await sub.RequestAsync(1);
            await pub.SendNextAsync(RawWatch());
            (await sub.ExpectNextAsync(TimeSpan.FromSeconds(3), cancellation)).Message.Should().BeOfType<SystemMessageEnvelope>();

            await pub.SendErrorAsync(new IOException("Injected control-stream failure."), cancellation);
            await sub.ExpectErrorAsync(cancellation);
            await stage.Stopped.WaitAsync(TimeSpan.FromSeconds(3), cancellation);

            context.DroppedEnvelopes.Should().ContainSingle()
                .Which.Message.Should().BeOfType<SystemMessageEnvelope>().Which.Message.Should().BeOfType<Watch>();
            context.Quarantines.Should().Be(1, "the peer may hold a Watch this side no longer tracks");
            association.SystemMessageDeliveryState.Buffer.Should().BeEmpty("nothing is kept for the next run");
        }

        [Fact(DisplayName = "A run that stops during transport shutdown owing a Watch reports it and does not quarantine the peer")]
        public async Task Should_Not_Quarantine_When_A_Run_Stops_Owing_A_Watch_During_Shutdown()
        {
            var cancellation = TestContext.Current.CancellationToken;
            var (_, association, context) = Handshaked();
            context.IsTransportTerminating = true;
            var stage = Stage(context, association.SystemMessageDeliveryState);
            var (pub, sub) = this.SourceProbe<IOutboundEnvelope>()
                .Via(Flow.FromGraph(stage))
                .ToMaterialized(this.SinkProbe<IOutboundEnvelope>(), Keep.Both)
                .Run(ActorMaterializer.Create(Sys));

            await sub.RequestAsync(1);
            await pub.SendNextAsync(RawWatch());
            (await sub.ExpectNextAsync(TimeSpan.FromSeconds(3), cancellation)).Message.Should().BeOfType<SystemMessageEnvelope>();

            await pub.SendErrorAsync(new IOException("Injected shutdown."), cancellation);
            await sub.ExpectErrorAsync(cancellation);
            await stage.Stopped.WaitAsync(TimeSpan.FromSeconds(3), cancellation);

            context.DroppedEnvelopes.Should().ContainSingle();
            context.Quarantines.Should().Be(0, "a clean shutdown is not a disagreement with the peer");
        }

        [Fact(DisplayName = "A run that stops with a remote deployment request waiting in the delivery stage reports it as dropped")]
        public async Task Should_Drop_A_Pass_Through_Element_Waiting_In_The_Stage_When_The_Run_Stops()
        {
            var cancellation = TestContext.Current.CancellationToken;
            var (registry, association, context) = Handshaked();
            registry.CompleteOutboundHandshake(Remote, Peer);
            var stage = Stage(context, association.SystemMessageDeliveryState);
            var (pub, sub) = this.SourceProbe<IOutboundEnvelope>()
                .Via(Flow.FromGraph(stage))
                .ToMaterialized(this.SinkProbe<IOutboundEnvelope>(), Keep.Both)
                .Run(ActorMaterializer.Create(Sys));

            // The stage asks upstream for an element, then spends the downstream demand on a
            // HandshakeReq of its own, so the element that arrives next has to wait in the stage.
            await sub.RequestAsync(1);
            association.ResetOutboundHandshake();
            (await sub.ExpectNextAsync(TimeSpan.FromSeconds(3), cancellation)).Message.Should().BeOfType<HandshakeReq>();
            var deploy = new OutboundEnvelope("remote-deploy-request", null, "/remote");
            await pub.SendNextAsync(deploy);

            await pub.SendErrorAsync(new IOException("Injected control-stream failure."), cancellation);
            await sub.ExpectErrorAsync(cancellation);
            await stage.Stopped.WaitAsync(TimeSpan.FromSeconds(3), cancellation);

            context.DroppedEnvelopes.Should().ContainSingle().Which.Should().BeSameAs(deploy);
        }

        [Fact(DisplayName = "A system message queued before its uid was quarantined is reported as dropped, not sent")]
        public async Task Should_Report_A_System_Message_Queued_Before_A_Quarantine()
        {
            var cancellation = TestContext.Current.CancellationToken;
            var (registry, association, context) = Handshaked();
            registry.CompleteOutboundHandshake(Remote, Peer);
            var stage = Stage(context, association.SystemMessageDeliveryState);
            var (pub, sub) = this.SourceProbe<IOutboundEnvelope>()
                .Via(Flow.FromGraph(stage))
                .ToMaterialized(this.SinkProbe<IOutboundEnvelope>(), Keep.Both)
                .Run(ActorMaterializer.Create(Sys));

            association.Quarantine(Peer.Uid).Should().BeTrue();
            await sub.RequestAsync(1);
            var watch = RawWatch();
            await pub.SendNextAsync(watch);

            await AwaitAssertAsync(() => context.DroppedEnvelopes.Should().ContainSingle().Which.Message.Should().BeSameAs(watch.Message),
                TimeSpan.FromSeconds(3), cancellationToken: cancellation);
            await sub.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(200), cancellation);
        }

        [Fact(DisplayName = "A late stop for a replaced uid leaves a run that handshaked against the newest uid running")]
        public async Task Should_Not_Stop_A_Run_On_The_Newest_Uid_When_A_Late_Stop_Names_An_Older_One()
        {
            var cancellation = TestContext.Current.CancellationToken;
            var registry = new AssociationRegistry();
            var association = registry.AssociationFor(Remote);
            var v = new UniqueAddress(Remote, 41L);
            var w = new UniqueAddress(Remote, 42L);
            registry.CompleteHandshake(Remote, v);
            registry.CompleteHandshake(Remote, w);

            var run = new OutboundRun(ArteryStreamId.Ordinary, KillSwitches.Shared("newest"), TimeSpan.FromHours(1), TimeSpan.FromHours(1));
            association.SetRun(run);
            run.HandshakeCompleted(w.Uid);
            var stopped = Source.Maybe<int>().Via(run.KillSwitch.Flow<int>()).RunWith(Sink.Ignore<int>(), ActorMaterializer.Create(Sys));

            // What the handshake that installed v does if it resumes only now.
            association.StopMessageRunsNotFor(v.Uid);

            (await AwaitConditionNoThrowAsync(() => stopped.IsCompleted, TimeSpan.FromMilliseconds(300), cancellationToken: cancellation))
                .Should().BeFalse("the run serves the current uid");

            var older = new OutboundRun(ArteryStreamId.Large, KillSwitches.Shared("older"), TimeSpan.FromHours(1), TimeSpan.FromHours(1));
            association.SetRun(older);
            older.HandshakeCompleted(v.Uid);
            var olderStopped = Source.Maybe<int>().Via(older.KillSwitch.Flow<int>()).RunWith(Sink.Ignore<int>(), ActorMaterializer.Create(Sys));
            association.StopMessageRunsNotFor(v.Uid);
            await FluentActions.Awaiting(() => olderStopped.WaitAsync(TimeSpan.FromSeconds(3), cancellation))
                .Should().ThrowAsync<OutboundStreamStoppedException>("a run on a replaced uid stops");
        }

        [Fact(DisplayName = "A run that stops with everything acknowledged keeps the next sequence number for the same incarnation")]
        public async Task Should_Keep_Numbering_When_A_Run_Stops_With_Nothing_Owed()
        {
            var cancellation = TestContext.Current.CancellationToken;
            var (_, association, context) = Handshaked();
            var stage = Stage(context, association.SystemMessageDeliveryState);
            var (pub, sub) = this.SourceProbe<IOutboundEnvelope>()
                .Via(Flow.FromGraph(stage))
                .ToMaterialized(this.SinkProbe<IOutboundEnvelope>(), Keep.Both)
                .Run(ActorMaterializer.Create(Sys));

            await sub.RequestAsync(1);
            await pub.SendNextAsync(RawWatch());
            var sent = (SystemMessageEnvelope)(await sub.ExpectNextAsync(TimeSpan.FromSeconds(3), cancellation)).Message;
            var subscriber = await context.Subscriber.Task.WaitAsync(TimeSpan.FromSeconds(3), cancellation);
            subscriber.ControlMessageReceived(Peer.Uid, new SysAck(sent.SeqNo, Peer));
            // The Ack reaches the stage before this element does: both enter its interpreter, the Ack first.
            var barrier = new OutboundEnvelope("after-ack", null, null);
            await sub.RequestAsync(1);
            await pub.SendNextAsync(barrier);
            (await sub.ExpectNextAsync(TimeSpan.FromSeconds(3), cancellation)).Should().BeSameAs(barrier);
            association.SystemMessageDeliveryState.Buffer.Should().BeEmpty();

            await pub.SendErrorAsync(new IOException("Injected control-stream failure."), cancellation);
            await sub.ExpectErrorAsync(cancellation);
            await stage.Stopped.WaitAsync(TimeSpan.FromSeconds(3), cancellation);

            context.DroppedEnvelopes.Should().BeEmpty();
            context.Quarantines.Should().Be(0);
            association.SystemMessageDeliveryState.NextSeq.Should().Be(sent.SeqNo + 1,
                "the peer's acker expects the next number from this incarnation");
        }

        [Fact(DisplayName = "A new incarnation reports the unacknowledged buffer as dropped and numbering starts again at 1")]
        public async Task Should_Drop_Owed_Messages_When_The_Incarnation_Changes()
        {
            var cancellation = TestContext.Current.CancellationToken;
            var (registry, association, context) = Handshaked();
            var (pub, sub) = this.SourceProbe<IOutboundEnvelope>()
                .Via(Flow.FromGraph(Stage(context, association.SystemMessageDeliveryState)))
                .ToMaterialized(this.SinkProbe<IOutboundEnvelope>(), Keep.Both)
                .Run(ActorMaterializer.Create(Sys));

            await sub.RequestAsync(2);
            await pub.SendNextAsync(RawWatch());
            (await sub.ExpectNextAsync(TimeSpan.FromSeconds(3), cancellation)).Message.Should().BeOfType<SystemMessageEnvelope>();

            registry.CompleteHandshake(Remote, new UniqueAddress(Remote, Peer.Uid + 1));
            await pub.SendNextAsync(RawWatch());
            var renumbered = (SystemMessageEnvelope)(await sub.ExpectNextAsync(TimeSpan.FromSeconds(3), cancellation)).Message;

            renumbered.SeqNo.Should().Be(1L);
            context.DroppedEnvelopes.Should().ContainSingle("the Watch numbered for the old incarnation can never be acknowledged");
            context.Quarantines.Should().Be(0);
            await pub.SendCompleteAsync();
            await sub.ExpectCompleteAsync(cancellationToken: cancellation);
        }

        [Fact(DisplayName = "A demanded Nack callback cannot refill or emit the quarantined reliable buffer")]
        public async Task Should_Not_Replay_Quarantined_Watch_From_Nack_Or_TryDeliver()
        {
            var cancellation = TestContext.Current.CancellationToken;
            var (_, association, context) = Handshaked();
            var (pub, sub) = this.SourceProbe<IOutboundEnvelope>()
                .Via(Flow.FromGraph(Stage(context, association.SystemMessageDeliveryState)))
                .ToMaterialized(this.SinkProbe<IOutboundEnvelope>(), Keep.Both)
                .Run(ActorMaterializer.Create(Sys));
            var subscriber = await context.Subscriber.Task.WaitAsync(TimeSpan.FromSeconds(3), cancellation);
            await sub.RequestAsync(1);
            await pub.SendNextAsync(RawWatch());
            (await sub.ExpectNextAsync(TimeSpan.FromSeconds(3), cancellation)).Message.Should().BeOfType<SystemMessageEnvelope>();
            await sub.RequestAsync(2);

            association.Quarantine(Peer.Uid).Should().BeTrue();
            var nackObserved = context.ObserveNextRead();
            subscriber.ControlMessageReceived(Peer.Uid, new SysNack(0L, Peer));
            await nackObserved.WaitAsync(TimeSpan.FromSeconds(3), cancellation);
            var barrier = new OutboundEnvelope("after-nack", null, null);
            await pub.SendNextAsync(barrier);
            (await sub.ExpectNextAsync(TimeSpan.FromSeconds(3), cancellation)).Should().BeSameAs(barrier);
            await pub.SendCompleteAsync();
            await sub.ExpectCompleteAsync(cancellationToken: cancellation);
            association.SystemMessageDeliveryState.Buffer.Should().BeEmpty();
            context.DroppedEnvelopes.Should().ContainSingle("the quarantine reports the Watch once");
        }
    }
}
