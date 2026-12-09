// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Serialization;
using Akka.Serialization.V2;
using Akka.Util;
using MessagePack;

namespace Akka.Cluster.Serialization;

/// <summary>
/// Gossip repeats every node address across members, seen, reachability and tombstones, so it is
/// written as one canonical address table plus index records instead of the plain domain graph.
/// </summary>
/// <remarks>
/// Layout: a map with int keys 1 addresses, 2 roles, 3 app versions, 4 members, 5 seen, 6 reachability,
/// 7 observer versions, 8 vector clock, 9 tombstones. Empty collections are omitted. Each member,
/// reachability record, observer and tombstone is a positional array. The tables and record lists are
/// written in a total order that does not depend on hash order: the address table sorts by UniqueAddress
/// ordering and then null before empty host and null before zero port.
/// </remarks>
internal sealed class GossipFormatter : IAkkaMessagePackFormatter<Gossip>
{
    private static readonly UniqueAddressFormatter UniqueAddresses = new();

    public void Write(ref MessagePackWriter writer, Gossip gossip)
    {
        var members = gossip.Members;
        var tombstones = gossip.Tombstones;
        var seen = gossip.Overview.Seen;
        var records = gossip.Overview.Reachability.Records;
        var observers = gossip.Overview.Reachability.Versions;
        var clock = gossip.Version.Versions;

        // One table of distinct addresses, in UniqueAddress ordering (a null and an empty host, and a null and a zero
        // port, compare equal even though Address equality distinguishes them), with null first as the tie-break.
        var addresses = new List<UniqueAddress>(members.Count + tombstones.Count);
        var seenAddresses = new HashSet<UniqueAddress>();
        foreach (var member in members)
            AddAddress(addresses, seenAddresses, member.UniqueAddress);
        foreach (var tombstone in tombstones)
            AddAddress(addresses, seenAddresses, tombstone.Key);
        var addressIndexes = new Dictionary<UniqueAddress, int>(addresses.Count);
        for (var index = 0; index < addresses.Count; index++)
            addressIndexes.Add(addresses[index], index);

        // Distinct roles and versions are collected in the index dictionaries themselves.
        var roleIndexes = new Dictionary<string, int>(StringComparer.Ordinal);
        var versionIndexes = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var member in members)
        {
            foreach (var role in member.Roles)
                roleIndexes[role] = 0;
            versionIndexes[member.AppVersion.Version] = 0;
        }
        var roles = SortedKeys(roleIndexes);
        var versions = SortedKeys(versionIndexes);

        // A record whose observer has no version entry cannot be read back, and the legacy writer drops it too.
        var reachable = new List<Reachability.Record>(records.Count);
        foreach (var record in records)
        {
            if (observers.ContainsKey(record.Observer))
                reachable.Add(record);
        }

        // Keys 1-3 are always written so a reader takes the fast in-order path even with no roles.
        var count = 3;
        if (members.Count > 0) count++;
        if (seen.Count > 0) count++;
        if (reachable.Count > 0) count++;
        if (observers.Count > 0) count++;
        if (clock.Count > 0) count++;
        if (tombstones.Count > 0) count++;
        writer.WriteMapHeader(count);

        writer.WriteInt32(1);
        writer.WriteArrayHeader(addresses.Count);
        foreach (var address in addresses)
            UniqueAddresses.Write(ref writer, address);

        writer.WriteInt32(2);
        writer.WriteArrayHeader(roles.Length);
        foreach (var role in roles)
            writer.WriteString(role);

        writer.WriteInt32(3);
        writer.WriteArrayHeader(versions.Length);
        foreach (var version in versions)
            writer.WriteString(version);

        if (members.Count > 0)
        {
            writer.WriteInt32(4);
            writer.WriteArrayHeader(members.Count);
            foreach (var member in members)
            {
                writer.WriteArrayHeader(5);
                writer.WriteInt32(Index(addressIndexes, member.UniqueAddress));
                writer.WriteInt32(member.UpNumber);
                writer.WriteInt32((int)member.Status);
                var memberRoles = new int[member.Roles.Count];
                var roleIndex = 0;
                foreach (var role in member.Roles)
                    memberRoles[roleIndex++] = roleIndexes[role];
                // Canonical table indices have the same ordering as the strings they identify.
                Array.Sort(memberRoles);
                writer.WriteArrayHeader(memberRoles.Length);
                foreach (var role in memberRoles)
                    writer.WriteInt32(role);
                writer.WriteInt32(versionIndexes[member.AppVersion.Version]);
            }
        }

