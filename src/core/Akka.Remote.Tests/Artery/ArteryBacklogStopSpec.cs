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
    /// reading. Every message still in the queue at the stop must be delivered or published as
    /// <see cref="Dropped"/>, never both and never twice; only what had left the queue (in flight at the
    /// stop, design.md group 9) may go unreported.
    /// </summary>
    /// <remarks>
    /// How much leaves the queue before the stall depends on the machine (kernel socket buffers,
    /// autotuning), so the test measures it: it sends until a backlog stays in the queue and has stopped
    /// moving, and takes what had left the queue at that moment as what was in flight.
    /// </remarks>
    public sealed class ArteryBacklogStopSpec : AkkaSpec
    {
        private const int Batch = 500;
        private const int MaxSent = 18000;
        private const int MinBacklog = 1000;
        private const int Senders = 4;
        private const int PayloadSize = 4 * 1024;
        private static readonly TimeSpan Still = TimeSpan.FromMilliseconds(500);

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

        /// <summary>Waits until the queue count has not changed for <see cref="Still"/>.</summary>
        private async Task AwaitQueueStillAsync(Func<int> queued, CancellationToken cancellation)
        {
            var last = queued();
            var since = DateTime.UtcNow;
            await AwaitConditionAsync(() =>
            {
                var now = queued();
                if (now != last)
                {
                    last = now;
                    since = DateTime.UtcNow;
                }

                return DateTime.UtcNow - since >= Still;
            }, TimeSpan.FromSeconds(30), 50.Milliseconds(), "the queue stops moving", cancellation);
        }

        [Theory(DisplayName = "A stopped run with a backlog behind a stalled receiver delivers or drops each message once, apart from what was in flight")]
        [InlineData(1)]
        [InlineData(4)]
        public async Task Should_Deliver_Or_Drop_Each_Message_Once_When_A_Run_With_A_Backlog_Stops(int lanes)
        {
            var cancellation = TestContext.Current.CancellationToken;
            HeldSerializer.Gate = new ManualResetEventSlim(false);
            HeldSerializer.Entered = false;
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

                // Several senders, so at four lanes their messages spread over the lanes. Each sender's
                // messages keep their order in one lane's queue.
                var from = Enumerable.Range(0, Senders).Select(_ => CreateTestProbe(a).Ref).ToArray();
                var payload = new byte[PayloadSize];
                int Queued() => Enumerable.Range(0, association.OutboundLanes).Sum(association.LaneQueueCount);

                // The receiver stops reading at its first message, so once the wire is full a backlog
                // waits in the queue. Send until it is there and has stopped moving.
                var sent = 0;
                void SendBatch()
                {
                    for (var i = 0; i < Batch; i++, sent++)
                        sink.Tell(new Held(sent, payload), from[sent % Senders]);
                }

                SendBatch();
                await AwaitConditionAsync(() => HeldSerializer.Entered, TimeSpan.FromSeconds(20),
                    "the receiver stops at its first message", cancellation);
                while (true)
                {
                    await AwaitQueueStillAsync(Queued, cancellation);
                    if (Queued() >= MinBacklog)
                        break;
                    sent.Should().BeLessThan(MaxSent, "a backlog must build up behind a receiver that stopped reading");
                    SendBatch();
                }

                await AwaitQueueStillAsync(Queued, cancellation);
                var queuedAtStop = Queued();
                association.StopRun(ArteryStreamId.Ordinary, new OutboundStreamStoppedException("stopped by the test"));
                await AwaitAssertAsync(() => AssertNothingPending(association, streamsMayRun: true), TimeSpan.FromSeconds(10),
                    cancellationToken: cancellation);
                HeldSerializer.Gate.Set();

                var delivered = new List<int>();
                while (await received.ReceiveOneAsync(TimeSpan.FromMilliseconds(1500), cancellation) is Held held)
                    delivered.Add(held.Seq);
                var droppedSeqs = new List<int>();
                while (await dropped.ReceiveOneAsync(TimeSpan.FromMilliseconds(500), cancellation) is Dropped d)
                {
                    if (d.Message is Held held)
                        droppedSeqs.Add(held.Seq);
                }

                Output!.WriteLine($"lanes={lanes}: sent {sent}, queued at the stop {queuedAtStop}, delivered {delivered.Count}, " +
                                  $"dropped {droppedSeqs.Count}, unreported {sent - delivered.Count - droppedSeqs.Count}");
                delivered.Should().OnlyHaveUniqueItems("a message is delivered at most once");
                droppedSeqs.Should().OnlyHaveUniqueItems("a message is dropped at most once");
                delivered.Intersect(droppedSeqs).Should().BeEmpty("a message is delivered or dropped, not both");
                (sent - delivered.Count - droppedSeqs.Count).Should().BeLessOrEqualTo(sent - queuedAtStop,
                    "only what had left the queue at the stop may go unreported");

                // What was still queued is each sender's newest messages, so every message a sender sent
                // after its last unreported one must be reported, and those must cover the whole backlog.
                var reported = delivered.Concat(droppedSeqs).ToHashSet();
                var reportedTails = 0;
                for (var s = 0; s < Senders; s++)
                {
                    var own = Enumerable.Range(0, sent).Where(seq => seq % Senders == s).ToList();
                    var lastUnreported = own.Where(seq => !reported.Contains(seq)).DefaultIfEmpty(-1).Max();
                    reportedTails += own.Count(seq => seq > lastUnreported);
                }

                reportedTails.Should().BeGreaterOrEqualTo(queuedAtStop,
                    "every message still in the queue at the stop is delivered or dropped");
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
