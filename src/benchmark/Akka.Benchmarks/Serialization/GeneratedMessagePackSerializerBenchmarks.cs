//-----------------------------------------------------------------------
// <copyright file="GeneratedMessagePackSerializerBenchmarks.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.Serialization;
using System.Text;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Dsl;
using Akka.Actor.Setup;
using Akka.Benchmarks.Configurations;
using Akka.Serialization;
using Akka.Serialization.V2;
using BenchmarkDotNet.Attributes;
using MessagePack;
using SerializerFoundation;

namespace Akka.Benchmarks.Serialization;

[MemoryDiagnoser]
[Config(typeof(MicroBenchmarkConfig))]
public class GeneratedMessagePackSerializerBenchmarks
{
    private ExtendedActorSystem _generatedSystem = null!;
    private ExtendedActorSystem _jsonSystem = null!;
    private SubmitOrder _message = null!;
    private SubmitOrder _remoteRefMessage = null!;
    private SerializerV2 _orderSerializerV2 = null!;
    private PooledPayloadWriter _arteryShapedWriter = null!;
    private Serializer _generatedSerializer = null!;
    private Serializer _envelopeSerializer = null!;
    private Serializer _jsonSerializer = null!;
    private CustomBenchmarkPayload _customPayload = null!;
    private CustomSubmitOrderPayload _customMessagePayload = null!;
    private BenchmarkEnvelope _generatedPayloadEnvelope = null!;
    private BenchmarkEnvelope _customPayloadEnvelope = null!;
    private BenchmarkOuterEnvelope _generatedNestedEnvelope = null!;
    private BenchmarkOuterEnvelope _customNestedEnvelope = null!;
    private BenchmarkOuterEnvelope _customSameShapeNestedEnvelope = null!;
    private byte[] _generatedBytes = null!;
    private byte[] _generatedPayloadEnvelopeBytes = null!;
    private byte[] _customPayloadEnvelopeBytes = null!;
    private byte[] _generatedNestedEnvelopeBytes = null!;
    private byte[] _customNestedEnvelopeBytes = null!;
    private byte[] _customSameShapeNestedEnvelopeBytes = null!;
    private byte[] _jsonBytes = null!;
    private string _generatedManifest = null!;
    private string _envelopeManifest = null!;
    private string _nestedEnvelopeManifest = null!;
    private string _jsonManifest = null!;
    private OrderBenchmarkSerializer _collectionSerializer = null!;
    private BenchmarkReadOnlyList _collectionList = null!;
    private BenchmarkReadOnlyList _collectionArray = null!;
    private ArrayBufferWriter<byte> _collectionWriter = null!;
    private PooledPayloadWriter _pooledCollectionWriter = null!;
    private PooledPayloadWriter _envelopeWriter = null!;
    private SerializerV2 _envelopeSerializerV2 = null!;
    private BenchmarkInnerEnvelope _singleLevelEnvelope = null!;
    private OpaqueBufferWriter _opaqueCollectionWriter = null!;

