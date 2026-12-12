// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Cluster;
using Akka.Cluster.Serialization;
using Akka.Serialization;
using Akka.Serialization.V2;
using Google.Protobuf;
using MessagePack;
using SerializerFoundation;

namespace Akka.DistributedData.Serialization;

/// <summary>
/// Reads the original dictionary without projecting its values into temporary wire objects.
/// Enumeration sorts the keys to keep the wire bytes independent of the map's internal order.
/// </summary>
internal class OrdinalEntries<T>(IImmutableDictionary<string, T> entries) : IReadOnlyDictionary<string, T>
{
    internal IImmutableDictionary<string, T> Entries { get; } = entries;

    public int Count => Entries.Count;
    public IEnumerable<string> Keys => Entries.Keys;
    public IEnumerable<T> Values => Entries.Values;
    public T this[string key] => Entries[key];
    public bool ContainsKey(string key) => Entries.ContainsKey(key);
    public bool TryGetValue(string key, out T value) => Entries.TryGetValue(key, out value!);

    public IEnumerator<KeyValuePair<string, T>> GetEnumerator()
        => Entries.Count <= 1 ? Entries.GetEnumerator() : Entries.OrderBy(entry => entry.Key, StringComparer.Ordinal).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

internal sealed class DigestFormatter : IAkkaMessagePackFormatter<ByteString>
{
    public void Write(ref BufferWriterWriteBuffer writer, ByteString value) => writer.WriteBinary(value.Span);

    public ByteString Read(ref MessagePackReader reader)
    {
        if (reader.TryReadNil())
            throw new SerializationException("Missing Replicator status digest.");
        return UnsafeByteOperations.UnsafeWrap(reader.ReadBinary());
    }

    public int SizeOf(ByteString value) => SerializerV2.UnknownSize;
}

internal sealed class ReadConsistencyFormatter : IAkkaMessagePackFormatter<IReadConsistency>
{
    public void Write(ref BufferWriterWriteBuffer writer, IReadConsistency value)
    {
        var kind = value switch
        {
            ReadLocal => 0,
            ReadFrom => 1,
            ReadMajority => 2,
            ReadMajorityPlus => 3,
            ReadAll => 4,
            _ => throw new SerializationException($"Unsupported read consistency [{value.GetType()}].")
        };

        writer.WriteArrayHeader(kind switch { 0 => 1, 4 => 2, 3 => 4, _ => 3 });
        writer.WriteInt32(kind);
        if (kind == 0)
            return;

        writer.WriteInt64(value.Timeout.Ticks);
        switch (value)
        {
            case ReadFrom from:
                writer.WriteInt32(from.N);
                break;
            case ReadMajority majority:
                writer.WriteInt32(majority.MinCapacity);
                break;
            case ReadMajorityPlus majorityPlus:
                writer.WriteInt32(majorityPlus.Additional);
                writer.WriteInt32(majorityPlus.MinCapacity);
                break;
        }
    }

    public IReadConsistency Read(ref MessagePackReader reader)
    {
        var count = reader.ReadArrayHeader();
        if (count == 0)
            throw new SerializationException("Missing read consistency discriminator.");

        var kind = reader.ReadInt32();
        IReadConsistency value = kind switch
        {
            0 => ReadLocal.Instance,
            1 when count >= 3 => new ReadFrom(ReadCountAfterTimeout(ref reader, out var fromTimeout), fromTimeout),
            2 when count >= 3 => new ReadMajority(TimeSpan.FromTicks(reader.ReadInt64()), reader.ReadInt32()),
            3 when count >= 4 => new ReadMajorityPlus(TimeSpan.FromTicks(reader.ReadInt64()), reader.ReadInt32(), reader.ReadInt32()),
            4 when count >= 2 => new ReadAll(TimeSpan.FromTicks(reader.ReadInt64())),
            _ => throw new SerializationException($"Invalid read consistency discriminator [{kind}] or field count [{count}].")
        };

        var used = kind switch { 0 => 1, 4 => 2, 3 => 4, _ => 3 };
        for (var index = used; index < count; index++)
            reader.Skip();
        return value;
    }

