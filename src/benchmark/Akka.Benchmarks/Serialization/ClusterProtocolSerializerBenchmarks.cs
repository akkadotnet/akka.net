//-----------------------------------------------------------------------
// <copyright file="ClusterProtocolSerializerBenchmarks.cs" company="Akka.NET Project">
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
using Akka.Cluster;
using Akka.Cluster.Routing;
using Akka.Routing;
using Akka.Util;
using Akka.Benchmarks.Configurations;
using Akka.Remote.Serialization;
using Akka.Configuration;
using Akka.Serialization;
using BenchmarkDotNet.Attributes;

namespace Akka.Benchmarks.Serialization;

/// <summary>
/// Compare actual id 5/45 bindings through the same entry points the transport uses: native buffer writes and the
/// Artery read, <see cref="Akka.Serialization.Serialization.Deserialize(ReadOnlySequence{byte}, int, ReadOnlySequence{byte})"/>.
/// The legacy rows include the <see cref="SerializerV1Adapter"/> payload copy. Fixed-size messages are in
/// <see cref="ClusterProtocolSerializerBenchmarks"/>; messages that carry a gossip are in <see cref="ClusterGossipSerializerBenchmarks"/>.
/// </summary>
public abstract class ClusterProtocolBenchmarkBase
{
    private ExtendedActorSystem _legacySystem = null!;
    private ExtendedActorSystem _v2System = null!;
    private Serializer _legacy = null!;
    private SerializerV2 _legacyAdapter = null!;
    private SerializerV2 _generated = null!;
    private object _message = null!;
    private string _manifest = null!;
    private ReadOnlySequence<byte> _legacySequence;
    private ReadOnlySequence<byte> _v2Sequence;
    private ReadOnlySequence<byte> _manifestSequence;
    private readonly ArrayBufferWriter<byte> _buffer = new();

    protected abstract object CreateMessage();

    protected abstract string Describe();

    [GlobalSetup]
    public void Setup()
    {
        _legacySystem = (ExtendedActorSystem)ActorSystem.Create("protocol-bench", Config(false));
        _v2System = (ExtendedActorSystem)ActorSystem.Create("protocol-bench", Config(true));
        _message = CreateMessage();
        _legacy = _legacySystem.Serialization.FindSerializerFor(_message);
        _generated = (SerializerV2)_v2System.Serialization.FindSerializerFor(_message);
        _legacyAdapter = new SerializerV1Adapter(_legacySystem, _legacy);
        _manifest = Akka.Serialization.Serialization.ManifestFor(_legacy, _message);
        if (_legacy.Identifier != 5 || _generated.Identifier != 45 || _generated.Manifest(_message) != _manifest)
            throw new InvalidOperationException("Protocol benchmark selected the wrong ids or manifests.");
        var legacyBytes = _legacy.ToBinary(_message);
        var v2Bytes = _generated.ToBinary(_message);
        _legacySequence = new ReadOnlySequence<byte>(legacyBytes);
        _v2Sequence = new ReadOnlySequence<byte>(v2Bytes);
        _manifestSequence = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(_manifest));
        foreach (var restored in new[] { ProtobufArteryRead(), MessagePackArteryRead() })
        {
            if (restored.GetType() != _message.GetType() ||
                !_legacy.ToBinary(restored).AsSpan().SequenceEqual(legacyBytes))
                throw new InvalidOperationException("Protocol benchmark failed full-member validation.");
        }
        Console.WriteLine($"{Describe()}: protobuf={legacyBytes.Length}B MessagePack={v2Bytes.Length}B");
    }

    private static Config Config(bool v2) => ConfigurationFactory.ParseString($$"""
        akka.actor.provider = cluster
        akka.remote.dot-netty.tcp.hostname = "127.0.0.1"
        akka.remote.dot-netty.tcp.port = 0
        akka.cluster.use-legacy-heartbeat-message = off
        akka.actor.serialization-v2 = {{(v2 ? "on" : "off")}}
        """).WithFallback(ConfigurationFactory.FromResource<Akka.Cluster.Cluster>("Akka.Cluster.Configuration.Cluster.conf")).WithFallback(ConfigurationFactory.FromResource<PrimitiveSerializers>("Akka.Remote.Configuration.Remote.conf"));

    [GlobalCleanup]
    public async Task Cleanup()
    {
        await Task.WhenAll(_legacySystem.Terminate(), _v2System.Terminate()).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Benchmark]
    public int ProtobufBufferWrite() => WriteToBuffer(_legacyAdapter);

    [Benchmark]
    public int MessagePackBufferWrite() => WriteToBuffer(_generated);

    [Benchmark]
    public object ProtobufArteryRead() => _v2System.Serialization.Deserialize(_legacySequence, 5, _manifestSequence);

    [Benchmark]
    public object MessagePackArteryRead() => _v2System.Serialization.Deserialize(_v2Sequence, 45, _manifestSequence);

    private int WriteToBuffer(SerializerV2 serializer)
    {
        _buffer.Clear();
        return serializer.Serialize(_message, _buffer);
    }

    protected static readonly UniqueAddress Node1 = new(new Address("akka.tcp", "cluster", "node1", 2552), (1L << 40) + 17);

    internal static Gossip CreateGossip(int memberCount)
    {
        var nodes = Enumerable.Range(0, memberCount)
            .Select(index => new UniqueAddress(new Address("akka.tcp", "cluster", "node" + (index + 1), 2552), (1L << 40) + index)).ToArray();
        var members = nodes.Select((node, index) => Member.Create(node, index + 1, MemberStatus.Up,
            ImmutableHashSet.Create("backend", "role" + index % 4), AppVersion.Create("1.2." + index % 3)));
        var records = nodes.Skip(1).Take(memberCount / 4)
            .Select(node => new Reachability.Record(nodes[0], node, Reachability.ReachabilityStatus.Unreachable, 3)).ToImmutableList();
        var versions = nodes.Aggregate(ImmutableDictionary<UniqueAddress, long>.Empty, (map, node) => map.Add(node, 5));
        var clock = nodes.Aggregate(VectorClock.Create(), (acc, node) => acc.Increment(VectorClock.Node.Create(node.ToString())));
        return new Gossip(ImmutableSortedSet.CreateRange(Member.Ordering, members),
            new GossipOverview(nodes.Take(Math.Max(1, memberCount / 2)).ToImmutableHashSet(), new Reachability(records, versions)),
            clock, ImmutableDictionary<UniqueAddress, long>.Empty.Add(new UniqueAddress(nodes[0].Address, 99), 123456789));
    }
}

