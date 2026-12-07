// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Cluster;
using Akka.Serialization.V2;
using MessagePack;

namespace Akka.DistributedData.Serialization;

/// <summary>
/// A map with unique addresses as keys. Multi-node maps from one actor system can carry
/// an explicit protocol and system prefix once, followed by the map of endpoint/UID keys.
/// </summary>
internal static class DDataNodeMap
{
    private static readonly DDataUniqueAddressFormatter Nodes = new();

    internal readonly record struct NodeScope(string Protocol, string System)
    {
        internal NodeScope(Address address) : this(address.Protocol, address.System)
        {
        }

        internal bool Matches(Address address) => address.Protocol == Protocol && address.System == System;

        internal int Size => checked(1 + DDataAddressFormatter.ProtocolSize(Protocol) + MessagePackSizes.SizeOfString(System));
    }

    internal static NodeScope? WriteHeader<T>(ref MessagePackWriter writer, KeyValuePair<UniqueAddress, T>[] entries)
    {
        NodeScope? scope = null;
        if (entries.Length > 1)
        {
            scope = new NodeScope(entries[0].Key.Address);
            for (var index = 1; index < entries.Length; index++)
            {
                if (scope.Value.Matches(entries[index].Key.Address))
                    continue;
                scope = null;
                break;
            }
        }

        if (scope is { } prefix)
        {
            writer.WriteArrayHeader(3);
            DDataAddressFormatter.WriteProtocol(ref writer, prefix.Protocol);
            writer.Write(prefix.System);
        }

        writer.WriteMapHeader(entries.Length);
        return scope;
    }

    internal static int ReadHeader(ref MessagePackReader reader, out NodeScope? scope, out int trailingFields)
    {
        scope = null;
        trailingFields = 0;
        if (reader.NextMessagePackType == MessagePackType.Array)
        {
            var count = reader.ReadArrayHeader();
            if (count < 3)
                throw new SerializationException("A DData node map is missing its prefix or entries.");

            scope = new NodeScope(DDataAddressFormatter.ReadProtocol(ref reader),
                DDataAddressFormatter.ReadRequiredString(ref reader, "actor system"));
            trailingFields = count - 3;
        }

        return reader.ReadMapHeader();
    }

    internal static void WriteNode(ref MessagePackWriter writer, UniqueAddress node, NodeScope? scope)
    {
        if (scope is null)
        {
            Nodes.Write(ref writer, node);
            return;
        }

        writer.WriteArrayHeader(3);
        DDataAddressFormatter.WriteEndpoint(ref writer, node.Address);
        writer.Write(node.Uid);
    }

    internal static UniqueAddress ReadNode(ref MessagePackReader reader, NodeScope? scope)
    {
        if (scope is not { } prefix)
            return Nodes.Read(ref reader);

        var count = reader.ReadArrayHeader();
        if (count < 3)
            throw new SerializationException("A DData node is missing its endpoint or UID.");

        var result = new UniqueAddress(DDataAddressFormatter.ReadEndpoint(ref reader, prefix.Protocol, prefix.System), reader.ReadInt64());
        for (var index = 3; index < count; index++)
            reader.Skip();
        return result;
    }

    internal static int Size<T>(int count, IEnumerator<KeyValuePair<UniqueAddress, T>> entries, Func<T, int> valueSize)
    {
        var fullSize = MessagePackSizes.SizeOfMapHeader(count);
        if (!entries.MoveNext())
            return fullSize;

        var prefix = new NodeScope(entries.Current.Key.Address);
        var sharedSize = checked(fullSize + prefix.Size);
        var sharesPrefix = count > 1;
        do
        {
            var entry = entries.Current;
            var dataSize = valueSize(entry.Value);
            fullSize = checked(fullSize + Nodes.SizeOf(entry.Key) + dataSize);
            if (sharesPrefix)
            {
                sharesPrefix = prefix.Matches(entry.Key.Address);
                if (sharesPrefix)
                    sharedSize = checked(sharedSize + 1 + DDataAddressFormatter.EndpointSize(entry.Key.Address)
                        + MessagePackSizes.SizeOfInt64(entry.Key.Uid) + dataSize);
            }
        } while (entries.MoveNext());

        return sharesPrefix ? sharedSize : fullSize;
    }
}
