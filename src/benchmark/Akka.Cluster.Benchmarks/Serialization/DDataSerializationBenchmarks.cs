//-----------------------------------------------------------------------
// <copyright file="DDataSerializationBenchmarks.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Dsl;
using Akka.Actor.Setup;
using Akka.Benchmarks.Configurations;
using Akka.Cluster.Sharding;
using Akka.Cluster.Tests;
using Akka.Configuration;
using Akka.DistributedData;
using Akka.DistributedData.Internal;
using Akka.DistributedData.Serialization;
using Akka.DistributedData.TestMessages;
using Akka.Serialization;
using Akka.Util;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Google.Protobuf;
using DDataGossip = Akka.DistributedData.Internal.Gossip;
using DDataStatus = Akka.DistributedData.Internal.Status;

namespace Akka.Cluster.Benchmarks.Serialization;

[Config(typeof(MicroBenchmarkConfig))]
public class DDataShardCoordinatorStateSerializationBenchmarks
{
    private static readonly Config BaseConfig = ConfigurationFactory.ParseString("""
                akka.actor.provider=cluster
                akka.remote.dot-netty.tcp.port = 0
        """).WithFallback(ClusterSharding.DefaultConfig());
    private ExtendedActorSystem _system = null!;
    private ReplicatedDataSerializer _replicatedDataSerializer = null!;
    private ReplicatorMessageSerializer _replicatorMessageSerializer = null!;
    
    private static readonly Member FakeNode = TestMember.Create(new Address("akka.tcp", "sys", "b", 2552), MemberStatus.Up,
        ImmutableHashSet.Create("r1"), appVersion: AppVersion.Create("1.1.0"));
    
    [Params(1, 20, 100, 1000)]
    public int ShardCount { get; set; }

    [Params(false, true)]
    public bool SerializationV2 { get; set; }


    public int RegionCount => Math.Max(ShardCount / 10, 1);
    
    // Used to represent shards and regions
    private IActorRef[] _placeHolders = null!;
    
    private readonly LWWRegisterKey<ShardCoordinator.CoordinatorState> _coordinatorStateKey = new("CoordinatorState");
    
    private LWWRegister<ShardCoordinator.CoordinatorState> _coordinatorState = null!;
    private byte[] _serializedCoordinatorState = null!;
    private string _lwwRegisterManifest = string.Empty;

    private DataEnvelope _dataEnvelope = null!;
    private byte[] _serializedDataEnvelope = null!;
    private string _dataEnvelopeManifest = string.Empty;

    private Write _dataWrite = null!;
    private byte[] _serializedDataWrite = null!;
    private string _dataWriteManifest = string.Empty;
    

    internal static ShardCoordinator.CoordinatorState ComputedState(IActorRef[] placeholders, int shardCount,
        int regionCount)
    {
        var shards = Enumerable.Range(0, shardCount)
            .ToImmutableDictionary(i => $"shard-{i}", i => placeholders[i % regionCount]);
        var regions = shards.GroupBy(pair => pair.Value)
            .ToImmutableDictionary(group => group.Key, group => (IImmutableList<string>)group.Select(pair => pair.Key).ToImmutableList());

        return new ShardCoordinator.CoordinatorState(shards, regions, ImmutableHashSet<IActorRef>.Empty,
            ImmutableHashSet<string>.Empty);
    }

