// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.Serialization;
using Akka.Cluster;
using Akka.Cluster.Serialization;
using Akka.Serialization;
using Akka.Serialization.V2;
using MessagePack;
using SerializerFoundation;

namespace Akka.DistributedData.Serialization;

/// <summary>
/// Shares the canonical V2 version vector representation between replication and CRDT messages.
/// </summary>
internal sealed class VersionVectorFormatter : IAkkaMessagePackFormatter<VersionVector>
{
    public void Write(ref BufferWriterWriteBuffer writer, VersionVector value)
    {
        if (value is SingleVersionVector single)
        {
            var singleScope = ScopedAddress.WriteMapHeader(ref writer, 1, single.Node.Address);
            singleScope.WriteUniqueAddress(ref writer, single.Node);
            writer.WriteInt64(single.Version);
            return;
        }

        if (value.IsEmpty)
        {
            ScopedAddress.WriteMapHeader(ref writer, 0, null);
            return;
        }

        using var versions = value.VersionEnumerator;
        var entries = new KeyValuePair<UniqueAddress, long>[value.Count];
        for (var index = 0; versions.MoveNext(); index++)
            entries[index] = versions.Current;

        Array.Sort(entries, static (left, right) => ScopedAddress.Compare(left.Key, right.Key));
        var scope = ScopedAddress.WriteMapHeader(ref writer, entries.Length, entries[0].Key.Address);
        foreach (var entry in entries)
        {
            scope.WriteUniqueAddress(ref writer, entry.Key);
            writer.WriteInt64(entry.Value);
        }
    }

    public VersionVector Read(ref MessagePackReader reader)
    {
        var scope = ScopedAddress.ReadMapHeader(ref reader, out var count);
        if (count == 0)
            return VersionVector.Empty;
        if (count == 1)
            return VersionVector.Create(scope.ReadUniqueAddress(ref reader), reader.ReadInt64());

        var entries = ImmutableDictionary.CreateBuilder<UniqueAddress, long>();
        for (var index = 0; index < count; index++)
        {
            var node = scope.ReadUniqueAddress(ref reader);
            if (entries.ContainsKey(node))
                throw new SerializationException("Duplicate node in version vector.");
            entries.Add(node, reader.ReadInt64());
        }
        return VersionVector.Create(entries.ToImmutable());
    }

    public int SizeOf(VersionVector value)
    {
        if (value.IsEmpty)
            return MessagePackSizes.SizeOfArrayHeader(0);

        using var versions = value.VersionEnumerator;
        versions.MoveNext();
        var first = versions.Current.Key.Address;
        var scope = new ScopedAddress(first.Protocol, first.System);
        var size = scope.SizeOfMapHeader(value.Count);
        do
        {
            var entry = versions.Current;
            if (!scope.Contains(entry.Key.Address))
                return SerializerV2.UnknownSize;
            size = checked(size + ScopedAddress.SizeOfUniqueAddressInScope(entry.Key) + MessagePackSizes.SizeOfInt64(entry.Value));
        } while (versions.MoveNext());
        return size;
    }
}
