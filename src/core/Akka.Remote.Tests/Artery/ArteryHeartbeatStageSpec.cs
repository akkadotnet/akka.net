//-----------------------------------------------------------------------
// <copyright file="ArteryHeartbeatStageSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Threading.Tasks;
using Akka.Remote.Artery;
using Akka.Streams;
using Akka.Streams.Dsl;
using Akka.Streams.TestKit;
using Akka.TestKit;
using FluentAssertions;
using Xunit;

namespace Akka.Remote.Tests.Artery
{
    /// <summary>
    /// Stage-level tests for <see cref="ArteryHeartbeatStage"/>'s completion: a heartbeat queued while
    /// there is no demand is still emitted after upstream finishes, and the stage then completes.
    /// </summary>
    public sealed class ArteryHeartbeatStageSpec : AkkaSpec
    {
        private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);

        public ArteryHeartbeatStageSpec(ITestOutputHelper output) : base(output)
        {
        }

        private (TestPublisher.Probe<IOutboundEnvelope> Pub, TestSubscriber.Probe<IOutboundEnvelope> Sub) Materialize() =>
            this.SourceProbe<IOutboundEnvelope>()
                .Via(Flow.FromGraph(new ArteryHeartbeatStage(Interval)))
                .ToMaterialized(this.SinkProbe<IOutboundEnvelope>(), Keep.Both)
                .Run(ActorMaterializer.Create(Sys));

        [Fact(DisplayName = "Should_EmitQueuedHeartbeatThenComplete_When_UpstreamFinishesWhileHeartbeatIsPending")]
        public async Task Should_EmitQueuedHeartbeatThenComplete_When_UpstreamFinishesWhileHeartbeatIsPending()
        {
            var (pub, sub) = Materialize();
            await sub.EnsureSubscriptionAsync();

            // Idle for several intervals with no demand: the stage queues one heartbeat.
            await sub.ExpectNoMsgAsync(Interval * 4);
            pub.SendComplete();

            await sub.RequestAsync(1);
            (await sub.ExpectNextAsync(TimeSpan.FromSeconds(3))).Message.Should().BeOfType<ArteryHeartbeat>();
            await sub.ExpectCompleteAsync();
        }

        [Fact(DisplayName = "Should_Complete_When_UpstreamFinishesWithNoHeartbeatPending")]
        public async Task Should_Complete_When_UpstreamFinishesWithNoHeartbeatPending()
        {
            var (pub, sub) = Materialize();
            await sub.RequestAsync(1);
            pub.SendComplete();

            await sub.ExpectCompleteAsync();
        }
    }
}
