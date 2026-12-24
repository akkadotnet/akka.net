// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.Serialization;
using Akka.Cluster;
using Akka.Cluster.Serialization;
using Akka.Serialization;
using Akka.DistributedData.Internal;
using Akka.Serialization.V2;
using MessagePack;
using SerializerFoundation;

namespace Akka.DistributedData.Serialization;

internal sealed class GCounterFormatter : IAkkaMessagePackFormatter<GCounter>
{
    public void Write(ref BufferWriterWriteBuffer writer, GCounter value)
    {
        if (value.State.IsEmpty)
        {
            ScopedAddress.WriteMapHeader(ref writer, 0, null);
            return;
        }

        if (value.State.Count == 1)
        {
            var entry = value.State.Single();
            var singleScope = ScopedAddress.WriteMapHeader(ref writer, 1, entry.Key.Address);
            singleScope.WriteUniqueAddress(ref writer, entry.Key);
            writer.WriteUInt64(entry.Value);
            return;
        }

        var entries = value.State.ToArray();
        Array.Sort(entries, static (left, right) => ScopedAddress.Compare(left.Key, right.Key));
        var entryScope = ScopedAddress.WriteMapHeader(ref writer, entries.Length, entries[0].Key.Address);
        foreach (var entry in entries)
        {
            entryScope.WriteUniqueAddress(ref writer, entry.Key);
            writer.WriteUInt64(entry.Value);
        }
    }

    public GCounter Read(ref MessagePackReader reader)
    {
        var scope = ScopedAddress.ReadMapHeader(ref reader, out var count);
        var entries = ImmutableDictionary.CreateBuilder<UniqueAddress, ulong>();
        for (var index = 0; index < count; index++)
        {
            var node = scope.ReadUniqueAddress(ref reader);
            if (entries.ContainsKey(node))
                throw new SerializationException("Duplicate node in GCounter.");
            entries.Add(node, reader.ReadUInt64());
        }
        return new GCounter(entries.ToImmutable());
    }

    public int SizeOf(GCounter value)
    {
        if (value.State.IsEmpty)
            return MessagePackSizes.SizeOfArrayHeader(0);

        using var entries = value.State.GetEnumerator();
        entries.MoveNext();
        var first = entries.Current.Key.Address;
        var scope = new ScopedAddress(first.Protocol, first.System);
        var size = scope.SizeOfMapHeader(value.State.Count);
        do
        {
            var entry = entries.Current;
            // Mixed scopes choose their default from the sorted entries at write time.
            if (!scope.Contains(entry.Key.Address))
                return SerializerV2.UnknownSize;
            size = checked(size + ScopedAddress.SizeOfUniqueAddressInScope(entry.Key) + MessagePackSizes.SizeOfUInt64(entry.Value));
        } while (entries.MoveNext());
        return size;
    }
}

internal sealed class DeletedDataFormatter : IAkkaMessagePackFormatter<DeletedData>
{
    public void Write(ref BufferWriterWriteBuffer writer, DeletedData value) => writer.WriteMapHeader(0);

    public DeletedData Read(ref MessagePackReader reader)
    {
        for (var count = reader.ReadMapHeader(); count > 0; count--)
        {
            reader.Skip();
            reader.Skip();
        }
        return DeletedData.Instance;
    }

    public int SizeOf(DeletedData value) => 1;
}

internal sealed class FlagFormatter : IAkkaMessagePackFormatter<Flag>
{
    public void Write(ref BufferWriterWriteBuffer writer, Flag value) => writer.WriteBoolean(value.Enabled);
    public Flag Read(ref MessagePackReader reader) => reader.ReadBoolean() ? Flag.True : Flag.False;
    public int SizeOf(Flag value) => 1;
}

internal sealed class PNCounterFormatter : IAkkaMessagePackFormatter<PNCounter>
{
    private static readonly GCounterFormatter Counters = new();

    public void Write(ref BufferWriterWriteBuffer writer, PNCounter value)
    {
        writer.WriteArrayHeader(2);
        Counters.Write(ref writer, value.Increments);
        Counters.Write(ref writer, value.Decrements);
    }

    public PNCounter Read(ref MessagePackReader reader)
    {
        if (reader.ReadArrayHeader() != 2)
            throw new SerializationException("A PN-counter requires increments and decrements.");
        return new PNCounter(Counters.Read(ref reader), Counters.Read(ref reader));
    }

    public int SizeOf(PNCounter value)
    {
        var increments = Counters.SizeOf(value.Increments);
        var decrements = Counters.SizeOf(value.Decrements);
        return increments == SerializerV2.UnknownSize || decrements == SerializerV2.UnknownSize
            ? SerializerV2.UnknownSize
            : checked(1 + increments + decrements);
    }
}
