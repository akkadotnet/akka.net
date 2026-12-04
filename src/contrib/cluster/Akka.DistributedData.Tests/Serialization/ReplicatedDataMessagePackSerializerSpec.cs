// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Configuration;
using Akka.Cluster;
using Akka.DistributedData.Serialization;
using Akka.Serialization;
using Akka.TestKit;
using Xunit;

namespace Akka.DistributedData.Tests.Serialization;

[Collection(DynamicTypeLoadingCollection.Name)]
public sealed class ReplicatedDataMessagePackSerializerSpec : V2PortSpec
{
    internal static readonly Config PortConfig = ConfigurationFactory.ParseString("""
        akka.actor.provider = remote
        akka.remote.dot-netty.tcp.port = 0
        """).WithFallback(DistributedData.DefaultConfig());

    internal static SerializerDetails CodecRegistration(ExtendedActorSystem system) =>
        SerializerDetails.Create("akka-replicated-data-v2", new ReplicatedDataMessagePackSerializer(system),
            ImmutableHashSet<Type>.Empty);

    public ReplicatedDataMessagePackSerializerSpec(ITestOutputHelper output)
        : base(ActorSystem.Create("crdt-wire", ActorSystemSetup.Create(BootstrapSetup.Create().WithConfig(PortConfig),
            SerializationSetup.Create(system => ImmutableHashSet.Create(CodecRegistration(system))))), output)
    {
    }

    protected override Serializer CreateLegacy(ExtendedActorSystem system) => new ReplicatedDataSerializer(system);
    protected override SerializerV2 CreateV2(ExtendedActorSystem system) => new ReplicatedDataMessagePackSerializer(system);

    protected override IReadOnlyList<V2PortCase> Cases => ReplicatedDataWireCases.Create(Sys.Name,
        ((ExtendedActorSystem)Sys).Provider.ResolveActorRef, ((ExtendedActorSystem)Sys).Provider.DefaultAddress.Protocol)
        .Select(item => new V2PortCase(item.Message, item.Manifest, item.Name)
        {
            RequiresDynamicTypeLoading = RequiresDynamic(item.Manifest, item.Name),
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

    [Theory(DisplayName = "Should_KeepNodeAddresses_When_AnotherActorSystemReadsTheBytes")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Should_KeepNodeAddresses_When_AnotherActorSystemReadsTheBytes(bool sameOrigin)
    {
        var first = new UniqueAddress(new Address("some.custom.protocol", "origin", "same-host", null), 817);
        var second = new UniqueAddress(new Address(sameOrigin ? "some.custom.protocol" : "akka.tcp",
            sameOrigin ? "origin" : "other-origin", "same-host", 0), 817);
        var firstCounter = GCounter.Empty.Increment(first, 2).Increment(second, ulong.MaxValue - 2);
        var secondCounter = GCounter.Empty.Increment(second, ulong.MaxValue - 2).Increment(first, 2);
        var vector = VersionVector.Create(ImmutableDictionary<UniqueAddress, long>.Empty.Add(first, 2).Add(second, 19));
        var sender = CreateV2((ExtendedActorSystem)Sys);
        using var receivingSystem = ActorSystem.Create("different-reader");
        var receiver = CreateV2((ExtendedActorSystem)receivingSystem);

        try
        {
            var bytes = sender.ToBinary(firstCounter);
            Assert.Equal(bytes, sender.ToBinary(secondCounter));
            Assert.Equal(bytes.Length, sender.SizeHint(firstCounter));
            var recoveredCounter = Assert.IsType<GCounter>(receiver.FromBinary(bytes, "F"));
            Assert.Equal(2, recoveredCounter.State.Count);
            Assert.Equal(2UL, recoveredCounter.State[first]);
            Assert.Equal(ulong.MaxValue - 2, recoveredCounter.State[second]);
            var vectorBytes = sender.ToBinary(vector);
            Assert.Equal(vectorBytes.Length, sender.SizeHint(vector));
            var recoveredVector = Assert.IsAssignableFrom<VersionVector>(receiver.FromBinary(vectorBytes, "L"));
            Assert.Equal(2, recoveredVector.Count);
            Assert.Equal(2, recoveredVector.VersionAt(first));
            Assert.Equal(19, recoveredVector.VersionAt(second));
        }
        finally
        {
            await receivingSystem.Terminate().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private static bool RequiresDynamic(string manifest, string name)
        => manifest is "H" or "I" or "J" or "K" or "Ha" or "Hr" or "Hk" or "Hu" or "Hg" or "Ig" or "Jo" or "Ko" or "h" or "i" or "k"
           || name is "GSetOther" or "GSetNull" or "ORSetOther" or "RegisterNested";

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
