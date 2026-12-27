// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Remote.Serialization;
using Akka.Serialization;
using Akka.TestKit;
using Xunit;

namespace Akka.Remote.Tests.Serialization;

[Collection(DynamicTypeLoadingCollection.Name)]
public sealed class MessageContainerMessagePackSerializerSpec : V2PortSpec
{
    internal static readonly Config PortConfig = ConfigurationFactory.ParseString("""
        akka.actor.provider = remote
        akka.remote.artery.enabled = off
        akka.remote.dot-netty.tcp.hostname = "127.0.0.1"
        akka.remote.dot-netty.tcp.port = 0
        """);

    public MessageContainerMessagePackSerializerSpec(ITestOutputHelper output) : base(output, PortConfig)
    {
    }

    protected override Serializer CreateLegacy(ExtendedActorSystem system) => new MessageContainerSerializer(system);
    protected override SerializerV2 CreateV2(ExtendedActorSystem system) => new MessageContainerMessagePackSerializer(system);
    protected override IReadOnlyList<V2PortCase> Cases => [..Corpus, Recursive];
    protected override IReadOnlyList<V2PortCase> LegacyCases => Corpus;
    protected override bool UseCompactGoldenSnapshots => true;

    internal static readonly V2PortCase[] Corpus =
    [
        Sample("hello", [], "empty-path"),
        Sample(null!, [], "null-payload"),
        Sample("", [new SelectChildName("user")], "empty-payload"),
        Sample("hello", [new SelectChildName("user"), new SelectChildName("target")], "child-names"),
        Sample("hello", [new SelectChildPattern("worker-*")], "child-pattern"),
        Sample("hello", [new SelectParent()], "parent"),
        Sample("hello", [new SelectChildName("user"), new SelectChildName("target"), new SelectParent(),
            new SelectChildPattern("worker-*"), new SelectChildName("leaf")], "mixed-path"),
        Sample(new byte[] { 0, 1, 127, 255 }, [new SelectChildName("bytes")], "binary-payload"),
        Sample(123456, [new SelectChildName("integer")], "integer-payload"),
        Sample(new ActorSelectionMessage("inner", [new SelectChildName("nested")]),
            [new SelectChildName("outer")], "nested-selection")
    ];

    // Legacy id 6 cannot write this selector, so it stays outside the shared corpus.
    private static readonly V2PortCase Recursive =
        Sample("hello", [new SelectChildName("user"), SelectChildRecursive.Instance], "recursive");

    private static V2PortCase Sample(object payload, SelectionPathElement[] elements, string name)
        => new(new ActorSelectionMessage(payload, elements), "", name)
        {
            V2Manifest = MessageContainerMessagePackSerializer.SelectionManifest,
            AssertEquivalent = AssertSelection
        };

    private static void AssertSelection(object expected, object actual)
    {
        var original = Assert.IsType<ActorSelectionMessage>(expected);
        var result = Assert.IsType<ActorSelectionMessage>(actual);
        Assert.Equal(original.WildCardFanOut, result.WildCardFanOut);
        Assert.Equal(original.Elements.Length, result.Elements.Length);
        for (var index = 0; index < original.Elements.Length; index++)
        {
            var element = original.Elements[index];
            var recovered = result.Elements[index];
            Assert.Equal(element.GetType(), recovered.GetType());
            Assert.Equal(element.ToString(), recovered.ToString());
            if (element is SelectChildRecursive)
                Assert.Same(SelectChildRecursive.Instance, recovered);
        }

        if (original.Message is ActorSelectionMessage nested)
            AssertSelection(nested, result.Message);
        else if (original.Message is byte[] bytes)
            Assert.Equal(bytes, Assert.IsType<byte[]>(result.Message));
        else
            Assert.Equal(original.Message, result.Message);
    }

    [Fact(DisplayName = "Should_ExchangeBothFormats_When_OneNodePinsLegacyWithTheGlobalSwitchOn")]
    public async Task Should_ExchangeBothFormats_When_OneNodePinsLegacyWithTheGlobalSwitchOn()
    {
        var enabled = ConfigurationFactory.ParseString("akka.actor.serialization-v2 = on").WithFallback(PortConfig);
        var pinned = MixedBindingPair.BindTo("akka-containers", typeof(ActorSelectionMessage)).WithFallback(enabled);
        await using var pair = MixedBindingPair.Create("selection-mixed", enabled, pinned);
        pair.AssertRoundTripsBothWays(Corpus, 46, 6);
    }

    [Fact(DisplayName = "Should_PreserveWildcardFanOut_When_V2RoundTripsTheNewField")]
    public void Should_PreserveWildcardFanOut_When_V2RoundTripsTheNewField()
    {
        // Legacy id 6 omits this flag; true is a V2-only behavioral check, outside parity corpus.
        var message = new ActorSelectionMessage("fan-out", [new SelectChildPattern("*")], wildCardFanOut: true);
        var serializer = CreateV2((ExtendedActorSystem)Sys);
        var result = Assert.IsType<ActorSelectionMessage>(serializer.FromBinary(serializer.ToBinary(message), "a"));
        Assert.True(result.WildCardFanOut);
        AssertSelection(message, result);
        var legacy = CreateLegacy((ExtendedActorSystem)Sys);
        Assert.False(Assert.IsType<ActorSelectionMessage>(legacy.FromBinary(legacy.ToBinary(message), "")).WildCardFanOut);
    }

    [Fact(DisplayName = "Should_RejectMissingPayload_When_SelectionContainsOnlyAPath")]
    public void Should_RejectMissingPayload_When_SelectionContainsOnlyAPath()
    {
        byte[] pathOnly = [0x81, 0x02, 0x90]; // {path: []}
        var error = Assert.Throws<SerializationException>(() => Sys.Serialization.Deserialize(pathOnly, 46, "a"));
        Assert.Contains("Missing payload", error.Message);
    }

    [Fact(DisplayName = "Should_RejectUnsupportedSelectors_When_Writing")]
    public void Should_RejectUnsupportedSelectors_When_Writing()
    {
        var serializer = CreateV2((ExtendedActorSystem)Sys);
        var message = new ActorSelectionMessage("custom", [new CustomSelector()]);
        Assert.Throws<ArgumentException>(() => serializer.ToBinary(message));
    }

    private sealed class CustomSelector : SelectionPathElement;
}
