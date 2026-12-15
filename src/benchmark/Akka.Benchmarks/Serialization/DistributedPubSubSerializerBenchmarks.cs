//-----------------------------------------------------------------------
// <copyright file="DistributedPubSubSerializerBenchmarks.cs" company="Akka.NET Project">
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
using Akka.Cluster.Tools.PublishSubscribe;
using Akka.Cluster.Tools.PublishSubscribe.Internal;
using Akka.Configuration;
using Akka.Remote.Serialization;
using Akka.Serialization;
using BenchmarkDotNet.Attributes;
using Status = Akka.Cluster.Tools.PublishSubscribe.Internal.Status;

namespace Akka.Benchmarks.Serialization;

/// <summary>
/// Compare actual id 9/49 bindings through the same entry points the transport uses: native buffer writes and the
/// Artery read, <see cref="Akka.Serialization.Serialization.Deserialize(ReadOnlySequence{byte}, int, ReadOnlySequence{byte})"/>.
/// The legacy rows include the <see cref="SerializerV1Adapter"/> payload copy. Messages that wrap a user payload are in
/// <see cref="DistributedPubSubPayloadSerializerBenchmarks"/>; registry gossip is in
/// <see cref="DistributedPubSubStatusSerializerBenchmarks"/> and <see cref="DistributedPubSubDeltaSerializerBenchmarks"/>.
/// </summary>
public abstract class DistributedPubSubBenchmarkBase
{
    private ExtendedActorSystem _legacySystem = null!;
    private ExtendedActorSystem _v2System = null!;
    private Serializer _legacy = null!;
    private SerializerV2 _legacyAdapter = null!;
    private SerializerV2 _generated = null!;
    private object _message = null!;
    private ReadOnlySequence<byte> _legacySequence;
    private ReadOnlySequence<byte> _v2Sequence;
    private ReadOnlySequence<byte> _manifestSequence;
    private readonly ArrayBufferWriter<byte> _buffer = new();

    protected abstract object CreateMessage(ExtendedActorSystem system);

    protected abstract string Describe();

