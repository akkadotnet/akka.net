//-----------------------------------------------------------------------
// <copyright file="CanonicalCollectionSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Akka.Actor;
using Akka.Configuration;
using Akka.TestKit;
using MessagePack;
using Xunit;

namespace Akka.Serialization.V2.Tests;

public sealed class CanonicalCollectionSpec : AkkaSpec
{
    private static readonly IComparer<byte[]> EncodedByteOrder =
        Comparer<byte[]>.Create(static (left, right) => left.AsSpan().SequenceCompareTo(right));

    private readonly CanonicalCollectionSerializer _serializer;

    public CanonicalCollectionSpec(ITestOutputHelper output) : base(ConfigurationFactory.Empty, output)
    {
        _serializer = new CanonicalCollectionSerializer((ExtendedActorSystem)Sys);
    }

    [Fact(DisplayName = "Should_KeepBuffersIndependent_When_DisposedTwice")]
    public void Should_KeepBuffersIndependent_When_DisposedTwice()
    {
        var output = new ArrayBufferWriter<byte>();
        CanonicalCollectionSerializer.WriteAfterDisposingBufferTwice(output);
        Assert.Equal(new byte[] { 0xcc, 0x80, 0x01 }, output.WrittenSpan.ToArray());
    }

    [Fact(DisplayName = "Should_MatchEncodedByteSort_When_EntriesUseTwoWriters")]
    public void Should_MatchEncodedByteSort_When_EntriesUseTwoWriters()
    {
        const string first = "z";
        const string second = "a";
        var expected = new[] { first, second }
            .Select(value => Encode(value, static (ref MessagePackWriter writer, string element) => writer.Write(element)))
            .OrderBy(bytes => bytes, EncodedByteOrder)
            .SelectMany(bytes => bytes)
            .ToArray();

        var output = new ArrayBufferWriter<byte>();
        CanonicalCollectionSerializer.WriteWithTwoWriters(output, first, second);
        Assert.Equal(expected, output.WrittenSpan.ToArray());
    }

    [Fact(DisplayName = "Should_WriteIdenticalBytes_When_InsertionAndHashOrdersDiffer")]
    public void Should_WriteIdenticalBytes_When_InsertionAndHashOrdersDiffer()
    {
        var first = Sys.ActorOf(Props.Empty, "first");
        var second = Sys.ActorOf(Props.Empty, "second");
        var forward = new[] { "aa", "z" };
        var backward = forward.Reverse().ToArray();
        var ascendingHash = new StringHashComparer(reverse: false);
        var descendingHash = new StringHashComparer(reverse: true);

        CanonicalState Create(string[] keys, IActorRef[] actors, IEqualityComparer<string> comparer)
        {
            var strings = keys.ToImmutableHashSet(comparer);
            return new CanonicalState(
                strings,
                strings,
                actors.ToImmutableHashSet(),
                keys.ToDictionary(key => key, key => new CanonicalNested(
                    new string(key[0], 513), [keys.ToDictionary(item => item, item => item.Length)])),
                keys.ToDictionary(key => new CanonicalKey(key), key => key.Length),
                actors.ToImmutableDictionary(actor => actor, _ => (IImmutableList<string>)ImmutableList.Create("z", "aa")),
                keys.ToImmutableDictionary(key => key, key => key.Length, comparer),
                keys.ToDictionary(key => key, key => key.Length),
                keys.ToDictionary(_ => new byte[] { 1 }, key => key.Length));
        }

        var left = Create(forward, [first, second], ascendingHash);
        var right = Create(backward, [second, first], descendingHash);
        Assert.False(left.Strings.SequenceEqual(right.Strings));
        Assert.False(left.StringMap.SequenceEqual(right.StringMap));
        Assert.False(left.ByName.Keys.SequenceEqual(right.ByName.Keys));

        var expected = _serializer.ToBinary(left);
        Assert.Equal(expected, _serializer.ToBinary(right));
        Assert.Equal(expected.Length, _serializer.SizeHint(right));

        var output = new ArrayBufferWriter<byte>(1);
        Assert.Equal(expected.Length, _serializer.Serialize(right, output));
        Assert.Equal(expected, output.WrittenSpan.ToArray());

        var recovered = Assert.IsType<CanonicalState>(_serializer.FromBinary(expected, _serializer.Manifest(left)));
        Assert.True(recovered.Actors.SetEquals([first, second]));
        Assert.Equal(2, recovered.ByKey[new CanonicalKey("aa")]);
        Assert.Equal(new[] { "z", "aa" }, recovered.Coordinator[first].ToArray());
        Assert.Equal(1, recovered.ByName["aa"].Groups[0]["z"]);
    }