    [GlobalSetup]
    public void Setup()
    {
        var generatedSetup = ActorSystemSetup.Create(Akka.Serialization.SerializationSetup.Create(system =>
        {
            var order = OrderBenchmarkSerializer.CreateSerializerDetails(system);
            var envelope = EnvelopeBenchmarkSerializer.CreateSerializerDetails(system);
            var custom = SerializerDetails.Create(
                "custom-protobuf-benchmark",
                new CustomBenchmarkPayloadSerializer(system),
                ImmutableHashSet.Create<Type>(typeof(CustomBenchmarkPayload), typeof(CustomSubmitOrderPayload)));
            return ImmutableHashSet.Create(order, envelope, custom);
        }));
        _generatedSystem = (ExtendedActorSystem)ActorSystem.Create("generated-messagepack-bench", generatedSetup);
        _jsonSystem = (ExtendedActorSystem)ActorSystem.Create("json-messagepack-bench",
            "akka.actor.serialization-settings.allow-unregistered-types = on");

        var replyTo = _generatedSystem.ActorOf(act => act.ReceiveAny((message, context) => context.Sender.Tell(message)), "replyTo");
        _message = new SubmitOrder(
            "order-12345",
            Guid.Parse("964e7a77-4112-4f75-8fa4-5a2d8af546bb"),
            12500042L,
            true,
            1337.42m,
            DateTimeOffset.FromUnixTimeMilliseconds(1_735_689_600_000),
            OrderPriority.High,
            replyTo);
        _customPayload = new CustomBenchmarkPayload("custom-payload-12345", 1337);
        _customMessagePayload = new CustomSubmitOrderPayload(
            _message.OrderId,
            _message.CustomerId,
            _message.SequenceNr,
            _message.Expedited,
            _message.Total,
            _message.CreatedAt,
            _message.Priority,
            _message.ReplyTo);

        _generatedSerializer = _generatedSystem.Serialization.FindSerializerFor(_message);
        _orderSerializerV2 = (SerializerV2)_generatedSerializer;
        _arteryShapedWriter = new PooledPayloadWriter(4096);
        _remoteRefMessage = _message with { ReplyTo = new RemoteLookingActorRef(_generatedSystem.Provider) };
        _envelopeSerializer = _generatedSystem.Serialization.FindSerializerFor(new BenchmarkEnvelope(
            "probe",
            new BenchmarkSerializedPayload(_generatedSerializer.Identifier, string.Empty, Array.Empty<byte>())));
        _jsonSerializer = _jsonSystem.Serialization.FindSerializerFor(_message);
        _generatedManifest = Akka.Serialization.Serialization.ManifestFor(_generatedSerializer, _message);
        _envelopeManifest = "benchmark-envelope-v1";
        _nestedEnvelopeManifest = "benchmark-outer-envelope-v1";
        _jsonManifest = Akka.Serialization.Serialization.ManifestFor(_jsonSerializer, _message);
        _generatedBytes = _generatedSystem.Serialization.Serialize(_message);
        _jsonBytes = _jsonSystem.Serialization.Serialize(_message);
        _generatedPayloadEnvelope = new BenchmarkEnvelope("generated-v2", CapturePayloadUsingV2BufferWhenAvailable(_generatedSystem, _message));
        _customPayloadEnvelope = new BenchmarkEnvelope("custom-v1", CapturePayloadUsingV2BufferWhenAvailable(_generatedSystem, _customPayload));
        _generatedNestedEnvelope = new BenchmarkOuterEnvelope("outer-generated", new BenchmarkInnerEnvelope("inner-generated", _message));
        _customNestedEnvelope = new BenchmarkOuterEnvelope("outer-custom", new BenchmarkInnerEnvelope("inner-custom", _customPayload));
        _customSameShapeNestedEnvelope = new BenchmarkOuterEnvelope("outer-custom-same-shape", new BenchmarkInnerEnvelope("inner-custom-same-shape", _customMessagePayload));
        _generatedPayloadEnvelopeBytes = _generatedSystem.Serialization.Serialize(_generatedPayloadEnvelope);
        _customPayloadEnvelopeBytes = _generatedSystem.Serialization.Serialize(_customPayloadEnvelope);
        _generatedNestedEnvelopeBytes = _generatedSystem.Serialization.Serialize(_generatedNestedEnvelope);
        _customNestedEnvelopeBytes = _generatedSystem.Serialization.Serialize(_customNestedEnvelope);
        _customSameShapeNestedEnvelopeBytes = _generatedSystem.Serialization.Serialize(_customSameShapeNestedEnvelope);

        if (_generatedSerializer is not OrderBenchmarkSerializer)
            throw new InvalidOperationException($"Expected generated order serializer, got [{_generatedSerializer.GetType()}].");
        if (_envelopeSerializer is not EnvelopeBenchmarkSerializer)
            throw new InvalidOperationException($"Expected generated envelope serializer, got [{_envelopeSerializer.GetType()}].");

        _collectionSerializer = (OrderBenchmarkSerializer)_generatedSerializer;
        var readings = new BenchmarkCollectionReading[8];
        for (var i = 0; i < readings.Length; i++)
            readings[i] = new BenchmarkCollectionReading($"sensor-{i}", i + 0.5, 1_700_000_000_000L + i);
        _collectionList = new BenchmarkReadOnlyList(new List<BenchmarkCollectionReading>(readings));
        _collectionArray = new BenchmarkReadOnlyList(readings);
        _collectionWriter = new ArrayBufferWriter<byte>(4096);
        _pooledCollectionWriter = new PooledPayloadWriter(4096);
        _opaqueCollectionWriter = new OpaqueBufferWriter(_collectionWriter);
        _envelopeWriter = new PooledPayloadWriter(4096);
        _envelopeSerializerV2 = (SerializerV2)_envelopeSerializer;
        _singleLevelEnvelope = new BenchmarkInnerEnvelope("single-generated", _message);
        var listBytes = _collectionSerializer.ToBinary(_collectionList);
        var arrayBytes = _collectionSerializer.ToBinary(_collectionArray);
        if (!listBytes.AsSpan().SequenceEqual(arrayBytes)
            || _collectionSerializer.SizeHint(_collectionList) != listBytes.Length
            || _collectionSerializer.SizeHint(_collectionArray) != arrayBytes.Length)
            throw new InvalidOperationException("Collection benchmark representations must have identical bytes and exact size hints.");

        // Artery appends payload bytes after a header: the reported count must exclude that prefix.
        _pooledCollectionWriter.GetSpan(1)[0] = 0xa5;
        _pooledCollectionWriter.Advance(1);
        var written = _collectionSerializer.Serialize(_collectionList, _pooledCollectionWriter);
        if (written != listBytes.Length || _pooledCollectionWriter.WrittenCount != listBytes.Length + 1
            || _pooledCollectionWriter.WrittenSpan[0] != 0xa5 || !_pooledCollectionWriter.WrittenSpan.Slice(1).SequenceEqual(listBytes))
            throw new InvalidOperationException("Pooled writer must preserve its prefix, payload bytes and relative count.");
        _pooledCollectionWriter.Reset();

        _collectionWriter.GetSpan(1)[0] = 0xa5;
        _collectionWriter.Advance(1);
        var opaqueWritten = _collectionSerializer.Serialize(_collectionList, _opaqueCollectionWriter);
        if (opaqueWritten != listBytes.Length || _collectionWriter.WrittenCount != listBytes.Length + 1
            || _collectionWriter.WrittenSpan[0] != 0xa5 || !_collectionWriter.WrittenSpan.Slice(1).SequenceEqual(listBytes))
            throw new InvalidOperationException("Opaque writer must preserve its prefix, payload bytes and relative count.");
        _collectionWriter.ResetWrittenCount();

        Console.WriteLine($"Generated MessagePack payload size: {_generatedBytes.Length} bytes");
        Console.WriteLine($"Generated envelope with generated payload size: {_generatedPayloadEnvelopeBytes.Length} bytes");
        Console.WriteLine($"Generated envelope with custom payload size: {_customPayloadEnvelopeBytes.Length} bytes");
        Console.WriteLine($"Nested generated envelope with generated payload size: {_generatedNestedEnvelopeBytes.Length} bytes");
        Console.WriteLine($"Nested generated envelope with custom payload size: {_customNestedEnvelopeBytes.Length} bytes");
        Console.WriteLine($"Nested generated envelope with custom same-shape payload size: {_customSameShapeNestedEnvelopeBytes.Length} bytes");
        Console.WriteLine($"Newtonsoft JSON payload size: {_jsonBytes.Length} bytes");
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        _pooledCollectionWriter.Dispose();
        _arteryShapedWriter.Dispose();
        _envelopeWriter.Dispose();
        await Task.WhenAll(_generatedSystem.Terminate(), _jsonSystem.Terminate());
    }

