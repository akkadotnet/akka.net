// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Cluster;
using Akka.Configuration;
using Akka.DistributedData.Serialization;
using Akka.DistributedData.TestMessages;
using Akka.Serialization;
using Akka.TestKit;
using VerifyTests;
using Xunit;

namespace Akka.DistributedData.Tests.Serialization;

[Collection(DynamicTypeLoadingCollection.Name)]
public sealed class ReplicatedDataMessagePackSerializerSpec : V2PortSpec
{
    internal static readonly Config PortConfig = ConfigurationFactory.ParseString("""
        akka.actor.provider = remote
        akka.remote.dot-netty.tcp.port = 0
        """).WithFallback(DistributedData.DefaultConfig());

    public ReplicatedDataMessagePackSerializerSpec(ITestOutputHelper output)
        : base(ActorSystem.Create("crdt-wire", ActorSystemSetup.Create(
            BootstrapSetup.Create().WithConfig(PortConfig.WithFallback(AkkaSpecConfig)),
            SerializationSetup.Create(system => ImmutableHashSet.Create(OrdersSerializer.CreateSerializerDetails(system))))), output)
    {
    }

    protected override Serializer CreateLegacy(ExtendedActorSystem system) => new ReplicatedDataSerializer(system);
    protected override SerializerV2 CreateV2(ExtendedActorSystem system) => new ReplicatedDataMessagePackSerializer(system);
    protected override bool UseCompactGoldenSnapshots => true;
    protected override StringCompare LegacyCompactSnapshotComparer => CompareLegacyGzipSnapshots;

    internal static Task<CompareResult> CompareLegacyGzipSnapshots(string received, string verified,
        IReadOnlyDictionary<string, object> context)
    {
        return Task.FromResult(new CompareResult(Normalize(received) == Normalize(verified)));

        // Legacy gzip output carries the platform in the header's OS byte, and some rows embed gzip
        // inside Protobuf, so replace the OS byte of every gzip header found on a byte boundary.
        static string Normalize(string snapshot) =>
            Regex.Replace(snapshot, @"(?m)(?<=\| )[0-9A-F]+(?=\r?$)", match => NormalizeHex(match.Value));

        static string NormalizeHex(string hex)
        {
            var chars = hex.ToCharArray();
            for (var i = 0; i + 20 <= chars.Length; i += 2)
            {
                if (string.CompareOrdinal(hex, i, "1F8B08", 0, 6) != 0)
                    continue;
                chars[i + 18] = 'F';
                chars[i + 19] = 'F';
            }
            return new string(chars);
        }
    }

    protected override IReadOnlyList<V2PortCase> Cases => CreateCases(includeGenerated: true)
        .Where(sample => sample.Message is not (GSet<object> or ORSet<object>)).ToArray();

    protected override IReadOnlyList<V2PortCase> LegacyCases => CreateCases(includeGenerated: false);

    private V2PortCase[] CreateCases(bool includeGenerated) => ReplicatedDataWireCases.Create(Sys.Name,
        ((ExtendedActorSystem)Sys).Provider.ResolveActorRef, ((ExtendedActorSystem)Sys).Provider.DefaultAddress.Protocol, includeGenerated)
        .Select(item => new V2PortCase(item.Message, item.Manifest, item.Name)
        {
            AssertEquivalent = AssertFields
        }).ToArray();

    [Theory(DisplayName = "Should_PreserveEarlierBytes_When_A_LaterPayloadIsMutated")]
    [InlineData("Counter")]
    [InlineData("ORSetString")]
    public void Should_PreserveEarlierBytes_When_A_LaterPayloadIsMutated(string name)
    {
        var serializer = CreateV2((ExtendedActorSystem)Sys);
        var message = Cases.Single(sample => sample.Name == name).Message;
        var earlier = serializer.ToBinary(message);
        var expected = (byte[])earlier.Clone();

        var later = serializer.ToBinary(message);
        later.AsSpan().Clear();

        Assert.Equal(expected, earlier);
    }

