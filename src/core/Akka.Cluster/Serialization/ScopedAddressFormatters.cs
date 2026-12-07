// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Serialization;
using Akka.Serialization.V2;
using MessagePack;

namespace Akka.Cluster.Serialization;

// An ordered address table whose indexes may also identify values carried by the containing message.
internal readonly record struct ScopedAddresses(Address[] Entries);

internal sealed class ScopedAddressesFormatter : IAkkaMessagePackFormatter<ScopedAddresses>
{
    public void Write(ref MessagePackWriter writer, ScopedAddresses value)
    {
        var entries = value.Entries;
        var scope = ScopedAddress.WriteArrayHeader(ref writer, entries.Length, entries.Length == 0 ? null : entries[0]);
        foreach (var entry in entries)
            scope.WriteAddress(ref writer, entry);
    }

    public ScopedAddresses Read(ref MessagePackReader reader)
    {
        var scope = ScopedAddress.ReadArrayHeader(ref reader, out var count);
        // Each entry requires at least a tuple header and two values.
        if (count > (reader.Sequence.Length - reader.Consumed) / 3)
            throw new SerializationException("A scoped address collection exceeds the remaining payload.");

        var entries = new Address[count];
        for (var index = 0; index < count; index++)
            entries[index] = scope.ReadAddress(ref reader);
        return new ScopedAddresses(entries);
    }

    public int SizeOf(ScopedAddresses value) => SerializerV2.UnknownSize;
}

internal sealed class ScopedAddressLongMapFormatter : IAkkaMessagePackFormatter<IImmutableDictionary<Address, long>>
{
    public void Write(ref MessagePackWriter writer, IImmutableDictionary<Address, long> value)
    {
        var entries = value.OrderBy(entry => entry.Key, ScopedAddress.Ordering).ToArray();
        var scope = ScopedAddress.WriteMapHeader(ref writer, entries.Length, entries.Length == 0 ? null : entries[0].Key);
        foreach (var entry in entries)
        {
            scope.WriteAddress(ref writer, entry.Key);
            writer.Write(entry.Value);
        }
    }

    public IImmutableDictionary<Address, long> Read(ref MessagePackReader reader)
    {
        var scope = ScopedAddress.ReadMapHeader(ref reader, out var count);
        var entries = ImmutableDictionary.CreateBuilder<Address, long>();
        for (var index = 0; index < count; index++)
        {
            var address = scope.ReadAddress(ref reader);
            if (entries.ContainsKey(address))
                throw new SerializationException("Duplicate address in a scoped map.");
            entries.Add(address, reader.ReadInt64());
        }

        return entries.ToImmutable();
    }

    public int SizeOf(IImmutableDictionary<Address, long> value) => SerializerV2.UnknownSize;
}
