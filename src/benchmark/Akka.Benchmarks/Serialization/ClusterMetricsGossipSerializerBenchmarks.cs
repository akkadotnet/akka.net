//-----------------------------------------------------------------------
// <copyright file="ClusterMetricsGossipSerializerBenchmarks.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Benchmarks.Configurations;
using Akka.Cluster.Metrics;
using Akka.Cluster.Metrics.Serialization;
using Akka.Configuration;
using Akka.Serialization;
using Akka.Util;
using BenchmarkDotNet.Attributes;
using Metric = Akka.Cluster.Metrics.Serialization.NodeMetrics.Types.Metric;

namespace Akka.Benchmarks.Serialization;

/// <summary>
/// Compares the actual id 10/50 bindings of <see cref="MetricsGossipEnvelope"/> through the entry points the transport
/// uses: native buffer writes and the Artery read,
/// <see cref="Akka.Serialization.Serialization.Deserialize(ReadOnlySequence{byte}, int, ReadOnlySequence{byte})"/>.
/// The legacy rows include the <see cref="SerializerV1Adapter"/> payload copy. Pools and selectors are deploy-time only.
/// </summary>
[Config(typeof(MicroBenchmarkConfig))]
public class ClusterMetricsGossipSerializerBenchmarks
{
    private ExtendedActorSystem _legacySystem = null!;
    private ExtendedActorSystem _v2System = null!;
    private Serializer _legacy = null!;
    private SerializerV2 _legacyAdapter = null!;
    private SerializerV2 _v2 = null!;
    private MetricsGossipEnvelope _message = null!;
    private ReadOnlySequence<byte> _legacySequence;
    private ReadOnlySequence<byte> _v2Sequence;
    private ReadOnlySequence<byte> _manifestSequence;
    private readonly ArrayBufferWriter<byte> _buffer = new();

    [Params(1, 10, 100)]
    public int NodeCount { get; set; }

    [Params(false, true)]
    public bool MovingAverages { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _legacySystem = (ExtendedActorSystem)ActorSystem.Create("metrics-bench", Config(false));
        _v2System = (ExtendedActorSystem)ActorSystem.Create("metrics-bench", Config(true));
        _message = CreateMessage();
        _legacy = _legacySystem.Serialization.FindSerializerFor(_message);
        _v2 = (SerializerV2)_v2System.Serialization.FindSerializerFor(_message);
        _legacyAdapter = new SerializerV1Adapter(_legacySystem, _legacy);
        var manifest = Akka.Serialization.Serialization.ManifestFor(_legacy, _message);
        if (_legacy.Identifier != 10 || _v2.Identifier != 50 || _v2.Manifest(_message) != manifest)
            throw new InvalidOperationException("Metrics benchmark selected the wrong ids or manifests.");
        var legacyBytes = _legacy.ToBinary(_message);
        var v2Bytes = _v2.ToBinary(_message);
        _legacySequence = new ReadOnlySequence<byte>(legacyBytes);
        _v2Sequence = new ReadOnlySequence<byte>(v2Bytes);
        _manifestSequence = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(manifest));
        foreach (var restored in new[] { ProtobufArteryRead(), MessagePackArteryRead() })
            AssertEqual((MetricsGossipEnvelope)restored);
        Console.WriteLine($"MetricsGossipEnvelope({NodeCount} nodes, averages={MovingAverages}): protobuf={legacyBytes.Length}B MessagePack={v2Bytes.Length}B");
    }

    private static Config Config(bool v2) => ConfigurationFactory.ParseString($"akka.actor.serialization-v2 = {(v2 ? "on" : "off")}")
        .WithFallback(ClusterMetrics.DefaultConfig());

    [GlobalCleanup]
    public async Task Cleanup()
    {
        await Task.WhenAll(_legacySystem.Terminate(), _v2System.Terminate()).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Benchmark]
    public int ProtobufBufferWrite() => WriteToBuffer(_legacyAdapter);

    [Benchmark]
    public int MessagePackBufferWrite() => WriteToBuffer(_v2);

    [Benchmark]
    public object ProtobufArteryRead() => _v2System.Serialization.Deserialize(_legacySequence, 10, _manifestSequence);

    [Benchmark]
    public object MessagePackArteryRead() => _v2System.Serialization.Deserialize(_v2Sequence, 50, _manifestSequence);

    private int WriteToBuffer(SerializerV2 serializer)
    {
        _buffer.Clear();
        return serializer.Serialize(_message, _buffer);
    }

    // The default collector's metric set; the moving averages exist on the three trended metrics, as in DefaultCollector.
    private MetricsGossipEnvelope CreateMessage()
    {
        var decay = MovingAverages ? Option<double>.Create(0.18) : Option<double>.None;
        var nodes = Enumerable.Range(0, NodeCount).Select(i =>
        {
            var metrics = new[]
            {
                Metric.Create(StandardMetrics.MemoryUsed, 200_000_000L + i * 1_048_576L, decay),
                Metric.Create(StandardMetrics.MemoryAvailable, 16_000_000_000L - i * 1_048_576L, Option<double>.None),
                Metric.Create(StandardMetrics.MaxMemoryRecommended, 17_179_869_184L, Option<double>.None),
                Metric.Create(StandardMetrics.Processors, 8 + i % 4, Option<double>.None),
                Metric.Create(StandardMetrics.CpuProcessUsage, 0.0123 + i * 0.001, decay),
                Metric.Create(StandardMetrics.CpuTotalUsage, 0.2517 + i * 0.002, decay)
            }.Select(m => m.Value);
            return new NodeMetrics(new Address("akka.tcp", "cluster", "node" + (i + 1) + ".example.com", 2552 + i % 8),
                1_764_000_000_000L + i, metrics);
        });
        return new MetricsGossipEnvelope(new Address("akka.tcp", "cluster", "node0.example.com", 2552),
            new MetricsGossip(nodes.ToImmutableHashSet()), true);
    }

    private void AssertEqual(MetricsGossipEnvelope restored)
    {
        if (!restored.FromAddress.Equals(_message.FromAddress) || restored.Reply != _message.Reply ||
            restored.Gossip.Nodes.Count != _message.Gossip.Nodes.Count)
            throw new InvalidOperationException("Metrics benchmark failed envelope validation.");
        foreach (var expected in _message.Gossip.Nodes)
        {
            var actual = restored.Gossip.Nodes.Single(n => n.Address.Equals(expected.Address));
            if (actual.Timestamp != expected.Timestamp || actual.Metrics.Count != expected.Metrics.Count ||
                !expected.Metrics.All(e => actual.Metrics.Any(a => a.Name == e.Name && a.Value.DoubleValue == e.Value.DoubleValue &&
                    a.Average.HasValue == e.Average.HasValue &&
                    (!e.Average.HasValue || (a.Average.Value.Value == e.Average.Value.Value && a.Average.Value.Alpha == e.Average.Value.Alpha)))))
                throw new InvalidOperationException("Metrics benchmark failed full-member validation.");
        }
    }
}