    [Fact(DisplayName = "Should_ReadLegacyOrder_When_EntriesAreNotCanonical")]
    public void Should_ReadLegacyOrder_When_EntriesAreNotCanonical()
    {
        // The old writer emitted "aa" before "z". MessagePack's string headers sort 0xa1 before 0xa2.
        var legacy = Convert.FromHexString("820192A26161A17A0282A2616102A17A01");
        var recovered = Assert.IsType<LegacyCollections>(_serializer.FromBinary(legacy, "legacy-collections"));

        Assert.True(recovered.Set.SetEquals(["aa", "z"]));
        Assert.Equal(2, recovered.Map["aa"]);
        Assert.Equal(1, recovered.Map["z"]);
        Assert.Equal(Convert.FromHexString("820192A17AA261610282A17A01A2616102"), _serializer.ToBinary(recovered));
    }

    [Fact(DisplayName = "Should_MatchEncodedByteSort_When_CollectionKeysCrossEncodingBoundaries")]
    public void Should_MatchEncodedByteSort_When_CollectionKeysCrossEncodingBoundaries()
    {
        var random = new Random(9170);
        var strings = new HashSet<string>(StringComparer.Ordinal)
        {
            "", "a", "a\0", "a\0\0", "abcdefg", "abcdefg\0", "abcdefg\0\0", "\uE000", "\U00010000",
            "\uD800", "\uD801", "\uDC00", "\uFFFD", new('a', 65535), new('a', 65536)
        };
        int[] lengths = [1, 7, 8, 9, 30, 31, 32, 33, 254, 255, 256, 257];
        const string alphabet = "abcz\0é€\uE000\uD800\uD801\uDC00\uFFFD";
        foreach (var length in lengths)
        {
            for (var i = 0; i < 12; i++)
            {
                strings.Add(new string((char)('a' + i), length));
                strings.Add(string.Create(length, random, static (chars, rng) =>
                {
                    for (var j = 0; j < chars.Length; j++)
                        chars[j] = alphabet[rng.Next(alphabet.Length)];
                }));
            }
        }

        var stringMap = strings.OrderBy(_ => random.Next()).ToDictionary(key => key, _ => random.Next(-500, 500));
        var signed = new HashSet<long> { long.MinValue, long.MaxValue };
        long[] boundaries = [int.MinValue, short.MinValue, sbyte.MinValue, -32, 0, 128, 256, 65536, 4294967296];
        foreach (var boundary in boundaries)
        {
            signed.Add(boundary - 1);
            signed.Add(boundary);
            signed.Add(boundary + 1);
        }

        var unsigned = new HashSet<ulong> { ulong.MaxValue, (ulong)long.MaxValue + 1 };
        foreach (var value in signed.Where(value => value >= 0))
            unsigned.Add((ulong)value);
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        for (var i = 0; i < 100; i++)
        {
            random.NextBytes(bytes);
            signed.Add(BitConverter.ToInt64(bytes));
            unsigned.Add(BitConverter.ToUInt64(bytes));
        }

        var unsignedMap = unsigned.OrderBy(_ => random.Next()).ToDictionary(key => key, _ => random.Next(-500, 500));
        var stringSet = strings.ToImmutableHashSet().Add(null!);
        var signedSet = signed.ToImmutableHashSet();
        WriteKey<string> writeString = static (ref MessagePackWriter writer, string key) => writer.Write(key);
        Assert.Equal(WriteReference(stringSet, stringMap, writeString, writeString),
            _serializer.ToBinary(new LegacyCollections(stringSet, stringMap)));
        Assert.Equal(WriteReference(signedSet, unsignedMap,
                static (ref MessagePackWriter writer, long key) => writer.Write(key),
                static (ref MessagePackWriter writer, ulong key) => writer.Write(key)),
            _serializer.ToBinary(new IntegralCollections(signedSet, unsignedMap)));
    }

