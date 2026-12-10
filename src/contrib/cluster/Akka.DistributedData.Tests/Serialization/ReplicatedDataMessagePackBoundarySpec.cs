// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Collections.Immutable;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Cluster;
using Akka.Configuration;
using Akka.DistributedData.Internal;
using Akka.DistributedData.Serialization;
using Akka.DistributedData.TestMessages;
using Akka.Serialization;
using Akka.Serialization.V2;
using Akka.TestKit;
using Akka.Util;
using MessagePack;
using Xunit;
using Gossip = Akka.DistributedData.Internal.Gossip;

namespace Akka.DistributedData.Tests.Serialization;

[Collection(DynamicTypeLoadingCollection.Name)]
public sealed class ReplicatedDataMessagePackBoundarySpec(ITestOutputHelper output) : AkkaSpec(CreateSetup(), output)
{
    private const string DynamicLoading = "Akka.DynamicTypeLoading";
    private static readonly ORSetKey<Order> Orders = new("orders");
    private static readonly ORDictionaryKey<string, ORSet<Order>> OrderMap = new("order-map");

    [Theory(DisplayName = "Should_RoundTripGeneratedElements_When_DynamicTypeLoadingIsOnOrOff")]
    [InlineData(true)]
    [InlineData(false)]
    public void Should_RoundTripGeneratedElements_When_DynamicTypeLoadingIsOnOrOff(bool dynamicLoading)
    {
        var hadSwitch = AppContext.TryGetSwitch(DynamicLoading, out var previous);
        try
        {
            AppContext.SetSwitch(DynamicLoading, dynamicLoading);
            Assert.Equal(dynamicLoading, AkkaFeatures.IsDynamicTypeLoadingSupported);
            Assert.NotEqual(typeof(ReplicatedDataMessagePackBoundarySpec).Assembly, typeof(Order).Assembly);

            var node = Cluster.Cluster.Get(Sys).SelfUniqueAddress;
            var order = new Order(42);
            var set = ORSet<Order>.Empty.Add(node, order);
            var add = set.Delta!;
            var remove = set.ResetDelta().Remove(node, order).Delta!;
            var full = set.ResetDelta().Clear(node).Delta!;
            var register = new LWWRegister<Order>(node, order, 17);
            var emptyMap = ORDictionary<string, ORSet<Order>>.Empty;
            var map = emptyMap.SetItem(node, "first", set);
            var removeMapEntry = map.ResetDelta().Remove(node, "first").Delta!;
            var removeMapKey = map.ResetDelta().RemoveKey(node, "first").Delta!;
            var updateMapEntry = map.ResetDelta().AddOrUpdate(node, "first", ORSet<Order>.Empty,
                valueDeltas: true, existing => existing.Add(node, new Order(43))).Delta!;
            var combined = new ORDictionary<string, ORSet<Order>>.DeltaGroup([map.Delta!, updateMapEntry, removeMapKey]);

            AssertWitness(RoundTrip(set, "C"), "order-v1", "C");
            AssertWitness(RoundTrip(ORSet<Order>.Empty, "C"), "order-v1", "C");
            AssertWitness(RoundTrip(ORSet<Receipt>.Empty.Add(node, new Receipt(42)), "C"), "receipt-v1", "C");
            var registerBytes = RoundTrip(register, "E");
            AssertWitness(registerBytes, "order-v1", "E");
            var inline = ReadField(registerBytes, 2);
            Assert.Equal(1, inline.ReadArrayHeader());
            Assert.Equal(MessagePackType.Map, inline.NextMessagePackType);
            Assert.Equal(Sys.Serialization.FindSerializerFor(order).ToBinary(order), inline.ReadRaw().ToArray());
            AssertWitness(RoundTrip(new LWWRegister<Order?>(node, null, 17), "E"), "order-v1", "E");
            AssertWitness(RoundTrip(add, "Ca"), "order-v1", "Ca");
            RoundTrip(remove, "Cr");
            RoundTrip(full, "Cf");
            RoundTrip(add.Merge(remove).Merge(full), "Cg");
            AssertMapWitness(RoundTrip(map, "H"));
            AssertMapWitness(RoundTrip(emptyMap, "H"));
            RoundTrip(map.Delta!, "Ha");
            RoundTrip(removeMapEntry, "Hr");
            RoundTrip(removeMapKey, "Hk");
            RoundTrip(updateMapEntry, "Hu");
            RoundTrip(combined, "Hg");

            RoundTrip(Orders, "c");
            RoundTrip(OrderMap, "h");
            RoundTrip(GSet<Order>.Empty.Add(order), "B");
            RoundTrip(ORSet<IOrdersProtocol>.Empty.Add(node, order).Add(node, new Receipt(42)).Add(node, new OrderCount(3)), "C");
            RoundTrip(ORSet<IOrderEvent>.Empty.Add(node, order), "C");
            RoundTrip(ORSet<OrderEvent>.Empty.Add(node, order), "C");
            RoundTrip(new ORSetKey<IOrdersProtocol>("protocol"), "c");
            RoundTrip(new LWWRegister<OrderEvent>(node, order, 17), "E");
            RoundTrip(ORDictionary<string, ORSet<OrderEvent>>.Empty, "H");
            var largeMap = emptyMap;
            for (var index = 0; index < 32; index++)
                largeMap = largeMap.SetItem(node, $"key-{index}", set.Add(node, new Order(index)));
            RoundTrip(largeMap, "H");
            RoundTrip(ORSet<ulong>.Empty.Add(node, ulong.MaxValue), "C");
            RoundTrip(ORSet<string>.Empty.Add(node, "shard-1"), "C");

            var multi = ORMultiValueDictionary<Order, Receipt>.EmptyWithValueDeltas.AddItem(node, order, new Receipt(42));
            RoundTrip(multi, "K");
            RoundTrip(multi.Delta, "Ko");
            RoundTrip(multi.ResetDelta().AddItem(node, order, new Receipt(43)).Delta, "Ko");

            var count = new OrderCount(3);
            var gossip = new Gossip(ImmutableDictionary<string, DataEnvelope>.Empty.WithComparers(StringComparer.Ordinal)
                .Add("orders", new DataEnvelope(set))
                .Add("register", new DataEnvelope(register))
                .Add("custom", new DataEnvelope(count)), sendBack: true);
            var gossipSerializer = Sys.Serialization.FindSerializerFor(gossip);
            Assert.Equal(52, gossipSerializer.Identifier);
            Assert.Equal(gossip, Sys.Serialization.Deserialize(gossipSerializer.ToBinary(gossip), 52, "N"));

            var countSet = ORSet<OrderCount>.Empty.Add(node, count);
            AssertWitness(RoundTrip(countSet, "C"), "order-count-v1", "C");
            RoundTrip(countSet.Delta!, "Ca");
            RoundTrip(GSet<OrderCount>.Empty.Add(count), "B");
            RoundTrip(new LWWRegister<OrderCount>(node, count, 17), "E");

            var countDictionary = LWWDictionary<string, OrderCount>.Empty.SetItem(node, "first", count);
            RoundTrip(countDictionary, "I");
            RoundTrip(countDictionary.Delta!, "Ig");

            var countMulti = ORMultiValueDictionary<string, OrderCount>.EmptyWithValueDeltas.AddItem(node, "first", count);
            RoundTrip(countMulti, "K");
            RoundTrip(countMulti.Delta!, "Ko");
            RoundTrip(countMulti.ResetDelta().AddItem(node, "first", new OrderCount(4)).Delta!, "Ko");
            RoundTrip(ORDictionary<OrderCount, OrderCount>.Empty.SetItem(node, count, count), "H");

            var customMap = ORDictionary<Guid, OrderCount>.Empty.SetItem(node, Guid.Empty, count);
            var customMapValue = ReadField(RoundTrip(customMap, "H"), 3);
            AssertWitness(ref customMapValue, "order-count-v1");
            RoundTrip(customMap.Delta!, "Ha");
            RoundTrip(new ORDictionaryKey<Guid, OrderCount>("custom"), "h");
            RoundTrip(ORDictionary<string, OrderState>.Empty.SetItem(node, "state", new OpenOrders(2)), "H");

            var nested = ORDictionary<string, ORDictionary<Guid, OrderCount>>.Empty;
            RoundTrip(new ORDictionaryKey<string, ORDictionary<Guid, OrderCount>>("nested"), "h");
            RoundTrip(nested, "H");
            nested = nested.SetItem(node, "nested", customMap);
            RoundTrip(nested, "H");
            RoundTrip(nested.Delta!, "Ha");
            RoundTrip(nested.ResetDelta().AddOrUpdate(node, "nested", customMap, valueDeltas: true,
                current => current.SetItem(node, Guid.Empty, new OrderCount(4))).Delta!, "Hu");

            RoundTrip(ORDictionary<string, ORDictionary<bool, GCounter>>.Empty
                .SetItem(node, "nested", ORDictionary<bool, GCounter>.Empty.SetItem(node, true, GCounter.Empty.Increment(node, 2))), "H");
            RoundTrip(ORDictionary<string, LWWDictionary<int, DateTime>>.Empty
                .SetItem(node, "nested", LWWDictionary<int, DateTime>.Empty.SetItem(node, 1, DateTime.UnixEpoch)), "H");
            RoundTrip(ORDictionary<string, PNCounterDictionary<long>>.Empty
                .SetItem(node, "nested", PNCounterDictionary<long>.Empty.Increment(node, 1, 2)), "H");
            RoundTrip(ORDictionary<string, ORMultiValueDictionary<Order, Receipt>>.Empty.SetItem(node, "nested", multi), "H");
        }
        finally
        {
            AppContext.SetSwitch(DynamicLoading, !hadSwitch || previous);
        }
    }

