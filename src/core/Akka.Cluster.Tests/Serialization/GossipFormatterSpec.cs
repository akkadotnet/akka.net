// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Cluster.Serialization;
using Akka.Util;
using FluentAssertions;
using MessagePack;
using SerializerFoundation;
using Xunit;

namespace Akka.Cluster.Tests.Serialization;

/// <summary>
/// The gossip wire layout, and the reader's behavior on foreign, reordered and damaged input. It drives the
/// formatter directly, so every payload is exactly one gossip value. Round trips of whole messages are in
/// <see cref="ClusterMessagePackSerializerSpec"/>.
/// </summary>
public sealed class GossipFormatterSpec
{
    private static readonly GossipFormatter Formatter = new();

    // Uids descend while hosts ascend, so a set ordered by uid never happens to be in table order.
    private static UniqueAddress Node(int index) => new(new Address("akka", "sys", "host" + index, 2552), 1000 - index);

    // A large gossip with every collection filled in a random order, including two tombstone keys that
    // UniqueAddress ordering treats as equal (a null and a zero port, a null and an empty host).
    private static Gossip Build(int seed)
    {
        var random = new Random(seed);
        List<T> Shuffle<T>(IEnumerable<T> items) => items.OrderBy(_ => random.Next()).ToList();
        var roles = new[] { "zeta", "alpha", "Mu", "kappa", "beta", "omega", "Eta", "i", "I", "ı", "å", "aa", "z" };
        var names = new[] { "aa", "å", "z", "I", "i", "ı", "A1", "a1", "B", "b", "10", "9" };
        var ids = Enumerable.Range(0, 12).ToArray();
        var members = ImmutableSortedSet<Member>.Empty.WithComparer(Member.Ordering).Union(Shuffle(ids).Select(i =>
            Member.Create(Node(i), i + 1, MemberStatus.Up, Shuffle(roles.Skip(i % 6).Take(5)).ToImmutableHashSet(), AppVersion.Create("1." + i % 3 + ".0"))));
        var records = Shuffle(from a in ids from b in ids where a != b && (a + b) % 4 == 0 select (a, b))
            .Select(pair => new Reachability.Record(Node(pair.a), Node(pair.b), Reachability.ReachabilityStatus.Unreachable, pair.a + pair.b));
        var versions = Shuffle(ids).Aggregate(ImmutableDictionary<UniqueAddress, long>.Empty, (map, i) => map.Add(Node(i), 10 + i));
        var seen = Shuffle(ids.Take(9)).Select(Node).ToImmutableHashSet();
        var tombstones = Shuffle(Enumerable.Range(50, 8)).Aggregate(ImmutableDictionary<UniqueAddress, long>.Empty, (map, i) => map.Add(Node(i), i));
        // Ties: a null and a zero port, and a null and an empty host.
        foreach (var address in Shuffle(new[] { new Address("akka", "sys", "tie", null), new Address("akka", "sys", "tie", 0),
                     new Address("akka", "sys", null, 1), new Address("akka", "sys", "", 1) }))
            tombstones = tombstones.Add(new UniqueAddress(address, 7), 1);
        var clock = Shuffle(ids).Aggregate(VectorClock.Create(), (acc, i) =>
            Enumerable.Range(0, i + 1).Aggregate(acc, (inner, _) => inner.Increment(VectorClock.Node.FromHash(names[i]))));
        return new Gossip(members, new GossipOverview(seen, new Reachability(records.ToImmutableList(), versions)), clock, tombstones);
    }

    // The small gossip the hand-written payloads below encode.
    private static readonly UniqueAddress A0 = new(new Address("akka", "sys", "h0", 1), 10);
    private static readonly UniqueAddress A1 = new(new Address("akka", "sys", "h1", 2), 11);
    private static readonly UniqueAddress Dead = new(new Address("akka", "sys", "h2", 3), 12);

    private static Gossip Logical() => new(
        ImmutableSortedSet.Create(Member.Ordering,
            Member.Create(A0, 1, MemberStatus.Up, ImmutableHashSet.Create("r1"), AppVersion.Create("1.0.0")),
            Member.Create(A1, 2, MemberStatus.Up, ImmutableHashSet<string>.Empty, AppVersion.Create("1.0.0"))),
        new GossipOverview(ImmutableHashSet.Create(A0), new Reachability(
            ImmutableList.Create(new Reachability.Record(A0, A1, Reachability.ReachabilityStatus.Unreachable, 3)),
            ImmutableDictionary<UniqueAddress, long>.Empty.Add(A0, 4))),
        VectorClock.Create(ImmutableSortedDictionary<VectorClock.Node, long>.Empty.Add(VectorClock.Node.FromHash("h"), 5)),
        ImmutableDictionary<UniqueAddress, long>.Empty.Add(Dead, 99));

