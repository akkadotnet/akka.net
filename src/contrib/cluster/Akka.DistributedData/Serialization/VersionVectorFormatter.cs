// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using Akka.Cluster;
using Akka.Serialization.V2;
using MessagePack;

namespace Akka.DistributedData.Serialization;

/// <summary>
/// Shares the canonical V2 version vector representation between replication and CRDT messages.
/// </summary>
internal sealed class VersionVectorFormatter : IAkkaMessagePackFormatter<VersionVector>
{
    public void Write(ref MessagePackWriter writer, VersionVector value)
    {
        if (value is SingleVersionVector single)
        {
            writer.WriteMapHeader(1);
            DDataNodeMap.WriteNode(ref writer, single.Node, scope: null);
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

        Array.Sort(entries, static (left, right) => DDataUniqueAddressFormatter.Compare(left.Key, right.Key));
        var scope = DDataNodeMap.WriteHeader(ref writer, entries);
        foreach (var entry in entries)
        {
            DDataNodeMap.WriteNode(ref writer, entry.Key, scope);
            writer.Write(entry.Value);
        }
    }

    public VersionVector Read(ref MessagePackReader reader)
    {
        var count = DDataNodeMap.ReadHeader(ref reader, out var scope, out var trailingFields);
        VersionVector vector;
        if (count == 0)
            vector = VersionVector.Empty;
        else if (count == 1)
            vector = VersionVector.Create(DDataNodeMap.ReadNode(ref reader, scope), reader.ReadInt64());
        else
        {
            var entries = ImmutableDictionary.CreateBuilder<UniqueAddress, long>();
            for (var index = 0; index < count; index++)
                entries.Add(DDataNodeMap.ReadNode(ref reader, scope), reader.ReadInt64());
            vector = VersionVector.Create(entries.ToImmutable());
        }

        for (var index = 0; index < trailingFields; index++)
            reader.Skip();
        return vector;
    }

    public int SizeOf(VersionVector value)
    {
        using var versions = value.VersionEnumerator;
        return DDataNodeMap.Size(value.Count, versions, MessagePackSizes.SizeOfInt64);
    }
}
