//-----------------------------------------------------------------------
// <copyright file="CanonicalCollectionBenchmarks.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Benchmarks.Configurations;
using Akka.Serialization;
using Akka.Serialization.V2;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using MessagePack;

namespace Akka.Benchmarks.Serialization;

[MemoryDiagnoser]
[Config(typeof(MicroBenchmarkConfig))]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
public class CanonicalCollectionBenchmarks
{
    private readonly ArrayBufferWriter<byte> _output = new(4096);
    private ExtendedActorSystem _system = null!;
    private CanonicalCollectionBenchSerializer _serializer = null!;
    private BenchmarkStringDictionary _dictionary = null!;
    private BenchmarkStringSet _set = null!;

    [GlobalSetup]
    public void Setup()
    {
        _system = (ExtendedActorSystem)ActorSystem.Create("canonical-collection-bench");
        _serializer = new CanonicalCollectionBenchSerializer(_system);

        var dictionary = new Dictionary<string, int>(100);
        for (var i = 99; i >= 0; i--)
            dictionary.Add("key-" + i.ToString("D3", CultureInfo.InvariantCulture), i);

        _dictionary = new BenchmarkStringDictionary(dictionary);
        _set = new BenchmarkStringSet(dictionary.Keys.ToImmutableHashSet());
    }

    [GlobalCleanup]
    public async Task Cleanup() => await _system.Terminate();

    // These baselines write the same field framing and entries as the old generated loops.
    [Benchmark(Baseline = true), BenchmarkCategory("Dictionary")]
    public int WriteDictionaryInEnumerationOrder()
    {
        _output.ResetWrittenCount();
        var writer = new MessagePackWriter(_output);
        writer.WriteMapHeader(1);
        writer.Write(1);
        writer.WriteMapHeader(_dictionary.Entries.Count);
        foreach (var entry in _dictionary.Entries)
        {
            writer.Write(entry.Key);
            writer.Write(entry.Value);
        }

        writer.Flush();
        return _output.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("Dictionary")]
    public int WriteCanonicalDictionary()
    {
        _output.ResetWrittenCount();
        return _serializer.Serialize(_dictionary, _output);
    }

    [Benchmark(Baseline = true), BenchmarkCategory("Set")]
    public int WriteSetInEnumerationOrder()
    {
        _output.ResetWrittenCount();
        var writer = new MessagePackWriter(_output);
        writer.WriteMapHeader(1);
        writer.Write(1);
        writer.WriteArrayHeader(_set.Entries.Count);
        foreach (var item in _set.Entries)
            writer.Write(item);

        writer.Flush();
        return _output.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("Set")]
    public int WriteCanonicalSet()
    {
        _output.ResetWrittenCount();
        return _serializer.Serialize(_set, _output);
    }
}

public interface ICanonicalCollectionBenchProtocol;

[AkkaSerializer<ICanonicalCollectionBenchProtocol>("canonical-collection-bench", 120103)]
public sealed partial class CanonicalCollectionBenchSerializer : AkkaSerializer
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}

[AkkaSerializable(Manifest = "benchmark-string-dictionary")]
public sealed record BenchmarkStringDictionary(
    [property: AkkaField(1)] Dictionary<string, int> Entries) : ICanonicalCollectionBenchProtocol;

[AkkaSerializable(Manifest = "benchmark-string-set")]
public sealed record BenchmarkStringSet(
    [property: AkkaField(1)] ImmutableHashSet<string> Entries) : ICanonicalCollectionBenchProtocol;
