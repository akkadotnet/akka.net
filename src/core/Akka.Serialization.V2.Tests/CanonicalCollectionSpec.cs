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
using Xunit;

namespace Akka.Serialization.V2.Tests;

public sealed class CanonicalCollectionSpec : AkkaSpec
{
    private readonly CanonicalCollectionSerializer _serializer;

    public CanonicalCollectionSpec(ITestOutputHelper output) : base(ConfigurationFactory.Empty, output)
    {
        _serializer = new CanonicalCollectionSerializer((ExtendedActorSystem)Sys);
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
                new HashSet<string>(keys),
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

    [Fact(DisplayName = "Should_PreserveEnumerationOrder_When_CollectionImplementationsAreOrdered")]
    public void Should_PreserveEnumerationOrder_When_CollectionImplementationsAreOrdered()
    {
        var set = ImmutableSortedSet.Create(StringComparer.Ordinal, "aa", "z");
        var map = ImmutableSortedDictionary.Create<string, int>(StringComparer.Ordinal).Add("z", 1).Add("aa", 2);
        var readOnly = new SortedDictionary<string, int>(StringComparer.Ordinal) { ["z"] = 1, ["aa"] = 2 };
        var ordered = new OrderedDictionary<string, int> { ["aa"] = 2, ["z"] = 1 };
        var message = new OrderedCollections(set, map, readOnly, ordered);

        Assert.Equal(Convert.FromHexString("840192A26161A17A0282A2616102A17A010382A2616102A17A010482A2616102A17A01"),
            _serializer.ToBinary(message));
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
}

[AkkaSerializable(Manifest = "canonical-state")]
public sealed record CanonicalState(
    [property: AkkaField(1)] HashSet<string> MutableStrings,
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

[AkkaSerializable(Manifest = "ordered-collections")]
public sealed record OrderedCollections(
    [property: AkkaField(1)] IImmutableSet<string> Set,
    [property: AkkaField(2)] IImmutableDictionary<string, int> Map,
    [property: AkkaField(3)] IReadOnlyDictionary<string, int> SortedMap,
    [property: AkkaField(4)] IReadOnlyDictionary<string, int> OrderedMap) : ICanonicalCollectionProtocol;
