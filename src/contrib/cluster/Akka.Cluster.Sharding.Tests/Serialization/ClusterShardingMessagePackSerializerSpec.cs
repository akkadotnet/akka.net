// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Cluster.Serialization;
using Akka.Cluster.Sharding.Internal;
using Akka.Cluster.Sharding.Serialization;
using Akka.Configuration;
using Akka.Serialization;
using Akka.TestKit;
using FluentAssertions;
using Google.Protobuf;
using MessagePack;
using VerifyXunit;
using Xunit;
using ProtoStarted = Akka.Cluster.Sharding.Serialization.Proto.Msg.EntityStarted;
using ProtoStopped = Akka.Cluster.Sharding.Serialization.Proto.Msg.EntityStopped;

namespace Akka.Cluster.Sharding.Tests;

[Collection(DynamicTypeLoadingCollection.Name)]
public sealed class ClusterShardingMessagePackSerializerSpec : V2PortSpec
{
    private readonly ITestOutputHelper _output;
    private static readonly Config Settings = ConfigurationFactory.ParseString("""
        akka.actor.provider = remote
        akka.remote.dot-netty.tcp.hostname = "127.0.0.1"
        akka.remote.dot-netty.tcp.port = 0
        """);

    public ClusterShardingMessagePackSerializerSpec(ITestOutputHelper output) : base(output, Settings)
    {
        _output = output;
        Cases = ShardingWireCases.Create(name => ((ExtendedActorSystem)Sys).Provider.ResolveActorRef(ShardingWireCases.Path(name)))
            .Select(item => new V2PortCase(item.Message, item.Manifest, item.Name)
            {
                AssertEquivalent = item.Message is ShardingEnvelope or ShardCoordinator.CoordinatorState or ClusterShardingStats or ShardRegionStats or CurrentShardRegionState
                    ? AssertDomainFields : null
            }).ToArray();
    }

    protected override IReadOnlyList<V2PortCase> Cases { get; }

    protected override Serializer CreateLegacy(ExtendedActorSystem system) => new ClusterShardingMessageSerializer(system);

    protected override SerializerV2 CreateV2(ExtendedActorSystem system) => new ClusterShardingMessagePackSerializer(system);

    [Fact(DisplayName = "Should_ReadBothFormats_When_GlobalToggleAndUserPinDiffer")]
    public async Task Should_ReadBothFormats_When_GlobalToggleAndUserPinDiffer()
    {
        var enabled = ConfigurationFactory.ParseString("akka.actor.serialization-v2 = on").WithFallback(Settings);
        foreach (var legacy in new[] { Settings, MixedBindingPair.BindTo("akka-sharding", typeof(IClusterShardingSerializable)).WithFallback(enabled) })
        {
            await using var pair = MixedBindingPair.CreateWithSameSystemName("sharding-mixed", enabled, legacy);
            InitializeLogger(pair.V2Node);
            InitializeLogger(pair.LegacyNode);
            pair.AssertRoundTripsBothWays(Cases, 53, 13);
        }
    }

    [Theory(DisplayName = "Should_ReadHistoricalSingleEntityEvents_When_StoredManifestsUseOldTokens")]
    [InlineData(true, "CB", "LegacyEntityStarted")]
    [InlineData(false, "CD", "LegacyEntityStopped")]
    public async Task Should_ReadHistoricalSingleEntityEvents_When_StoredManifestsUseOldTokens(bool started, string manifest, string name)
    {
        // Id 13 only reads these 1.4 event tokens. Recreate the original protobuf record.
        var bytes = started
            ? new ProtoStarted { EntityId = "e1" }.ToByteArray()
            : new ProtoStopped { EntityId = "e1" }.ToByteArray();
        var restored = Sys.Serialization.Deserialize(bytes, 13, manifest);
        AssertSingleEntity(restored, started);
        await Verifier.Verify(HexDumpFormatter.Format(name, HexDumpFormatter.FriendlyTypeName(restored.GetType()), manifest, 13, bytes))
            .UseDirectory("Snapshots").UseFileName($"ClusterShardingMessagePackSerializerSpec.{name}.legacy");
    }