    public int SizeOf(IReadConsistency value) => SerializerV2.UnknownSize;

    private static int ReadCountAfterTimeout(ref MessagePackReader reader, out TimeSpan timeout)
    {
        timeout = TimeSpan.FromTicks(reader.ReadInt64());
        return reader.ReadInt32();
    }
}

internal readonly record struct PruningEntries(ImmutableDictionary<UniqueAddress, IPruningState> Entries, bool PerformedOnly = false);

internal sealed class PruningEntriesFormatter : IAkkaMessagePackFormatter<PruningEntries>
{
    private static readonly UniqueAddressFormatter Nodes = new();
    private static readonly Comparer<UniqueAddress> NodeOrder = Comparer<UniqueAddress>.Create(ScopedAddress.Compare);

    public void Write(ref BufferWriterWriteBuffer writer, PruningEntries value)
    {
        if (value.Entries.Count == 0)
        {
            ScopedAddress.WriteMapHeader(ref writer, 0, null);
            return;
        }

        var entries = value.Entries
            .Where(entry => !value.PerformedOnly || entry.Value is PruningPerformed)
            .OrderBy(entry => entry.Key, NodeOrder)
            .ToArray();
        var scope = ScopedAddress.WriteMapHeader(ref writer, entries.Length, entries.Length == 0 ? null : entries[0].Key.Address);
        foreach (var entry in entries)
        {
            scope.WriteUniqueAddress(ref writer, entry.Key);
            switch (entry.Value)
            {
                case PruningPerformed performed:
                    writer.WriteArrayHeader(2);
                    writer.WriteInt32(0);
                    writer.WriteInt64(performed.ObsoleteTime.Ticks);
                    break;
                case PruningInitialized initialized:
                    writer.WriteArrayHeader(3);
                    writer.WriteInt32(1);
                    Nodes.Write(ref writer, initialized.Owner);
                    var seen = initialized.Seen.ToArray();
                    Array.Sort(seen, ScopedAddress.Compare);
                    var seenScope = ScopedAddress.WriteArrayHeader(ref writer, seen.Length, seen.Length == 0 ? null : seen[0]);
                    foreach (var address in seen)
                        seenScope.WriteAddress(ref writer, address);
                    break;
                default:
                    throw new SerializationException($"Unsupported pruning state [{entry.Value.GetType()}].");
            }
        }
    }

    public PruningEntries Read(ref MessagePackReader reader)
    {
        var scope = ScopedAddress.ReadMapHeader(ref reader, out var count);
        if (count == 0)
            return new PruningEntries(ImmutableDictionary<UniqueAddress, IPruningState>.Empty);

        var entries = ImmutableDictionary.CreateBuilder<UniqueAddress, IPruningState>();
        for (var index = 0; index < count; index++)
        {
            var removed = scope.ReadUniqueAddress(ref reader);
            if (entries.ContainsKey(removed))
                throw new SerializationException("Duplicate node in pruning entries.");
            var fields = reader.ReadArrayHeader();
            if (fields < 2)
                throw new SerializationException("Missing pruning state fields.");

            var kind = reader.ReadInt32();
            IPruningState value = kind switch
            {
                0 => new PruningPerformed(new DateTime(reader.ReadInt64())),
                1 when fields >= 3 => ReadInitialized(ref reader),
                _ => throw new SerializationException($"Invalid pruning state kind [{kind}] or field count [{fields}].")
            };
            for (var field = kind == 0 ? 2 : 3; field < fields; field++)
                reader.Skip();
            entries.Add(removed, value);
        }

        return new PruningEntries(entries.ToImmutable());
    }

    public int SizeOf(PruningEntries value) => SerializerV2.UnknownSize;

    private static PruningInitialized ReadInitialized(ref MessagePackReader reader)
    {
        var owner = Nodes.Read(ref reader);
        var seen = ImmutableHashSet.CreateBuilder<Address>();
        var scope = ScopedAddress.ReadArrayHeader(ref reader, out var count);
        for (var index = 0; index < count; index++)
            seen.Add(scope.ReadAddress(ref reader));
        return new PruningInitialized(owner, seen.ToImmutable());
    }
}