    // One IActorRef field holding a remote-looking ref: SizeHint must not build the path string.
    [Benchmark]
    public int ActorRefField_SizeHint() => _orderSerializerV2.SizeHint(_remoteRefMessage);

    // Artery-shaped send: SizeHint to size the buffer, then Serialize into a reused writer.
    [Benchmark]
    public int ActorRefField_SizeHint_then_write()
    {
        var hint = _orderSerializerV2.SizeHint(_remoteRefMessage);
        _arteryShapedWriter.Reset();
        return hint + _orderSerializerV2.Serialize(_remoteRefMessage, _arteryShapedWriter);
    }

    [Benchmark]
    public byte[] Generated_MessagePack_serialize()
    {
        return _generatedSystem.Serialization.Serialize(_message);
    }

    // The same eight nested readings are held behind IReadOnlyList in both cases. Construction
    // and writer capacity are outside measurement; these isolate generated traversal allocations.
    [Benchmark]
    public int ReadOnlyList_ListWrite()
    {
        _collectionWriter.ResetWrittenCount();
        return _collectionSerializer.Serialize(_collectionList, _collectionWriter);
    }

    [Benchmark]
    public int ReadOnlyList_ListSizeHint() => _collectionSerializer.SizeHint(_collectionList);

    [Benchmark]
    public int ReadOnlyList_ArrayWrite()
    {
        _collectionWriter.ResetWrittenCount();
        return _collectionSerializer.Serialize(_collectionArray, _collectionWriter);
    }

    [Benchmark]
    public int ReadOnlyList_ArraySizeHint() => _collectionSerializer.SizeHint(_collectionArray);

