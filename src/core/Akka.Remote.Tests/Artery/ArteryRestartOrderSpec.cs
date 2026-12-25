//-----------------------------------------------------------------------
// <copyright file="ArteryRestartOrderSpec.cs" company="Akka.NET Project">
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
using Akka.Actor.Setup;
using Akka.Configuration;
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
    /// Ordering while a stream waits for the peer to answer its handshake, and across a connection the
    /// run loses and opens again. A handshake that times out stops the run and publishes the queue as
    /// dropped, so nothing is carried across a stopped run and there is no order to keep there;
    /// ArteryOutboundLifecycleSpec covers that drop.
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
            akka.remote.artery.advanced.handshake-timeout = 30s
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

        // The peer is blackholed, so the handshake stage holds the first queued message while the rest
        // stay in the queue and the stage keeps retrying its request. Once the blackhole heals, inside
        // handshake-timeout, every message must reach the recipient in send order.
        [Theory(DisplayName = "Should_Deliver_In_Send_Order_When_The_Handshake_Completes_After_Retries")]
        [InlineData(1, "Ordinary")]
        [InlineData(4, "Ordinary")]
        [InlineData(1, "Large")]
        public async Task Should_Deliver_In_Send_Order_When_The_Handshake_Completes_After_Retries(int outboundLanes, string stream)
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


                // One local sender and one recipient: one sender-recipient pair, so one lane. The
                // large case configures the recipient as a large-message destination.
                var sender = CreateTestProbe(systemA).Ref;
                var target = RARP.For(systemA).Provider.ResolveActorRef($"akka://{systemB.Name}@127.0.0.1:{addressB.Port}/user/collector");
                for (var i = 0; i < count; i++)
                    target.Tell($"m-{i}", sender);

                // The stream is running and holding the first message for the handshake; let it retry a few times.
                var association = TransportOf(systemA).Registry.AssociationFor(addressB);
                await AwaitAssertAsync(() => (streamId == ArteryStreamId.Large
                        ? association.IsLargeOutboundMaterialized
                        : association.IsOutboundMaterialized).Should().BeTrue(), TimeSpan.FromSeconds(10));
                await received.ExpectNoMsgAsync(TimeSpan.FromSeconds(1));

                (await TransportOf(systemB).ManagementCommand(
                        new SetThrottle(addressA, ThrottleTransportAdapter.Direction.Send, Unthrottled.Instance)))
                    .Should().BeTrue();

                var delivered = (await received.ReceiveNAsync(count, TimeSpan.FromSeconds(30)).ToListAsync())
                    .Cast<string>()
                    .ToList();

                delivered.Should().Equal(Enumerable.Range(0, count).Select(i => $"m-{i}"),
                    "one sender's messages to one recipient must arrive in send order once the handshake completes");
            }
            finally
            {
                await systemA.Terminate().AwaitWithTimeout(15.Seconds());
                await systemB.Terminate().AwaitWithTimeout(15.Seconds());
            }
        }

        [Theory(DisplayName = "Each sender's messages arrive in send order, none twice, across a connection the run loses and opens again")]
        [InlineData(1, "Ordinary")]
        [InlineData(4, "Ordinary")]
        [InlineData(1, "Large")]
        public async Task Should_Keep_Send_Order_Across_A_Lost_Connection(int outboundLanes, string stream)
        {
            var streamId = Enum.Parse<ArteryStreamId>(stream);
            const int senders = 8;
            const int perSender = 300;
            var cancellation = TestContext.Current.CancellationToken;
            Action? abort = null;
            var setup = new ArteryTransportSetup(onOutboundConnectionStarted: (_, id, abortConnection) =>
            {
                if (id == streamId)
                    Volatile.Write(ref abort, abortConnection);
            });
            var large = streamId == ArteryStreamId.Large;
            var systemA = ActorSystem.Create("BlipOrderA",
                ActorSystemSetup.Create(BootstrapSetup.Create().WithConfig(ArteryConfig(outboundLanes, large))).WithSetup(setup));
            var systemB = ActorSystem.Create("BlipOrderB", ArteryConfig(outboundLanes, large));
            try
            {
                var addressB = AddressOf(systemB);
                var received = CreateTestProbe(systemB);
                systemB.ActorOf(Props.Create(() => new ForwardToProbe(received.Ref)), "collector");
                var target = RARP.For(systemA).Provider.ResolveActorRef($"{addressB}/user/collector");

                // Several senders to one recipient: at four lanes their pairs spread over the lanes.
                var from = Enumerable.Range(0, senders).Select(_ => CreateTestProbe(systemA).Ref).ToArray();
                void Send(int first, int last)
                {
                    for (var seq = first; seq < last; seq++)
                    for (var sender = 0; sender < senders; sender++)
                        target.Tell($"{sender}:{seq}", from[sender]);
                }

                Send(0, perSender / 2);
                await AwaitConditionAsync(() => received.HasMessages, TimeSpan.FromSeconds(10), "the stream delivers", cancellation);
                var lost = Volatile.Read(ref abort)!;
                lost();
                Send(perSender / 2, perSender - 1);

                // The last message of each sender goes out once the run has opened a new connection.
                await AwaitConditionAsync(() => !ReferenceEquals(Volatile.Read(ref abort), lost), TimeSpan.FromSeconds(10),
                    "the run opens a new connection", cancellation);
                Send(perSender - 1, perSender);

                // What the lost connection held may be gone, but not reordered or sent twice, and what
                // was sent after it reaches the recipient.
                var seen = Enumerable.Range(0, senders).Select(_ => new List<int>()).ToArray();
                while (seen.Any(list => list.LastOrDefault(-1) != perSender - 1))
                {
                    var message = (string)(await received.ReceiveOneAsync(TimeSpan.FromSeconds(20), cancellation)
                        ?? throw new TimeoutException("a sender's last message did not arrive"));
                    var parts = message.Split(':');
                    seen[int.Parse(parts[0])].Add(int.Parse(parts[1]));
                }

                foreach (var list in seen)
                    list.Should().BeInAscendingOrder().And.OnlyHaveUniqueItems("one sender's messages keep their order");
            }
            finally
            {
                await systemA.Terminate().AwaitWithTimeout(15.Seconds());
                await systemB.Terminate().AwaitWithTimeout(15.Seconds());
            }
        }
    }
}
