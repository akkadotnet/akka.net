// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>

#nullable enable
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Benchmarks.Configurations;
using Akka.Cluster.Sharding;
using Akka.Configuration;
using Akka.DistributedData;
using BenchmarkDotNet.Attributes;

namespace Akka.Cluster.Benchmarks.Serialization;

/// <summary>
/// Measures a coordinator-state write acknowledged by both loopback replicas, using the
/// same DData wire serializers and changing only the binding of the nested state.
/// </summary>
[Config(typeof(MicroBenchmarkConfig))]
public class ShardingCoordinatorStateReplicationBenchmarks
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private readonly LWWRegisterKey<ShardCoordinator.CoordinatorState> _key = new("benchmarkCoordinatorState");
    private readonly WriteAll _writeAll = new(Timeout);
    private ExtendedActorSystem _writer = null!;
    private ExtendedActorSystem _reader = null!;
    private IActorRef _replicator = null!;
    private UniqueAddress _writerAddress = null!;
    private ShardCoordinator.CoordinatorState _state = null!;
    private long _timestamp;

    [Params(false, true)]
    public bool SerializationV2 { get; set; }

    [Params(20, 1000)]
    public int ShardCount { get; set; }

    [GlobalSetup]
    public async Task Setup()
    {
        var config = ConfigurationFactory.ParseString($$"""
            akka.actor.provider = cluster
            akka.actor.serialization-v2 = {{(SerializationV2 ? "on" : "off")}}
            akka.remote.artery.enabled = on
            akka.remote.artery.canonical.hostname = "127.0.0.1"
            akka.remote.artery.canonical.port = 0
            akka.cluster.distributed-data.durable.keys = []
            """).WithFallback(ClusterSharding.DefaultConfig());
        _writer = (ExtendedActorSystem)ActorSystem.Create("sharding-replication-bench", config);
        _reader = (ExtendedActorSystem)ActorSystem.Create("sharding-replication-bench", config);

        using var cancellation = new CancellationTokenSource(Timeout);
        var writerCluster = Cluster.Get(_writer);
        _writerAddress = writerCluster.SelfUniqueAddress;
        var formation = Stopwatch.StartNew();
        await writerCluster.JoinAsync(writerCluster.SelfAddress, cancellation.Token);
        await Cluster.Get(_reader).JoinAsync(writerCluster.SelfAddress, cancellation.Token);

        _replicator = DistributedData.DistributedData.Get(_writer).Replicator;
        var replica = DistributedData.DistributedData.Get(_reader).Replicator;
        using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        while ((await _replicator.Ask<ReplicaCount>(Dsl.GetReplicaCount, Timeout, cancellation.Token)).N != 2)
            await poll.WaitForNextTickAsync(cancellation.Token);
        Console.WriteLine($"Two replicas ready in {formation.Elapsed.TotalMilliseconds:F1} ms.");

        var regionCount = ShardCount / 10;
        var regions = Enumerable.Range(0, regionCount)
            .Select(i => _writer.Provider.ResolveActorRef($"akka://remote@127.0.0.1:2552/user/region-{i}#42")).ToArray();
        _state = DDataShardCoordinatorStateSerializationBenchmarks.ComputedState(regions, ShardCount, regionCount);
        if (_writer.Serialization.FindSerializerFor(_state).Identifier != (SerializationV2 ? 53 : 13))
            throw new InvalidOperationException("The replication benchmark selected the wrong coordinator-state serializer.");

        await WriteAndReplicate();
        var local = await replica.Ask<GetSuccess>(Dsl.Get(_key, Dsl.ReadLocal), Timeout, cancellation.Token);
        var restored = local.Get(_key);
        if (restored.Timestamp != _timestamp || restored.Value.Shards.Count != ShardCount)
            throw new InvalidOperationException("The second replica did not receive the coordinator-state write.");
    }

    [Benchmark]
    public async Task WriteAndReplicate()
    {
        var state = new LWWRegister<ShardCoordinator.CoordinatorState>(_writerAddress, _state, ++_timestamp);
        var response = await _replicator.Ask<IUpdateResponse>(Dsl.Update(_key, state, _writeAll), Timeout);
        if (response is not UpdateSuccess)
            throw new InvalidOperationException($"Coordinator-state replication failed: {response}");
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        await Task.WhenAll(_writer.Terminate(), _reader.Terminate()).WaitAsync(Timeout);
    }
}