[Config(typeof(MicroBenchmarkConfig))]
public class ClusterProtocolSerializerBenchmarks : ClusterProtocolBenchmarkBase
{
    [Params("Heartbeat", "HeartbeatRsp", "InitJoin", "Join", "GossipStatus", "RouterPool")]
    public string Shape { get; set; } = "Heartbeat";

    protected override string Describe() => Shape;

    protected override object CreateMessage() => Shape switch
    {
        "Heartbeat" => new ClusterHeartbeatSender.Heartbeat(Node1.Address, 17, 1234),
        "HeartbeatRsp" => new ClusterHeartbeatSender.HeartbeatRsp(Node1, 17, 1234),
        "InitJoin" => new InternalClusterAction.InitJoin(),
        "Join" => new InternalClusterAction.Join(Node1, ImmutableHashSet.Create("backend"), AppVersion.Create("1.2.3")),
        "GossipStatus" => new GossipStatus(Node1, CreateGossip(3).Version),
        "RouterPool" => new ClusterRouterPool(new RoundRobinPool(4), new ClusterRouterPoolSettings(13, 5, true, "backend")),
        _ => throw new InvalidOperationException($"Unknown benchmark shape [{Shape}]")
    };
}

[Config(typeof(MicroBenchmarkConfig))]
public class ClusterGossipSerializerBenchmarks : ClusterProtocolBenchmarkBase
{
    [Params("Welcome", "GossipEnvelope")]
    public string Shape { get; set; } = "Welcome";

    [Params(3, 50, 200)]
    public int MemberCount { get; set; }

    protected override string Describe() => $"{Shape}({MemberCount} members)";

    protected override object CreateMessage() => Shape switch
    {
        "Welcome" => new InternalClusterAction.Welcome(Node1, CreateGossip(MemberCount)),
        "GossipEnvelope" => new GossipEnvelope(Node1, new UniqueAddress(new Address("akka.tcp", "cluster", "node2", 2553), 18), CreateGossip(MemberCount)),
        _ => throw new InvalidOperationException($"Unknown benchmark shape [{Shape}]")
    };
}