    [Fact(DisplayName = "Should_RebuildRegionListsAndOmitRuntimeFlag_When_CoordinatorStateRoundTrips")]
    public void Should_RebuildRegionListsAndOmitRuntimeFlag_When_CoordinatorStateRoundTrips()
    {
        var node = (ExtendedActorSystem)Sys;
        var first = node.Provider.ResolveActorRef(ShardingWireCases.Path("first"));
        var idle = node.Provider.ResolveActorRef(ShardingWireCases.Path("idle"));
        var proxy = node.Provider.ResolveActorRef(ShardingWireCases.Path("proxy"));
        var state = new ShardCoordinator.CoordinatorState(
            ImmutableDictionary<string, IActorRef>.Empty.Add("s2", first).Add("s1", first),
            ImmutableDictionary<IActorRef, IImmutableList<string>>.Empty.Add(first, ImmutableList.Create("stale"))
                .Add(idle, ImmutableList<string>.Empty), ImmutableHashSet.Create(proxy), ImmutableHashSet.Create("waiting"), true);
        var regionRefs = state.RegionRefs;
        foreach (var serializer in new[] { CreateLegacy(node), CreateV2(node) })
        {
            var restored = (ShardCoordinator.CoordinatorState)serializer.FromBinary(serializer.ToBinary(state), "AA");
            Assert.Same(regionRefs, state.RegionRefs);
            restored.Shards.Should().BeEquivalentTo(state.Shards);
            restored.Regions.Keys.Should().BeEquivalentTo(state.Regions.Keys);
            restored.RegionRefs.Should().BeEquivalentTo(regionRefs);
            restored.Regions[first].Should().BeEquivalentTo(new[] { "s1", "s2" });
            restored.Regions[idle].Should().BeEmpty();
            restored.RegionProxies.Should().BeEquivalentTo(state.RegionProxies);
            restored.UnallocatedShards.Should().BeEquivalentTo(state.UnallocatedShards);
            restored.RememberEntities.Should().BeFalse();
        }
    }

    [Fact(DisplayName = "Should_PreserveAllNestedStatistics_When_SeveralRegionsAndShardsRespond")]
    public void Should_PreserveAllNestedStatistics_When_SeveralRegionsAndShardsRespond()
    {
        var first = new ShardRegionStats(ImmutableDictionary<string, int>.Empty.Add("s2", int.MaxValue).Add("s1-long", 0),
            ImmutableHashSet.Create("f1-long", "f2"));
        var second = new ShardRegionStats(ImmutableDictionary<string, int>.Empty.Add("s3", 17), ImmutableHashSet<string>.Empty);
        var regions = ImmutableSortedDictionary.Create<Address, ShardRegionStats>(Address.Comparer)
            .Add(ShardingWireCases.Owner, first).Add(new Address("akka", "wire", "node2", 2553), second);
        var message = new ClusterShardingStats(regions);
        var serializer = CreateV2((ExtendedActorSystem)Sys);
        var bytes = serializer.ToBinary(message);
        AssertDomainFields(message, serializer.FromBinary(bytes, "CS"));
        var reversed = regions.WithComparers(Comparer<Address>.Create(static (left, right) => right.CompareTo(left)));
        serializer.ToBinary(new ClusterShardingStats(reversed)).Should().Equal(bytes);

        var currentRegions = new CurrentRegions(regions.Keys.ToImmutableSortedSet(Address.Comparer));
        var regionBytes = serializer.ToBinary(currentRegions);
        var restoredRegions = (CurrentRegions)serializer.FromBinary(regionBytes, "DH");
        restoredRegions.Regions.Should().BeEquivalentTo(currentRegions.Regions);
        serializer.ToBinary(new CurrentRegions(reversed.Keys.ToImmutableSortedSet(reversed.KeyComparer))).Should().Equal(regionBytes);
        var shards = new CurrentShardRegionState(ImmutableHashSet.Create(
            new ShardState("s1", ImmutableHashSet.Create("e1", "e2")), new ShardState("s2", ImmutableHashSet.Create("e3"))),
            ImmutableHashSet.Create("f1", "f2"));
        AssertDomainFields(shards, serializer.FromBinary(serializer.ToBinary(shards), "FE"));

        foreach (var invalid in new[] { new ShardRegionStats(null!, first.Failed), new ShardRegionStats(first.Stats, null!) })
        {
            var nested = new ClusterShardingStats(ImmutableDictionary<Address, ShardRegionStats>.Empty.Add(ShardingWireCases.Owner, invalid));
            var directError = Assert.Throws<SerializationException>(() => serializer.ToBinary(invalid));
            var nestedError = Assert.Throws<SerializationException>(() => serializer.ToBinary(nested));
            nestedError.Message.Should().Be(directError.Message);
        }

        // Mixed-length IDs exercise the scoped map's ordinal shard ID order.
        var singleRegion = new ClusterShardingStats(ImmutableDictionary<Address, ShardRegionStats>.Empty.Add(ShardingWireCases.Owner, first));
        var reader = new MessagePackReader((ReadOnlyMemory<byte>)serializer.ToBinary(singleRegion));
        try
        {
            reader.ReadMapHeader().Should().Be(1);
            reader.ReadInt32().Should().Be(1);
            var scope = ScopedAddress.ReadMapHeader(ref reader, out var count);
            count.Should().Be(1);
            scope.ReadAddress(ref reader).Should().Be(ShardingWireCases.Owner);
            reader.ReadMapHeader().Should().Be(2);
            reader.ReadInt32().Should().Be(1);
            reader.ReadMapHeader().Should().Be(2);
            reader.ReadString().Should().Be("s1-long");
            reader.ReadInt32().Should().Be(0);
            reader.ReadString().Should().Be("s2");
            reader.ReadInt32().Should().Be(int.MaxValue);
            reader.ReadInt32().Should().Be(2);
            reader.ReadArrayHeader().Should().Be(2);
            reader.ReadString().Should().Be("f1-long");
            reader.ReadString().Should().Be("f2");
            reader.End.Should().BeTrue();
        }
        finally
        {
            reader.Dispose();
        }
    }

