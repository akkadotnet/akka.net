// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.Serialization;
using Akka.Cluster;
using Akka.Cluster.Serialization;
using Akka.DistributedData.Internal;
using Akka.Serialization.V2;
using MessagePack;

namespace Akka.DistributedData.Serialization;

internal sealed class GCounterFormatter : IAkkaMessagePackFormatter<GCounter>
{
    private static readonly UniqueAddressFormatter Nodes = new();

    public void Write(ref MessagePackWriter writer, GCounter value)
    {
        if (value.State.Count == 1)
        {
            var entry = value.State.Single();
            writer.WriteMapHeader(1);
            Nodes.Write(ref writer, entry.Key);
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
        writer.WriteMapHeader(entries.Length);
        foreach (var entry in entries)
        {
            Nodes.Write(ref writer, entry.Key);
            writer.Write(entry.Value);
        }
    }

    public GCounter Read(ref MessagePackReader reader)
    {
        var count = reader.ReadMapHeader();
        var entries = ImmutableDictionary.CreateBuilder<UniqueAddress, ulong>();
        for (var index = 0; index < count; index++)
        {
            var node = Nodes.Read(ref reader);
            if (entries.ContainsKey(node))
                throw new SerializationException("Duplicate node in GCounter.");
            entries.Add(node, reader.ReadUInt64());
        }
        return new GCounter(entries.ToImmutable());
    }

    public int SizeOf(GCounter value)
    {
        var size = MessagePackSizes.SizeOfMapHeader(value.State.Count);
        foreach (var entry in value.State)
            size = checked(size + Nodes.SizeOf(entry.Key) + MessagePackSizes.SizeOfUInt64(entry.Value));
        return size;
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
