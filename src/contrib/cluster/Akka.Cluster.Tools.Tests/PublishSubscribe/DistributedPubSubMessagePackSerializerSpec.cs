//-----------------------------------------------------------------------
// <copyright file="DistributedPubSubMessagePackSerializerSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Tools.PublishSubscribe;
using Akka.Cluster.Tools.PublishSubscribe.Internal;
using Akka.Cluster.Tools.PublishSubscribe.Serialization;
using Akka.Configuration;
using Akka.Serialization;
using Akka.TestKit;
using FluentAssertions;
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

    protected override Serializer CreateLegacy(ExtendedActorSystem system) => new DistributedPubSubMessageSerializer(system);

    protected override SerializerV2 CreateV2(ExtendedActorSystem system) => new DistributedPubSubMessagePackSerializer(system);

    protected override IReadOnlyList<V2PortCase> Cases { get; }

    [Fact(DisplayName = "Should_WriteCanonicalAddressCollections_When_PubSubOwnersHaveMixedScopes")]
    public void Should_WriteCanonicalAddressCollections_When_PubSubOwnersHaveMixedScopes()
    {
        var serializer = CreateV2((ExtendedActorSystem)Sys);
        var first = new Address("akka", "pubsub", "node", 2552);
        var second = new Address("akka", "remote", "node", 2552);
        var third = new Address("akka.tcp", "pubsub", "node", 2552);
        var versions = ImmutableSortedDictionary.Create<Address, long>(Address.Comparer)
            .Add(first, 13).Add(second, 19).Add(third, 23);

        var status = new Status(versions, true);
        var statusBytes = serializer.ToBinary(status);
        var restoredStatus = (Status)serializer.FromBinary(statusBytes, serializer.Manifest(status));
        restoredStatus.Versions.Should().BeEquivalentTo(versions);
        restoredStatus.IsReplyToStatus.Should().BeTrue();
        var reversed = versions.WithComparers(Comparer<Address>.Create(static (left, right) => right.CompareTo(left)));
        serializer.ToBinary(new Status(reversed, true)).Should().Equal(statusBytes);

        var firstBucket = new Bucket(first, 13, ImmutableDictionary<string, ValueHolder>.Empty);
        var secondBucket = new Bucket(second, 19, ImmutableDictionary<string, ValueHolder>.Empty);
        var thirdBucket = new Bucket(third, 23, ImmutableDictionary<string, ValueHolder>.Empty);
        var delta = new Delta(ImmutableList.Create(thirdBucket, secondBucket, firstBucket));
        var deltaBytes = serializer.ToBinary(delta);
        var wireBuckets = delta.WireBuckets;
        Assert.Same(wireBuckets.Owners.Entries, delta.WireBuckets.Owners.Entries);
        Assert.Same(wireBuckets.Values, delta.WireBuckets.Values);
        var restoredDelta = (Delta)serializer.FromBinary(deltaBytes, serializer.Manifest(delta));
        restoredDelta.Buckets.Should().Equal(firstBucket, secondBucket, thirdBucket);
        serializer.ToBinary(new Delta(ImmutableList.Create(secondBucket, firstBucket, thirdBucket))).Should().Equal(deltaBytes);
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