    [Fact(DisplayName = "Should_UseAmbientTransportAddress_When_ActorReferencesAreSerialized")]
    public async Task Should_UseAmbientTransportAddress_When_ActorReferencesAreSerialized()
    {
        var actor = Sys.ActorOf(Props.Empty, "local-region");
        var node = (ExtendedActorSystem)Sys;
        var before = Akka.Serialization.Serialization.CurrentTransportInformation;
        try
        {
            var path = actor.Path.ToSerializationFormatWithAddress(node.Provider.DefaultAddress);
            foreach (var serializer in new[] { CreateLegacy(node), CreateV2(node) })
            {
                var message = new ShardCoordinator.Register(actor);
                var bytes = Akka.Serialization.Serialization.WithTransport(node, () => serializer.ToBinary(message));
                Encoding.UTF8.GetString(bytes).Should().Contain(path);
                ((ShardCoordinator.Register)serializer.FromBinary(bytes, "BA")).ShardRegion.Should().BeSameAs(actor);
                if (serializer is SerializerV2 v2)
                {
                    var buffer = new ArrayBufferWriter<byte>();
                    Akka.Serialization.Serialization.WithTransport(node, () => v2.Serialize(message, buffer)).Should().Be(buffer.WrittenCount);
                    buffer.WrittenSpan.ToArray().Should().Equal(bytes);
                }
                Akka.Serialization.Serialization.CurrentTransportInformation.Should().BeSameAs(before);
            }
        }
        finally
        {
            await WatchAsync(actor);
            Sys.Stop(actor);
            await ExpectTerminatedAsync(actor, TimeSpan.FromSeconds(5));
        }
    }