        if (seen.Count > 0)
        {
            var seenIndexes = new int[seen.Count];
            var seenIndex = 0;
            foreach (var address in seen)
                seenIndexes[seenIndex++] = Index(addressIndexes, address);
            // The table is in address order, so index order is address order.
            Array.Sort(seenIndexes);
            writer.WriteInt32(5);
            writer.WriteArrayHeader(seenIndexes.Length);
            foreach (var index in seenIndexes)
                writer.WriteInt32(index);
        }

        if (reachable.Count > 0)
        {
            var sorted = new ReachabilityEntry[reachable.Count];
            var position = 0;
            foreach (var record in reachable)
            {
                sorted[position] = new ReachabilityEntry(Index(addressIndexes, record.Observer),
                    Index(addressIndexes, record.Subject), (int)record.Status, record.Version, position);
                position++;
            }
            Array.Sort(sorted);
            writer.WriteInt32(6);
            writer.WriteArrayHeader(sorted.Length);
            foreach (var entry in sorted)
            {
                writer.WriteArrayHeader(4);
                writer.WriteInt32(entry.Observer);
                writer.WriteInt32(entry.Subject);
                writer.WriteInt32(entry.Status);
                writer.WriteInt64(entry.Version);
            }
        }

        if (observers.Count > 0)
        {
            WriteIndexedLongs(ref writer, 7, observers, addressIndexes);
        }

        if (clock.Count > 0)
        {
            writer.WriteInt32(8);
            VectorClockFormatter.WriteVersions(ref writer, clock);
        }

