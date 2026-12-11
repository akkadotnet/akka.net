// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.Serialization;
using Akka.Cluster;
using Akka.Cluster.Serialization;
using Akka.Serialization.V2;
using MessagePack;

namespace Akka.DistributedData.Serialization;

/// <summary>
/// Shares the canonical V2 version vector representation between replication and CRDT messages.
/// </summary>
internal sealed class VersionVectorFormatter : IAkkaMessagePackFormatter<VersionVector>
{
    private static readonly UniqueAddressFormatter Nodes = new();

    public void Write(ref MessagePackWriter writer, VersionVector value)
    {
        if (value is SingleVersionVector single)
        {
            writer.WriteMapHeader(1);
            Nodes.Write(ref writer, single.Node);
            writer.Write(single.Version);
            return;
        }

        if (value.IsEmpty)
        {
            writer.WriteMapHeader(0);
            return;
        }

        using var versions = value.VersionEnumerator;
        var entries = new KeyValuePair<UniqueAddress, long>[value.Count];
        for (var index = 0; versions.MoveNext(); index++)
            entries[index] = versions.Current;

        Array.Sort(entries, static (left, right) => UniqueAddressOrder.Compare(left.Key, right.Key));
        writer.WriteMapHeader(entries.Length);
        foreach (var entry in entries)
        {
            Nodes.Write(ref writer, entry.Key);
            writer.Write(entry.Value);
        }
    }

    public VersionVector Read(ref MessagePackReader reader)
    {
        var count = reader.ReadMapHeader();
        if (count == 0)
            return VersionVector.Empty;
        if (count == 1)
            return VersionVector.Create(Nodes.Read(ref reader), reader.ReadInt64());

        var entries = ImmutableDictionary.CreateBuilder<UniqueAddress, long>();
        for (var index = 0; index < count; index++)
        {
            var node = Nodes.Read(ref reader);
            if (entries.ContainsKey(node))
                throw new SerializationException("Duplicate node in version vector.");
            entries.Add(node, reader.ReadInt64());
        }
        return VersionVector.Create(entries.ToImmutable());
    }

    public int SizeOf(VersionVector value)
    {
        var size = MessagePackSizes.SizeOfMapHeader(value.Count);
        using var versions = value.VersionEnumerator;
        while (versions.MoveNext())
        {
            var entry = versions.Current;
            size = checked(size + Nodes.SizeOf(entry.Key) + MessagePackSizes.SizeOfInt64(entry.Value));
        }
        return size;
    }
}