    [Fact(DisplayName = "Should_RoundTripCoordinatorState_When_CollectionEnumerationOrderDiffers")]
    public void Should_RoundTripCoordinatorState_When_CollectionEnumerationOrderDiffers()
    {
        var node = (ExtendedActorSystem)Sys;
        var first = node.Provider.ResolveActorRef(ShardingWireCases.Path("first"));
        var second = node.Provider.ResolveActorRef(ShardingWireCases.Path("second"));
        var proxy1 = node.Provider.ResolveActorRef(ShardingWireCases.Path("proxy1"));
        var proxy2 = node.Provider.ResolveActorRef(ShardingWireCases.Path("proxy2"));
        var state = ShardCoordinator.CoordinatorState.Empty.WithRememberEntities(true);
        var forward = state.Updated(new ShardCoordinator.ShardRegionRegistered(first))
            .Updated(new ShardCoordinator.ShardRegionRegistered(second))
            .Updated(new ShardCoordinator.ShardRegionProxyRegistered(proxy1))
            .Updated(new ShardCoordinator.ShardRegionProxyRegistered(proxy2))
            .Updated(new ShardCoordinator.ShardHomeAllocated("s1", first))
            .Updated(new ShardCoordinator.ShardHomeAllocated("s2", second));
        var reverse = state.Updated(new ShardCoordinator.ShardRegionRegistered(second))
            .Updated(new ShardCoordinator.ShardRegionRegistered(first))
            .Updated(new ShardCoordinator.ShardRegionProxyRegistered(proxy2))
            .Updated(new ShardCoordinator.ShardRegionProxyRegistered(proxy1))
            .Updated(new ShardCoordinator.ShardHomeAllocated("s2", second))
            .Updated(new ShardCoordinator.ShardHomeAllocated("s1", first));

        // Force opposing enumeration orders as well as exercising different insertion orders.
        var descending = Comparer<string>.Create((left, right) => string.CompareOrdinal(right, left));
        forward = forward.Copy(shards: forward.Shards.ToImmutableSortedDictionary(StringComparer.Ordinal),
            unallocatedShards: ImmutableSortedSet.Create(StringComparer.Ordinal, "s3", "s4"));
        reverse = reverse.Copy(shards: reverse.Shards.ToImmutableSortedDictionary(descending),
            unallocatedShards: ImmutableSortedSet.Create(descending, "s4", "s3"));
        Assert.Equal(forward.Shards.Keys, reverse.Shards.Keys.Reverse());
        Assert.Equal(forward.UnallocatedShards, reverse.UnallocatedShards.Reverse());

        var serializer = CreateV2(node);
        var forwardBytes = serializer.ToBinary(forward);
        var reverseBytes = serializer.ToBinary(reverse);
        AssertDomainFields(forward, serializer.FromBinary(forwardBytes, "AA"));
        AssertDomainFields(reverse, serializer.FromBinary(reverseBytes, "AA"));
    }

    [Fact(DisplayName = "Should_MatchLegacyReferenceNormalization_When_RegisterHasNoSender")]
    public void Should_MatchLegacyReferenceNormalization_When_RegisterHasNoSender()
    {
        var node = (ExtendedActorSystem)Sys;
        var message = new ShardCoordinator.Register(ActorRefs.NoSender!);
        var legacy = CreateLegacy(node);
        var v2 = CreateV2(node);
        var expected = (ShardCoordinator.Register)legacy.FromBinary(legacy.ToBinary(message), "BA");
        var restored = (ShardCoordinator.Register)v2.FromBinary(v2.ToBinary(message), "BA");
        Assert.Same(expected.ShardRegion, restored.ShardRegion);
    }

    [Fact(DisplayName = "Should_ReadRegisterWithoutShards_When_TheRegionRunsAnOlderVersion")]
    public void Should_ReadRegisterWithoutShards_When_TheRegionRunsAnOlderVersion()
    {
        var node = (ExtendedActorSystem)Sys;
        var path = ShardingWireCases.Path("region");
        byte[] v2 = [0x81, 0x01, 0xd9, (byte)path.Length, .. Encoding.UTF8.GetBytes(path)];
        byte[] legacy = [0x0a, (byte)path.Length, .. Encoding.UTF8.GetBytes(path)];
        var expected = new ShardCoordinator.Register(node.Provider.ResolveActorRef(path));
        CreateV2(node).FromBinary(v2, "BA").Should().Be(expected);
        CreateLegacy(node).FromBinary(legacy, "BA").Should().Be(expected);
    }

    [Fact(DisplayName = "Should_UseTheRegisteredPayloadSerializer_When_ShardingEnvelopeWrapsACustomMessage")]
    public async Task Should_UseTheRegisteredPayloadSerializer_When_ShardingEnvelopeWrapsACustomMessage()
    {
        var config = ConfigurationFactory.ParseString("akka.actor.serialization-v2 = on");
        var setup = ActorSystemSetup.Create(BootstrapSetup.Create().WithConfig(config),
            SerializationSetup.Create(system => ImmutableHashSet.Create(
                SerializerDetails.Create("test-sharding-payload", new PayloadSerializer(system), ImmutableHashSet.Create(typeof(Payload))))));
        var system = (ExtendedActorSystem)ActorSystem.Create("sharding-custom-payload", setup);
        InitializeLogger(system);
        try
        {
            var payload = new Payload(17);
            var registered = (PayloadSerializer)system.Serialization.FindSerializerFor(payload);
            var envelope = new ShardingEnvelope("e1", payload);
            var serializer = system.Serialization.FindSerializerFor(envelope);
            Assert.Equal(53, serializer.Identifier);
            var restored = Assert.IsType<ShardingEnvelope>(system.Serialization.Deserialize(serializer.ToBinary(envelope), 53, "a"));
            Assert.Equal(envelope.EntityId, restored.EntityId);
            Assert.Equal(payload, Assert.IsType<Payload>(restored.Message));
            Assert.True(registered.Writes > 0);
            Assert.Equal(1, registered.Reads);
        }
        finally
        {
            await system.Terminate();
        }
    }