        if (tombstones.Count > 0)
        {
            WriteIndexedLongs(ref writer, 9, tombstones, addressIndexes);
        }
    }

    public Gossip Read(ref MessagePackReader reader) => Read(ref reader, default);

    public Gossip Read(ref MessagePackReader reader, in ReadOnlySequence<byte> source)
    {
        var state = new ReadState();
        var fields = reader.ReadMapHeader();
        var seenKeys = 0;
        // Values that arrive before their index tables are captured and decoded after the loop.
        Span<(long Start, long Length)> deferred = stackalloc (long, long)[6];
        var deferredKeys = 0;
        byte[]?[]? copied = null;
        for (var field = 0; field < fields; field++)
        {
            var key = reader.ReadInt32();
            if (key is >= 1 and <= 9)
            {
                var bit = 1 << key;
                if ((seenKeys & bit) != 0)
                    throw new SerializationException($"Duplicate gossip key [{key}].");
                seenKeys |= bit;
            }

            switch (key)
            {
                case 1:
                    state.Addresses = new UniqueAddress[reader.ReadArrayHeader()];
                    for (var index = 0; index < state.Addresses.Length; index++)
                        state.Addresses[index] = UniqueAddresses.Read(ref reader);
                    break;
                case 2:
                    state.Roles = ReadStrings(ref reader);
                    break;
                case 3:
                    state.Versions = ReadStrings(ref reader);
                    break;
                case >= 4 and <= 9:
                    if ((seenKeys & TablesMask) == TablesMask)
                    {
                        ReadData(key, ref reader, state);
                    }
                    else
                    {
                        var index = key - 4;
                        deferredKeys |= 1 << index;
                        if (source.IsEmpty)
                        {
                            (copied ??= new byte[6][])[index] = reader.ReadRaw();
                        }
                        else
                        {
                            var start = reader.BytesConsumed;
                            reader.Skip();
                            deferred[index] = (start, reader.BytesConsumed - start);
                        }
                    }
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        // A table that never arrived is empty; the deferred values index into whatever tables did arrive.
        for (var index = 0; deferredKeys != 0; index++, deferredKeys >>= 1)
        {
            if ((deferredKeys & 1) == 0)
                continue;

            // Deferred slices are consumed in Read while the caller still owns the source.
            var bytes = copied is null
                ? source.Slice(deferred[index].Start, deferred[index].Length)
                : new ReadOnlySequence<byte>(copied[index]!);
            var pending = new MessagePackReader(bytes);
            try
            {
                ReadData(index + 4, ref pending, state);
            }
            finally
            {
                pending.Dispose();
            }
        }

        var observers = state.Observers.ToImmutable();
        var records = state.Records.ToImmutable();
        foreach (var record in records)
        {
            if (!observers.ContainsKey(record.Observer))
                throw new SerializationException($"Reachability record observer [{record.Observer}] has no version entry.");
        }

        return new Gossip(state.Members.ToImmutable(),
            new GossipOverview(state.Seen.ToImmutable(), new Reachability(records, observers)),
            state.Clock, state.Tombstones.ToImmutable());
    }

    // Keys 1, 2 and 3 are the address, role and version tables.
    private const int TablesMask = (1 << 1) | (1 << 2) | (1 << 3);

    private sealed class ReadState
    {
        public UniqueAddress[] Addresses = [];
        public string[] Roles = [];
        public string[] Versions = [];
        public readonly ImmutableSortedSet<Member>.Builder Members = ImmutableSortedSet.CreateBuilder(Member.Ordering);
        public readonly ImmutableHashSet<UniqueAddress>.Builder Seen = ImmutableHashSet.CreateBuilder<UniqueAddress>();
        public readonly ImmutableList<Reachability.Record>.Builder Records = ImmutableList.CreateBuilder<Reachability.Record>();
        public readonly ImmutableDictionary<UniqueAddress, long>.Builder Observers = ImmutableDictionary.CreateBuilder<UniqueAddress, long>();
        public VectorClock Clock = VectorClock.Create();
        public readonly ImmutableDictionary<UniqueAddress, long>.Builder Tombstones = ImmutableDictionary.CreateBuilder<UniqueAddress, long>();
    }

    private static void ReadData(int key, ref MessagePackReader reader, ReadState state)
    {
        switch (key)
        {
            case 4:
                for (var remaining = reader.ReadArrayHeader(); remaining > 0; remaining--)
                    state.Members.Add(ReadMember(ref reader, state.Addresses, state.Roles, state.Versions));
                break;
            case 5:
                for (var remaining = reader.ReadArrayHeader(); remaining > 0; remaining--)
                    state.Seen.Add(Lookup(state.Addresses, reader.ReadInt32()));
                break;
            case 6:
                for (var remaining = reader.ReadArrayHeader(); remaining > 0; remaining--)
                {
                    var length = ReadRecordHeader(ref reader, 4);
                    var observer = Lookup(state.Addresses, reader.ReadInt32());
                    var subject = Lookup(state.Addresses, reader.ReadInt32());
                    var status = (Reachability.ReachabilityStatus)reader.ReadInt32();
                    state.Records.Add(new Reachability.Record(observer, subject, status, reader.ReadInt64()));
                    SkipExtras(ref reader, length, 4);
                }
                break;
            case 7:
                ReadIndexedLongs(ref reader, state.Addresses, state.Observers);
                break;
            case 8:
                state.Clock = VectorClockFormatter.ReadClock(ref reader);
                break;
            default:
                ReadIndexedLongs(ref reader, state.Addresses, state.Tombstones);
                break;
        }
    }

    // The exact size would need the canonical tables built a second time. Report it as unknown.
    public int SizeOf(Gossip value) => SerializerV2.UnknownSize;

    private static void AddAddress(List<UniqueAddress> addresses, HashSet<UniqueAddress> seen, UniqueAddress address)
    {
        if (!seen.Add(address))
            return;
        // Binary search for the first entry greater than the new one.
        int low = 0, high = addresses.Count;
        while (low < high)
        {
            var middle = (low + high) >> 1;
            if (Compare(addresses[middle], address) <= 0) low = middle + 1;
            else high = middle;
        }
        addresses.Insert(low, address);
    }

    // A total order: UniqueAddress ordering treats a null and an empty host, and a null and a zero port, as equal.
    // Equal addresses were already removed, so no two entries tie and the table never depends on hash order.
    private static int Compare(UniqueAddress left, UniqueAddress right)
    {
        var result = left.CompareTo(right);
        if (result != 0)
            return result;
        // The address ordering also treats a null and an empty host as equal; null sorts first, then a null port.
        result = (left.Address.Host is null ? 0 : 1) - (right.Address.Host is null ? 0 : 1);
        return result != 0 ? result : (left.Address.Port.HasValue ? 1 : 0) - (right.Address.Port.HasValue ? 1 : 0);
    }

    private static string[] SortedKeys(Dictionary<string, int> indexes)
    {
        var keys = new string[indexes.Count];
        indexes.Keys.CopyTo(keys, 0);
        Array.Sort(keys, StringComparer.Ordinal);
        for (var index = 0; index < keys.Length; index++)
            indexes[keys[index]] = index;
        return keys;
    }

    private static int Index(Dictionary<UniqueAddress, int> indexes, UniqueAddress address) =>
        indexes.TryGetValue(address, out var index) ? index
            : throw new ArgumentException($"Unknown address [{address}] in cluster gossip");

    private static void WriteIndexedLongs(ref MessagePackWriter writer, int key, ImmutableDictionary<UniqueAddress, long> values,
        Dictionary<UniqueAddress, int> addressIndexes)
    {
        var entries = new KeyValuePair<int, long>[values.Count];
        var position = 0;
        foreach (var pair in values)
            entries[position++] = new KeyValuePair<int, long>(Index(addressIndexes, pair.Key), pair.Value);
        Array.Sort(entries, static (left, right) => left.Key.CompareTo(right.Key));
        writer.WriteInt32(key);
        writer.WriteArrayHeader(entries.Length);
        foreach (var entry in entries)
        {
            writer.WriteArrayHeader(2);
            writer.WriteInt32(entry.Key);
            writer.WriteInt64(entry.Value);
        }
    }

    private static void ReadIndexedLongs(ref MessagePackReader reader, UniqueAddress[] addresses,
        ImmutableDictionary<UniqueAddress, long>.Builder values)
    {
        for (var remaining = reader.ReadArrayHeader(); remaining > 0; remaining--)
        {
            var length = ReadRecordHeader(ref reader, 2);
            var address = Lookup(addresses, reader.ReadInt32());
            values[address] = reader.ReadInt64();
            SkipExtras(ref reader, length, 2);
        }
    }

    private static Member ReadMember(ref MessagePackReader reader, UniqueAddress[] addresses, string[] roles, string[] versions)
    {
        var length = ReadRecordHeader(ref reader, 5);
        var address = Lookup(addresses, reader.ReadInt32());
        var upNumber = reader.ReadInt32();
        var status = (MemberStatus)reader.ReadInt32();
        var memberRoles = ImmutableHashSet.CreateBuilder<string>();
        for (var remaining = reader.ReadArrayHeader(); remaining > 0; remaining--)
            memberRoles.Add(Lookup(roles, reader.ReadInt32()));
        var versionIndex = reader.ReadInt32();
        // No table means no member carried a version, so only index 0 is meaningful and it is the zero version.
        string versionText;
        if (versions.Length == 0)
            versionText = versionIndex == 0 ? string.Empty : throw new SerializationException($"Gossip version index [{versionIndex}] has no version table.");
        else
            versionText = Lookup(versions, versionIndex);
        var version = AppVersionFormatter.Parse(versionText);
        SkipExtras(ref reader, length, 5);
        return Member.Create(address, upNumber, status, memberRoles.ToImmutable(), version);
    }

    private static int ReadRecordHeader(ref MessagePackReader reader, int expected)
    {
        var length = reader.ReadArrayHeader();
        if (length < expected)
            throw new SerializationException($"Expected at least {expected} gossip record fields, got {length}.");
        return length;
    }

    // A newer writer may append fields to a record. Skip what this reader does not know.
    private static void SkipExtras(ref MessagePackReader reader, int length, int expected)
    {
        for (var extra = expected; extra < length; extra++)
            reader.Skip();
    }

    private static string[] ReadStrings(ref MessagePackReader reader)
    {
        var values = new string[reader.ReadArrayHeader()];
        for (var index = 0; index < values.Length; index++)
            values[index] = reader.ReadString() ?? throw new SerializationException("Missing string in cluster gossip table.");
        return values;
    }

    private static T Lookup<T>(T[] table, int index) =>
        (uint)index < (uint)table.Length ? table[index]
            : throw new SerializationException($"Gossip table index [{index}] is outside [0, {table.Length}).");

    private readonly struct ReachabilityEntry(int observer, int subject, int status, long version, int position) : IComparable<ReachabilityEntry>
    {
        public int Observer { get; } = observer;
        public int Subject { get; } = subject;
        public int Status { get; } = status;
        public long Version { get; } = version;
        private int Position { get; } = position;

        public int CompareTo(ReachabilityEntry other)
        {
            var result = Observer.CompareTo(other.Observer);
            if (result == 0) result = Subject.CompareTo(other.Subject);
            return result == 0 ? Position.CompareTo(other.Position) : result;
        }
    }
}
