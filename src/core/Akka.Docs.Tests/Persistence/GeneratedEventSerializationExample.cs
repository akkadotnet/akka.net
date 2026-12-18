//-----------------------------------------------------------------------
// <copyright file="GeneratedEventSerializationExample.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System.Collections.Immutable;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Persistence;
using Akka.Persistence.Serialization;
using Akka.Serialization;
using Akka.Serialization.V2;
using Akka.TestKit.Xunit;
using Xunit;

namespace DocsExamples.Persistence.GeneratedEventSerialization
{
    // <order-event>
    public interface IOrderEvent
    {
    }

    [AkkaSerializable(Manifest = "order-placed-v1")]
    public sealed record OrderPlaced(
        [property: AkkaField(1)] string OrderId,
        [property: AkkaField(2)] string CustomerId) : IOrderEvent;

    [AkkaSerializer<IOrderEvent>("order-events", 74123)]
    public sealed partial class OrderEventSerializer : AkkaSerializer;
    // </order-event>

    // <order-event-setup>
    public static class OrderEventSystem
    {
        public static ActorSystemSetup CreateSetup() =>
            ActorSystemSetup.Create(SerializationSetup.Create(system =>
                ImmutableHashSet.Create(OrderEventSerializer.CreateSerializerDetails(system))));

        public static ActorSystem Create() => ActorSystem.Create("orders", CreateSetup());
    }
    // </order-event-setup>

    public sealed class GeneratedEventSerializationExampleSpec : TestKit
    {
        public GeneratedEventSerializationExampleSpec(ITestOutputHelper output)
            : base(OrderEventSystem.CreateSetup(), "generated-event-serialization-example", output)
        {
        }

        [Fact(DisplayName = "Generated event serializer round-trips a persisted event")]
        public void Should_RoundTripGeneratedEvent_ThroughPersistenceMessageSerializer()
        {
            var eventSerializer = Assert.IsType<OrderEventSerializer>(
                Sys.Serialization.FindSerializerForType(typeof(OrderPlaced)));
            Assert.Equal(74123, eventSerializer.Identifier);

            var payload = new OrderPlaced("order-42", "customer-17");
            Assert.Equal("order-placed-v1", eventSerializer.Manifest(payload));

            var persistenceSerializer = new PersistenceMessageSerializer((ExtendedActorSystem)Sys);
            var persistent = new Persistent(payload, sequenceNr: 1, persistenceId: "orders");
            var bytes = persistenceSerializer.ToBinary(persistent);
            var restored = Assert.IsType<Persistent>(
                persistenceSerializer.FromBinary(bytes, typeof(Persistent)));

            Assert.Equal("orders", restored.PersistenceId);
            Assert.Equal(1, restored.SequenceNr);
            Assert.Equal(payload, restored.Payload);

            Assert.NotSame(eventSerializer, Sys.Serialization.FindSerializerForType(typeof(string)));
        }
    }
}
