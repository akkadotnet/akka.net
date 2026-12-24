//-----------------------------------------------------------------------
// <copyright file="GeneratedFieldlessMessageBenchmarks.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Text;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Benchmarks.Configurations;
using Akka.Serialization;
using Akka.Serialization.V2;
using BenchmarkDotNet.Attributes;

namespace Akka.Benchmarks.Serialization;

/// <summary>
/// Measures generated V2 serializers for fieldless messages (AllowEmpty) against a one-field control.
/// </summary>
[MemoryDiagnoser]
[Config(typeof(MicroBenchmarkConfig))]
public class GeneratedFieldlessMessageBenchmarks
{
    private const string SignalManifest = "fieldless-signal-v1";
    private const string PlainManifest = "fieldless-plain-v1";
    private const string OneFieldManifest = "fieldless-one-field-v1";

    private ExtendedActorSystem _system = null!;
    private FieldlessBenchSerializer _generated = null!;
    private SerializerV2 _generatedV2 = null!;
    private PooledPayloadWriter _writer = null!;

    private FieldlessSignal _signal = null!;
    private FieldlessPlain _plain = null!;
    private OneFieldMessage _oneField = null!;

    private byte[] _signalBytes = null!;
    private byte[] _plainBytes = null!;
    private byte[] _oneFieldBytes = null!;

    private ReadOnlySequence<byte> _signalUtf8;
    private ReadOnlySequence<byte> _plainUtf8;

    [GlobalSetup]
    public void Setup()
    {
        _system = (ExtendedActorSystem)ActorSystem.Create("generated-fieldless-bench");
        _generated = new FieldlessBenchSerializer(_system);
        _generatedV2 = _generated;
        _writer = new PooledPayloadWriter(4096);

        _signal = FieldlessSignal.Instance;
        _plain = new FieldlessPlain();
        _oneField = new OneFieldMessage(42);

        _signalBytes = _generated.ToBinary(_signal);
        _plainBytes = _generated.ToBinary(_plain);
        _oneFieldBytes = _generated.ToBinary(_oneField);

        _signalUtf8 = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(SignalManifest));
        _plainUtf8 = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(PlainManifest));

        AssertSingleEmptyMap(_signalBytes, nameof(FieldlessSignal));
        AssertSingleEmptyMap(_plainBytes, nameof(FieldlessPlain));

        if (_generated.Manifest(_signal) != SignalManifest
            || _generated.Manifest(_plain) != PlainManifest
            || _generated.Manifest(_oneField) != OneFieldManifest)
            throw new InvalidOperationException("Unexpected generated manifest.");

        AssertEqual(_signal, _generatedV2.Deserialize(new ReadOnlySequence<byte>(_signalBytes), SignalManifest), "signal/string");
        AssertEqual(_signal, _generatedV2.Deserialize(new ReadOnlySequence<byte>(_signalBytes), _signalUtf8), "signal/utf8");
        AssertEqual(_plain, _generatedV2.Deserialize(new ReadOnlySequence<byte>(_plainBytes), PlainManifest), "plain/string");
        AssertEqual(_plain, _generatedV2.Deserialize(new ReadOnlySequence<byte>(_plainBytes), _plainUtf8), "plain/utf8");
        AssertEqual(_oneField, _generatedV2.Deserialize(new ReadOnlySequence<byte>(_oneFieldBytes), OneFieldManifest), "onefield/string");

        // Buffer-write path must produce identical bytes to ToBinary.
        _writer.Reset();
        var written = _generated.Serialize(_oneField, _writer);
        if (written != _oneFieldBytes.Length || !_writer.WrittenSpan.SequenceEqual(_oneFieldBytes))
            throw new InvalidOperationException("Buffer write bytes differ from ToBinary for OneFieldMessage.");
        _writer.Reset();
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        _writer.Dispose();
        await _system.Terminate();
    }

    private static void AssertSingleEmptyMap(byte[] bytes, string name)
    {
        if (bytes.Length != 1 || bytes[0] != 0x80)
            throw new InvalidOperationException($"Expected [{name}] to serialize to the single byte 0x80 but got [{BitConverter.ToString(bytes)}].");
    }

    private static void AssertEqual(object expected, object actual, string label)
    {
        if (!expected.Equals(actual))
            throw new InvalidOperationException($"Round trip mismatch [{label}]: expected [{expected}] got [{actual}].");
    }

    // ---- FieldlessSignal, generated ----

    [Benchmark]
    [BenchmarkCategory("Signal", "BufferWrite")]
    public int Signal_BufferWrite()
    {
        _writer.Reset();
        return _generated.Serialize(_signal, _writer);
    }

    [Benchmark]
    [BenchmarkCategory("Signal", "Read")]
    public object Signal_ReadStringManifest() => _generatedV2.Deserialize(new ReadOnlySequence<byte>(_signalBytes), SignalManifest);

    [Benchmark]
    [BenchmarkCategory("Signal", "Read")]
    public object Signal_ReadUtf8Manifest() => _generatedV2.Deserialize(new ReadOnlySequence<byte>(_signalBytes), _signalUtf8);

    // ---- FieldlessPlain, generated ----

    [Benchmark]
    [BenchmarkCategory("Plain", "BufferWrite")]
    public int Plain_BufferWrite()
    {
        _writer.Reset();
        return _generated.Serialize(_plain, _writer);
    }

    [Benchmark]
    [BenchmarkCategory("Plain", "Read")]
    public object Plain_ReadStringManifest() => _generatedV2.Deserialize(new ReadOnlySequence<byte>(_plainBytes), PlainManifest);

    [Benchmark]
    [BenchmarkCategory("Plain", "Read")]
    public object Plain_ReadUtf8Manifest() => _generatedV2.Deserialize(new ReadOnlySequence<byte>(_plainBytes), _plainUtf8);

    // ---- OneFieldMessage control, generated ----

    [Benchmark]
    [BenchmarkCategory("OneField", "BufferWrite")]
    public int OneField_BufferWrite()
    {
        _writer.Reset();
        return _generated.Serialize(_oneField, _writer);
    }

    [Benchmark]
    [BenchmarkCategory("OneField", "Read")]
    public object OneField_ReadStringManifest() => _generatedV2.Deserialize(new ReadOnlySequence<byte>(_oneFieldBytes), OneFieldManifest);
}

public interface IFieldlessBenchProtocol
{
}

[AkkaSerializable(Manifest = "fieldless-signal-v1", AllowEmpty = true)]
public sealed record FieldlessSignal : IFieldlessBenchProtocol
{
    public static readonly FieldlessSignal Instance = new();

    public FieldlessSignal()
    {
    }
}

[AkkaSerializable(Manifest = "fieldless-plain-v1", AllowEmpty = true)]
public sealed record FieldlessPlain : IFieldlessBenchProtocol
{
    public FieldlessPlain()
    {
    }
}

[AkkaSerializable(Manifest = "fieldless-one-field-v1")]
public sealed record OneFieldMessage([property: AkkaField(1)] int Value) : IFieldlessBenchProtocol;

[AkkaSerializer<IFieldlessBenchProtocol>("fieldless-benchmark", 130001)]
public sealed partial class FieldlessBenchSerializer : AkkaSerializer
{
    public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
}
