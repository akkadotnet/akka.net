//-----------------------------------------------------------------------
// <copyright file="DistributedPubSubMessagePackSerializerSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System.Collections.Generic;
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