    private delegate void WriteKey<T>(ref MessagePackWriter writer, T key);

    private static byte[] Encode<T>(T item, WriteKey<T> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        write(ref writer, item);
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] WriteReference<TSet, TKey>(IReadOnlyCollection<TSet> set, Dictionary<TKey, int> map,
        WriteKey<TSet> writeElement, WriteKey<TKey> writeKey) where TKey : notnull
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(output);
        writer.WriteMapHeader(2);
        writer.Write(1);
        writer.WriteArrayHeader(set.Count);
        foreach (var element in set.Select(item => Encode(item, writeElement)).OrderBy(bytes => bytes, EncodedByteOrder))
            writer.WriteRaw(element);

        writer.Write(2);
        writer.WriteMapHeader(map.Count);
        var entries = map.Select(entry => (Key: Encode(entry.Key, writeKey),
            Value: Encode(entry.Value, static (ref MessagePackWriter valueWriter, int value) => valueWriter.Write(value))));
        foreach (var entry in entries.OrderBy(entry => entry.Key, EncodedByteOrder).ThenBy(entry => entry.Value, EncodedByteOrder))
        {
            writer.WriteRaw(entry.Key);
            writer.WriteRaw(entry.Value);
        }

        writer.Flush();
        return output.WrittenSpan.ToArray();
    }

    [Fact(DisplayName = "Should_WriteCanonicalBytes_When_CollectionImplementationsAreOrdered")]
    public void Should_WriteCanonicalBytes_When_CollectionImplementationsAreOrdered()
    {
        var set = ImmutableSortedSet.Create(StringComparer.Ordinal, "aa", "z");
        var map = ImmutableSortedDictionary.Create<string, int>(StringComparer.Ordinal).Add("z", 1).Add("aa", 2);
        var sorted = new SortedDictionary<string, int>(StringComparer.Ordinal) { ["z"] = 1, ["aa"] = 2 };
        var ordered = new OrderedDictionary<string, int> { ["aa"] = 2, ["z"] = 1 };
        var message = new OrderedCollections(set, map, sorted, ordered);
        var expected = Convert.FromHexString("840192A17AA261610282A17A01A26161020382A17A01A26161020482A17A01A2616102");

        Assert.Equal(expected, _serializer.ToBinary(message));
        Assert.Equal(expected, _serializer.ToBinary(message with { SortedMap = new SortedList<string, int>(sorted, StringComparer.Ordinal) }));
        Assert.Equal(expected, _serializer.ToBinary(message with { SortedMap = map.ToBuilder() }));
        Assert.Equal(expected, _serializer.ToBinary(message with
        {
            OrderedMap = new OrderedDictionary<string, int> { ["z"] = 1, ["aa"] = 2 }
        }));
    }

    [Theory(DisplayName = "Should_MatchImmutableDictionaryBytes_When_SortedMapComparerOrInsertionOrderDiffers")]
    [InlineData(true)]
    [InlineData(false)]
    public void Should_MatchImmutableDictionaryBytes_When_SortedMapComparerOrInsertionOrderDiffers(bool reverseComparer)
    {
        var plain = ImmutableDictionary<string, int>.Empty.Add("aa", 2).Add("b", 1).Add("z", 1);
        IComparer<string> comparer = reverseComparer
            ? Comparer<string>.Create(static (left, right) => string.CompareOrdinal(right, left))
            : StringComparer.Ordinal;
        var sorted = ImmutableSortedDictionary.Create<string, int>(comparer).Add("z", 1).Add("b", 1).Add("aa", 2);
        var baseline = new OrderedCollections(ImmutableHashSet<string>.Empty, plain, plain, plain);

        Assert.Equal(_serializer.ToBinary(baseline), _serializer.ToBinary(baseline with { Map = sorted }));
    }

    private sealed class StringHashComparer(bool reverse) : IEqualityComparer<string>
    {
        public bool Equals(string? x, string? y) => StringComparer.Ordinal.Equals(x, y);

        public int GetHashCode(string value) => reverse ? -value[0] : value[0];
    }
}

