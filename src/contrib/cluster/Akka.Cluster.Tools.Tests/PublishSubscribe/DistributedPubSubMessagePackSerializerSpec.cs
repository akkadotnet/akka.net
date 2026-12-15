//-----------------------------------------------------------------------
// <copyright file="DistributedPubSubMessagePackSerializerSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Serialization;
using Akka.Cluster.Tools.PublishSubscribe;
using Akka.Cluster.Tools.PublishSubscribe.Internal;
using Akka.Cluster.Tools.PublishSubscribe.Serialization;
using Akka.Configuration;
using Akka.Serialization;
using Akka.TestKit;
using FluentAssertions;
using MessagePack;
using Xunit;
using Status = Akka.Cluster.Tools.PublishSubscribe.Internal.Status;

namespace Akka.Cluster.Tools.Tests.PublishSubscribe;

[Collection(DynamicTypeLoadingCollection.Name)]
public sealed class DistributedPubSubMessagePackSerializerSpec : V2PortSpec
{
    private static readonly Config ClusterConfig = ConfigurationFactory.ParseString("""
        akka.actor.provider = cluster
        akka.remote.dot-netty.tcp.hostname = "127.0.0.1"
        akka.remote.dot-netty.tcp.port = 0
        """);

    public DistributedPubSubMessagePackSerializerSpec(ITestOutputHelper output) : base(output, ClusterConfig)
    {
        Cases = PubSubWireCases.Create((ExtendedActorSystem)Sys)
            .Select(item => new V2PortCase(item.Message, item.Manifest, item.Name)).ToArray();
    }

    [Fact(DisplayName = "Should_PreserveBucketOrder_When_PubSubDeltaHasTwentyFiveOwners")]
    public void Should_PreserveBucketOrder_When_PubSubDeltaHasTwentyFiveOwners()
    {
        var serializer = CreateV2((ExtendedActorSystem)Sys);
        var buckets = Enumerable.Range(1, 25)
            .Select(index => new Bucket(new Address("akka.tcp", "pubsub", $"10.0.0.{index}", 2552),
                index, ImmutableDictionary<string, ValueHolder>.Empty.Add("/user/gone", new ValueHolder(index, null))))
            .ToImmutableList();
        var delta = new Delta(buckets);
        var restored = Assert.IsType<Delta>(serializer.FromBinary(serializer.ToBinary(delta), serializer.Manifest(delta)));

        Assert.Equal(buckets.Select(bucket => bucket.Owner), restored.Buckets.Select(bucket => bucket.Owner));
        Assert.Equal(delta, restored);
    }

    protected override Serializer CreateLegacy(ExtendedActorSystem system) => new DistributedPubSubMessageSerializer(system);

    protected override SerializerV2 CreateV2(ExtendedActorSystem system) => new DistributedPubSubMessagePackSerializer(system);

    protected override IReadOnlyList<V2PortCase> Cases { get; }

    [Fact(DisplayName = "Should_PreserveAddressCollectionOrder_When_PubSubOwnersHaveMixedScopes")]
    public void Should_PreserveAddressCollectionOrder_When_PubSubOwnersHaveMixedScopes()
    {
        var serializer = CreateV2((ExtendedActorSystem)Sys);
        var first = new Address("akka", "pubsub", "node", 2552);
        var second = new Address("akka", "remote", "node", 2552);
        var third = new Address("akka.tcp", "pubsub", "node", 2552);
        var versions = ImmutableSortedDictionary.Create<Address, long>(Address.Comparer)
            .Add(first, 13).Add(second, 19).Add(third, 23);

        var reversed = versions.WithComparers(Comparer<Address>.Create(static (left, right) => right.CompareTo(left)));
        foreach (var orderedVersions in new[] { versions, reversed })
        {
            var status = new Status(orderedVersions, true);
            var statusBytes = serializer.ToBinary(status);
            var restoredStatus = (Status)serializer.FromBinary(statusBytes, serializer.Manifest(status));
            restoredStatus.Versions.Should().BeEquivalentTo(orderedVersions);
            restoredStatus.IsReplyToStatus.Should().BeTrue();

            var reader = new MessagePackReader((ReadOnlyMemory<byte>)statusBytes);
            try
            {
                Assert.Equal(2, reader.ReadMapHeader());
                Assert.Equal(1, reader.ReadInt32());
                var scope = ScopedAddress.ReadMapHeader(ref reader, out var count);
                Assert.Equal(orderedVersions.Count, count);
                var firstOwner = orderedVersions.First().Key;
                Assert.Equal(new ScopedAddress(firstOwner.Protocol, firstOwner.System), scope);
                foreach (var (owner, version) in orderedVersions)
                {
                    Assert.Equal(owner, scope.ReadAddress(ref reader));
                    Assert.Equal(version, reader.ReadInt64());
                }
            }
            finally
            {
                reader.Dispose();
            }
        }

        var firstBucket = new Bucket(first, 13, ImmutableDictionary<string, ValueHolder>.Empty);
        var secondBucket = new Bucket(second, 19, ImmutableDictionary<string, ValueHolder>.Empty);
        var thirdBucket = new Bucket(third, 23, ImmutableDictionary<string, ValueHolder>.Empty);
        var delta = new Delta(ImmutableList.Create(thirdBucket, secondBucket, firstBucket));
        var deltaBytes = serializer.ToBinary(delta);
        var wireBuckets = delta.WireBuckets;
        Assert.Same(wireBuckets.Owners.Entries, delta.WireBuckets.Owners.Entries);
        Assert.Same(wireBuckets.Values, delta.WireBuckets.Values);
        var restoredDelta = (Delta)serializer.FromBinary(deltaBytes, serializer.Manifest(delta));
        restoredDelta.Buckets.Should().Equal(thirdBucket, secondBucket, firstBucket);
        Assert.Equal(delta, restoredDelta);
        var reorderedDelta = new Delta(ImmutableList.Create(secondBucket, firstBucket, thirdBucket));
        var reorderedBytes = serializer.ToBinary(reorderedDelta);
        reorderedBytes.Should().NotEqual(deltaBytes);
        Assert.Equal(reorderedDelta,
            Assert.IsType<Delta>(serializer.FromBinary(reorderedBytes, serializer.Manifest(reorderedDelta))));
    }

    [Fact(DisplayName = "Should_ReadBothFormats_When_GlobalToggleAndUserPinsDiffer")]
    public async Task Should_ReadBothFormats_When_GlobalToggleAndUserPinsDiffer()
    {
        var enabled = ConfigurationFactory.ParseString("akka.actor.serialization-v2 = on").WithFallback(ClusterConfig);
        foreach (var legacyConfig in new[] { ClusterConfig,
                     MixedBindingPair.BindTo("akka-pubsub", typeof(IDistributedPubSubMessage), typeof(SendToOneSubscriber)).WithFallback(enabled) })
        {
            await using var pair = MixedBindingPair.CreateWithSameSystemName("pubsub-mixed", enabled, legacyConfig);
            InitializeLogger(pair.V2Node);
            InitializeLogger(pair.LegacyNode);
            pair.AssertRoundTripsBothWays(Cases, DistributedPubSubMessagePackSerializer.SerializerId, 9);
        }
    }
}