    private delegate void Body(ref BufferWriterWriteBuffer writer);

    private static byte[] Craft(Body body)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new BufferWriterWriteBuffer(buffer);
        body(ref writer);
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] Write(Gossip gossip) => Craft((ref BufferWriterWriteBuffer w) => Formatter.Write(ref w, gossip));

    private static Gossip Read(byte[] bytes)
    {
        var source = new ReadOnlySequence<byte>(bytes);
        var reader = new MessagePackReader(source);
        try
        {
            return Formatter.Read(ref reader, in source);
        }
        finally
        {
            reader.Dispose();
        }
    }

    private static void WriteAddress(ref BufferWriterWriteBuffer w, UniqueAddress address, bool extra)
    {
        w.WriteArrayHeader(extra ? 5 : 3);
        w.WriteString(address.Address.Host);
        w.WriteInt32(address.Address.Port!.Value);
        w.WriteInt64(address.Uid);
        if (extra)
        {
            w.WriteNil(); // No override for the collection's scope.
            w.WriteString("future");
        }
    }

    // Every top-level key of the logical gossip, each as one hand-written value; extras adds what a newer writer might.
    private static Dictionary<int, Body> Parts(bool extras = false)
    {
        void Tail(ref BufferWriterWriteBuffer w)
        {
            if (extras)
                w.WriteString("future");
        }

        int Length(int count) => extras ? count + 1 : count;
        return new Dictionary<int, Body>
        {
            [1] = (ref BufferWriterWriteBuffer w) =>
            {
                w.WriteArrayHeader(3);
                w.WriteString("akka");
                w.WriteString("sys");
                w.WriteArrayHeader(3);
                WriteAddress(ref w, A0, extras);
                WriteAddress(ref w, A1, extras);
                WriteAddress(ref w, Dead, extras);
            },
            [2] = (ref BufferWriterWriteBuffer w) => { w.WriteArrayHeader(1); w.WriteString("r1"); },
            [3] = (ref BufferWriterWriteBuffer w) => { w.WriteArrayHeader(1); w.WriteString("1.0.0"); },
            [4] = (ref BufferWriterWriteBuffer w) =>
            {
                w.WriteArrayHeader(2);
                w.WriteArrayHeader(Length(5)); w.WriteInt32(0); w.WriteInt32(1); w.WriteInt32((int)MemberStatus.Up); w.WriteArrayHeader(1); w.WriteInt32(0); w.WriteInt32(0); Tail(ref w);
                w.WriteArrayHeader(Length(5)); w.WriteInt32(1); w.WriteInt32(2); w.WriteInt32((int)MemberStatus.Up); w.WriteArrayHeader(0); w.WriteInt32(0); Tail(ref w);
            },
            [5] = (ref BufferWriterWriteBuffer w) => { w.WriteArrayHeader(1); w.WriteInt32(0); },
            [6] = (ref BufferWriterWriteBuffer w) =>
            {
                w.WriteArrayHeader(1);
                w.WriteArrayHeader(Length(4)); w.WriteInt32(0); w.WriteInt32(1); w.WriteInt32((int)Reachability.ReachabilityStatus.Unreachable); w.WriteInt64(3L); Tail(ref w);
            },
            [7] = (ref BufferWriterWriteBuffer w) => { w.WriteArrayHeader(1); w.WriteArrayHeader(Length(2)); w.WriteInt32(0); w.WriteInt64(4L); Tail(ref w); },
            [8] = (ref BufferWriterWriteBuffer w) => { w.WriteMapHeader(1); w.WriteString("h"); w.WriteInt64(5L); },
            [9] = (ref BufferWriterWriteBuffer w) => { w.WriteArrayHeader(1); w.WriteArrayHeader(Length(2)); w.WriteInt32(2); w.WriteInt64(99L); Tail(ref w); }
        };
    }

    // The gossip map with the given keys in the given order; an override replaces one key's value.
    private static byte[] Payload(IEnumerable<int> order, IDictionary<int, Body>? parts = null, int? replaceKey = null, Body? replacement = null,
        bool unknownKey = false) => Craft((ref BufferWriterWriteBuffer w) =>
    {
        var keys = order.ToList();
        parts ??= Parts();
        w.WriteMapHeader(keys.Count + (unknownKey ? 1 : 0));
        foreach (var key in keys)
        {
            w.WriteInt32(key);
            (key == replaceKey ? replacement! : parts[key])(ref w);
        }
        if (unknownKey)
        {
            w.WriteInt32(99);
            w.WriteMapHeader(1);
            w.WriteString("future");
            w.WriteArrayHeader(2);
            w.WriteInt32(1);
            w.WriteNil();
        }
    });

    private static readonly int[] AllKeys = [1, 2, 3, 4, 5, 6, 7, 8, 9];
    private static byte[] Expected() => Write(Logical());

    [Fact(DisplayName = "Should_WriteCanonicalBytes_When_GossipIsBuiltInAnyOrderUnderAnyCulture")]
    public void Should_WriteCanonicalBytes_When_GossipIsBuiltInAnyOrderUnderAnyCulture()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            var gossip = Build(1);
            var reference = Write(gossip);

            // The layout itself, byte for byte: the small logical gossip is the hand-written payload with every key in order.
            Write(Logical()).Should().Equal(Payload(AllKeys));

            // Every table and index list ascends. This names a leak of hash order that equal bytes alone cannot show.
            AssertAscending(reference);

            // The two tombstones for the same host and uid become one when port zero reads as absent.
            var zeroPort = gossip.Tombstones.Keys.Single(key => key.Address.Port == 0);
            var normalized = gossip.Copy(tombstones: gossip.Tombstones.Remove(zeroPort));
            var restored = Read(reference);
            restored.Tombstones.Should().BeEquivalentTo(normalized.Tombstones);
            Write(restored).Should().Equal(Write(normalized));

            // The culture checks only mean something where the runtime really has culture-sensitive string ordering.
            Assert.SkipWhen(!CulturesOrderStringsDifferently(), "Culture-sensitive string comparison is not available (invariant globalization or no ICU data).");
            foreach (var name in new[] { "", "en-US", "tr-TR", "da-DK", "sv-SE" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
                for (var seed = 0; seed < 20; seed++)
                    Write(Build(seed)).Should().Equal(reference, "seed {0} under culture '{1}'", seed, name);
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    // True when every culture the test uses exists and Danish really orders "aa" differently from the invariant culture.
    private static bool CulturesOrderStringsDifferently()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            foreach (var name in new[] { "en-US", "tr-TR", "da-DK", "sv-SE" })
                CultureInfo.GetCultureInfo(name);
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("da-DK");
            var danish = string.Compare("aa", "z");
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            return Math.Sign(danish) != Math.Sign(string.Compare("aa", "z"));
        }
        catch (CultureNotFoundException)
        {
            return false;
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    // Decodes the gossip map and checks each table and index list ascends, so a failure names the list that leaked.
    private static void AssertAscending(byte[] bytes)
    {
        var source = new ReadOnlySequence<byte>(bytes);
        var reader = new MessagePackReader(source);
        try
        {
            var addresses = new List<UniqueAddress>();
            for (var fields = reader.ReadMapHeader(); fields > 0; fields--)
            {
                var key = reader.ReadInt32();
                if (key == 8)
                {
                    var clockKeys = new List<string>();
                    for (var entries = reader.ReadMapHeader(); entries > 0; entries--)
                    {
                        clockKeys.Add(reader.ReadString()!);
                        reader.Skip();
                    }
                    clockKeys.Should().Equal(clockKeys.OrderBy(name => name, StringComparer.Ordinal), "clock keys");
                    continue;
                }

                if (key == 1)
                {
                    addresses.AddRange(ScopedAddress.ReadUniqueAddresses(ref reader));
                    continue;
                }

                var rows = new List<int[]>();
                var strings = new List<string>();
                for (var remaining = reader.ReadArrayHeader(); remaining > 0; remaining--)
                {
                    switch (key)
                    {
                        case 2:
                        case 3:
                            strings.Add(reader.ReadString()!);
                            break;
                        case 4: // member: address, up number, status, role indexes, version
                            reader.ReadArrayHeader();
                            reader.Skip();
                            reader.Skip();
                            reader.Skip();
                            var roles = new int[reader.ReadArrayHeader()];
                            for (var index = 0; index < roles.Length; index++)
                                roles[index] = reader.ReadInt32();
                            reader.Skip();
                            roles.Should().BeInAscendingOrder("role indexes of a member");
                            break;
                        case 5:
                            rows.Add([reader.ReadInt32()]);
                            break;
                        case 6: // record: observer, subject, status, version
                            reader.ReadArrayHeader();
                            rows.Add([reader.ReadInt32(), reader.ReadInt32()]);
                            reader.Skip();
                            reader.Skip();
                            break;
                        default: // 7 and 9: address index and value
                            reader.ReadArrayHeader();
                            rows.Add([reader.ReadInt32()]);
                            reader.Skip();
                            break;
                    }
                }

                if (key is 2 or 3)
                    strings.Should().Equal(strings.OrderBy(text => text, StringComparer.Ordinal), "table {0}", key);
                else if (key is 5 or 7 or 9)
                    rows.Select(row => row[0]).Should().BeInAscendingOrder("indexes of key {0}", key);
                else if (key == 6)
                    rows.Select(row => (row[0], row[1])).Should().BeInAscendingOrder("records");
            }

            addresses.Should().BeInAscendingOrder(Comparer<UniqueAddress>.Create((left, right) => left.CompareTo(right)), "address table");
        }
        finally
        {
            reader.Dispose();
        }
    }

    [Theory(DisplayName = "Should_RoundTripAddresses_When_GossipContainsMixedScopes")]
    [InlineData("akka.tcp", "sys")]
    [InlineData("akka", "another-system")]
    public void Should_RoundTripAddresses_When_GossipContainsMixedScopes(string protocol, string system)
    {
        var other = new UniqueAddress(new Address(protocol, system, A0.Address.Host, A0.Address.Port), A0.Uid + 100);
        var gossip = Logical();
        var overview = gossip.Overview.Copy(seen: gossip.Overview.Seen.Add(other));
        gossip = gossip.Copy(
            members: gossip.Members.Add(Member.Create(other, 3, MemberStatus.Up, ImmutableHashSet<string>.Empty, AppVersion.Zero)),
            overview: overview,
            tombstones: gossip.Tombstones.Add(new UniqueAddress(other.Address, long.MinValue), 42));

        var bytes = Write(gossip);
        var restored = Read(bytes);
        restored.Members.Select(member => member.UniqueAddress)
            .Should().Equal(gossip.Members.Select(member => member.UniqueAddress));
        restored.Overview.Seen.Should().BeEquivalentTo(gossip.Overview.Seen);
        restored.Tombstones.Should().BeEquivalentTo(gossip.Tombstones);
        Write(restored).Should().Equal(bytes);
    }

    [Theory(DisplayName = "Should_ReadTheSameGossip_When_KeysArriveInThisOrder")]
    [InlineData(new[] { 4, 5, 6, 7, 8, 9, 1, 2, 3 })]
    [InlineData(new[] { 9, 8, 7, 6, 5, 4, 3, 2, 1 })]
    public void Should_ReadTheSameGossip_When_KeysArriveInThisOrder(int[] order)
    {
        Write(Read(Payload(order))).Should().Equal(Expected());
    }

    [Fact(DisplayName = "Should_IgnoreUnknownKeysAndExtraFields_When_AFutureWriterAddsThemAtEveryLevel")]
    public void Should_IgnoreUnknownKeysAndExtraFields_When_AFutureWriterAddsThemAtEveryLevel()
    {
        Write(Read(Payload(AllKeys, Parts(extras: true), unknownKey: true))).Should().Equal(Expected());
    }

    // Each damaged payload with whether the reader's own check must catch it. A payload that only runs into the end of the
    // data or a bad MessagePack token (strict = false) may raise one of the other exceptions MessagePack throws.
    public static IEnumerable<object[]> DamagedPayloads()
    {
        static object[] Row(string because, byte[] payload, bool strict = true) => [because, payload, strict];

        // A record shorter than its known fields.
        foreach (var key in new[] { 4, 6, 9 })
            yield return Row("short record " + key, Replace(key, (ref BufferWriterWriteBuffer w) => { w.WriteArrayHeader(1); w.WriteArrayHeader(1); w.WriteInt32(0); }));
        // A repeated table key and a repeated data key.
        foreach (var key in new[] { 1, 4 })
            yield return Row("duplicate key " + key, Payload(AllKeys.Append(key)));
        // An index outside its table.
        foreach (var index in new[] { -1L, 3L })
            yield return Row("seen index " + index, Replace(5, (ref BufferWriterWriteBuffer w) => { w.WriteArrayHeader(1); w.WriteInt64(index); }), strict: false);
        yield return Row("observer without a version entry", Payload(AllKeys.Where(key => key != 7)));
        yield return Row("address without a uid", Craft((ref BufferWriterWriteBuffer w) =>
        {
            w.WriteMapHeader(1);
            w.WriteInt32(1);
            w.WriteArrayHeader(3);
            w.WriteString("akka");
            w.WriteString("sys");
            w.WriteArrayHeader(1);
            w.WriteArrayHeader(2);
            w.WriteString("h");
            w.WriteInt32(1);
        }));
        // A member may name a version index other than 0 only when a version table exists.
        yield return Row("version index without a table", Payload([1, 2, 4], replaceKey: 4, replacement: (ref BufferWriterWriteBuffer w) =>
        {
            w.WriteArrayHeader(1);
            w.WriteArrayHeader(5); w.WriteInt32(0); w.WriteInt32(1); w.WriteInt32((int)MemberStatus.Up); w.WriteArrayHeader(0); w.WriteInt32(7);
        }));
    }

    [Theory(DisplayName = "Should_Throw_When_TheReaderMeetsStructuralDamage")]
    [MemberData(nameof(DamagedPayloads))]
    public void Should_Throw_When_TheReaderMeetsStructuralDamage(string because, byte[] payload, bool strict)
    {
        AssertThrows(payload, because, strict);
    }

    [Fact(DisplayName = "Should_ThrowWithoutAllocatingTheTable_When_AnArrayHeaderClaimsTwoBillionElements")]
    public void Should_ThrowWithoutAllocatingTheTable_When_AnArrayHeaderClaimsTwoBillionElements()
    {
        const int key = 1;
        var payload = Craft((ref BufferWriterWriteBuffer w) =>
        {
            w.WriteMapHeader(1);
            w.WriteInt32(key);
            w.WriteArrayHeader(3);
            w.WriteString("akka");
            w.WriteString("sys");
            w.WriteArrayHeader(2_000_000_000);
        });
        AssertThrows(payload, "warm up", strict: false);

        var before = GC.GetAllocatedBytesForCurrentThread();
        AssertThrows(payload, "claimed length for key " + key, strict: false);

        (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeLessThan(1_000_000, "key {0}", key);
    }

    [Theory(DisplayName = "Should_ReadTheZeroVersion_When_NoVersionIsAvailable")]
    [InlineData(false)] // no version table, member index 0
    [InlineData(true)]  // an empty version string
    public void Should_ReadTheZeroVersion_When_NoVersionIsAvailable(bool emptyString)
    {
        var payload = emptyString
            ? Payload(AllKeys, replaceKey: 3, replacement: (ref BufferWriterWriteBuffer w) => { w.WriteArrayHeader(1); w.WriteString(string.Empty); })
            : Payload([1, 2, 4]);

        Read(payload).Members.Should().OnlyContain(member => member.AppVersion.Version == AppVersion.Zero.Version);
    }

    [Fact(DisplayName = "Should_OmitReachabilityRecords_When_TheirObserverHasNoVersionEntry")]
    public void Should_OmitReachabilityRecords_When_TheirObserverHasNoVersionEntry()
    {
        var gossip = new Gossip(
            ImmutableSortedSet.Create(Member.Ordering,
                Member.Create(A0, 1, MemberStatus.Up, ImmutableHashSet<string>.Empty, AppVersion.Zero),
                Member.Create(A1, 2, MemberStatus.Up, ImmutableHashSet<string>.Empty, AppVersion.Zero)),
            new GossipOverview(ImmutableHashSet<UniqueAddress>.Empty, new Reachability(
                ImmutableList.Create(new Reachability.Record(A0, A1, Reachability.ReachabilityStatus.Unreachable, 3)),
                ImmutableDictionary<UniqueAddress, long>.Empty)));

        var bytes = Write(gossip);

        // Key 6 holds the reachability records; the legacy writer drops them too when the observer has no version.
        var source = new ReadOnlySequence<byte>(bytes);
        using var reader = new MessagePackReader(source);
        var keys = new List<int>();
        for (var fields = reader.ReadMapHeader(); fields > 0; fields--)
        {
            keys.Add(reader.ReadInt32());
            reader.Skip();
        }
        keys.Should().NotContain(6);
        Read(bytes).Overview.Reachability.Records.Should().BeEmpty();
    }

    private static byte[] Replace(int key, Body replacement) => Payload(AllKeys, replaceKey: key, replacement: replacement);

    // The reader's own checks must raise SerializationException.
    private static void AssertThrows(byte[] bytes, string because, bool strict = true)
    {
        var error = Record.Exception(() => { Read(bytes); });
        error.Should().NotBeNull(because);
        if (strict)
        {
            error.Should().BeOfType<SerializationException>(because);
            return;
        }

        (error is SerializationException or MessagePackSerializationException or System.IO.EndOfStreamException or ArgumentException
            or OverflowException or FormatException)
            .Should().BeTrue("{0} raised {1}", because, error!.GetType());
    }
}