    // Reuse both known writer types so allocation results isolate the counting wrapper.
    [Benchmark]
    public int ReadOnlyList_PooledWrite()
    {
        _pooledCollectionWriter.Reset();
        return _collectionSerializer.Serialize(_collectionList, _pooledCollectionWriter);
    }

    [Benchmark]
    public int ReadOnlyList_OpaqueWrite()
    {
        _collectionWriter.ResetWrittenCount();
        return _collectionSerializer.Serialize(_collectionList, _opaqueCollectionWriter);
    }

    // Allocate this adapter once during setup. Its runtime type hides the reusable array writer
    // so serialization exercises the IBufferWriter fallback without per-invocation adapter churn.
    private sealed class OpaqueBufferWriter : IBufferWriter<byte>
    {
        private readonly IBufferWriter<byte> _inner;

        public OpaqueBufferWriter(IBufferWriter<byte> inner) => _inner = inner;

        public void Advance(int count) => _inner.Advance(count);

        public Memory<byte> GetMemory(int sizeHint = 0) => _inner.GetMemory(sizeHint);

        public Span<byte> GetSpan(int sizeHint = 0) => _inner.GetSpan(sizeHint);
    }

    [Benchmark]
    public object Generated_MessagePack_deserialize()
    {
        return _generatedSystem.Serialization.Deserialize(_generatedBytes, _generatedSerializer.Identifier, _generatedManifest);
    }

    [Benchmark]
    public byte[] Envelope_generated_payload_capture_ToBinary_serialize()
    {
        var envelope = new BenchmarkEnvelope("generated-v2", CapturePayloadUsingToBinary(_generatedSystem, _message));
        return _generatedSystem.Serialization.Serialize(envelope);
    }

    [Benchmark]
    public byte[] Envelope_generated_payload_capture_V2Buffer_serialize()
    {
        var envelope = new BenchmarkEnvelope("generated-v2", CapturePayloadUsingV2BufferWhenAvailable(_generatedSystem, _message));
        return _generatedSystem.Serialization.Serialize(envelope);
    }

    [Benchmark]
    public byte[] Envelope_generated_payload_precaptured_serialize()
    {
        return _generatedSystem.Serialization.Serialize(_generatedPayloadEnvelope);
    }

    [Benchmark]
    public object Envelope_generated_payload_deserialize_and_recover()
    {
        var envelope = (BenchmarkEnvelope)_generatedSystem.Serialization.Deserialize(
            _generatedPayloadEnvelopeBytes,
            _envelopeSerializer.Identifier,
            _envelopeManifest);
        return RecoverPayload(_generatedSystem, envelope.Payload);
    }

    [Benchmark]
    public byte[] Envelope_custom_payload_capture_ToBinary_serialize()
    {
        var envelope = new BenchmarkEnvelope("custom-v1", CapturePayloadUsingToBinary(_generatedSystem, _customPayload));
        return _generatedSystem.Serialization.Serialize(envelope);
    }

    [Benchmark]
    public byte[] Envelope_custom_payload_capture_V2Buffer_serialize()
    {
        var envelope = new BenchmarkEnvelope("custom-v1", CapturePayloadUsingV2BufferWhenAvailable(_generatedSystem, _customPayload));
        return _generatedSystem.Serialization.Serialize(envelope);
    }

    [Benchmark]
    public byte[] Envelope_custom_payload_precaptured_serialize()
    {
        return _generatedSystem.Serialization.Serialize(_customPayloadEnvelope);
    }

    [Benchmark]
    public object Envelope_custom_payload_deserialize_and_recover()
    {
        var envelope = (BenchmarkEnvelope)_generatedSystem.Serialization.Deserialize(
            _customPayloadEnvelopeBytes,
            _envelopeSerializer.Identifier,
            _envelopeManifest);
        return RecoverPayload(_generatedSystem, envelope.Payload);
    }

    [Benchmark]
    public byte[] NestedEnvelope_generated_payload_serialize()
    {
        return _generatedSystem.Serialization.Serialize(_generatedNestedEnvelope);
    }

    // Artery-style write: a reused PooledPayloadWriter, no result array. The object field forces
    // one envelope-payload write (single level) or a re-entrant one (outer envelope holding an inner envelope).
    [Benchmark]
    public int Envelope_object_field_buffer_write()
    {
        _envelopeWriter.Reset();
        return _envelopeSerializerV2.Serialize(_singleLevelEnvelope, _envelopeWriter);
    }

