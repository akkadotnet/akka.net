//-----------------------------------------------------------------------
// <copyright file="ClusterSingletonV2SerializerSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Tools.Singleton;
using Akka.Cluster.Tools.Singleton.Serialization;
using Akka.Configuration;
using Akka.Serialization;
using Akka.TestKit;
using FluentAssertions;
using Xunit;

namespace Akka.Cluster.Tools.Tests.Singleton;

/// <summary>Port contracts for all four singleton hand-over messages, including original singleton identity.</summary>
[Collection(DynamicTypeLoadingCollection.Name)]
public sealed class ClusterSingletonV2SerializerSpec : V2PortSpec
{
    private static readonly IReadOnlyList<V2PortCase> Corpus = new[]
    {
        new V2PortCase(HandOverToMe.Instance, "A", "hand-over-to-me"),
        new V2PortCase(HandOverInProgress.Instance, "B", "hand-over-in-progress"),
        new V2PortCase(HandOverDone.Instance, "C", "hand-over-done"),
        new V2PortCase(TakeOverFromMe.Instance, "D", "take-over-from-me")
    };

    public ClusterSingletonV2SerializerSpec(ITestOutputHelper output)
        : base(output, ClusterSingleton.DefaultConfig())
    {
    }

    protected override Serializer CreateLegacy(ExtendedActorSystem system) => new ClusterSingletonMessageSerializer(system);

    protected override SerializerV2 CreateV2(ExtendedActorSystem system) => new ClusterSingletonMessagePackSerializer(system);

    protected override IReadOnlyList<V2PortCase> Cases => Corpus;

    [Fact(DisplayName = "Should_ReadBothFormats_When_GlobalToggleAndUserPinsDiffer")]
    public async Task Should_ReadBothFormats_When_GlobalToggleAndUserPinsDiffer()
    {
        var enabled = ConfigurationFactory.ParseString("akka.actor.serialization-v2 = on").WithFallback(ClusterSingleton.DefaultConfig());
        foreach (var legacyConfig in new[] { ClusterSingleton.DefaultConfig(),
                     MixedBindingPair.BindTo("akka-singleton", typeof(IClusterSingletonMessage)).WithFallback(enabled) })
        {
            await using var pair = MixedBindingPair.Create("singleton-mixed", enabled, legacyConfig);
            pair.AssertRoundTripsBothWays(Cases, 54, 14);
        }
    }
}
