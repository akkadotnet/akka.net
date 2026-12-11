//-----------------------------------------------------------------------
// <copyright file="DDataSerializationBenchmarks.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Akka.Actor;
using Akka.Benchmarks.Configurations;
using Akka.Cluster.Sharding;
using Akka.Actor.Dsl;
using Akka.Cluster.Tests;
using Akka.Configuration;
using Akka.DistributedData;
using Akka.DistributedData.Internal;
using Akka.DistributedData.Serialization;
using Akka.Util;
using BenchmarkDotNet.Attributes;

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
