//-----------------------------------------------------------------------
// <copyright file="ArteryBacklogStopSpec.cs" company="Akka.NET Project">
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
using Akka.Serialization;
using Akka.TestKit;
using Akka.TestKit.Extensions;
using FluentAssertions;
using FluentAssertions.Extensions;
using Xunit;
using static Akka.Remote.Tests.Artery.ArteryTestSystems;

namespace Akka.Remote.Tests.Artery
{
    /// <summary>
    /// A connected ordinary run stops while a deep backlog waits behind a receiver that has stopped
    /// reading. Every message must be delivered or published as <see cref="Dropped"/>, never both and
    /// never twice, except what was in flight at the stop (design.md group 9, "In flight at a stop"):
    /// what the TCP connection and the merge hub held.
    /// </summary>
    public sealed class ArteryBacklogStopSpec : AkkaSpec
    {
        private const int Burst = 6000;
        private const int Senders = 4;
        private const int PayloadSize = 4 * 1024;

        // Each side pins 1 MiB socket buffers, which the operating system may double, plus a 1 MiB pipe
        // between the socket and the stream: at most 6 MiB on the wire, written or not yet read.
        private const long WireBytes = 6L * 1024 * 1024;

        // With more than one lane, the merge hub holds up to 16 encoded batches per lane, at most 16 KiB
        // each; the restart stage holds one more element and the batch encoder one.
        private const long BatchBytes = 16 * 1024;

        public ArteryBacklogStopSpec(ITestOutputHelper output) : base(output)
        {
        }

        public sealed record Held(int Seq, byte[] Data);

        /// <summary>Blocks the receiver's first read of a <see cref="Held"/> until the test opens the gate.</summary>
        public sealed class HeldSerializer : SerializerWithStringManifest
        {
            internal static ManualResetEventSlim Gate = new(false);
            internal static volatile bool Entered;

            public HeldSerializer(ExtendedActorSystem system) : base(system)
            {
            }

            public override int Identifier => 918279;

            public override string Manifest(object o) => ((Held)o).Seq.ToString();

            public override byte[] ToBinary(object obj) => ((Held)obj).Data;

            public override object FromBinary(byte[] bytes, string manifest)
            {
                Entered = true;
                Gate.Wait(TimeSpan.FromSeconds(60));
                return new Held(int.Parse(manifest), bytes);
            }
        }

        private static Config NodeConfig(int lanes) => ConfigurationFactory.ParseString($$"""
            akka.actor.provider = "Akka.Remote.RemoteActorRefProvider, Akka.Remote"
            akka.remote.artery.enabled = on
            akka.remote.artery.canonical.hostname = "127.0.0.1"
            akka.remote.artery.canonical.port = 0
            akka.remote.artery.advanced.outbound-lanes = {{lanes}}
            akka.remote.artery.advanced.outbound-message-queue-size = 20000
            akka.actor.serializers.held = "{{typeof(HeldSerializer).AssemblyQualifiedName}}"
            akka.actor.serialization-bindings { "{{typeof(Held).AssemblyQualifiedName}}" = held }
            """);

        [Theory(DisplayName = "A stopped run with a backlog behind a stalled receiver delivers or drops each message once, apart from what was in flight")]
        [InlineData(1)]
        [InlineData(4)]
        public async Task Should_Deliver_Or_Drop_Each_Message_Once_When_A_Run_With_A_Backlog_Stops(int lanes)
        {
            var cancellation = TestContext.Current.CancellationToken;
            HeldSerializer.Gate = new ManualResetEventSlim(false);
            HeldSerializer.Entered = false;
            var inFlightBound = (int)((WireBytes + (lanes * 16 + 2) * BatchBytes) / PayloadSize);
            var a = ActorSystem.Create("BacklogStopA", NodeConfig(lanes));
            var b = ActorSystem.Create("BacklogStopB", NodeConfig(lanes));
            try
            {
                var received = CreateTestProbe(b);
                b.ActorOf(Props.Create(() => new Forward(received.Ref)), "sink");
                var addressB = AddressOf(b);
                var sink = await a.ActorSelection($"{addressB}/user/sink").ResolveOne(10.Seconds(), cancellation);
                var association = TransportOf(a).Registry.AssociationFor(addressB);
                var dropped = CreateTestProbe(a);
                a.EventStream.Subscribe(dropped.Ref, typeof(Dropped));

                // Several senders, so at four lanes their messages spread over the lanes.
                var from = Enumerable.Range(0, Senders).Select(_ => CreateTestProbe(a).Ref).ToArray();
                var payload = new byte[PayloadSize];
                for (var i = 0; i < Burst; i++)
                    sink.Tell(new Held(i, payload), from[i % Senders]);

                // The receiver stops reading at its first message, so the backlog builds up in the queue:
                // all of it but what the wire and the merge hub hold.
                int Queued() => Enumerable.Range(0, association.OutboundLanes).Sum(association.LaneQueueCount);
                await AwaitConditionAsync(() => HeldSerializer.Entered && Queued() >= Burst - inFlightBound,
                    TimeSpan.FromSeconds(20), "the backlog waits in the queue", cancellation);

                association.StopRun(ArteryStreamId.Ordinary, new OutboundStreamStoppedException("stopped by the test"));
                await AwaitAssertAsync(() => AssertNothingPending(association, streamsMayRun: true), TimeSpan.FromSeconds(10),
                    cancellationToken: cancellation);
                HeldSerializer.Gate.Set();

                var delivered = new List<int>();
                while (await received.ReceiveOneAsync(TimeSpan.FromSeconds(3), cancellation) is Held held)
                    delivered.Add(held.Seq);
                var droppedSeqs = new List<int>();
                while (await dropped.ReceiveOneAsync(TimeSpan.FromMilliseconds(500), cancellation) is Dropped d)
                {
                    if (d.Message is Held held)
                        droppedSeqs.Add(held.Seq);
                }

                Output!.WriteLine($"lanes={lanes}: delivered {delivered.Count}, dropped {droppedSeqs.Count}, " +
                                  $"unreported {Burst - delivered.Count - droppedSeqs.Count} (bound {inFlightBound})");
                delivered.Should().OnlyHaveUniqueItems("a message is delivered at most once");
                droppedSeqs.Should().OnlyHaveUniqueItems("a message is dropped at most once");
                delivered.Intersect(droppedSeqs).Should().BeEmpty("a message is delivered or dropped, not both");
                (delivered.Count + droppedSeqs.Count).Should().BeGreaterOrEqualTo(Burst - inFlightBound,
                    "only what was in flight at the stop may go unreported");
            }
            finally
            {
                HeldSerializer.Gate.Set();
                await a.Terminate().AwaitWithTimeout(15.Seconds());
                await b.Terminate().AwaitWithTimeout(15.Seconds());
            }
        }
    }
}