    [Fact(DisplayName = "Should_PreserveOuterElementSlices_When_AThreadRentsAnotherBuffer")]
    public void Should_PreserveOuterElementSlices_When_AThreadRentsAnotherBuffer()
    {
        var order = new Order(42);
        var serializer = Assert.IsAssignableFrom<SerializerV2>(Sys.Serialization.FindSerializerFor(order));
        using var outerLease = ReplicatedDataMessagePackSerializer.ElementBuffer.Rent();
        var outer = outerLease.Buffer;
        var outerElement = outer.Add(serializer, null, order);
        var expected = outerElement.Bytes.ToArray();

        var nestedLease = ReplicatedDataMessagePackSerializer.ElementBuffer.Rent();
        var nested = nestedLease.Buffer;
        using (nestedLease)
        {
            Assert.NotSame(outer, nested);
            nested.Add(serializer, null, new Order(43));
        }
        nestedLease.Dispose();

        using var reusedLease = ReplicatedDataMessagePackSerializer.ElementBuffer.Rent();
        var reused = reusedLease.Buffer;
        Assert.Same(nested, reused);
        var reusedElement = reused.Add(serializer, "order-v1", new Order(44));
        Assert.Equal(0, reusedElement.Offset);
        nestedLease.Dispose();
        Assert.Equal((byte)(MessagePackCode.MinFixArray | 2), reusedElement.Bytes[0]);
        Assert.Equal(expected, outerElement.Bytes.ToArray());
    }

