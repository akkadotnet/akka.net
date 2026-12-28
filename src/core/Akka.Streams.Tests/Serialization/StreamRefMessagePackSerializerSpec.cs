//-----------------------------------------------------------------------
// <copyright file="StreamRefMessagePackSerializerSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Configuration;
using Akka.Serialization;
using Akka.Streams.Dsl;
using Akka.Streams.Implementation.StreamRef;
using Akka.Streams.Serialization;
using Akka.TestKit;
using FluentAssertions;
using Xunit;
using LegacyStreamRefSerializer = Akka.Streams.Serialization.StreamRefSerializer;

namespace Akka.Streams.Tests.Serialization;

[Collection(DynamicTypeLoadingCollection.Name)]
public sealed class StreamRefMessagePackSerializerSpec : V2PortSpec
{
    private const string RemoteConfig = """
        akka.actor.provider = remote
        akka.remote.dot-netty.tcp.hostname = "127.0.0.1"
        akka.remote.dot-netty.tcp.port = 0
        """;

    private static ActorSystemSetup Setup() => ActorSystemSetup.Create(
        BootstrapSetup.Create().WithConfig(ConfigurationFactory.ParseString(RemoteConfig).WithFallback(AkkaSpecConfig)),
        // TypedRefSerializer is a generated V2 serializer, so TypedRefOrder elements take the inline payload path
        SerializationSetup.Create(system => ImmutableHashSet.Create(TypedRefSerializer.CreateSerializerDetails(system))));

    public StreamRefMessagePackSerializerSpec(ITestOutputHelper output) : base(Setup(), output)
    {
        var target = ((ExtendedActorSystem)Sys).Provider.ResolveActorRef("akka.tcp://stream-refs@10.0.0.1:2552/user/target#1724");
        Cases =
        [
            // a classic-serializer element (string) and a generated-V2 element
            new V2PortCase(new SequencedOnNext(17, "hello"), LegacyStreamRefSerializer.SequencedOnNextManifest, "SequencedOnNextString"),
            new V2PortCase(new SequencedOnNext(0, new TypedRefOrder(7)), LegacyStreamRefSerializer.SequencedOnNextManifest, "SequencedOnNextGenerated"),
            new V2PortCase(new CumulativeDemand(64), LegacyStreamRefSerializer.CumulativeDemandManifest, "CumulativeDemand"),
            new V2PortCase(new RemoteStreamFailure("Boom!"), LegacyStreamRefSerializer.RemoteSinkFailureManifest, "RemoteStreamFailure"),
            new V2PortCase(new RemoteStreamCompleted(99), LegacyStreamRefSerializer.RemoteSinkCompletedManifest, "RemoteStreamCompleted"),
            new V2PortCase(new OnSubscribeHandshake(target), LegacyStreamRefSerializer.OnSubscribeHandshakeManifest, "OnSubscribeHandshake")
        ];
    }

    protected override Serializer CreateLegacy(ExtendedActorSystem system) => new LegacyStreamRefSerializer(system);

    protected override SerializerV2 CreateV2(ExtendedActorSystem system) => new StreamRefMessagePackSerializer(system);

    protected override IReadOnlyList<V2PortCase> Cases { get; }

    [Fact(DisplayName = "Should dispatch identical maps to their original StreamRefs messages by manifest")]
    public void Should_DispatchToOriginalMessage_When_ManifestsShareTheSameWireShape()
    {
        var serializer = CreateV2((ExtendedActorSystem)Sys);
        // Both messages have exactly the same wire descriptor. Freeze the tokens independently
        // of the constants used by the serializer so that swapping the two cannot pass this test.
        byte[] payload = [0x81, 0x01, 0x40];
        Assert.IsType<CumulativeDemand>(serializer.FromBinary(payload, "B")).SeqNr.Should().Be(64L);
        Assert.IsType<RemoteStreamCompleted>(serializer.FromBinary(payload, "D")).SeqNr.Should().Be(64L);
    }

    [Fact(DisplayName = "Should_ReadBothFormats_When_GlobalToggleAndUserPinsDiffer")]
    public async Task Should_ReadBothFormats_When_GlobalToggleAndUserPinsDiffer()
    {
        var common = ConfigurationFactory.ParseString(RemoteConfig);
        var enabled = ConfigurationFactory.ParseString("akka.actor.serialization-v2 = on").WithFallback(common);
        var elementCases = Cases.Where(c => c.Name != "SequencedOnNextGenerated").ToArray();
        foreach (var legacyConfig in new[] { common,
                     MixedBindingPair.BindTo("akka-stream-ref", typeof(IStreamRefsProtocol)).WithFallback(enabled) })
        {
            await using var pair = MixedBindingPair.CreateWithSameSystemName("stream-refs", enabled, legacyConfig);
            pair.AssertRoundTripsBothWays(elementCases, StreamRefMessagePackSerializer.SerializerId, 30);

            // bare refs cannot be written by V2, so they stay on the legacy serializer with the switch on
            var bareRef = new SourceRefImpl<string>(pair.V2Node.DeadLetters);
            pair.V2Node.Serialization.FindSerializerFor(bareRef).Identifier.Should().Be(30);
            pair.V2Node.Serialization.FindSerializerFor(new SinkRefImpl<string>(pair.V2Node.DeadLetters)).Identifier.Should().Be(30);
        }
    }
}
