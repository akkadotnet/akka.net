// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.Serialization;
using Akka.Cluster;
using Akka.DistributedData.Internal;
using Akka.Serialization.V2;
using MessagePack;

namespace Akka.DistributedData.Serialization;

internal sealed class GCounterFormatter : IAkkaMessagePackFormatter<GCounter>
{
    public void Write(ref MessagePackWriter writer, GCounter value)
    {
        if (value.State.Count == 1)
        {
            var entry = value.State.Single();
            writer.WriteMapHeader(1);
            DDataNodeMap.WriteNode(ref writer, entry.Key, scope: null);
            writer.Write(entry.Value);
            return;
        }

        if (value.State.IsEmpty)
        {
            writer.WriteMapHeader(0);
            return;
        }

        var entries = value.State.ToArray();
        Array.Sort(entries, static (left, right) => UniqueAddressOrder.Compare(left.Key, right.Key));
        var scope = DDataNodeMap.WriteHeader(ref writer, entries);
        foreach (var entry in entries)
        {
            DDataNodeMap.WriteNode(ref writer, entry.Key, scope);
            writer.Write(entry.Value);
        }
    }

    public GCounter Read(ref MessagePackReader reader)
    {
        var count = DDataNodeMap.ReadHeader(ref reader, out var scope, out var trailingFields);
        var entries = ImmutableDictionary.CreateBuilder<UniqueAddress, ulong>();
        for (var index = 0; index < count; index++)
            entries.Add(DDataNodeMap.ReadNode(ref reader, scope), reader.ReadUInt64());
        for (var index = 0; index < trailingFields; index++)
            reader.Skip();
        return new GCounter(entries.ToImmutable());
    }

    public int SizeOf(GCounter value)
    {
        using var entries = value.State.GetEnumerator();
        return DDataNodeMap.Size(value.State.Count, entries, MessagePackSizes.SizeOfUInt64);
    }
}

internal sealed class DeletedDataFormatter : IAkkaMessagePackFormatter<DeletedData>
{
    public void Write(ref MessagePackWriter writer, DeletedData value) => writer.WriteMapHeader(0);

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
    public void Write(ref MessagePackWriter writer, Flag value) => writer.Write(value.Enabled);
    public Flag Read(ref MessagePackReader reader) => reader.ReadBoolean() ? Flag.True : Flag.False;
    public int SizeOf(Flag value) => 1;
}

internal sealed class PNCounterFormatter : IAkkaMessagePackFormatter<PNCounter>
{
    private static readonly GCounterFormatter Counters = new();

    public void Write(ref MessagePackWriter writer, PNCounter value)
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

    public int SizeOf(PNCounter value) => checked(1 + Counters.SizeOf(value.Increments) + Counters.SizeOf(value.Decrements));
}
