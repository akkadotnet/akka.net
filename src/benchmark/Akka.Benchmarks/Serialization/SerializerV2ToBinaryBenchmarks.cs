//-----------------------------------------------------------------------
// <copyright file="SerializerV2ToBinaryBenchmarks.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Benchmarks.Configurations;
using Akka.Serialization;
using Akka.Serialization.V2;
using BenchmarkDotNet.Attributes;

namespace Akka.Benchmarks.Serialization;

/// <summary>
/// Measures <c>ToBinary</c> (byte[] result) for generated and hand-written V2 serializers against
/// encode-only and allocate-and-copy reference points.
/// </summary>
[MemoryDiagnoser]
[Config(typeof(MicroBenchmarkConfig))]
public class SerializerV2ToBinaryBenchmarks
{
    public enum PayloadSize
    {
        Tiny,
        Small,
        Large
    }

    [Params(PayloadSize.Tiny, PayloadSize.Small, PayloadSize.Large)]
    public PayloadSize Size { get; set; }

    private ExtendedActorSystem _system = null!;
    private ToBinaryBenchSerializer _generated = null!;
    private ExactHintSerializer _exact = null!;
    private UnknownHintSerializer _unknown = null!;
    private PooledPayloadWriter _writer = null!;

    private object _message = null!;
    private byte[] _bytes = null!;

    [GlobalSetup]
    public void Setup()
    {
        _system = (ExtendedActorSystem)ActorSystem.Create("serializerv2-tobinary-bench");
        _generated = new ToBinaryBenchSerializer(_system);
        _writer = new PooledPayloadWriter(8192);

        _message = Size switch
        {
            PayloadSize.Tiny => new TinyMessage(),
            PayloadSize.Small => new SmallMessage(
                123456789L,
                42,
                true,
                3.14159,
                "0123456789012345678901234567890123456789012345678901234567890123"),
            PayloadSize.Large => new LargeMessage(CreateLargePayload(), 7),
            _ => throw new InvalidOperationException()
        };

        var expected = new ArrayBufferWriter<byte>();
        _generated.Serialize(_message, expected);
        _bytes = expected.WrittenSpan.ToArray();

        var viaToBinary = _generated.ToBinary(_message);
        if (!viaToBinary.AsSpan().SequenceEqual(_bytes))
            throw new InvalidOperationException($"ToBinary bytes differ from Serialize bytes for [{Size}].");

        _writer.Reset();
        var written = _generated.Serialize(_message, _writer);
        if (written != _bytes.Length || !_writer.WrittenSpan.SequenceEqual(_bytes))
            throw new InvalidOperationException($"Pooled writer bytes differ from Serialize bytes for [{Size}].");
        _writer.Reset();

        _exact = new ExactHintSerializer(_system, _bytes);
        _unknown = new UnknownHintSerializer(_system, _bytes);
        if (!_exact.ToBinary(_message).AsSpan().SequenceEqual(_bytes) || !_unknown.ToBinary(_message).AsSpan().SequenceEqual(_bytes))
            throw new InvalidOperationException($"Hand-written serializer bytes differ for [{Size}].");
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        _writer.Dispose();
        await _system.Terminate();
    }

    private static byte[] CreateLargePayload()
    {
        var bytes = new byte[4096];
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] = (byte)(i * 31);
        return bytes;
    }

    [Benchmark]
    public byte[] Generated_ToBinary() => _generated.ToBinary(_message);

    [Benchmark]
    public int Generated_BufferWrite()
    {
        _writer.Reset();
        return _generated.Serialize(_message, _writer);
    }

    [Benchmark]
    public byte[] Floor_AllocateAndCopy()
    {
        var a = new byte[_bytes.Length];
        _bytes.CopyTo(a, 0);
        return a;
    }

    [Benchmark]
    public byte[] HandWritten_ExactHint_ToBinary() => _exact.ToBinary(_message);

    [Benchmark]
    public byte[] HandWritten_UnknownHint_ToBinary() => _unknown.ToBinary(_message);
}

public interface IToBinaryBenchProtocol
{
}

[AkkaSerializable(Manifest = "tobinary-tiny-v1", AllowEmpty = true)]
public sealed record TinyMessage : IToBinaryBenchProtocol
{
    public TinyMessage()
    {
    }
}

[AkkaSerializable(Manifest = "tobinary-small-v1")]
public sealed record SmallMessage(
    [property: AkkaField(1)] long Sequence,
    [property: AkkaField(2)] int Count,
    [property: AkkaField(3)] bool Flag,
    [property: AkkaField(4)] double Ratio,
    [property: AkkaField(5)] string Text) : IToBinaryBenchProtocol;

[AkkaSerializable(Manifest = "tobinary-large-v1")]
public sealed record LargeMessage(
    [property: AkkaField(1)] byte[] Data,
    [property: AkkaField(2)] int Tag) : IToBinaryBenchProtocol;

[AkkaSerializer<IToBinaryBenchProtocol>("tobinary-benchmark", 130011)]
public sealed partial class ToBinaryBenchSerializer : AkkaSerializer
{
    public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
}

/// <summary>Hand-written V2 serializer that copies a prebuilt payload and reports the exact size hint.</summary>
public sealed class ExactHintSerializer : SerializerV2
{
    private readonly byte[] _payload;

    public ExactHintSerializer(ExtendedActorSystem system, byte[] payload) : base(system)
    {
        _payload = payload;
    }

    public override int Identifier => 130012;

    public override string Manifest(object obj) => "bench";

    public override int SizeHint(object obj) => _payload.Length;

    public override int Serialize(object obj, IBufferWriter<byte> writer)
    {
        var n = _payload.Length;
        _payload.AsSpan().CopyTo(writer.GetSpan(n));
        writer.Advance(n);
        return n;
    }

    public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest) => _payload;
}

/// <summary>Hand-written V2 serializer that copies a prebuilt payload and leaves SizeHint as UnknownSize.</summary>
public sealed class UnknownHintSerializer : SerializerV2
{
    private readonly byte[] _payload;

    public UnknownHintSerializer(ExtendedActorSystem system, byte[] payload) : base(system)
    {
        _payload = payload;
    }

    public override int Identifier => 130013;

    public override string Manifest(object obj) => "bench";

    public override int Serialize(object obj, IBufferWriter<byte> writer)
    {
        var n = _payload.Length;
        _payload.AsSpan().CopyTo(writer.GetSpan(n));
        writer.Advance(n);
        return n;
    }

    public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest) => _payload;
}