    [Fact(DisplayName = "Should_RejectGeneratedElement_When_SerializerReportsWrongByteCount")]
    public void Should_RejectGeneratedElement_When_SerializerReportsWrongByteCount()
    {
        var system = (ExtendedActorSystem)Sys;
        var elementSerializer = new WrongByteCountSerializer(system);
        system.Serialization.AddSerializer("wrong-byte-count", elementSerializer);
        system.Serialization.AddSerializationMap(typeof(WrongByteCountElement), elementSerializer);
        var register = new LWWRegister<WrongByteCountElement>(
            Cluster.Cluster.Get(Sys).SelfUniqueAddress, new WrongByteCountElement(), 17);
        var serializer = new ReplicatedDataMessagePackSerializer(system);
        var writer = new ArrayBufferWriter<byte>();

        var error = Assert.Throws<SerializationException>(() => serializer.Serialize(register, writer));
        Assert.Equal($"Serializer [{elementSerializer.GetType()}] reported [2] bytes but wrote [1] bytes.", error.Message);
        Assert.Equal(0, writer.WrittenCount);
    }

    [Theory(DisplayName = "Should_SelectAnUnambiguousOwner_When_ResolvingDeclaredMapElements")]
    [InlineData(false, false, OrdersSerializer.Id)]
    [InlineData(true, true, AlternateOrdersSerializer.Id)]
    [InlineData(true, false, null)]
    public async Task Should_SelectAnUnambiguousOwner_When_ResolvingDeclaredMapElements(
        bool competingOwner, bool bindDeclaredType, int? expectedOwner)
    {
        var config = ConfigurationFactory.ParseString("""
            akka.actor.serialization-v2 = on
            akka.actor.serialization-settings.allow-unregistered-types = false
            """).WithFallback(DistributedData.DefaultConfig());
        var setup = ActorSystemSetup.Create(BootstrapSetup.Create().WithConfig(config),
            SerializationSetup.Create(system =>
            {
                var orders = OrdersSerializer.CreateSerializerDetails(system);
                var serializers = ImmutableHashSet.Create(SerializerDetails.Create(orders.Alias, orders.Serializer, [typeof(Order)]));
                if (!competingOwner)
                    return serializers;

                var alternate = AlternateOrdersSerializer.CreateSerializerDetails(system);
                return serializers.Add(SerializerDetails.Create(alternate.Alias, alternate.Serializer,
                    bindDeclaredType ? [typeof(SharedOrderEvent)] : []));
            }));
        var actorSystem = ActorSystem.Create("ddata-type-witness", setup);
        try
        {
            var serialization = actorSystem.Serialization;
            Assert.Equal(OrdersSerializer.Id, serialization.FindSerializerFor(new Order(42)).Identifier);
            if (!competingOwner)
            {
                Assert.Throws<SerializationException>(() => serialization.FindSerializerForType(typeof(OrderEvent)));
                AssertOwner(ORDictionary<string, ORSet<OrderEvent>>.Empty);
            }
            else
            {
                if (bindDeclaredType)
                    Assert.Equal(AlternateOrdersSerializer.Id, serialization.FindSerializerForType(typeof(SharedOrderEvent)).Identifier);
                else
                    Assert.Throws<SerializationException>(() => serialization.FindSerializerForType(typeof(SharedOrderEvent)));
                AssertOwner(ORDictionary<string, ORSet<SharedOrderEvent>>.Empty);
            }

            void AssertOwner<T>(ORDictionary<string, ORSet<T>> map)
            {
                var serializer = serialization.FindSerializerFor(map);
                Assert.Equal(51, serializer.Identifier);
                if (expectedOwner is not { } owner)
                {
                    var error = Assert.Throws<SerializationException>(() => serializer.ToBinary(map));
                    Assert.Contains("requires an unambiguous generated V2 serializer", error.Message);
                    return;
                }

                var bytes = serializer.ToBinary(map);
                Assert.Equal(map, Assert.IsType<ORDictionary<string, ORSet<T>>>(
                    serialization.Deserialize(bytes, 51, "H")));
                var descriptor = ReadField(InflateIfNeeded(bytes), 3);
                Assert.Equal(2, descriptor.ReadArrayHeader());
                Assert.Equal((int)CrdtTypeKind.ORSet, descriptor.ReadInt32());
                Assert.Equal(3, descriptor.ReadArrayHeader());
                Assert.Equal((int)CrdtTypeKind.Generated, descriptor.ReadInt32());
                Assert.Equal(owner, descriptor.ReadInt32());
            }
        }
        finally
        {
            await actorSystem.Terminate().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact(DisplayName = "Should_PreserveBuiltInElements_When_UsingFixedTypeTokens")]
    public void Should_PreserveBuiltInElements_When_UsingFixedTypeTokens()
    {
        var node = Cluster.Cluster.Get(Sys).SelfUniqueAddress;
        var guid = Guid.Parse("62127f42-5825-4bbf-90b4-85be33ef4838");
        RoundTrip(ORSet<Guid>.Empty.Add(node, guid), "C");
        RoundTrip(ORDictionary<Guid, ORSet<bool>>.Empty.SetItem(node, guid, ORSet<bool>.Empty.Add(node, true)), "H");
        RoundTrip(new LWWRegister<bool>(node, true, 1), "E");
        RoundTripScalar(byte.MaxValue);
        RoundTripScalar(sbyte.MinValue);
        RoundTripScalar(short.MinValue);
        RoundTripScalar(ushort.MaxValue);
        RoundTripScalar(int.MinValue);
        RoundTripScalar(uint.MaxValue);
        RoundTripScalar(long.MinValue);
        RoundTripScalar(ulong.MaxValue);
        RoundTripScalar(float.MaxValue);
        RoundTripScalar(double.MaxValue);
        RoundTripScalar('\uD800');
        RoundTripScalar("value");
        RoundTripScalar(guid);
        RoundTripScalar(TimeSpan.MinValue);
        RoundTripScalar(TestActor);
        var actors = GSet<IActorRef>.Empty;
        Assert.Equal(RoundTrip(actors.Add(TestActor).Add(Sys.DeadLetters), "B"),
            RoundTrip(actors.Add(Sys.DeadLetters).Add(TestActor), "B"));
        RoundTripScalar(node.Address);
        RoundTripScalar(node);

        foreach (var kind in new[] { DateTimeKind.Unspecified, DateTimeKind.Utc, DateTimeKind.Local })
            Assert.Equal(kind, RoundTripScalar(new DateTime(638654033123456789, kind)).Kind);
        var instant = new DateTimeOffset(638654033123456789, TimeSpan.FromMinutes(330));
        Assert.True(instant.EqualsExact(RoundTripScalar(instant)));
        const decimal number = -12.3400m;
        Assert.Equal(decimal.GetBits(number), decimal.GetBits(RoundTripScalar(number)));
        RoundTripScalar(new byte[] { 0, 1, 255 });

        T RoundTripScalar<T>(T value)
        {
            var register = new LWWRegister<T>(node, value, 1);
            var serializer = Sys.Serialization.FindSerializerFor(register);
            Assert.Equal(51, serializer.Identifier);
            var bytes = serializer.ToBinary(register);
            var restored = Assert.IsType<LWWRegister<T>>(Sys.Serialization.Deserialize(bytes, 51, "E"));
            Assert.Equal(value, restored.Value);
            Assert.Equal(bytes, serializer.ToBinary(restored));
            return restored.Value;
        }
    }

    [Theory(DisplayName = "Should_RejectInvalidWireInput_When_TheTypeDescriptorCannotBeUsed")]
    [InlineData("serializer", "Unknown CRDT element serializer ID [98765].")]
    [InlineData("manifest", "Unknown CRDT element manifest [missing-v1] for serializer ID [781].")]
    [InlineData("payload", "Decoded CRDT element does not match its descriptor [order-v1].")]
    [InlineData("shape", "CRDT element descriptor must be a leaf. Found [ORSet].")]
    [InlineData("depth", "CRDT type descriptor exceeds maximum depth 3.")]
    public void Should_RejectInvalidWireInput_When_TheTypeDescriptorCannotBeUsed(string fault, string expected)
    {
        var type = new CrdtTypeWire(CrdtTypeKind.Generated, OrdersSerializer.Id, "order-v1");
        var codec = new ReplicatedDataMessagePackCodec((ExtendedActorSystem)Sys);
        var elements = new CrdtElementsWire(type, []);
        var dots = Array.Empty<VersionVector>();

        switch (fault)
        {
            case "serializer": elements = elements with { Type = type with { SerializerId = 98765 } }; break;
            case "manifest": elements = elements with { Type = type with { Manifest = "missing-v1" } }; break;
            case "payload":
                var receipt = new Receipt(42);
                var serializer = Sys.Serialization.FindSerializerFor(receipt);
                Assert.Equal(OrdersSerializer.Id, serializer.Identifier);
                var payload = new ArrayBufferWriter<byte>();
                var writer = new MessagePackWriter(payload);
                writer.WriteArrayHeader(2);
                writer.Write("receipt-v1");
                writer.WriteRaw(serializer.ToBinary(receipt));
                writer.Flush();
                elements = elements with { Elements = [new CrdtElementWire.Encoded(new ReadOnlySequence<byte>(payload.WrittenMemory))] };
                dots = [VersionVector.Empty];
                break;
            case "shape":
                elements = elements with { Type = new CrdtTypeWire(CrdtTypeKind.ORSet, Element: type) };
                break;
            case "depth":
                elements = elements with
                {
                    Type = new CrdtTypeWire(CrdtTypeKind.ORSet,
                        Element: new CrdtTypeWire(CrdtTypeKind.ORSet,
                            Element: new CrdtTypeWire(CrdtTypeKind.ORSet, Element: type)))
                };
                break;
        }

        var bytes = codec.ToBinary(new CrdtORSetAddWire(new CrdtORSetWire(elements, VersionVector.Empty, dots)));
        var error = Assert.Throws<SerializationException>(() => Sys.Serialization.Deserialize(bytes, 51, "Ca"));
        Assert.Equal(expected, error.Message);
        Output?.WriteLine(error.Message);
    }

    [Theory(DisplayName = "Should_ThrowSerializationException_When_AWirePayloadIsMalformed")]
    [InlineData(51, "F", "duplicate counter node")]
    [InlineData(51, "L", "duplicate vector node")]
    [InlineData(51, "C", "truncated set")]
    [InlineData(51, "H", "invalid map")]
    [InlineData(51, "E", "invalid register value")]
    [InlineData(51, "c", "invalid key")]
    [InlineData(51, "h", "generated non-CRDT value")]
    [InlineData(51, "h", "nested map inside nested map")]
    [InlineData(52, "N", "invalid gossip")]
    [InlineData(52, "B", "wrong key type")]
    [InlineData(52, "B", "wrong data type")]
    [InlineData(52, "P", "invalid pruning ticks")]
    [InlineData(52, "P", "duplicate pruning node")]
    public void Should_ThrowSerializationException_When_AWirePayloadIsMalformed(int id, string manifest, string fault)
    {
        var node = Cluster.Cluster.Get(Sys).SelfUniqueAddress;
        var codec = new ReplicatedDataMessagePackCodec((ExtendedActorSystem)Sys);
        var counter = GCounter.Empty.Increment(node, 1);
        var counterReader = new MessagePackReader(codec.ToBinary(counter));
        counterReader.ReadMapHeader();
        var encodedNode = counterReader.ReadRaw();
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);

        switch (fault)
        {
            case "duplicate counter node":
            case "duplicate vector node":
                writer.WriteMapHeader(2);
                writer.WriteRaw(encodedNode);
                writer.Write(1);
                writer.WriteRaw(encodedNode);
                writer.Write(1);
                break;
            case "truncated set":
                writer.WriteArrayHeader(5);
                break;
            case "invalid map":
            case "invalid key":
            case "invalid gossip":
                writer.WriteMapHeader(1);
                writer.Write(1);
                writer.Write(true);
                break;
            case "invalid register value":
                writer.WriteRaw(codec.ToBinary(new CrdtRegisterWire(new(CrdtTypeKind.Int32),
                    new CrdtElementWire.Scalar(ulong.MaxValue), node, 1)));
                break;
            case "generated non-CRDT value":
                writer.WriteRaw(codec.ToBinary(new CrdtDictionaryKeyWire("map", new(CrdtTypeKind.String),
                    new(CrdtTypeKind.Generated, OrdersSerializer.Id, "order-v1"))));
                break;
            case "nested map inside nested map":
                var key = new CrdtTypeWire(CrdtTypeKind.String);
                var nestedMap = new CrdtTypeWire(CrdtTypeKind.ORDictionary, Key: key, Element: new(CrdtTypeKind.GCounter));
                writer.WriteRaw(codec.ToBinary(new CrdtDictionaryKeyWire("map", key, nestedMap with { Element = nestedMap })));
                break;
            case "wrong key type":
            case "wrong data type":
                writer.WriteMapHeader(2);
                writer.Write(1);
                WriteEnvelope(ref writer, fault == "wrong key type" ? counter : new GCounterKey("count"));
                writer.Write(3);
                WriteEnvelope(ref writer, fault == "wrong data type" ? new GCounterKey("count") : counter);
                break;
            case "invalid pruning ticks":
            case "duplicate pruning node":
                writer.WriteMapHeader(2);
                writer.Write(1);
                WriteEnvelope(ref writer, counter);
                writer.Write(2);
                var count = fault == "duplicate pruning node" ? 2 : 1;
                writer.WriteMapHeader(count);
                for (var i = 0; i < count; i++)
                {
                    writer.WriteRaw(encodedNode);
                    writer.WriteArrayHeader(2);
                    writer.Write(0);
                    writer.Write(count == 1 ? -1 : 0);
                }
                break;
        }

        writer.Flush();
        var bytes = buffer.WrittenSpan.ToArray();
        Assert.Throws<SerializationException>(() => Sys.Serialization.Deserialize(bytes, id, manifest));
        if (id == 52)
        {
            var serializer = Assert.IsType<ReplicatorMessagePackSerializer>(
                Sys.Serialization.FindSerializerFor(new DataEnvelope(counter)));
            Assert.Throws<SerializationException>(() => serializer.Deserialize(new ReadOnlySequence<byte>(bytes),
                new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(manifest))));
        }

