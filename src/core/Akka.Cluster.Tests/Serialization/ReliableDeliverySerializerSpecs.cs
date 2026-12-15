//-----------------------------------------------------------------------
// <copyright file="ReliableDeliverySerializerSpecs.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.Serialization;
using System.Text;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Configuration;
using Akka.Cluster.Serialization;
using Akka.Delivery;
using Akka.Delivery.Internal;
using Akka.Event;
using Akka.TestKit;
using Akka.TestKit.TestActors;
using FluentAssertions;
using Google.Protobuf;
using Xunit;

namespace Akka.Cluster.Tests.Serialization;

public class ReliableDeliverySerializerSpecs : AkkaSpec
{
    public ReliableDeliverySerializerSpecs(ITestOutputHelper outputHelper) : base(ClusterConfigFactory.Default(),
        outputHelper)
    {
        DeliverySerialization.Register<string>(Sys);
        DeliverySerialization.Register<(int, double)>(Sys);
        Serializer = new ReliableDeliverySerializer((ExtendedActorSystem)Sys);
        RealActorRef = Sys.ActorOf(BlackHoleActor.Props, "blackhole");
    }

    ReliableDeliverySerializer Serializer { get; }

    public static long Timestamp { get; } = DateTime.UtcNow.Ticks;

    public IActorRef RealActorRef { get; }

    public static IEnumerable<object[]> ReliableDeliveryMsgs()
    {
        yield return
        [
            "SequencedMessage-1",
            new ConsumerController.SequencedMessage<string>("prod-1", 17L, "msg17", false, false)
        ];
        yield return
        [
            "SequencedMessage-2", new ConsumerController.SequencedMessage<string>("prod-1", 1L, "msg01", true, true)
        ];
        yield return ["Ack", new ProducerController.Ack(5L)];
        yield return ["Request", new ProducerController.Request(5L, 25L, true, true)];
        yield return ["Resend", new ProducerController.Resend(5L)];
        yield return
        [
            "RegisterConsumer", new ProducerController.RegisterConsumer<(int, double)>(ActorRefs
                .Nobody)
        ];
        yield return
        [
            "DurableProducerQueue.MessageSent-1",
            new DurableProducerQueue.MessageSent<string>(3L, "msg03", false, "", Timestamp)
        ];
        yield return
        [
            "DurableProducerQueue.MessageSent-2",
            new DurableProducerQueue.MessageSent<string>(3L, "msg03", true, "q1", Timestamp)
        ];
        yield return
        [
            "DurableProducerQueue.Confirmed", new DurableProducerQueue.Confirmed(3L, "q2", Timestamp)
        ];
        yield return
        [
            "DurableProducerQueue.State-1", new DurableProducerQueue.State<string>(3L, 2L,
                ImmutableDictionary<string, (long, long)>.Empty,
                ImmutableList<DurableProducerQueue.MessageSent<string>>.Empty)
        ];
        yield return
        [
            "DurableProducerQueue.State-2", new DurableProducerQueue.State<string>(3L, 2L,
                ImmutableDictionary<string, (long, long)>.Empty.Add("", (2L, Timestamp)),
                ImmutableList<DurableProducerQueue.MessageSent<string>>.Empty.Add(
                    new DurableProducerQueue.MessageSent<string>(3L, "msg03", false, "", Timestamp)))
        ];
        yield return
        [
            "DurableProducerQueue.State-3", new DurableProducerQueue.State<string>(17L, 12L,
                ImmutableDictionary<string, (long, long)>.Empty.Add("q1", (5L, Timestamp)).Add("q2", (7L, Timestamp))
                    .Add("q3", (12L, Timestamp))
                    .Add("q4", (14L, Timestamp)),
                ImmutableList<DurableProducerQueue.MessageSent<string>>.Empty.Add(
                    new DurableProducerQueue.MessageSent<string>(15L, "msg15", true, "q4", Timestamp))
                    .Add(
                        new DurableProducerQueue.MessageSent<string>(16L, "msg16", true, "q4", Timestamp)))
        ];
        yield return
        [
            "DurableProducerQueue.Cleanup",
            new DurableProducerQueue.Cleanup(new[] { "q1", "q2", "q3" }.ToImmutableHashSet())
        ];
        yield return
        [
            "SequencedMessage-chunked-1",
            ConsumerController.SequencedMessage<string>.FromChunkedMessage("prod-1", 1L, new ChunkedMessage("abc"u8.ToArray().AsMemory(), true, true, 20, ""), true, true, ActorRefs.Nobody)
        ];
        yield return
        [
            "SequencedMessage-chunked-2",
            ConsumerController.SequencedMessage<string>.FromChunkedMessage("prod-1", 1L, new ChunkedMessage(new byte[]{ 1,2,3 }.AsMemory(), true, false, 123456, "A"), false, false, ActorRefs.Nobody)
        ];
        yield return
        [
            "DurableProducerQueue.MessageSent-chunked",
            DurableProducerQueue.MessageSent<string>.FromChunked(3L, new ChunkedMessage("abc"u8.ToArray().AsMemory(), true, true, 20, ""), false, "", Timestamp)
        ];
    }

