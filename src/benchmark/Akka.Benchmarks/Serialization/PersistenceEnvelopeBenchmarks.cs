//-----------------------------------------------------------------------
// <copyright file="PersistenceEnvelopeBenchmarks.cs" company="Akka.NET Project">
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
using Akka.Persistence;
using Akka.Persistence.Serialization;
using Akka.Serialization;
using BenchmarkDotNet.Attributes;

namespace Akka.Benchmarks.Serialization;

/// <summary>
/// Measures the core persistence envelopes with a generated MessagePack V2 serializer
/// and the default JSON serializer, using the same event and snapshot data.
/// </summary>
[Config(typeof(MicroBenchmarkConfig))]
public class PersistenceEnvelopeBenchmarks
{
    private ExtendedActorSystem _system = null!;
    private PersistenceMessageSerializer _eventSerializer = null!;
    private PersistenceSnapshotSerializer _snapshotSerializer = null!;
    private Persistent _event = null!;
    private Snapshot _snapshot = null!;
    private byte[] _eventBytes = null!;
    private byte[] _snapshotBytes = null!;

    [Params(32, 4096)]
    public int PayloadBytes { get; set; }

    [Params(false, true)]
    public bool GeneratedV2 { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var setup = GeneratedV2
            ? ActorSystemSetup.Create(SerializationSetup.Create(system =>
                ImmutableHashSet.Create(EnvelopeBenchmarkSerializer.CreateSerializerDetails(system))))
            : ActorSystemSetup.Create(BootstrapSetup.Create().WithConfig("akka.actor.serialization-settings.allow-unregistered-types = on"));
        _system = (ExtendedActorSystem)ActorSystem.Create("persistence-envelope-bench", setup);

        var data = new byte[PayloadBytes];
        new Random(42).NextBytes(data);
        var payload = new BenchmarkBytesLeaf(data);
        var serializer = _system.Serialization.FindSerializerFor(payload);
        if (GeneratedV2 ? serializer is not EnvelopeBenchmarkSerializer : serializer is not NewtonSoftJsonSerializer)
            throw new InvalidOperationException($"Unexpected persistence payload serializer: {serializer.GetType()}.");

        _event = new Persistent(payload, sequenceNr: 42, persistenceId: "orders-123", sender: ActorRefs.NoSender);
        _snapshot = new Snapshot(payload);
        _eventSerializer = new PersistenceMessageSerializer(_system);
        _snapshotSerializer = new PersistenceSnapshotSerializer(_system);
        _eventBytes = EncodeEvent();
        _snapshotBytes = EncodeSnapshot();

        var restoredEvent = DecodeEvent();
        var restoredSnapshot = DecodeSnapshot();
        if (restoredEvent.Payload is not BenchmarkBytesLeaf restoredEventPayload ||
            !data.AsSpan().SequenceEqual(restoredEventPayload.Bytes) ||
            restoredEvent.SequenceNr != _event.SequenceNr || restoredEvent.PersistenceId != _event.PersistenceId ||
            restoredSnapshot.Data is not BenchmarkBytesLeaf restoredSnapshotPayload ||
            !data.AsSpan().SequenceEqual(restoredSnapshotPayload.Bytes))
            throw new InvalidOperationException("Persistence envelope round-trip failed.");

        Console.WriteLine($"Payload={PayloadBytes}B V2={GeneratedV2} event={_eventBytes.Length}B snapshot={_snapshotBytes.Length}B");
    }

    [GlobalCleanup]
    public Task Cleanup() => _system.Terminate().WaitAsync(TimeSpan.FromSeconds(10));

    [Benchmark]
    public byte[] EncodeEvent() => _eventSerializer.ToBinary(_event);

    [Benchmark]
    public Persistent DecodeEvent() => _eventSerializer.FromBinary<Persistent>(_eventBytes);

    [Benchmark]
    public byte[] EncodeSnapshot() => _snapshotSerializer.ToBinary(_snapshot);

    [Benchmark]
    public Snapshot DecodeSnapshot() => _snapshotSerializer.FromBinary<Snapshot>(_snapshotBytes);
}