    [GlobalSetup]
    public void Setup()
    {
        var config = ConfigurationFactory.ParseString($"akka.actor.serialization-v2 = {(SerializationV2 ? "on" : "off")}")
            .WithFallback(BaseConfig);
        _system = (ExtendedActorSystem)ActorSystem.Create("system", config);
        _placeHolders = Enumerable.Range(0, RegionCount).Select(c => _system.ActorOf(ctx => { })).ToArray();
        _replicatedDataSerializer = new ReplicatedDataSerializer(_system);
        _replicatorMessageSerializer = new ReplicatorMessageSerializer(_system);
        _coordinatorState = new LWWRegister<ShardCoordinator.CoordinatorState>(FakeNode.UniqueAddress, 
            ComputedState(_placeHolders, ShardCount, RegionCount));
        
        // LWWRegister
        
        _serializedCoordinatorState = _replicatedDataSerializer.ToBinary(_coordinatorState);
        _lwwRegisterManifest = _replicatedDataSerializer.Manifest(_coordinatorState);
        
        // DataEnvelope
        _dataEnvelope = new DataEnvelope(_coordinatorState);
        _serializedDataEnvelope = _replicatorMessageSerializer.ToBinary(_dataEnvelope);
        _dataEnvelopeManifest = _replicatorMessageSerializer.Manifest(_dataEnvelope);
        
        // Write
        _dataWrite = new Write(_coordinatorStateKey.Id, _dataEnvelope, FakeNode.UniqueAddress);
        _serializedDataWrite = _replicatorMessageSerializer.ToBinary(_dataWrite);
        _dataWriteManifest = _replicatorMessageSerializer.Manifest(_dataWrite);

        var expectedId = SerializationV2 ? 53 : 13;
        var encoded = DistributedData.Serialization.Proto.Msg.LWWRegister.Parser.ParseFrom(_serializedCoordinatorState);
        if (encoded.State.SerializerId != expectedId || encoded.State.MessageManifest.ToStringUtf8() != "AA")
            throw new InvalidOperationException("The DData register selected the wrong coordinator-state serializer.");
        var restored = (LWWRegister<ShardCoordinator.CoordinatorState>)DeserializeCoordinatorState();
        if (!restored.Value.Shards.All(shard => _coordinatorState.Value.Shards[shard.Key].Equals(shard.Value))
            || restored.Value.Shards.Count != ShardCount || restored.Value.Regions.Count != RegionCount)
            throw new InvalidOperationException("The DData register lost coordinator allocations.");

        Console.WriteLine($"Shards={ShardCount}, regions={RegionCount}, nested serializer={expectedId}: "
            + $"register={_serializedCoordinatorState.Length}B envelope={_serializedDataEnvelope.Length}B write={_serializedDataWrite.Length}B");
    }

    /// <summary>
    /// Serialize the raw LWWRegister payload
    /// </summary>
    [Benchmark]
    public byte[] SerializeCoordinatorState()
    {
        return _replicatedDataSerializer.ToBinary(_coordinatorState);
    }
    
    [Benchmark]
    public object DeserializeCoordinatorState()
    {
        return _replicatedDataSerializer.FromBinary(_serializedCoordinatorState, _lwwRegisterManifest);
    } 
    
    [Benchmark]
    public byte[] SerializeDataEnvelope()
    {
        return _replicatorMessageSerializer.ToBinary(_dataEnvelope);
    }
    
    [Benchmark]
    public object DeserializeDataEnvelope()
    {
        return _replicatorMessageSerializer.FromBinary(_serializedDataEnvelope, _dataEnvelopeManifest);
    }
    
    [Benchmark]
    public byte[] SerializeDataWrite()
    {
        return _replicatorMessageSerializer.ToBinary(_dataWrite);
    }
    
    [Benchmark]
    public object DeserializeDataWrite()
    {
        return _replicatorMessageSerializer.FromBinary(_serializedDataWrite, _dataWriteManifest);
    }
    
    [GlobalCleanup]
    public void Cleanup()
    {
        _system.Dispose();
    }
}