    [GlobalSetup]
    public void Setup()
    {
        _legacySystem = (ExtendedActorSystem)ActorSystem.Create("pubsub-bench", Config(false));
        _v2System = (ExtendedActorSystem)ActorSystem.Create("pubsub-bench", Config(true));
        _message = CreateMessage(_v2System);
        _legacy = _legacySystem.Serialization.FindSerializerFor(_message);
        _generated = (SerializerV2)_v2System.Serialization.FindSerializerFor(_message);
        _legacyAdapter = new SerializerV1Adapter(_legacySystem, _legacy);
        var manifest = Akka.Serialization.Serialization.ManifestFor(_legacy, _message);
        if (_legacy.Identifier != 9 || _generated.Identifier != 49 || _generated.Manifest(_message) != manifest)
            throw new InvalidOperationException("PubSub benchmark selected the wrong ids or manifests.");
        var legacyBytes = _legacy.ToBinary(_message);
        var v2Bytes = _generated.ToBinary(_message);
        _legacySequence = new ReadOnlySequence<byte>(legacyBytes);
        _v2Sequence = new ReadOnlySequence<byte>(v2Bytes);
        _manifestSequence = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(manifest));
        foreach (var restored in new[] { ProtobufArteryRead(), MessagePackArteryRead() })
        {
            // Dictionaries are written in hash order, so compare the domain value rather than the bytes.
            if (restored.GetType() != _message.GetType() || !restored.Equals(_message))
                throw new InvalidOperationException("PubSub benchmark failed full-member validation.");
        }
        Console.WriteLine($"{Describe()}: protobuf={legacyBytes.Length}B MessagePack={v2Bytes.Length}B");
    }

    private static Config Config(bool v2) => ConfigurationFactory.ParseString($$"""
        akka.actor.provider = cluster
        akka.remote.dot-netty.tcp.hostname = "127.0.0.1"
        akka.remote.dot-netty.tcp.port = 0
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
    public object ProtobufArteryRead() => _v2System.Serialization.Deserialize(_legacySequence, 9, _manifestSequence);

    [Benchmark]
    public object MessagePackArteryRead() => _v2System.Serialization.Deserialize(_v2Sequence, 49, _manifestSequence);

    private int WriteToBuffer(SerializerV2 serializer)
    {
        _buffer.Clear();
        return serializer.Serialize(_message, _buffer);
    }

    protected static Address Node(int index) => new("akka.tcp", "cluster", $"10.0.{index / 250}.{index % 250 + 1}", 2552);

    // Versions are milliseconds since 0001-01-01, as the mediator's NextVersion makes them.
    protected const long BaseVersion = 63_900_000_000_000;
}

[Config(typeof(MicroBenchmarkConfig))]
public class DistributedPubSubPayloadSerializerBenchmarks : DistributedPubSubBenchmarkBase
{
    // A typical small application message carried as the user payload.
    private const string Payload = "order-created:7f3c9a1e-5b2d-4c8e-9f61-0a2b3c4d5e6f:quantity=3:sku=WIDGET-42";

    // SendToAll has the same shape as Send.
    [Params("Send", "Publish", "SendToOneSubscriber")]
    public string Shape { get; set; } = "Send";

    protected override string Describe() => Shape;

    protected override object CreateMessage(ExtendedActorSystem system) => Shape switch
    {
        "Send" => new Send("/user/orders/processor", Payload, true),
        "Publish" => new Publish("orders", Payload),
        "SendToOneSubscriber" => new SendToOneSubscriber(Payload),
        _ => throw new InvalidOperationException($"Unknown benchmark shape [{Shape}]")
    };
}

[Config(typeof(MicroBenchmarkConfig))]
public class DistributedPubSubStatusSerializerBenchmarks : DistributedPubSubBenchmarkBase
{
    [Params(3, 100)]
    public int NodeCount { get; set; }

    protected override string Describe() => $"Status({NodeCount} nodes)";

    protected override object CreateMessage(ExtendedActorSystem system) =>
        new Status(Enumerable.Range(0, NodeCount).ToImmutableDictionary(Node, index => BaseVersion + index), false);
}

/// <remarks>
/// A delta carries at most <c>max-delta-elements</c> (default 3000) registrations, so the largest case stays under it.
/// </remarks>
[Config(typeof(MicroBenchmarkConfig))]
public class DistributedPubSubDeltaSerializerBenchmarks : DistributedPubSubBenchmarkBase
{
    /// <summary>Nodes, and registrations (topics, groups and Put destinations) each node owns.</summary>
    public readonly record struct DeltaSize(int NodeCount, int TopicsPerNode)
    {
        public override string ToString() => $"{NodeCount}x{TopicsPerNode}";
    }

    public static DeltaSize[] Sizes { get; } = [new(3, 10), new(25, 100)];

    [ParamsSource(nameof(Sizes))]
    public DeltaSize Size { get; set; }

    protected override string Describe() => $"Delta({Size.NodeCount} nodes x {Size.TopicsPerNode} topics)";

    protected override object CreateMessage(ExtendedActorSystem system) =>
        new Delta(Enumerable.Range(0, Size.NodeCount).Select(index => CreateBucket(system, index)).ToImmutableList());

    // Each registration is a topic actor on its owner, as the mediator registers them: the key is the actor's path and
    // the value its ref on the owner's address.
    private Bucket CreateBucket(ExtendedActorSystem system, int index)
    {
        var owner = Node(index);
        var content = Enumerable.Range(0, Size.TopicsPerNode).ToImmutableDictionary(
            topic => $"/system/distributedPubSubMediator/topic-{topic}",
            topic => new ValueHolder(BaseVersion + topic,
                system.Provider.ResolveActorRef($"{owner}/system/distributedPubSubMediator/topic-{topic}#{1_000_000 + topic}")));
        return new Bucket(owner, BaseVersion + Size.TopicsPerNode, content);
    }
}
