//-----------------------------------------------------------------------
// <copyright file="StreamRefSerializerBenchmarks.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Collections.Immutable;
using System.Text;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Benchmarks.Configurations;
using Akka.Configuration;
using Akka.Remote.Serialization;
using Akka.Serialization;
using Akka.Serialization.V2;
using Akka.Streams.Implementation.StreamRef;
using BenchmarkDotNet.Attributes;

namespace Akka.Benchmarks.Serialization;

[AkkaSerializable(Manifest = "stream-ref-bench-element")]
internal sealed record StreamRefBenchElement(
    [property: AkkaField(1)] string OrderId,
    [property: AkkaField(2)] int Quantity,
    [property: AkkaField(3)] string Sku) : IStreamRefBenchElement;

internal interface IStreamRefBenchElement
{
}

[AkkaSerializer<IStreamRefBenchElement>("stream-ref-bench-element", 18420)]
internal sealed partial class StreamRefBenchElementSerializer : AkkaSerializer
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}

/// <summary>
/// Compare actual id 30/70 bindings through the same entry points the transport uses: native buffer writes and the
/// Artery read, <see cref="Akka.Serialization.Serialization.Deserialize(ReadOnlySequence{byte}, int, ReadOnlySequence{byte})"/>.
/// The legacy rows include the <see cref="SerializerV1Adapter"/> payload copy. <c>SequencedOnNext</c> is the hot path,
/// once per stream element; the generated element is written inline by V2 and as separate bytes by legacy.
/// </summary>
[Config(typeof(MicroBenchmarkConfig))]
public class StreamRefSerializerBenchmarks
{
    private ExtendedActorSystem _legacySystem = null!;
    private ExtendedActorSystem _v2System = null!;
    private Serializer _legacy = null!;
    private SerializerV2 _legacyAdapter = null!;
    private SerializerV2 _generated = null!;
    private object _message = null!;
    private int _expectedSeqNr;
    private ReadOnlySequence<byte> _legacySequence;
    private ReadOnlySequence<byte> _v2Sequence;
    private ReadOnlySequence<byte> _manifestSequence;
    private readonly ArrayBufferWriter<byte> _buffer = new();

    [Params("SequencedOnNextString", "SequencedOnNextGenerated", "CumulativeDemand")]
    public string Shape { get; set; } = "SequencedOnNextString";

    [GlobalSetup]
    public void Setup()
    {
        _legacySystem = CreateSystem(false);
        _v2System = CreateSystem(true);
        _message = Shape switch
        {
            "SequencedOnNextString" => new SequencedOnNext(1_024, "order-created:7f3c9a1e-5b2d-4c8e-9f61-0a2b3c4d5e6f:quantity=3"),
            "SequencedOnNextGenerated" => new SequencedOnNext(1_024, new StreamRefBenchElement("7f3c9a1e-5b2d-4c8e-9f61-0a2b3c4d5e6f", 3, "WIDGET-42")),
            "CumulativeDemand" => new CumulativeDemand(4_096),
            _ => throw new InvalidOperationException($"Unknown benchmark shape [{Shape}]")
        };
        _expectedSeqNr = _message switch { SequencedOnNext n => (int)n.SeqNr, CumulativeDemand d => (int)d.SeqNr, _ => 0 };
        _legacy = _legacySystem.Serialization.FindSerializerFor(_message);
        _generated = (SerializerV2)_v2System.Serialization.FindSerializerFor(_message);
        _legacyAdapter = new SerializerV1Adapter(_legacySystem, _legacy);
        var manifest = Akka.Serialization.Serialization.ManifestFor(_legacy, _message);
        if (_legacy.Identifier != 30 || _generated.Identifier != 70 || _generated.Manifest(_message) != manifest)
            throw new InvalidOperationException("Stream ref benchmark selected the wrong ids or manifests.");
        var legacyBytes = _legacy.ToBinary(_message);
        var v2Bytes = _generated.ToBinary(_message);
        _legacySequence = new ReadOnlySequence<byte>(legacyBytes);
        _v2Sequence = new ReadOnlySequence<byte>(v2Bytes);
        _manifestSequence = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(manifest));
        foreach (var restored in new[] { ProtobufArteryRead(), MessagePackArteryRead() })
        {
            var seqNr = restored switch { SequencedOnNext n => (int)n.SeqNr, CumulativeDemand d => (int)d.SeqNr, _ => -1 };
            var payloadMatches = restored is not SequencedOnNext received || received.Payload.Equals(((SequencedOnNext)_message).Payload);
            if (restored.GetType() != _message.GetType() || seqNr != _expectedSeqNr || !payloadMatches)
                throw new InvalidOperationException("Stream ref benchmark failed full-member validation.");
        }
        Console.WriteLine($"{Shape}: protobuf={legacyBytes.Length}B MessagePack={v2Bytes.Length}B");
    }

    private static ExtendedActorSystem CreateSystem(bool v2)
    {
        var config = ConfigurationFactory.ParseString($$"""
            akka.actor.provider = remote
            akka.remote.dot-netty.tcp.hostname = "127.0.0.1"
            akka.remote.dot-netty.tcp.port = 0
            akka.actor.serialization-v2 = {{(v2 ? "on" : "off")}}
            """).WithFallback(ConfigurationFactory.FromResource<PrimitiveSerializers>("Akka.Remote.Configuration.Remote.conf"));
        return (ExtendedActorSystem)ActorSystem.Create("stream-ref-bench", ActorSystemSetup.Create(
            BootstrapSetup.Create().WithConfig(config),
            SerializationSetup.Create(system => ImmutableHashSet.Create(StreamRefBenchElementSerializer.CreateSerializerDetails(system)))));
    }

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
    public object ProtobufArteryRead() => _v2System.Serialization.Deserialize(_legacySequence, 30, _manifestSequence);

    [Benchmark]
    public object MessagePackArteryRead() => _v2System.Serialization.Deserialize(_v2Sequence, 70, _manifestSequence);

    private int WriteToBuffer(SerializerV2 serializer)
    {
        _buffer.Clear();
        return serializer.Serialize(_message, _buffer);
    }
}