        void WriteEnvelope(ref MessagePackWriter dest, object data)
        {
            var serializer = Sys.Serialization.FindSerializerFor(data);
            dest.WriteMapHeader(3);
            dest.Write(1);
            dest.Write(serializer.Identifier);
            dest.Write(2);
            dest.Write(Akka.Serialization.Serialization.ManifestFor(serializer, data));
            dest.Write(3);
            dest.Write(serializer.ToBinary(data));
        }
    }

    [Theory(DisplayName = "Should_RejectUnownedTypes_When_WritingSetsKeysOrDictionaries")]
    [InlineData(true)]
    [InlineData(false)]
    public void Should_RejectUnownedTypes_When_WritingSetsKeysOrDictionaries(bool dynamicLoading)
    {
        var hadSwitch = AppContext.TryGetSwitch(DynamicLoading, out var previous);
        try
        {
            AppContext.SetSwitch(DynamicLoading, dynamicLoading);
            var codec = new ReplicatedDataMessagePackSerializer((ExtendedActorSystem)Sys);
            foreach (var value in new object[] { ORSet<object>.Empty, GSet<object>.Empty, new ORSetKey<object>("unowned") })
            {
                var writer = new ArrayBufferWriter<byte>();
                Assert.Throws<SerializationException>(() => codec.Serialize(value, writer));
                Assert.Equal(0, writer.WrittenCount);
            }

            var node = Cluster.Cluster.Get(Sys).SelfUniqueAddress;
            var map = ORDictionary<string, UnregisteredCount>.Empty.SetItem(node, "count", new UnregisteredCount(3));
            var mapWriter = new ArrayBufferWriter<byte>();
            var error = Assert.Throws<SerializationException>(() => codec.Serialize(map, mapWriter));
            Assert.Contains("Unsupported CRDT dictionary value type", error.Message);
            Assert.Contains("A custom CRDT requires an unambiguous generated V2 serializer.", error.Message);
            Assert.Equal(0, mapWriter.WrittenCount);
        }
        finally
        {
            AppContext.SetSwitch(DynamicLoading, !hadSwitch || previous);
        }
    }

    [Theory(DisplayName = "Should_RejectPayload_When_TotalInflatedBytesExceedTheLimit")]
    [InlineData(false)]
    [InlineData(true)]
    public void Should_RejectPayload_When_TotalInflatedBytesExceedTheLimit(bool nested)
    {
        var node = Cluster.Cluster.Get(Sys).SelfUniqueAddress;
        var map = ORDictionary<int, ORSet<string>>.Empty;
        var largeValue = new string('x', 6 * 1024 * 1024);
        // At 32 entries the dictionary writes each set in its own deflate block.
        // Each block is within budget, but inflating three of them exceeds it.
        for (var i = 0; i < (nested ? 32 : 3); i++)
            map = map.SetItem(node, i, ORSet<string>.Empty.Add(node, i < 3 ? largeValue : "small"));

        var serializer = Sys.Serialization.FindSerializerFor(map);
        var bytes = serializer.ToBinary(map);
        Assert.True(bytes.Length < 64 * 1024);
        var error = Assert.Throws<SerializationException>(() => Sys.Serialization.Deserialize(bytes, 51, "H"));
        Assert.Contains("decompression exceeded", error.Message);
        RoundTrip(ORDictionary<int, ORSet<string>>.Empty, "H");
    }

    [Fact(DisplayName = "Should_ReplicateGeneratedORSetAndDictionary_When_TwoV2ClusterNodesJoin")]
    public async Task Should_ReplicateGeneratedORSetAndDictionary_When_TwoV2ClusterNodesJoin()
    {
        var peer = ActorSystem.Create(Sys.Name, CreateSetup());
        InitializeLogger(peer);
        try
        {
            var localCluster = Cluster.Cluster.Get(Sys);
            var peerCluster = Cluster.Cluster.Get(peer);
            var localReplicator = DistributedData.Get(Sys).Replicator;
            var peerReplicator = DistributedData.Get(peer).Replicator;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));

            await localCluster.JoinAsync(localCluster.SelfAddress, deadline.Token);
            await peerCluster.JoinAsync(localCluster.SelfAddress, deadline.Token);
            await AwaitAssertAsync(() =>
            {
                Assert.Equal(2, localCluster.State.Members.Count(member => member.Status == MemberStatus.Up));
                Assert.Equal(2, peerCluster.State.Members.Count(member => member.Status == MemberStatus.Up));
            }, TimeSpan.FromSeconds(10));

            var order = new Order(42);
            Assert.Equal(52, Sys.Serialization.FindSerializerFor(new DataEnvelope(ORSet<Order>.Empty)).Identifier);
            await localReplicator.Ask<UpdateSuccess>(
                Dsl.Update(Orders, ORSet<Order>.Empty, WriteLocal.Instance, set => set.Add(localCluster, order)), deadline.Token);
            await localReplicator.Ask<UpdateSuccess>(Dsl.Update(OrderMap, ORDictionary<string, ORSet<Order>>.Empty,
                WriteLocal.Instance, map => map.SetItem(localCluster, "first", ORSet<Order>.Empty.Add(localCluster, order))), deadline.Token);

            // Gossip runs once an hour. This tick is the Replicator's normal delta sender.
            localReplicator.Tell(DeltaPropagationTick.Instance);
            await AwaitAssertAsync(async () =>
            {
                var setReply = await peerReplicator.Ask<IGetResponse>(Dsl.Get(Orders, ReadLocal.Instance), deadline.Token);
                Assert.Contains(order, Assert.IsType<GetSuccess>(setReply).Get(Orders).Elements);
                var mapReply = await peerReplicator.Ask<IGetResponse>(Dsl.Get(OrderMap, ReadLocal.Instance), deadline.Token);
                Assert.Contains(order, Assert.IsType<GetSuccess>(mapReply).Get(OrderMap).Entries["first"].Elements);
            }, TimeSpan.FromSeconds(10));

            var unsupported = new ORSetKey<object>("unowned");
            var gossipOnly = new LWWRegisterKey<bool>("gossip-only");
            await localReplicator.Ask<UpdateSuccess>(
                Dsl.Update(gossipOnly, new LWWRegister<bool>(localCluster.SelfUniqueAddress, true, 1),
                    WriteLocal.Instance, register => register), deadline.Token);

            await EventFilter.Error(start: "Dropping unserializable DistributedData for key [unowned]").ExpectAsync(1, async () =>
            {
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    var failure = await localReplicator.Ask<ModifyFailure>(Dsl.Update(unsupported, ORSet<object>.Empty,
                        WriteLocal.Instance, set => set.Add(localCluster, new object())), deadline.Token);
                    Assert.Contains("requires an unambiguous generated V2 serializer", failure.ErrorMessage);
                    localReplicator.Tell(GossipTick.Instance);
                }

                Assert.IsType<NotFound>(await localReplicator.Ask<IGetResponse>(Dsl.Get(unsupported, ReadLocal.Instance), deadline.Token));
                var local = await localReplicator.Ask<GetSuccess>(Dsl.Get(Orders, ReadLocal.Instance), deadline.Token);
                Assert.Contains(order, local.Get(Orders).Elements);
                await AwaitAssertAsync(async () =>
                {
                    localReplicator.Tell(GossipTick.Instance);
                    var remote = await peerReplicator.Ask<IGetResponse>(Dsl.Get(gossipOnly, ReadLocal.Instance), deadline.Token);
                    Assert.True(Assert.IsType<GetSuccess>(remote).Get(gossipOnly).Value);
                }, TimeSpan.FromSeconds(10));
            });
        }
        finally
        {
            await peer.Terminate().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private byte[] RoundTrip(object original, string manifest)
    {
        var serializer = Sys.Serialization.FindSerializerFor(original);
        Assert.Equal(51, serializer.Identifier);
        Assert.Equal(manifest, serializer.Manifest(original));
        var bytes = serializer.ToBinary(original);
        var restored = Sys.Serialization.Deserialize(bytes, 51, manifest);
        Assert.IsType(original.GetType(), restored);
        Assert.Equal(original, restored);

        bytes = InflateIfNeeded(bytes);
        var text = Encoding.UTF8.GetString(bytes);
        foreach (var type in new[] { typeof(Order), typeof(Receipt), typeof(OrderCount), typeof(ORSet<Order>) })
            Assert.DoesNotContain(type.FullName!, text, StringComparison.Ordinal);
        return bytes;
    }

    private static byte[] InflateIfNeeded(byte[] bytes)
    {
        if (bytes is not [0x1f, 0x8b, ..])
            return bytes;
        using var frame = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
        using var raw = new MemoryStream();
        frame.CopyTo(raw);
        return raw.ToArray();
    }

    private static void AssertWitness(byte[] bytes, string typeManifest, string crdtManifest)
    {
        var reader = crdtManifest is "E" or "Ca" ? ReadField(bytes, 1) : new MessagePackReader(bytes);
        if (crdtManifest is "C" or "Ca")
            Assert.Equal(5, reader.ReadArrayHeader()); // Descriptor, node table, vector, elements and dots.
        AssertWitness(ref reader, typeManifest);
    }

    private static void AssertMapWitness(byte[] bytes)
    {
        var reader = ReadField(bytes, 3);
        Assert.Equal(2, reader.ReadArrayHeader());
        Assert.Equal((int)CrdtTypeKind.ORSet, reader.ReadInt32());
        AssertWitness(ref reader, "order-v1");
    }

    private static void AssertWitness(ref MessagePackReader reader, string manifest)
    {
        Assert.Equal(3, reader.ReadArrayHeader());
        Assert.Equal((int)CrdtTypeKind.Generated, reader.ReadInt32());
        Assert.Equal(OrdersSerializer.Id, reader.ReadInt32());
        Assert.Equal(manifest, reader.ReadString());
    }

    private static MessagePackReader ReadField(byte[] bytes, params int[] path)
    {
        var reader = new MessagePackReader(new ReadOnlySequence<byte>(bytes));
        foreach (var field in path)
        {
            var count = reader.ReadMapHeader();
            var found = false;
            for (var index = 0; index < count; index++)
            {
                if (reader.ReadInt32() == field)
                {
                    found = true;
                    break;
                }

                reader.Skip();
            }

            Assert.True(found, $"Expected MessagePack field [{field}].");
        }

        return reader;
    }

    private static ActorSystemSetup CreateSetup()
    {
        var config = ConfigurationFactory.ParseString("""
            akka.cluster.distributed-data.gossip-interval = 1 h
            akka.actor.provider = cluster
            akka.actor.serialization-v2 = on
            akka.remote.dot-netty.tcp.hostname = "127.0.0.1"
            akka.remote.dot-netty.tcp.port = 0
            """).WithFallback(DistributedData.DefaultConfig()).WithFallback(AkkaSpecConfig);
        return ActorSystemSetup.Create(BootstrapSetup.Create().WithConfig(config),
            SerializationSetup.Create(system => ImmutableHashSet.Create(OrdersSerializer.CreateSerializerDetails(system))));
    }

    private sealed record UnregisteredCount(int Count) : IReplicatedData<UnregisteredCount>
    {
        public UnregisteredCount Merge(UnregisteredCount other) => new(Math.Max(Count, other.Count));

        IReplicatedData IReplicatedData.Merge(IReplicatedData other) => Merge((UnregisteredCount)other);
    }

    private sealed record WrongByteCountElement;

    private sealed class WrongByteCountSerializer(ExtendedActorSystem system) : AkkaSerializer(system)
    {
        private const string ElementManifest = "wrong-byte-count-v1";

        public override int Identifier => 783;

        public override string Manifest(object obj) => ElementManifest;

        public override bool TryGetTypeManifest(Type type, out string manifest)
        {
            var matches = type == typeof(WrongByteCountElement);
            manifest = matches ? ElementManifest : string.Empty;
            return matches;
        }

        public override bool TryVisitType<TResult>(string manifest, ITypeVisitor<TResult> visitor, out TResult result)
        {
            var matches = manifest == ElementManifest;
            result = matches ? visitor.Visit<WrongByteCountElement>() : default!;
            return matches;
        }

        public override int Serialize(object obj, IBufferWriter<byte> writer)
        {
            writer.GetSpan(1)[0] = MessagePackCode.Nil;
            writer.Advance(1);
            return 2;
        }

        public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest)
            => throw new NotSupportedException();
    }
}
