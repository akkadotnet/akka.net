//-----------------------------------------------------------------------
// <copyright file="ArteryHeartbeatStageSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Dispatch.SysMsg;
using Akka.Remote.Artery;
using Akka.Streams;
using Akka.Streams.Dsl;
using Akka.Streams.TestKit;
using Akka.TestKit;
using FluentAssertions;
using FluentAssertions.Extensions;
using Xunit;

namespace Akka.Remote.Tests.Artery
{
    public sealed class ArteryHeartbeatStageSpec : AkkaSpec
    {
        public ArteryHeartbeatStageSpec(ITestOutputHelper output) : base(output)
        {
        }

        public enum Ending
        {
            /// <summary>Upstream stays open.</summary>
            Open,

            /// <summary>Upstream finishes while an element is held.</summary>
            FinishWithHeld,

            /// <summary>Upstream finishes while an element is held and a heartbeat waits behind it.</summary>
            FinishWithHeldAndHeartbeat,

            /// <summary>Upstream finishes while only a heartbeat waits.</summary>
            FinishWithHeartbeat
        }

        [Theory(DisplayName = "Should_Push_Everything_Once_In_Order_When_A_Heartbeat_Takes_The_Demand_An_Element_Was_Pulled_For")]
        [InlineData(Ending.Open)]
        [InlineData(Ending.FinishWithHeld)]
        [InlineData(Ending.FinishWithHeldAndHeartbeat)]
        [InlineData(Ending.FinishWithHeartbeat)]
        public async Task Should_Push_Everything_Once_In_Order_When_A_Heartbeat_Takes_The_Demand_An_Element_Was_Pulled_For(Ending ending)
        {
            // Short where a second heartbeat must queue; long where none may come before the end.
            var interval = ending is Ending.Open or Ending.FinishWithHeld ? 1.Seconds() : 100.Milliseconds();
            var (pub, sub) = this.SourceProbe<IOutboundEnvelope>()
                .ViaMaterialized(Flow.FromGraph(new ArteryHeartbeatStage(interval)), Keep.Left)
                .ToMaterialized(this.SinkProbe<IOutboundEnvelope>(), Keep.Both)
                .Run(ActorMaterializer.Create(Sys));
            var first = new OutboundEnvelope("first", null, null);
            var second = new OutboundEnvelope("second", null, null);

            if (ending == Ending.FinishWithHeartbeat)
            {
                // No demand: the idle timer queues one heartbeat.
                await sub.EnsureSubscriptionAsync();
                await sub.ExpectNoMsgAsync(interval * 3);
                await pub.SendCompleteAsync();
                await sub.RequestAsync(2);
                (await sub.ExpectNextAsync()).Message.Should().BeOfType<ArteryHeartbeat>();
                await sub.ExpectCompleteAsync();
                return;
            }

            // The stage pulls for the one request, then the idle timer pushes a heartbeat into it.
            await sub.RequestAsync(1);
            (await sub.ExpectNextAsync(interval * 3)).Message.Should().BeOfType<ArteryHeartbeat>();

            // The element pulled for arrives with no demand left and waits. The stage must not pull
            // again while it holds one: the second would be lost or pushed twice.
            // The next heartbeat is due one interval after the element: with the long interval, not yet.
            await pub.SendNextAsync(first);
            await pub.SendNextAsync(second);
            await sub.ExpectNoMsgAsync(ending == Ending.FinishWithHeldAndHeartbeat ? interval * 3 : 200.Milliseconds());

            switch (ending)
            {
                case Ending.Open:
                    await sub.RequestAsync(2);
                    (await sub.ExpectNextAsync()).Should().BeSameAs(first);
                    (await sub.ExpectNextAsync()).Should().BeSameAs(second);
                    break;
                case Ending.FinishWithHeld:
                    await pub.SendCompleteAsync();
                    await sub.RequestAsync(2);
                    (await sub.ExpectNextAsync()).Should().BeSameAs(first);
                    (await sub.ExpectNextAsync()).Should().BeSameAs(second);
                    await sub.ExpectCompleteAsync();
                    break;
                case Ending.FinishWithHeldAndHeartbeat:
                    // The wait above was longer than the interval, so a heartbeat waits behind the held one.
                    await pub.SendCompleteAsync();
                    await sub.RequestAsync(3);
                    (await sub.ExpectNextAsync()).Should().BeSameAs(first);
                    (await sub.ExpectNextAsync()).Message.Should().BeOfType<ArteryHeartbeat>();
                    (await sub.ExpectNextAsync()).Should().BeSameAs(second);
                    await sub.ExpectCompleteAsync();
                    break;
            }
        }

        private sealed record TestSystemMessage : ISystemMessage;

        [Theory(DisplayName = "Should_Keep_Or_Report_The_Held_Element_When_The_Control_Run_Stops")]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Should_Keep_Or_Report_The_Held_Element_When_The_Control_Run_Stops(bool systemMessage)
        {
            // The control stream's own stages, as the transport chains them.
            var remote = new Address("akka", "remote-sys", "remote-host", 2552);
            var context = new AssociationRegistryOutboundContext(new AssociationRegistry(),
                new UniqueAddress(new Address("akka", "local-sys", "local-host", 2551), 111L), remote,
                sendControl: _ => { }, subscribeControl: _ => { }, unsubscribeControl: _ => { }, quarantine: (_, _) => { });
            var state = new SystemMessageDeliveryState();
            var delivery = new SystemMessageDeliveryStage(context, state, 100, 30.Seconds(), 30.Seconds());
            var reported = new ConcurrentQueue<IOutboundEnvelope>();
            var heartbeat = new ArteryHeartbeatStage(100.Milliseconds(), reported.Enqueue);
            var (pub, sub) = this.SourceProbe<IOutboundEnvelope>()
                .ViaMaterialized(ArteryRemoting.ControlStages(delivery, heartbeat), Keep.Left)
                .ToMaterialized(this.SinkProbe<IOutboundEnvelope>(), Keep.Both)
                .Run(ActorMaterializer.Create(Sys));

            // A heartbeat takes the last demand the connection gave, so the next element waits.
            await sub.RequestAsync(1);
            (await sub.ExpectNextAsync(1.Seconds())).Message.Should().BeOfType<ArteryHeartbeat>();
            var element = new OutboundEnvelope(systemMessage ? new TestSystemMessage() : "ordinary", null, $"{remote}/user/target");
            await pub.SendNextAsync(element);
            await sub.ExpectNoMsgAsync(200.Milliseconds());

            // The run stops from the head, as a stop from outside the chain does.
            await pub.SendErrorAsync(new OutboundStreamStoppedException("stopped by the test"));
            await sub.ExpectErrorAsync();

            if (systemMessage)
            {
                // In the delivery buffer, the run-stop handler sends it again or reports it.
                state.Buffer.Select(entry => ((SystemMessageEnvelope)entry.Envelope.Message).Message).Should().ContainSingle()
                    .Which.Should().BeOfType<TestSystemMessage>("a held system message must not be lost unreported");
            }
            else
            {
                await AwaitConditionAsync(() => !reported.IsEmpty, 3.Seconds(), "the stop reports the held element");
                reported.Should().ContainSingle().Which.Should().BeSameAs(element);
            }
        }
    }
}
