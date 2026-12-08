// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using Akka.Actor;
using Akka.Cluster.Routing;
using Akka.Serialization;
using Akka.Serialization.V2;
using Akka.Util;
using MessagePack;

namespace Akka.Cluster.Serialization;

/// <summary>
/// AppVersion lives in core Akka, which cannot carry the V2 attributes, and it is a parsed version string.
/// An empty or absent string reads as <see cref="AppVersion.Zero"/>, as the legacy reader does.
/// </summary>
internal sealed class AppVersionFormatter : IAkkaMessagePackFormatter<AppVersion>
{
    public void Write(ref MessagePackWriter writer, AppVersion value) => writer.Write(value.Version);

    public AppVersion Read(ref MessagePackReader reader) => Parse(reader.ReadString());

    /// <summary>
    /// Parses version text from the wire. Text that is not a version surfaces as a <see cref="System.Runtime.Serialization.SerializationException"/>,
    /// not as the parser's own exception.
    /// </summary>
    internal static AppVersion Parse(string? version)
    {
        if (string.IsNullOrEmpty(version))
            return AppVersion.Zero;
        try
        {
            return AppVersion.Create(version);
        }
        // AppVersion.Create throws FormatException or OverflowException for a bad number, and
        // ArgumentOutOfRangeException (an ArgumentException) for a bad shape such as "1.2.3.4".
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        {
            throw new System.Runtime.Serialization.SerializationException("Invalid app version in cluster message.", ex);
        }
    }

    public int SizeOf(AppVersion value) => MessagePackSizes.SizeOfString(value.Version);
}

/// <summary>
/// A vector clock is built from node hashes and counters; the generator cannot bind its
/// <c>Create(ImmutableSortedDictionary)</c> factory. It is a map of node hash to counter.
/// </summary>
internal sealed class VectorClockFormatter : IAkkaMessagePackFormatter<VectorClock>
{
    public void Write(ref MessagePackWriter writer, VectorClock value) => WriteVersions(ref writer, value.Versions);

    public VectorClock Read(ref MessagePackReader reader) => ReadClock(ref reader);

    public int SizeOf(VectorClock value)
    {
        var versions = value.Versions;
        var size = MessagePackSizes.SizeOfMapHeader(versions.Count);
        foreach (var version in versions)
            size += MessagePackSizes.SizeOfString(version.Key.ToString()) + MessagePackSizes.SizeOfInt64(version.Value);
        return size;
    }

    internal static void WriteVersions(ref MessagePackWriter writer, ImmutableSortedDictionary<VectorClock.Node, long> versions)
    {
        // The dictionary orders nodes with the current culture's string comparison. Write an ordinal order so the
        // bytes do not depend on the process culture.
        var entries = new KeyValuePair<string, long>[versions.Count];
        var index = 0;
        foreach (var version in versions)
            entries[index++] = new KeyValuePair<string, long>(version.Key.ToString(), version.Value);
        Array.Sort(entries, static (left, right) => string.CompareOrdinal(left.Key, right.Key));
        writer.WriteMapHeader(entries.Length);
        foreach (var entry in entries)
        {
            writer.Write(entry.Key);
            writer.Write(entry.Value);
        }
    }

    internal static VectorClock ReadClock(ref MessagePackReader reader)
    {
        var count = reader.ReadMapHeader();
        if (count == 0)
            return VectorClock.Create();
        var versions = ImmutableSortedDictionary.CreateBuilder<VectorClock.Node, long>();
        for (var index = 0; index < count; index++)
        {
            var hash = reader.ReadString() ?? throw new System.Runtime.Serialization.SerializationException("Missing vector clock node hash.");
            versions[VectorClock.Node.FromHash(hash)] = reader.ReadInt64();
        }
        return VectorClock.Create(versions.ToImmutable());
    }
}

/// <summary>
/// The shared address encoding, except that a read treats port zero as an absent port,
/// as the legacy AddressData reader does.
/// </summary>
internal sealed class ClusterAddressFormatter : IAkkaMessagePackFormatter<Address>
{
    private static readonly AddressFormatter Inner = new();

    public void Write(ref MessagePackWriter writer, Address value) => Inner.Write(ref writer, value);

    public Address Read(ref MessagePackReader reader)
    {
        var address = Inner.Read(ref reader);
        return address.Port == 0 ? new Address(address.Protocol, address.System, address.Host, null) : address;
    }

    public int SizeOf(Address value) => Inner.SizeOf(value);
}