    [Fact(DisplayName = "Should_PreserveBinaryPayload_When_ShardingEnvelopeUsesTheByteArraySerializer")]
    public void Should_PreserveBinaryPayload_When_ShardingEnvelopeUsesTheByteArraySerializer()
    {
        var serializer = CreateV2((ExtendedActorSystem)Sys);
        var payload = new byte[] { 0, 1, 127, 255 };
        var restored = (ShardingEnvelope)serializer.FromBinary(serializer.ToBinary(new ShardingEnvelope("e1", payload)), "a");
        restored.EntityId.Should().Be("e1");
        restored.Message.Should().BeOfType<byte[]>().Which.Should().Equal(payload);
    }

    private static void AssertSingleEntity(object actual, bool started)
    {
        if (started) actual.Should().BeOfType<EventSourcedRememberEntitiesShardStore.EntitiesStarted>().Which.Entities.Should().BeEquivalentTo(new[] { "e1" });
        else actual.Should().BeOfType<EventSourcedRememberEntitiesShardStore.EntitiesStopped>().Which.Entities.Should().BeEquivalentTo(new[] { "e1" });
    }

    private static void AssertDomainFields(object expected, object actual)
    {
        actual.GetType().Should().Be(expected.GetType());
        switch (expected)
        {
            case ShardingEnvelope envelope:
                var restoredEnvelope = (ShardingEnvelope)actual;
                restoredEnvelope.EntityId.Should().Be(envelope.EntityId);
                restoredEnvelope.Message.Should().Be(envelope.Message);
                break;
            case ShardCoordinator.CoordinatorState state:
                var restored = (ShardCoordinator.CoordinatorState)actual;
                restored.Shards.Should().BeEquivalentTo(state.Shards);
                restored.Regions.Keys.Should().BeEquivalentTo(state.Regions.Keys);
                foreach (var pair in state.Regions)
                    restored.Regions[pair.Key].Should().BeEquivalentTo(state.Shards.Where(shard => shard.Value.Equals(pair.Key)).Select(shard => shard.Key));
                restored.RegionProxies.Should().BeEquivalentTo(state.RegionProxies);
                restored.UnallocatedShards.Should().BeEquivalentTo(state.UnallocatedShards);
                restored.RememberEntities.Should().BeFalse();
                break;
            case ShardRegionStats stats:
                var other = (ShardRegionStats)actual;
                other.Stats.Should().BeEquivalentTo(stats.Stats);
                other.Failed.Should().BeEquivalentTo(stats.Failed);
                break;
            case ClusterShardingStats cluster:
                var c = (ClusterShardingStats)actual;
                c.Regions.Keys.Should().BeEquivalentTo(cluster.Regions.Keys);
                foreach (var pair in cluster.Regions) AssertDomainFields(pair.Value, c.Regions[pair.Key]);
                break;
            case CurrentShardRegionState region:
                var r = (CurrentShardRegionState)actual;
                r.Failed.Should().BeEquivalentTo(region.Failed);
                r.Shards.Count.Should().Be(region.Shards.Count);
                foreach (var shard in region.Shards)
                    r.Shards.Single(other => other.ShardId == shard.ShardId).EntityIds.Should().BeEquivalentTo(shard.EntityIds);
                break;
        }
    }

    private sealed record Payload(int Value);
    private sealed class PayloadSerializer(ExtendedActorSystem system) : SerializerWithStringManifest(system)
    {
        public int Writes { get; private set; }
        public int Reads { get; private set; }
        public override int Identifier => 777;
        public override string Manifest(object obj) => "payload";
        public override byte[] ToBinary(object obj)
        {
            Writes++;
            return BitConverter.GetBytes(((Payload)obj).Value);
        }
        public override object FromBinary(byte[] bytes, string manifest)
        {
            Reads++;
            return new Payload(BitConverter.ToInt32(bytes));
        }
    }
}