    [Benchmark]
    public int NestedEnvelope_generated_payload_buffer_write()
    {
        _envelopeWriter.Reset();
        return _envelopeSerializerV2.Serialize(_generatedNestedEnvelope, _envelopeWriter);
    }

    // Read from a ReadOnlySequence through the serializer's Deserialize(ReadOnlySequence<byte>, string) overload, with no
    // byte[] copy and no serializer-id lookup.
    [Benchmark]
    public object NestedEnvelope_generated_payload_sequence_read()
    {
        var envelope = (BenchmarkOuterEnvelope)_envelopeSerializerV2.Deserialize(
            new ReadOnlySequence<byte>(_generatedNestedEnvelopeBytes),
            _nestedEnvelopeManifest);
        return ((BenchmarkInnerEnvelope)envelope.Inner).Payload;
    }

    [Benchmark]
    public object NestedEnvelope_generated_payload_deserialize_and_recover()
    {
        var envelope = (BenchmarkOuterEnvelope)_generatedSystem.Serialization.Deserialize(
            _generatedNestedEnvelopeBytes,
            _envelopeSerializer.Identifier,
            _nestedEnvelopeManifest);
        return ((BenchmarkInnerEnvelope)envelope.Inner).Payload;
    }

    [Benchmark]
    public byte[] NestedEnvelope_custom_payload_serialize()
    {
        return _generatedSystem.Serialization.Serialize(_customNestedEnvelope);
    }

    [Benchmark]
    public object NestedEnvelope_custom_payload_deserialize_and_recover()
    {
        var envelope = (BenchmarkOuterEnvelope)_generatedSystem.Serialization.Deserialize(
            _customNestedEnvelopeBytes,
            _envelopeSerializer.Identifier,
            _nestedEnvelopeManifest);
        return ((BenchmarkInnerEnvelope)envelope.Inner).Payload;
    }

    [Benchmark]
    public byte[] NestedEnvelope_custom_same_shape_payload_serialize()
    {
        return _generatedSystem.Serialization.Serialize(_customSameShapeNestedEnvelope);
    }

    [Benchmark]
    public object NestedEnvelope_custom_same_shape_payload_deserialize_and_recover()
    {
        var envelope = (BenchmarkOuterEnvelope)_generatedSystem.Serialization.Deserialize(
            _customSameShapeNestedEnvelopeBytes,
            _envelopeSerializer.Identifier,
            _nestedEnvelopeManifest);
        return ((BenchmarkInnerEnvelope)envelope.Inner).Payload;
    }

    [Benchmark(Baseline = true)]
    public byte[] NewtonsoftJson_serialize()
    {
        return _jsonSystem.Serialization.Serialize(_message);
    }

    [Benchmark]
    public object NewtonsoftJson_deserialize()
    {
        return _jsonSystem.Serialization.Deserialize(_jsonBytes, _jsonSerializer.Identifier, _jsonManifest);
    }

    public int Generated_MessagePack_payload_size()
    {
        return _generatedBytes.Length;
    }

    public int NewtonsoftJson_payload_size()
    {
        return _jsonBytes.Length;
    }

    private static BenchmarkSerializedPayload CapturePayloadUsingToBinary(ExtendedActorSystem system, object payload)
    {
        var serializer = system.Serialization.FindSerializerFor(payload);
        var manifest = Akka.Serialization.Serialization.ManifestFor(serializer, payload);
        return new BenchmarkSerializedPayload(serializer.Identifier, manifest, serializer.ToBinary(payload));
    }

    private static BenchmarkSerializedPayload CapturePayloadUsingV2BufferWhenAvailable(ExtendedActorSystem system, object payload)
    {
        var serializer = system.Serialization.FindSerializerFor(payload);
        var manifest = Akka.Serialization.Serialization.ManifestFor(serializer, payload);
        if (serializer is not SerializerV2 serializerV2)
            return new BenchmarkSerializedPayload(serializer.Identifier, manifest, serializer.ToBinary(payload));

        var sizeHint = serializerV2.SizeHint(payload);
        var writer = sizeHint > 0 ? new ArrayBufferWriter<byte>(sizeHint) : new ArrayBufferWriter<byte>();
        var bytesWritten = serializerV2.Serialize(payload, writer);
        if (bytesWritten != writer.WrittenCount)
            throw new SerializationException($"Serializer [{serializer.GetType()}] reported [{bytesWritten}] bytes but wrote [{writer.WrittenCount}] bytes.");

        return new BenchmarkSerializedPayload(serializer.Identifier, manifest, writer.WrittenMemory.ToArray());
    }