/// <summary>
/// A unique address is a map of 1 address and 2 uid. The address uses <see cref="ClusterAddressFormatter"/>.
/// This lives here rather than as attributes on the public type so the public API does not change.
/// </summary>
internal sealed class UniqueAddressFormatter : IAkkaMessagePackFormatter<UniqueAddress>
{
    private static readonly ClusterAddressFormatter Addresses = new();

    public void Write(ref MessagePackWriter writer, UniqueAddress value)
    {
        writer.WriteMapHeader(2);
        writer.Write(1);
        Addresses.Write(ref writer, value.Address);
        writer.Write(2);
        writer.Write(value.Uid);
    }

    public UniqueAddress Read(ref MessagePackReader reader)
    {
        Address? address = null;
        long? uid = null;
        for (var fields = reader.ReadMapHeader(); fields > 0; fields--)
        {
            switch (reader.ReadInt32())
            {
                case 1:
                    address = Addresses.Read(ref reader);
                    break;
                case 2:
                    uid = reader.ReadInt64();
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }
        return new UniqueAddress(address ?? throw new System.Runtime.Serialization.SerializationException("Missing address in cluster gossip."),
            uid ?? throw new System.Runtime.Serialization.SerializationException("Missing uid in cluster gossip address."));
    }

    public int SizeOf(UniqueAddress value) => MessagePackSizes.SizeOfMapHeader(2) + 1 + Addresses.SizeOf(value.Address) + 1 + MessagePackSizes.SizeOfInt64(value.Uid);
}

/// <summary>
/// A set of roles on the wire. The generator would write an <see cref="ImmutableHashSet{T}"/> in hash order and
/// cannot take a formatter for a closed generic type, so a join carries its roles in this wrapper instead.
/// </summary>
internal readonly record struct SortedRoles(ImmutableHashSet<string> Roles);

/// <summary>
/// Writes roles as an array of strings in ordinal order, so the bytes do not depend on how the set was built.
/// </summary>
internal sealed class SortedRolesFormatter : IAkkaMessagePackFormatter<SortedRoles>
{
    public void Write(ref MessagePackWriter writer, SortedRoles value)
    {
        var roles = new string[value.Roles.Count];
        var index = 0;
        foreach (var role in value.Roles)
            roles[index++] = role;
        Array.Sort(roles, StringComparer.Ordinal);
        writer.WriteArrayHeader(roles.Length);
        foreach (var role in roles)
            writer.Write(role);
    }

    public SortedRoles Read(ref MessagePackReader reader)
    {
        var roles = ImmutableHashSet.CreateBuilder<string>();
        for (var remaining = reader.ReadArrayHeader(); remaining > 0; remaining--)
            roles.Add(reader.ReadString() ?? throw new System.Runtime.Serialization.SerializationException("Missing role in join."));
        return new SortedRoles(roles.ToImmutable());
    }

    public int SizeOf(SortedRoles value)
    {
        var size = MessagePackSizes.SizeOfArrayHeader(value.Roles.Count);
        foreach (var role in value.Roles)
            size += MessagePackSizes.SizeOfString(role);
        return size;
    }
}

/// <summary>
/// A cluster router pool is deploy-time configuration: it is built once per router deployment and carries a
/// nested pool that has its own serializer. This formatter wraps the legacy encoding, byte for byte, in a binary
/// value rather than duplicating it.
/// </summary>
internal sealed class ClusterRouterPoolFormatter : IAkkaMessagePackFormatter<ClusterRouterPool>
{
    private readonly ClusterMessageSerializer _legacy;

    public ClusterRouterPoolFormatter(ExtendedActorSystem system) => _legacy = new ClusterMessageSerializer(system);

    public void Write(ref MessagePackWriter writer, ClusterRouterPool value) => writer.Write(_legacy.ToBinary(value));

    public ClusterRouterPool Read(ref MessagePackReader reader)
    {
        var bytes = System.Buffers.BuffersExtensions.ToArray(reader.ReadBytes() ?? throw new System.Runtime.Serialization.SerializationException("Missing router pool bytes."));
        try
        {
            return (ClusterRouterPool)_legacy.FromBinary(bytes, ClusterMessageSerializer.ClusterRouterPoolManifest);
        }
        catch (Google.Protobuf.InvalidProtocolBufferException ex)
        {
            throw new System.Runtime.Serialization.SerializationException("Invalid router pool bytes in cluster message.", ex);
        }
    }

    public int SizeOf(ClusterRouterPool value) => SerializerV2.UnknownSize;
}