[Config(typeof(MicroBenchmarkConfig))]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class DDataSerializerComparisonBenchmarks
{
    [Params("WriteAck", "Delta4", "Gossip20", "Counter", "ObservedSet", "MapDelta",
        "ORSet10", "LWWRegister", "ORDictionary", "Write", "Status", "ORSetOrder", "RegisterOrder")]
    public string Shape { get; set; } = "WriteAck";

    private readonly ArrayBufferWriter<byte> _writer = new();
    private ExtendedActorSystem _legacySystem = null!;
    private ExtendedActorSystem _v2System = null!;
    private SerializerWithStringManifest _legacy = null!;
    private SerializerV1Adapter _legacyAdapter = null!;
    private SerializerV2 _v2 = null!;
    private object _message = null!;
    private byte[] _legacyBytes = null!;
    private byte[] _v2Bytes = null!;
    private string _manifest = null!;

    [GlobalSetup]
    public void Setup()
    {
        var protocol = Shape is "WriteAck" or "Delta4" or "Gossip20" or "Write" or "Status";
        var name = protocol ? "replicator-bench" : "crdt-benchmark";
        _legacySystem = CreateSystem(name, false);
        _v2System = CreateSystem(name, true);
        _message = protocol ? CreateProtocolMessage() : CreateCrdt();

        _legacy = (SerializerWithStringManifest)_legacySystem.Serialization.FindSerializerFor(_message);
        _v2 = (SerializerV2)_v2System.Serialization.FindSerializerFor(_message);
        _manifest = _legacy.Manifest(_message);
        if (_legacy.Identifier != (protocol ? 12 : 11) || _v2.Identifier != _legacy.Identifier + 40
            || _v2.Manifest(_message) != _manifest)
            throw new InvalidOperationException("Expected the legacy and V2 DData bindings with matching manifests.");

        _legacyAdapter = new SerializerV1Adapter(_legacySystem, _legacy);
        _legacyBytes = ProtobufArrayWrite();
        _v2Bytes = MessagePackArrayWrite();
        Console.WriteLine($"{Shape} payload bytes: Protobuf={_legacyBytes.Length}, MessagePack={_v2Bytes.Length}");
    }

    private static ExtendedActorSystem CreateSystem(string name, bool useV2)
    {
        var config = ConfigurationFactory.ParseString($"akka.actor.serialization-v2 = {(useV2 ? "on" : "off")}")
            .WithFallback(DistributedData.DistributedData.DefaultConfig());
        var setup = ActorSystemSetup.Create(BootstrapSetup.Create().WithConfig(config),
            SerializationSetup.Create(system => ImmutableHashSet.Create(OrdersSerializer.CreateSerializerDetails(system))));
        return (ExtendedActorSystem)ActorSystem.Create(name, setup);
    }

    private static ORSet<string> CreateSet(UniqueAddress node)
        => Enumerable.Range(0, 10).Aggregate(ORSet<string>.Empty, (set, i) => set.Add(node, $"element-{i}"));

    private object CreateProtocolMessage()
    {
        var protocol = _legacySystem.Provider.DefaultAddress.Protocol;
        var owner = new UniqueAddress(new Address(protocol, _legacySystem.Name, "node.example", 2552), 1L << 40);
        if (Shape == "WriteAck")
            return WriteAck.Instance;
        if (Shape == "Delta4")
            return new DeltaPropagation(owner, true, Enumerable.Range(0, 4).ToImmutableDictionary(
                i => $"counter-{i}", i => new Delta(new DataEnvelope(GCounter.Empty.Increment(owner, (ulong)i + 1)), i + 1, i + 2)));

        if (Shape == "Write")
            return new Write("key-0", new DataEnvelope(CreateSet(owner)), owner);
        if (Shape == "Status")
        {
            IImmutableDictionary<string, ByteString> digests = Enumerable.Range(0, 10).ToImmutableDictionary(
                i => $"key-{i}", i => ByteString.CopyFrom(SHA1.HashData(Encoding.UTF8.GetBytes($"key-{i}"))));
            return new DDataStatus(digests, chunk: 0, totalChunks: 1, toSystemUid: 2, fromSystemUid: 1);
        }

        var removed = new UniqueAddress(new Address(protocol, _legacySystem.Name, "removed.example", 2552), 2L << 40);
        var pruning = ImmutableDictionary<UniqueAddress, IPruningState>.Empty
            .Add(removed, new PruningPerformed(new DateTime(123456)))
            .Add(owner, new PruningInitialized(removed, owner.Address));
        var versions = VersionVector.Create(owner, 17);
        var entries = Enumerable.Range(0, 20).ToImmutableDictionary(
            i => $"counter-{i}", i => new DataEnvelope(GCounter.Empty.Increment(owner, (ulong)i + 1), pruning, versions));
        return new DDataGossip(entries, true, 123, 456);
    }

    private object CreateCrdt()
    {
        var nodes = Enumerable.Range(0, 4).Select(i => new UniqueAddress(
            new Address("akka", _legacySystem.Name, $"node-{i}.example", 2552 + i), (1L << 40) + i)).ToArray();
        var owner = nodes[0];
        switch (Shape)
        {
            case "ORSet10":
                return CreateSet(owner);
            case "LWWRegister":
                return new LWWRegister<string>(owner, "value", timestamp: 1);
            case "ORDictionary":
                var set = CreateSet(owner);
                return ORDictionary.Create(Enumerable.Range(0, 10).Select(i => (owner, $"key-{i}", set)));
            case "ORSetOrder":
                return Enumerable.Range(0, 100).Aggregate(ORSet<Order>.Empty,
                    (orders, i) => orders.Add(owner, new Order(i, $"sku-{i:D3}", i + 1)));
            case "RegisterOrder":
                return new LWWRegister<Order>(owner, new Order(42, "sku-042", 43), 17);
        }

        var counter = nodes.Aggregate(GCounter.Empty, (c, node) => c.Increment(node, 123456789));
        if (Shape == "Counter")
            return counter;

        var vector = nodes.Aggregate(VersionVector.Empty, (v, node) => v.Merge(VersionVector.Create(node, 100)));
        var dots = Enumerable.Range(0, 32).ToImmutableDictionary(i => $"key-{i:D2}",
            i => VersionVector.Create(nodes[i % nodes.Length], i + 1));
        var keys = new ORSet<string>(dots, vector);
        if (Shape == "ObservedSet")
            return keys;

        var added = new ORSet<string>.AddDeltaOperation(keys);
        var values = dots.Keys.ToImmutableDictionary(key => key, _ => (IReplicatedData)counter);
        return new ORDictionary<string, GCounter>.DeltaGroup(
            [new ORDictionary<string, GCounter>.UpdateDeltaOperation(added, values)]);
    }

    [Benchmark(Baseline = true), BenchmarkCategory("Array write")]
    public byte[] ProtobufArrayWrite() => _legacy.ToBinary(_message);

    [Benchmark, BenchmarkCategory("Array write")]
    public byte[] MessagePackArrayWrite() => _v2.ToBinary(_message);

    [Benchmark(Baseline = true), BenchmarkCategory("Buffer write")]
    public int ProtobufBufferWrite() => WriteBuffer(_legacyAdapter);

    [Benchmark, BenchmarkCategory("Buffer write")]
    public int MessagePackBufferWrite() => WriteBuffer(_v2);

    [Benchmark(Baseline = true), BenchmarkCategory("Sequence read")]
    public object ProtobufSequenceRead() => _legacyAdapter.Deserialize(new ReadOnlySequence<byte>(_legacyBytes), _manifest);

    [Benchmark, BenchmarkCategory("Sequence read")]
    public object MessagePackSequenceRead() => _v2.Deserialize(new ReadOnlySequence<byte>(_v2Bytes), _manifest);

    private int WriteBuffer(SerializerV2 serializer)
    {
        _writer.Clear();
        return serializer.Serialize(_message, _writer);
    }

    [GlobalCleanup]
    public Task Cleanup() => Task.WhenAll(_legacySystem.Terminate(), _v2System.Terminate())
        .WaitAsync(TimeSpan.FromSeconds(10));
}