    private static object RecoverPayload(ExtendedActorSystem system, BenchmarkSerializedPayload payload)
    {
        return system.Serialization.Deserialize(payload.Bytes, payload.SerializerId, payload.Manifest);
    }
}

public interface IOrderBenchmarkProtocol
{
}

/// <summary>
/// DData-shaped nesting: a chain of object-field envelopes (delta/write wrappers around a user payload),
/// written into one reused PooledPayloadWriter as the Artery path does, ending in a generated leaf so the whole
/// chain takes the generated path. Uses only public types so the same file compiles against builds with
/// different envelope write strategies.
/// </summary>
[MemoryDiagnoser]
[Config(typeof(MicroBenchmarkConfig))]
public class DDataShapedEnvelopeBenchmarks
{
    private ExtendedActorSystem _system = null!;
    private PooledPayloadWriter _writer = null!;
    private SerializerV2 _serializer = null!;
    private BenchmarkOuterEnvelope _chain = null!;
    private byte[] _chainBytes = null!;

    // Number of object-field envelope messages in the chain (outermost is a BenchmarkOuterEnvelope).
    [Params(3, 4)]
    public int Depth { get; set; }

    // Approximate size in bytes of the innermost payload.
    [Params(100, 1024, 65536)]
    public int PayloadBytes { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var setup = ActorSystemSetup.Create(Akka.Serialization.SerializationSetup.Create(system =>
            ImmutableHashSet.Create(EnvelopeBenchmarkSerializer.CreateSerializerDetails(system))));
        _system = (ExtendedActorSystem)ActorSystem.Create("ddata-shaped-envelope-bench", setup);

        object payload = new BenchmarkBytesLeaf(new byte[PayloadBytes]);
        for (var level = 1; level < Depth; level++)
            payload = new BenchmarkInnerEnvelope($"level-{level}", payload);
        _chain = new BenchmarkOuterEnvelope("outer", payload);

        _serializer = (SerializerV2)_system.Serialization.FindSerializerFor(_chain);
        _writer = new PooledPayloadWriter(4096);
        _chainBytes = _serializer.ToBinary(_chain);
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        _writer.Dispose();
        await _system.Terminate();
    }

    [Benchmark]
    public int DData_shaped_envelope_chain_buffer_write()
    {
        _writer.Reset();
        return _serializer.Serialize(_chain, _writer);
    }

    // Artery-style read of the same chain from a ReadOnlySequence.
    [Benchmark]
    public object DData_shaped_envelope_chain_buffer_read()
    {
        return _serializer.Deserialize(new ReadOnlySequence<byte>(_chainBytes), _serializer.Manifest(_chain));
    }
}

/// <summary>A ref whose path carries a remote address, so serializing it never takes the local-address branch.</summary>
public sealed class RemoteLookingActorRef : MinimalActorRef
{
    private static readonly ActorPath RemotePath =
        (new RootActorPath(new Address("akka.tcp", "remote-system", "remote-host.example.com", 4053)) / "user" / "service" / "worker-42").WithUid(123456789);

    private readonly IActorRefProvider _provider;

    public RemoteLookingActorRef(IActorRefProvider provider) => _provider = provider;

    public override ActorPath Path => RemotePath;

    public override IActorRefProvider Provider => _provider;
}

[AkkaSerializer<IOrderBenchmarkProtocol>("order-benchmark", 120001)]
public sealed partial class OrderBenchmarkSerializer : AkkaSerializer
{
    public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
}

public interface IEnvelopeBenchmarkProtocol
{
}

[AkkaSerializer<IEnvelopeBenchmarkProtocol>("envelope-benchmark", 120002)]
public sealed partial class EnvelopeBenchmarkSerializer : AkkaSerializer
{
    public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
}

[AkkaSerializable(Manifest = "submit-order-v1")]
public sealed record SubmitOrder(
    [property: AkkaField(0)] string OrderId,
    [property: AkkaField(1)] Guid CustomerId,
    [property: AkkaField(2)] long SequenceNr,
    [property: AkkaField(3)] bool Expedited,
    [property: AkkaField(4)] decimal Total,
    [property: AkkaField(5)] DateTimeOffset CreatedAt,
    [property: AkkaField(6)] OrderPriority Priority,
    [property: AkkaField(7)] IActorRef? ReplyTo) : IOrderBenchmarkProtocol;

