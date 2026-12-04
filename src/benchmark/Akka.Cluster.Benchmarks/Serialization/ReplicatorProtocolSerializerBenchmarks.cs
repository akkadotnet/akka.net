// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Buffers;
using System.Collections.Immutable;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Benchmarks.Configurations;
using Akka.Configuration;
using Akka.DistributedData;
using Akka.DistributedData.Internal;
using Akka.Serialization;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using DDataGossip = Akka.DistributedData.Internal.Gossip;

namespace Akka.Cluster.Benchmarks.Serialization;

[Config(typeof(MicroBenchmarkConfig))]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
public class ReplicatorProtocolSerializerBenchmarks
{
    private readonly ArrayBufferWriter<byte> _buffer = new();
    private ExtendedActorSystem _legacySystem = null!;
    private ExtendedActorSystem _v2System = null!;
    private SerializerWithStringManifest _legacy = null!;
    private SerializerV1Adapter _legacyAdapter = null!;
    private SerializerV2 _v2 = null!;
    private object _message = null!;
    private string _manifest = null!;
    private byte[] _legacyBytes = null!;
    private byte[] _v2Bytes = null!;

    [Params("WriteAck", "Gossip20", "Delta4")]
    public string Shape { get; set; } = "WriteAck";

    [GlobalSetup]
    public void Setup()
    {
        _legacySystem = CreateSystem(false);
        _v2System = CreateSystem(true);
        var protocol = _legacySystem.Provider.DefaultAddress.Protocol;
        var owner = new UniqueAddress(new Address(protocol, _legacySystem.Name, "node.example", 2552), 1L << 40);
        var removed = new UniqueAddress(new Address(protocol, _legacySystem.Name, "removed.example", 2552), 2L << 40);
        var counter = GCounter.Empty.Increment(owner, 13);
        var pruning = ImmutableDictionary<UniqueAddress, IPruningState>.Empty
            .Add(removed, new PruningPerformed(new DateTime(123456)))
            .Add(owner, new PruningInitialized(removed, owner.Address));
        var envelope = new DataEnvelope(counter, pruning, VersionVector.Create(owner, 17));
        _message = Shape switch
        {
            "WriteAck" => WriteAck.Instance,
            "Gossip20" => new DDataGossip(CreateGossip(envelope, owner), true, 123, 456),
            "Delta4" => new DeltaPropagation(owner, true, CreateDeltas(owner)),
            _ => throw new InvalidOperationException($"Unknown Replicator benchmark shape [{Shape}].")
        };

        _legacy = (SerializerWithStringManifest)_legacySystem.Serialization.FindSerializerFor(_message);
        _legacyAdapter = new SerializerV1Adapter(_legacySystem, _legacy);
        _v2 = (SerializerV2)_v2System.Serialization.FindSerializerFor(_message);
        _manifest = _legacy.Manifest(_message);
        if (_legacy.Identifier != 12 || _v2.Identifier != 52 || _v2.Manifest(_message) != _manifest ||
            _legacySystem.Serialization.FindSerializerFor(counter).Identifier != 11 ||
            _v2System.Serialization.FindSerializerFor(counter).Identifier != 51)
        {
            throw new InvalidOperationException("Benchmarks require production DData bindings for both protocol and nested CRDTs.");
        }

        _legacyBytes = ProtobufArrayWrite();
        _v2Bytes = MessagePackArrayWrite();
        Verify(_message, _v2System.Serialization.Deserialize(_legacyBytes, 12, _manifest));
        Verify(_message, _legacySystem.Serialization.Deserialize(_v2Bytes, 52, _manifest));
        VerifyBuffer(_legacyAdapter, _legacyBytes);
        VerifyBuffer(_v2, _v2Bytes);
        Console.WriteLine($"{Shape} payload bytes: Protobuf={_legacyBytes.Length}, MessagePack={_v2Bytes.Length}");
    }

    private static ExtendedActorSystem CreateSystem(bool useV2)
        => (ExtendedActorSystem)ActorSystem.Create("replicator-bench",
            ConfigurationFactory.ParseString($"akka.actor.serialization-v2 = {(useV2 ? "on" : "off")}")
                .WithFallback(DistributedData.DistributedData.DefaultConfig()));

    private static ImmutableDictionary<string, DataEnvelope> CreateGossip(DataEnvelope envelope, UniqueAddress owner)
    {
        var entries = ImmutableDictionary.CreateBuilder<string, DataEnvelope>();
        for (var i = 0; i < 20; i++)
            entries.Add($"counter-{i}", envelope.WithData(GCounter.Empty.Increment(owner, (ulong)i + 1)));
        return entries.ToImmutable();
    }

    private static ImmutableDictionary<string, Delta> CreateDeltas(UniqueAddress owner)
    {
        var entries = ImmutableDictionary.CreateBuilder<string, Delta>();
        for (var i = 0; i < 4; i++)
        {
            var counter = GCounter.Empty.Increment(owner, (ulong)i + 1);
            entries.Add($"counter-{i}", new Delta(new DataEnvelope(counter), i + 1, i + 2));
        }

        return entries.ToImmutable();
    }

    private void VerifyBuffer(SerializerV2 serializer, byte[] expected)
    {
        var count = WriteBuffer(serializer);
        if (count != _buffer.WrittenCount || !_buffer.WrittenSpan.SequenceEqual(expected))
            throw new InvalidOperationException("Caller-buffer output and array output differ.");
        Verify(_message, serializer.Deserialize(new ReadOnlySequence<byte>(_buffer.WrittenMemory), _manifest));
    }

    private static void Verify(object expected, object restored)
    {
        var same = Equals(expected, restored);
        if (expected is DDataGossip left && restored is DDataGossip right)
        {
            same = left.SendBack == right.SendBack && left.ToSystemUid == right.ToSystemUid &&
                   left.FromSystemUid == right.FromSystemUid && left.UpdatedData.Count == right.UpdatedData.Count;
            foreach (var entry in left.UpdatedData)
                same &= right.UpdatedData.TryGetValue(entry.Key, out var actual) && entry.Value.Equals(actual);
        }

        if (!same)
            throw new InvalidOperationException("Protocol benchmark changed message state during round trip.");
    }

    [GlobalCleanup]
    public Task Cleanup() => Task.WhenAll(_legacySystem.Terminate(), _v2System.Terminate())
        .WaitAsync(TimeSpan.FromSeconds(10));

    [Benchmark(Baseline = true), BenchmarkCategory("Array write")]
    public byte[] ProtobufArrayWrite() => _legacy.ToBinary(_message);

    [Benchmark, BenchmarkCategory("Array write")]
    public byte[] MessagePackArrayWrite() => _v2.ToBinary(_message);

    [Benchmark(Baseline = true), BenchmarkCategory("Buffer write")]
    public int ProtobufBufferWrite() => WriteBuffer(_legacyAdapter);

    [Benchmark, BenchmarkCategory("Buffer write")]
    public int MessagePackBufferWrite() => WriteBuffer(_v2);

    [Benchmark(Baseline = true), BenchmarkCategory("Read")]
    public object ProtobufRead() => _legacy.FromBinary(_legacyBytes, _manifest);

    [Benchmark, BenchmarkCategory("Read")]
    public object MessagePackRead() => _v2.FromBinary(_v2Bytes, _manifest);

    private int WriteBuffer(SerializerV2 serializer)
    {
        _buffer.Clear();
        return serializer.Serialize(_message, _buffer);
    }
}