    [Theory(DisplayName = "Reliable Delivery recovers historical state with a registration on the receiving system")]
    [InlineData("System.Private.CoreLib")]
    [InlineData("mscorlib")]
    public async Task Should_RecoverHistoricalState_When_ReceivingSystemRegistersPayload(string coreLibrary)
    {
        // A snapshot written by the legacy Protobuf serializer.
        var bytes = Convert.FromHexString(
            "080410021A09080212017118BFC407226C0803120171180120C0C4072A320A077061796C6F616410111A2553797374656D2E537472696E672C2053797374656D2E507269766174652E436F72654C69623001380142270A2553797374656D2E537472696E672C2053797374656D2E507269766174652E436F72654C69622A270A2553797374656D2E537472696E672C2053797374656D2E507269766174652E436F72654C6962");
        var proto = global::Akka.Cluster.Serialization.Proto.Msg.State.Parser.ParseFrom(bytes);
        var typeName = $"System.String, {coreLibrary}";
        proto.TypeInfo.TypeName = typeName;
        var pending = Assert.Single(proto.Unconfirmed);
        pending.TypeInfo.TypeName = typeName;
        pending.Message.MessageManifest = Google.Protobuf.ByteString.CopyFromUtf8(typeName);
        var persistedBytes = proto.ToByteArray();

        var receiver = ActorSystem.Create("delivery-recovery", ClusterConfigFactory.Default());
        try
        {
            const int serializerId = 36;
            const string stateManifest = "h";
            Assert.Throws<SerializationException>(() => receiver.Serialization.Deserialize(persistedBytes, serializerId, stateManifest));

            DeliverySerialization.Register<string>(receiver);
            var state = Assert.IsType<DurableProducerQueue.State<string>>(
                receiver.Serialization.Deserialize(persistedBytes, serializerId, stateManifest));
            Assert.Equal(4, state.CurrentSeqNr);
            Assert.Equal(2, state.HighestConfirmedSeqNr);
            Assert.Equal(2, state.ConfirmedSeqNr["q"].Item1);
            var unconfirmed = Assert.Single(state.Unconfirmed);
            Assert.Equal(3, unconfirmed.SeqNr);
            Assert.Equal("payload", unconfirmed.Message.Message);
        }
        finally
        {
            await receiver.Terminate();
        }
    }

    [Theory]
    [MemberData(nameof(ReliableDeliveryMsgs))]
    public void ReliableDeliveryMsgs_should_be_serializable(string scenario, IDeliverySerializable msg)
    {
        Sys.Log.Info(scenario);
        Sys.Serialization.FindSerializerForType(msg.GetType()).Should().BeOfType<ReliableDeliverySerializer>();
        if (msg is ConsumerController.SequencedMessage<string> sequencedMessage)
        {
            // need to update the IActorRef
            sequencedMessage = sequencedMessage with { ProducerController = RealActorRef };
            VerifySerialization(sequencedMessage);
        }
        else if (msg is ProducerController.RegisterConsumer<(int, double)> registerConsumer)
        {
            // need to update the IActorRef
            registerConsumer = new ProducerController.RegisterConsumer<(int, double)>(ConsumerController: RealActorRef);
            VerifySerialization(registerConsumer);
        }
        else
        {
            VerifySerialization(msg);
        }
    }

    private void VerifySerialization(object msg)
    {
        var m1 = Serializer.FromBinary(Serializer.ToBinary(msg), Serializer.Manifest(msg));
        m1.Should().BeEquivalentTo(msg);
    }
}