[AkkaSerializable(Manifest = "benchmark-readonly-list-v1")]
public sealed record BenchmarkReadOnlyList(
    [property: AkkaField(1)] IReadOnlyList<BenchmarkCollectionReading> Readings) : IOrderBenchmarkProtocol;

[AkkaSerializable]
public sealed record BenchmarkCollectionReading(
    [property: AkkaField(1)] string SensorId,
    [property: AkkaField(2)] double Value,
    [property: AkkaField(3)] long TimestampTicks);

[AkkaSerializable(Manifest = "benchmark-envelope-v1")]
public sealed record BenchmarkEnvelope(
    [property: AkkaField(0)] string EnvelopeId,
    [property: AkkaField(1)] BenchmarkSerializedPayload Payload) : IEnvelopeBenchmarkProtocol;

[AkkaSerializable(Manifest = "benchmark-bytes-leaf-v1")]
public sealed record BenchmarkBytesLeaf(
    [property: AkkaField(0)] byte[] Bytes) : IEnvelopeBenchmarkProtocol;

[AkkaSerializable]
public sealed record BenchmarkSerializedPayload(
    [property: AkkaField(0)] int SerializerId,
    [property: AkkaField(1)] string Manifest,
    [property: AkkaField(2)] byte[] Bytes);

[AkkaSerializable(Manifest = "benchmark-outer-envelope-v1")]
public sealed record BenchmarkOuterEnvelope(
    [property: AkkaField(0)] string EnvelopeId,
    [property: AkkaField(1)] object Inner) : IEnvelopeBenchmarkProtocol;

[AkkaSerializable(Manifest = "benchmark-inner-envelope-v1")]
public sealed record BenchmarkInnerEnvelope(
    [property: AkkaField(0)] string EnvelopeId,
    [property: AkkaField(1)] object Payload) : IEnvelopeBenchmarkProtocol;

public sealed record CustomBenchmarkPayload(string PayloadId, int Value);

public sealed record CustomSubmitOrderPayload(
    string OrderId,
    Guid CustomerId,
    long SequenceNr,
    bool Expedited,
    decimal Total,
    DateTimeOffset CreatedAt,
    OrderPriority Priority,
    IActorRef? ReplyTo);

public sealed class CustomBenchmarkPayloadSerializer : SerializerWithStringManifest
{
    public const int IdentifierValue = 120003;
    public const string ManifestName = "custom-protobuf-benchmark-v1";
    public const string SubmitOrderManifestName = "custom-submit-order-benchmark-v1";

    public CustomBenchmarkPayloadSerializer(ExtendedActorSystem system) : base(system)
    {
    }

    public override int Identifier => IdentifierValue;

    public override string Manifest(object o)
    {
        return o switch
        {
            CustomBenchmarkPayload => ManifestName,
            CustomSubmitOrderPayload => SubmitOrderManifestName,
            _ => throw new ArgumentException($"Unsupported benchmark payload type: {o.GetType()}", nameof(o))
        };
    }

    public override byte[] ToBinary(object obj)
    {
        return obj switch
        {
            CustomBenchmarkPayload payload => Encoding.UTF8.GetBytes($"fake-protobuf|{payload.PayloadId}|{payload.Value.ToString(CultureInfo.InvariantCulture)}"),
            CustomSubmitOrderPayload payload => SerializeSubmitOrder(payload),
            _ => throw new ArgumentException($"Unsupported benchmark payload type: {obj.GetType()}", nameof(obj))
        };
    }

    public override object FromBinary(byte[] bytes, string manifest)
    {
        if (manifest == SubmitOrderManifestName)
            return DeserializeSubmitOrder(bytes);

        if (manifest != ManifestName)
            throw new SerializationException($"Unknown benchmark payload manifest [{manifest}].");

        var parts = Encoding.UTF8.GetString(bytes).Split('|');
        if (parts.Length != 3 || parts[0] != "fake-protobuf")
            throw new SerializationException("Invalid benchmark payload bytes.");

        return new CustomBenchmarkPayload(parts[1], int.Parse(parts[2], CultureInfo.InvariantCulture));
    }