public interface ICanonicalCollectionProtocol;

[AkkaSerializer<ICanonicalCollectionProtocol>("canonical-collections", 189301)]
public sealed partial class CanonicalCollectionSerializer : AkkaSerializer
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);

    internal static void WriteWithTwoWriters(IBufferWriter<byte> output, string first, string second)
    {
        using var buffer = new CanonicalCollectionBuffer(2);
        var writer = new MessagePackWriter(output);
        var firstWriter = buffer.CreateWriter(ref writer);
        firstWriter.Write(first);
        buffer.AddEntry(ref firstWriter);
        var secondWriter = buffer.CreateWriter(ref writer);
        secondWriter.Write(second);
        buffer.AddEntry(ref secondWriter);

        buffer.WriteTo(ref writer);
        writer.Flush();
    }

    internal static void WriteAfterDisposingBufferTwice(IBufferWriter<byte> output)
    {
        var disposed = new CanonicalCollectionBuffer(2);
        disposed.Dispose();
        using var first = new CanonicalCollectionBuffer(2);
        disposed.Dispose();
        using var second = new CanonicalCollectionBuffer(2);
        var writer = new MessagePackWriter(output);
        var firstWriter = first.CreateWriter(ref writer);
        firstWriter.Write(128);
        first.AddEntry(ref firstWriter);
        var secondWriter = second.CreateWriter(ref writer);
        secondWriter.Write(1);
        second.AddEntry(ref secondWriter);

        first.WriteTo(ref writer);
        second.WriteTo(ref writer);
        writer.Flush();
    }
}

[AkkaSerializable(Manifest = "canonical-state")]
public sealed record CanonicalState(
    [property: AkkaField(2)] ImmutableHashSet<string> Strings,
    [property: AkkaField(3)] IImmutableSet<string> StringInterface,
    [property: AkkaField(4)] ImmutableHashSet<IActorRef> Actors,
    [property: AkkaField(5)] Dictionary<string, CanonicalNested> ByName,
    [property: AkkaField(6)] Dictionary<CanonicalKey, int> ByKey,
    [property: AkkaField(7)] IImmutableDictionary<IActorRef, IImmutableList<string>> Coordinator,
    [property: AkkaField(8)] ImmutableDictionary<string, int> StringMap,
    [property: AkkaField(9)] IReadOnlyDictionary<string, int> ReadOnlyMap,
    [property: AkkaField(10)] Dictionary<byte[], int> ByBinary) : ICanonicalCollectionProtocol;

[AkkaSerializable]
public sealed record CanonicalNested(
    [property: AkkaField(1)] string Label,
    [property: AkkaField(2)] List<Dictionary<string, int>> Groups);

[AkkaSerializable]
public sealed record CanonicalKey([property: AkkaField(1)] string Name);

[AkkaSerializable(Manifest = "legacy-collections")]
public sealed record LegacyCollections(
    [property: AkkaField(1)] ImmutableHashSet<string> Set,
    [property: AkkaField(2)] Dictionary<string, int> Map) : ICanonicalCollectionProtocol;

[AkkaSerializable(Manifest = "integral-collections")]
public sealed record IntegralCollections(
    [property: AkkaField(1)] ImmutableHashSet<long> Set,
    [property: AkkaField(2)] Dictionary<ulong, int> Map) : ICanonicalCollectionProtocol;

[AkkaSerializable(Manifest = "ordered-collections")]
public sealed record OrderedCollections(
    [property: AkkaField(1)] IImmutableSet<string> Set,
    [property: AkkaField(2)] IImmutableDictionary<string, int> Map,
    [property: AkkaField(3)] IReadOnlyDictionary<string, int> SortedMap,
    [property: AkkaField(4)] IReadOnlyDictionary<string, int> OrderedMap) : ICanonicalCollectionProtocol;
