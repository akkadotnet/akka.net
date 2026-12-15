//-----------------------------------------------------------------------
// <copyright file="ArteryRestartOrderSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Event;
using Akka.Remote.Artery;
using Akka.Remote.Transport;
using Akka.TestKit;
using Akka.TestKit.Extensions;
using FluentAssertions;
using FluentAssertions.Extensions;
using Xunit;

namespace Akka.Remote.Tests.Artery
{
    /// <summary>
    /// Ordering across an ordinary outbound stream restart. The peer is blackholed so the ordinary
    /// stream's handshake cannot complete: its OutboundHandshakeStage pulls the first queued message
    /// and holds it, while the rest stay in the lane channel. The handshake then times out and the
    /// stream restarts. Once the blackhole is healed, every message must reach the recipient in
    /// send order.
    /// </summary>
    public sealed class ArteryRestartOrderSpec : AkkaSpec
    {
        public ArteryRestartOrderSpec(ITestOutputHelper output) : base(output)
        {
        }

        private static Config ArteryConfig(int outboundLanes, bool largeDestination) => ConfigurationFactory.ParseString($"""
            akka.actor.provider = "Akka.Remote.RemoteActorRefProvider, Akka.Remote"
            akka.remote.artery.enabled = on
            akka.remote.artery.canonical.hostname = "127.0.0.1"
            akka.remote.artery.canonical.port = 0
            akka.remote.artery.large-message-destinations = [{(largeDestination ? "\"/user/collector\"" : "")}]
            akka.remote.artery.advanced.test-mode = on
            akka.remote.artery.advanced.outbound-lanes = {outboundLanes}
            akka.remote.artery.advanced.outbound-restart-backoff = 300ms
            akka.remote.artery.advanced.handshake-timeout = 2s
            akka.remote.artery.advanced.handshake-retry-interval = 300ms
            """);

        private static Address AddressOf(ActorSystem system) => RARP.For(system).Provider.DefaultAddress;

        private static ArteryRemoting TransportOf(ActorSystem system) => (ArteryRemoting)RARP.For(system).Provider.Transport;

        private sealed class ForwardToProbe : ReceiveActor
        {
            public ForwardToProbe(IActorRef target)
            {
                ReceiveAny(msg => target.Tell(msg));
            }
        }

        private static bool IsHandshakeTimeout(Exception? e) => e switch
        {
            HandshakeTimeoutException => true,
            AggregateException aggregate => aggregate.InnerExceptions.Any(IsHandshakeTimeout),
            _ => false
        };

        // A stream's first fault is logged at WARNING with the stream id as its first argument and the fault as its cause.
        private static bool IsHandshakeTimeout(object message, ArteryStreamId streamId) =>
            message is Warning { Message: LogMessage log } warning &&
            log.Parameters().FirstOrDefault() is ArteryStreamId id && id == streamId &&
            IsHandshakeTimeout(warning.Cause);

        [Theory(DisplayName = "Should_Deliver_In_Send_Order_When_Outbound_Stream_Restarts_Before_Handshake_Completes")]
        [InlineData(1, "Ordinary")]
        [InlineData(4, "Ordinary")]
        [InlineData(1, "Large")]
        public async Task Should_Deliver_In_Send_Order_When_Outbound_Stream_Restarts_Before_Handshake_Completes(int outboundLanes, string stream)
        {
            var streamId = Enum.Parse<ArteryStreamId>(stream);
            const int count = 10;
            var systemA = ActorSystem.Create("RestartOrderA", ArteryConfig(outboundLanes, streamId == ArteryStreamId.Large));
            var systemB = ActorSystem.Create("RestartOrderB", ArteryConfig(outboundLanes, streamId == ArteryStreamId.Large));
            try
            {
                var addressA = AddressOf(systemA);
                var addressB = AddressOf(systemB);

                var received = CreateTestProbe(systemB);
                systemB.ActorOf(Props.Create(() => new ForwardToProbe(received.Ref)), "collector");

                // B drops everything it sends to A, its HandshakeRsp included, so A's handshake cannot complete.
                (await TransportOf(systemB).ManagementCommand(
                        new SetThrottle(addressA, ThrottleTransportAdapter.Direction.Send, Blackhole.Instance)))
                    .Should().BeTrue();

                var warnings = CreateTestProbe(systemA);
                systemA.EventStream.Subscribe(warnings.Ref, typeof(Warning));

                // One local sender and one recipient: one sender-recipient pair, so one lane. The
                // large case configures the recipient as a large-message destination.
                var sender = CreateTestProbe(systemA).Ref;
                var target = RARP.For(systemA).Provider.ResolveActorRef($"akka://{systemB.Name}@127.0.0.1:{addressB.Port}/user/collector");
                for (var i = 0; i < count; i++)
                    target.Tell($"m-{i}", sender);

                // The stream's handshake has timed out, so it has stopped and restarted at least once.
                await warnings.FishForMessageAsync(m => IsHandshakeTimeout(m, streamId), TimeSpan.FromSeconds(30));

                (await TransportOf(systemB).ManagementCommand(
                        new SetThrottle(addressA, ThrottleTransportAdapter.Direction.Send, Unthrottled.Instance)))
                    .Should().BeTrue();

                var delivered = (await received.ReceiveNAsync(count, TimeSpan.FromSeconds(30)).ToListAsync())
                    .Cast<string>()
                    .ToList();

                delivered.Should().Equal(Enumerable.Range(0, count).Select(i => $"m-{i}"),
                    "one sender's messages to one recipient must arrive in send order across a stream restart");
            }
            finally
            {
                await systemA.Terminate().AwaitWithTimeout(15.Seconds());
                await systemB.Terminate().AwaitWithTimeout(15.Seconds());
            }
        }
    }
}