    private static byte[] SerializeSubmitOrder(CustomSubmitOrderPayload payload)
    {
        using var buffer = new PooledPayloadWriter();
        var writer = new BufferWriterWriteBuffer(buffer);
        writer.WriteMapHeader(8);
        writer.WriteInt32(0);
        writer.WriteString(payload.OrderId);
        writer.WriteInt32(1);
        WriteGuid(ref writer, payload.CustomerId);
        writer.WriteInt32(2);
        writer.WriteInt64(payload.SequenceNr);
        writer.WriteInt32(3);
        writer.WriteBoolean(payload.Expedited);
        writer.WriteInt32(4);
        WriteDecimal(ref writer, payload.Total);
        writer.WriteInt32(5);
        WriteDateTimeOffset(ref writer, payload.CreatedAt);
        writer.WriteInt32(6);
        writer.WriteInt32((int)payload.Priority);
        writer.WriteInt32(7);
        writer.WriteString(Akka.Serialization.Serialization.SerializedActorPath(payload.ReplyTo));
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private CustomSubmitOrderPayload DeserializeSubmitOrder(byte[] bytes)
    {
        var reader = new MessagePackReader(new ReadOnlySequence<byte>(bytes));
        try
        {
            var fieldCount = reader.ReadMapHeader();
            string? orderId = null;
            var customerId = Guid.Empty;
            var sequenceNr = 0L;
            var expedited = false;
            var total = 0m;
            var createdAt = default(DateTimeOffset);
            var priority = OrderPriority.Low;
            IActorRef? replyTo = ActorRefs.NoSender;

            for (var entryIndex = 0; entryIndex < fieldCount; entryIndex++)
            {
                var fieldId = reader.ReadInt32();
                switch (fieldId)
                {
                    case 0:
                        orderId = reader.ReadString();
                        break;
                    case 1:
                        customerId = ReadGuid(ref reader);
                        break;
                    case 2:
                        sequenceNr = reader.ReadInt64();
                        break;
                    case 3:
                        expedited = reader.ReadBoolean();
                        break;
                    case 4:
                        total = ReadDecimal(ref reader);
                        break;
                    case 5:
                        createdAt = ReadDateTimeOffset(ref reader);
                        break;
                    case 6:
                        priority = (OrderPriority)reader.ReadInt32();
                        break;
                    case 7:
                        var path = reader.ReadString();
                        replyTo = string.IsNullOrEmpty(path) ? ActorRefs.NoSender : system.Provider.ResolveActorRef(path);
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            return new CustomSubmitOrderPayload(orderId!, customerId, sequenceNr, expedited, total, createdAt, priority, replyTo);
        }
        finally
        {
            reader.Dispose();
        }
    }

    private static Guid ReadGuid(ref MessagePackReader reader)
    {
        var length = reader.TryReadNil() ? 0 : reader.ReadBinHeader();
        if (length != 16)
            throw new SerializationException($"Expected 16 bytes for Guid, got {length}.");

        Span<byte> span = stackalloc byte[16];
        reader.ReadRaw(span);
        return new Guid(span);
    }

    private static void WriteGuid(ref BufferWriterWriteBuffer writer, Guid value)
    {
        Span<byte> span = stackalloc byte[16];
        value.TryWriteBytes(span);
        writer.WriteBinary(span);
    }

    private static decimal ReadDecimal(ref MessagePackReader reader)
    {
        var arrayLength = reader.ReadArrayHeader();
        if (arrayLength != 4)
            throw new SerializationException($"Expected decimal array with 4 elements, got {arrayLength}.");

        var lo = reader.ReadInt32();
        var mid = reader.ReadInt32();
        var hi = reader.ReadInt32();
        var flags = reader.ReadInt32();
        return new decimal(new[] { lo, mid, hi, flags });
    }

    private static void WriteDecimal(ref BufferWriterWriteBuffer writer, decimal value)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        writer.WriteArrayHeader(4);
        writer.WriteInt32(bits[0]);
        writer.WriteInt32(bits[1]);
        writer.WriteInt32(bits[2]);
        writer.WriteInt32(bits[3]);
    }

    private static DateTimeOffset ReadDateTimeOffset(ref MessagePackReader reader)
    {
        var arrayLength = reader.ReadArrayHeader();
        if (arrayLength != 2)
            throw new SerializationException($"Expected DateTimeOffset array with 2 elements, got {arrayLength}.");

        var ticks = reader.ReadInt64();
        var offsetMinutes = reader.ReadInt32();
        return new DateTimeOffset(ticks, TimeSpan.FromMinutes(offsetMinutes));
    }

    private static void WriteDateTimeOffset(ref BufferWriterWriteBuffer writer, DateTimeOffset value)
    {
        writer.WriteArrayHeader(2);
        writer.WriteInt64(value.Ticks);
        writer.WriteInt32((int)value.Offset.TotalMinutes);
    }
}

public enum OrderPriority
{
    Low = 0,
    Normal = 1,
    High = 2
}
