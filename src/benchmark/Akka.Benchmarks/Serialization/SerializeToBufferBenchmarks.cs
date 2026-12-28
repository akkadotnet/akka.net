//-----------------------------------------------------------------------
// <copyright file="SerializeToBufferBenchmarks.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Immutable;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Benchmarks.Configurations;
using Akka.Configuration;
using Akka.Serialization;
using BenchmarkDotNet.Attributes;

namespace Akka.Benchmarks.Serialization;

/// <summary>
/// What a persistence plugin pays to serialize one payload: a new array from <c>ToBinary</c>, or
/// <c>Serialization.Serialize</c> into a writer it reuses.
/// </summary>
[Config(typeof(MicroBenchmarkConfig))]
public class SerializeToBufferBenchmarks
{
    private ExtendedActorSystem _system = null!;
    private BenchmarkBytesLeaf _payload = null!;
    private PooledPayloadWriter _writer = null!;

    [Params(128, 4096)]
    public int PayloadBytes { get; set; }

    [Params(false, true)]
    public bool GeneratedV2 { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _system = (ExtendedActorSystem)ActorSystem.Create("serialize-to-buffer-bench", BytesLeafSetup.Create(GeneratedV2, "akka.loglevel = OFF"));
        _payload = new BenchmarkBytesLeaf(new byte[PayloadBytes]);
        _writer = new PooledPayloadWriter(2 * PayloadBytes);
        SerializeToWriter();
        if (!ToBinary().AsSpan().SequenceEqual(_writer.WrittenSpan))
            throw new InvalidOperationException("The two paths wrote different bytes.");
    }

    [GlobalCleanup]
    public Task Cleanup()
    {
        _writer.Dispose();
        return _system.Terminate().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Benchmark(Baseline = true)]
    public byte[] ToBinary()
    {
        var serializer = _system.Serialization.FindSerializerForType(_payload.GetType());
        var bytes = Akka.Serialization.Serialization.WithTransport(
            _system, (serializer, _payload), static s => s.serializer.ToBinary(s._payload));
        _ = serializer.Manifest(_payload);
        return bytes;
    }

    [Benchmark]
    public int SerializeToWriter()
    {
        _writer.Reset();
        return _system.Serialization.Serialize(_payload, _writer).BytesWritten;
    }
}

/// <summary>Binds <see cref="BenchmarkBytesLeaf"/> to its generated V2 serializer or to <see cref="BytesLeafV1Serializer"/>.</summary>
internal static class BytesLeafSetup
{
    public static ActorSystemSetup Create(bool generatedV2, Config config)
        => ActorSystemSetup.Create(
            BootstrapSetup.Create().WithConfig(config),
            SerializationSetup.Create(system => ImmutableHashSet.Create(generatedV2
                ? EnvelopeBenchmarkSerializer.CreateSerializerDetails(system)
                : SerializerDetails.Create("bytes-leaf-v1", new BytesLeafV1Serializer(system), ImmutableHashSet.Create(typeof(BenchmarkBytesLeaf))))));
}

/// <summary>A V1 serializer that allocates little beyond the arrays its contract needs.</summary>
internal sealed class BytesLeafV1Serializer(ExtendedActorSystem system) : SerializerWithStringManifest(system)
{
    public override int Identifier => 9501;

    public override string Manifest(object obj) => "b";

    public override byte[] ToBinary(object obj) => ((BenchmarkBytesLeaf)obj).Bytes.AsSpan().ToArray();

    public override object FromBinary(byte[] bytes, string manifest) => new BenchmarkBytesLeaf(bytes);
}
