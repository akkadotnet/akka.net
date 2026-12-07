// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Serialization.V2;
using MessagePack;

namespace Akka.Cluster.Serialization;

/// <summary>
/// The shared protocol and system of an ordered address collection. An empty collection is an empty array.
/// A nonempty collection is [protocol, system, entries], where entries is an array or an address-keyed map.
/// Each address is [host, port] or [host, port, uid]. An entry in another scope appends [protocol, system].
/// Host and port may be nil. An omitted or nil scope override leaves the collection scope in effect.
/// A zero port reads as an absent port, as in the single-address format.
/// </summary>
internal readonly record struct ScopedAddress(string Protocol, string System)
{
    internal static readonly IComparer<Address> Ordering = Comparer<Address>.Create(Compare);

    internal static ScopedAddress WriteArrayHeader(ref MessagePackWriter writer, int count, Address? first) =>
        WriteHeader(ref writer, count, first, map: false);

    internal static ScopedAddress WriteMapHeader(ref MessagePackWriter writer, int count, Address? first) =>
        WriteHeader(ref writer, count, first, map: true);

    internal static ScopedAddress ReadArrayHeader(ref MessagePackReader reader, out int count) =>
        ReadHeader(ref reader, out count, map: false);

    internal static ScopedAddress ReadMapHeader(ref MessagePackReader reader, out int count) =>
        ReadHeader(ref reader, out count, map: true);

    private static ScopedAddress WriteHeader(ref MessagePackWriter writer, int count, Address? first, bool map)
    {
        if (count == 0)
        {
            writer.WriteArrayHeader(0);
            return default;
        }

        var scope = new ScopedAddress(first!.Protocol, first.System);
        writer.WriteArrayHeader(3);
        scope.WriteScope(ref writer);
        if (map)
            writer.WriteMapHeader(count);
        else
            writer.WriteArrayHeader(count);
        return scope;
    }

    private static ScopedAddress ReadHeader(ref MessagePackReader reader, out int count, bool map)
    {
        var fields = reader.ReadArrayHeader();
        if (fields == 0)
        {
            count = 0;
            return default;
        }

        if (fields != 3)
            throw new SerializationException("An address collection requires a protocol, system and entries.");

        var scope = ReadScope(ref reader);
        count = map ? reader.ReadMapHeader() : reader.ReadArrayHeader();
        return scope;
    }

    private static ScopedAddress ReadScope(ref MessagePackReader reader) => new(
        reader.ReadString() ?? throw new SerializationException("Missing address protocol."),
        reader.ReadString() ?? throw new SerializationException("Missing address system name."));

    private void WriteScope(ref MessagePackWriter writer)
    {
        writer.Write(Protocol);
        writer.Write(System);
    }

    internal bool Contains(Address address) => Protocol == address.Protocol && System == address.System;

    internal void WriteAddress(ref MessagePackWriter writer, Address address) => WriteEntry(ref writer, address, null);

    internal void WriteUniqueAddress(ref MessagePackWriter writer, UniqueAddress address) =>
        WriteEntry(ref writer, address.Address, address.Uid);

    private void WriteEntry(ref MessagePackWriter writer, Address address, long? uid)
    {
        var scoped = Contains(address);
        writer.WriteArrayHeader((uid.HasValue ? 3 : 2) + (scoped ? 0 : 1));
        writer.Write(address.Host);
        if (address.Port is { } port)
            writer.Write(port);
        else
            writer.WriteNil();
        if (uid is { } value)
            writer.Write(value);

        if (!scoped)
        {
            writer.WriteArrayHeader(2);
            writer.Write(address.Protocol);
            writer.Write(address.System);
        }
    }

    internal Address ReadAddress(ref MessagePackReader reader) => ReadEntry(ref reader, unique: false, out _);

    internal UniqueAddress ReadUniqueAddress(ref MessagePackReader reader)
    {
        var address = ReadEntry(ref reader, unique: true, out var uid);
        return new UniqueAddress(address, uid);
    }

    private Address ReadEntry(ref MessagePackReader reader, bool unique, out long uid)
    {
        var fields = reader.ReadArrayHeader();
        var required = unique ? 3 : 2;
        if (fields < required)
            throw new SerializationException("Missing fields in a scoped address entry.");

        var host = reader.ReadString();
        var port = reader.TryReadNil() ? (int?)null : reader.ReadInt32();
        uid = unique ? reader.ReadInt64() : 0L;

        var scope = this;
        if (fields > required && !reader.TryReadNil())
        {
            if (reader.ReadArrayHeader() != 2)
                throw new SerializationException("An address scope override requires a protocol and system.");
            scope = ReadScope(ref reader);
        }

        for (var field = required + 1; field < fields; field++)
            reader.Skip();

        return new Address(scope.Protocol, scope.System, host, port == 0 ? null : port);
    }

    internal static void WriteUniqueAddresses(ref MessagePackWriter writer, IReadOnlyList<UniqueAddress> addresses)
    {
        var scope = WriteArrayHeader(ref writer, addresses.Count, addresses.Count == 0 ? null : addresses[0].Address);
        for (var index = 0; index < addresses.Count; index++)
            scope.WriteUniqueAddress(ref writer, addresses[index]);
    }

    internal static UniqueAddress[] ReadUniqueAddresses(ref MessagePackReader reader)
    {
        var scope = ReadArrayHeader(ref reader, out var count);
        // Each entry requires at least a tuple header and three values.
        if (count > (reader.Sequence.Length - reader.Consumed) / 4)
            throw new SerializationException("A scoped unique address collection exceeds the remaining payload.");

        var addresses = new UniqueAddress[count];
        for (var index = 0; index < count; index++)
            addresses[index] = scope.ReadUniqueAddress(ref reader);
        return addresses;
    }

    internal int SizeOfMapHeader(int count) =>
        checked(1 + MessagePackSizes.SizeOfString(Protocol) + MessagePackSizes.SizeOfString(System)
            + MessagePackSizes.SizeOfMapHeader(count));

    internal static int SizeOfUniqueAddressInScope(UniqueAddress value) =>
        checked(1 + MessagePackSizes.SizeOfString(value.Address.Host)
            + (value.Address.Port is { } port ? MessagePackSizes.SizeOfInt32(port) : MessagePackSizes.SizeOfNil())
            + MessagePackSizes.SizeOfInt64(value.Uid));

    // Address.Comparer treats null and empty host, and null and zero port, as equal.
    internal static int Compare(Address left, Address right)
    {
        var result = left.CompareTo(right);
        return result != 0 ? result : CompareHostAndPort(left, right);
    }

    internal static int Compare(UniqueAddress left, UniqueAddress right)
    {
        var result = left.CompareTo(right);
        return result != 0 ? result : CompareHostAndPort(left.Address, right.Address);
    }

    private static int CompareHostAndPort(Address left, Address right)
    {
        var result = string.CompareOrdinal(left.Host, right.Host);
        return result != 0 ? result : Nullable.Compare(left.Port, right.Port);
    }
}