    [Theory(DisplayName = "Should_RetainCausalState_When_CompressedInputSpansSegments")]
    [InlineData("ORSetString")]
    [InlineData("Dictionary")]
    public void Should_RetainCausalState_When_CompressedInputSpansSegments(string name)
    {
        var serializer = CreateV2((ExtendedActorSystem)Sys);
        var sample = Cases.Single(item => item.Name == name);
        var bytes = serializer.ToBinary(sample.Message);

        foreach (var cut in new[] { 1, bytes.Length / 2, bytes.Length - 1 }.Distinct())
        {
            var first = new SequencePart(bytes.AsMemory(0, cut));
            var last = new SequencePart(bytes.AsMemory(cut), first);
            var sequence = new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
            var restored = serializer.Deserialize(sequence, sample.Manifest);

            Assert.Equal(sample.Message.GetType(), restored.GetType());
            AssertFields(sample.Message, restored);
        }
    }

    [Theory(DisplayName = "Should_WriteIdenticalNodeMaps_When_EntriesAreInsertedInDifferentOrders")]
    [InlineData("akka.tcp", "origin", 817L)]
    [InlineData("akka.tcp", "other", 818L)]
    [InlineData("akka", "origin", 818L)]
    public void Should_WriteIdenticalNodeMaps_When_EntriesAreInsertedInDifferentOrders(string protocol, string system, long uid)
    {
        var first = new UniqueAddress(new Address("akka.tcp", "origin"), 817);
        var second = new UniqueAddress(new Address(protocol, system, string.Empty), uid);
        var firstCounter = GCounter.Empty.Increment(first, 2).Increment(second, 19);
        var secondCounter = GCounter.Empty.Increment(second, 19).Increment(first, 2);
        var firstVector = VersionVector.Create(ImmutableDictionary<UniqueAddress, long>.Empty.Add(first, 2).Add(second, 19));
        var secondVector = VersionVector.Create(ImmutableDictionary<UniqueAddress, long>.Empty.Add(second, 19).Add(first, 2));
        var serializer = CreateV2((ExtendedActorSystem)Sys);

        var counterBytes = serializer.ToBinary(firstCounter);
        var vectorBytes = serializer.ToBinary(firstVector);
        Assert.Equal(counterBytes, serializer.ToBinary(secondCounter));
        Assert.Equal(vectorBytes, serializer.ToBinary(secondVector));
        Assert.Equal(firstCounter, Assert.IsType<GCounter>(serializer.FromBinary(counterBytes, "F")));
        Assert.Equal(firstVector, Assert.IsAssignableFrom<VersionVector>(serializer.FromBinary(vectorBytes, "L")));
    }

    private static void AssertFields(object expected, object actual)
    {
        // The fixed corpus has one entry per unordered map. Require the complete domain
        // equality (including internal causal state), rather than a public-member fallback.
        Assert.True(expected.Equals(actual), $"Changed replicated-data state: {expected.GetType().Name}");
        if (expected is ORMultiValueDictionary<string, string> map)
            Assert.Equal(map.DeltaValues, ((ORMultiValueDictionary<string, string>)actual).DeltaValues);
        if (expected is ORMultiValueDictionary<string, string>.ORMultiValueDictionaryDelta delta)
            Assert.Equal(delta.WithValueDeltas, ((ORMultiValueDictionary<string, string>.ORMultiValueDictionaryDelta)actual).WithValueDeltas);
    }

    private sealed class SequencePart : ReadOnlySequenceSegment<byte>
    {
        public SequencePart(ReadOnlyMemory<byte> memory, SequencePart? previous = null)
        {
            Memory = memory;
            if (previous is null)
                return;
            RunningIndex = previous.RunningIndex + previous.Memory.Length;
            previous.Next = this;
        }
    }
}
