//-----------------------------------------------------------------------
// <copyright file="FSharpBridgeSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Buffers;
using System.Collections.Immutable;
using System.Runtime.Serialization;
using System.Text;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Serialization.V2.FSharp.TestTypes;
using Akka.Serialization.V2.Tests.Harness;
using Akka.TestKit;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using Xunit;
using ProtocolEvent = Akka.Serialization.V2.FSharp.TestTypes.Event;

namespace Akka.Serialization.V2.Tests;

public sealed class FSharpBridgeSpec : AkkaSpec
{
    public FSharpBridgeSpec(ITestOutputHelper output) : base(ActorSystemSetup.Create(
        SerializationSetup.Create(system => ImmutableHashSet.Create(FSharpBridgeSerializer.CreateSerializerDetails(system)))), output)
    {
    }

    [Fact(DisplayName = "Should_RoundTripNestedRecords_When_ProtocolIsDeclaredInFSharp")]
    public void Should_RoundTripNestedRecords_When_ProtocolIsDeclaredInFSharp()
    {
        var serializer = Assert.IsType<FSharpBridgeSerializer>(Sys.Serialization.FindSerializerForType(typeof(IProtocol)));
        AssertRoundTrip(serializer, new Person("Ada", new FSharp.TestTypes.Address("London")));
    }

    [Fact(DisplayName = "Should_RoundTripUnionCases_When_CasesHaveFieldsOrAreFieldless")]
    public void Should_RoundTripUnionCases_When_CasesHaveFieldsOrAreFieldless()
    {
        var serializer = Assert.IsType<FSharpBridgeSerializer>(Sys.Serialization.FindSerializerForType(typeof(IProtocol)));
        var created = ProtocolEvent.NewCreated(new Person("Ada", new FSharp.TestTypes.Address("London")), 42);
        Assert.Same(serializer, Sys.Serialization.FindSerializerFor(created));
        AssertRoundTrip(serializer, created);
        AssertRoundTrip(serializer, ProtocolEvent.Heartbeat);
        AssertRoundTrip(serializer, Position.Unknown);
        AssertRoundTrip(serializer, Position.NewAbsolute(1, 2));
        AssertRoundTrip(serializer, Position.NewRelative(3, 4));
    }

    [Fact(DisplayName = "Should_RoundTripNestedUnions_When_CasesIncludeRecursionOrOneCase")]
    public void Should_RoundTripNestedUnions_When_CasesIncludeRecursionOrOneCase()
    {
        var serializer = Assert.IsType<FSharpBridgeSerializer>(Sys.Serialization.FindSerializerForType(typeof(IProtocol)));
        var created = ProtocolEvent.NewCreated(new Person("Ada", new FSharp.TestTypes.Address("London")), 42);
        var message = new Nested(created, Token.NewToken(new TokenValue("abc")), Chain.NewLink(1, Chain.NewLink(2, Chain.End)),
            Position.NewRelative(3, 4), new[] { ProtocolEvent.Heartbeat, created });
        AssertRoundTrip(serializer, message);
        AssertRoundTrip(serializer, new ProtocolEnvelope(created));
    }

    [Fact(DisplayName = "Should_RoundTripFSharpCollections_When_ElementsIncludeNestedUnions")]
    public void Should_RoundTripFSharpCollections_When_ElementsIncludeNestedUnions()
    {
        var serializer = Assert.IsType<FSharpBridgeSerializer>(Sys.Serialization.FindSerializerForType(typeof(IProtocol)));
        var queue = ListModule.OfSeq(new[]
        {
            ProtocolEvent.Heartbeat,
            ProtocolEvent.NewCreated(new Person("Ada", new FSharp.TestTypes.Address("London")), 42)
        });
        var lookup = MapModule.OfSeq(new[] { Tuple.Create("events", queue), Tuple.Create("empty", FSharpList<ProtocolEvent>.Empty) });
        AssertRoundTrip(serializer, new Collections(queue, lookup, SetModule.OfSeq(new[] { 3, 1, 3 })));
        AssertRoundTrip(serializer, new Collections(FSharpList<ProtocolEvent>.Empty,
            MapModule.Empty<string, FSharpList<ProtocolEvent>>(), SetModule.Empty<int>()));
    }

    [Fact(DisplayName = "Should_RoundTripFSharpCoreValues_When_ClosedFormattersAreRegistered")]
    public void Should_RoundTripFSharpCoreValues_When_ClosedFormattersAreRegistered()
    {
        var serializer = new FSharpCoreValuesSerializer((ExtendedActorSystem)Sys);
        AssertRoundTrip(serializer, CoreValues.NewCoreValues(FSharpOption<int>.Some(42),
            FSharpValueOption<int>.NewValueSome(7), FSharpResult<int, string>.NewOk(3), null!));
        AssertRoundTrip(serializer, CoreValues.NewCoreValues(FSharpOption<int>.None,
            FSharpValueOption<int>.ValueNone, FSharpResult<int, string>.NewError("retry"), null!));
    }

    [Fact(DisplayName = "Should_RejectUnknownCaseName_When_ReadingFSharpUnion")]
    public void Should_RejectUnknownCaseName_When_ReadingFSharpUnion()
    {
        var serializer = new FSharpReorderedSerializer((ExtendedActorSystem)Sys);
        // { 1: "Other", 2: {} }
        var bytes = Convert.FromHexString("8201A54F746865720280");
        var error = Assert.Throws<SerializationException>(() => serializer.FromBinary(bytes, "versioned"));
        Assert.Contains("Unknown union manifest [Other]", error.Message);
    }

    [Theory(DisplayName = "Should_PreserveGoldenBytes_When_UnionCasesAreReordered")]
    [InlineData(true, "8201A44D6F76650282010702FE")]
    [InlineData(false, "8201A453746F700280")]
    public void Should_PreserveGoldenBytes_When_UnionCasesAreReordered(bool hasFields, string goldenHex)
    {
        var original = hasFields ? Original.NewMove(7, -2) : Original.Stop;
        var reordered = hasFields ? Reordered.NewMove(7, -2) : Reordered.Stop;
        Assert.NotEqual(original.Tag, reordered.Tag);
        var golden = Convert.FromHexString(goldenHex);
        var originalSerializer = new FSharpOriginalSerializer((ExtendedActorSystem)Sys);
        var reorderedSerializer = new FSharpReorderedSerializer((ExtendedActorSystem)Sys);

        Assert.Equal("versioned", originalSerializer.Manifest(original));
        Assert.Equal("versioned", reorderedSerializer.Manifest(reordered));
        Assert.Equal(golden, originalSerializer.ToBinary(original));
        Assert.Equal(golden, reorderedSerializer.ToBinary(reordered));
        Assert.Equal(reordered, reorderedSerializer.FromBinary(golden, "versioned"));
        Assert.Equal(reordered, reorderedSerializer.Deserialize(new ReadOnlySequence<byte>(golden),
            new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes("versioned"))));
    }

    [Theory(DisplayName = "Should_ExplainUnsupportedRepresentation_When_UnionCannotUsePublicCaseFactories")]
    [InlineData(nameof(Opaque), "F# union cases must have a public representation")]
    [InlineData(nameof(NullUnion), "Unions compiled with UseNullAsTrueValue are unsupported")]
    public void Should_ExplainUnsupportedRepresentation_When_UnionCannotUsePublicCaseFactories(string type, string reason)
    {
        var result = RunDiagnostic(type);

        var diagnostic = Assert.Single(result.GeneratorDiagnostics, d => d.Id == "AKKASG026");
        Assert.Contains(type, diagnostic.GetMessage());
        Assert.Contains(reason, diagnostic.GetMessage());
    }

    [Fact(DisplayName = "Should_IdentifyFieldsNeedingFormatters_When_FSharpCoreValuesHaveNoNativeCodec")]
    public void Should_IdentifyFieldsNeedingFormatters_When_FSharpCoreValuesHaveNoNativeCodec()
    {
        var result = RunDiagnostic(nameof(CoreValues));
        Assert.Contains(result.GeneratorDiagnostics, d => d.Id == "AKKASG003" && d.GetMessage().Contains("FSharpOption"));
        Assert.Contains(result.GeneratorDiagnostics, d => d.Id == "AKKASG003" && d.GetMessage().Contains("FSharpValueOption"));
        Assert.Contains(result.GeneratorDiagnostics, d => d.Id == "AKKASG003" && d.GetMessage().Contains("FSharpResult"));
        Assert.Contains(result.GeneratorDiagnostics, d => d.Id == "AKKASG007" && d.GetMessage().Contains("Unit"));
    }

    private static GeneratorRunResult RunDiagnostic(string type) =>
        GeneratorTestHarness.Run($$"""
            using Akka.Actor;
            using Akka.Serialization;
            using Akka.Serialization.V2;
            using Akka.Serialization.V2.FSharp.TestTypes;

            public interface ITestProtocol {}

            [AkkaSerializer<ITestProtocol>("fsharp-diagnostic", 130107)]
            [AkkaSerializerIncludes<{{type}}>]
            public sealed partial class DiagnosticSerializer : AkkaSerializer
            {
                public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
            }
            """);

    private static void AssertRoundTrip<T>(AkkaSerializer serializer, T value) where T : notnull
    {
        var bytes = serializer.ToBinary(value);
        Assert.Equal(bytes.Length, serializer.SizeHint(value));
        Assert.Equal(value, Assert.IsAssignableFrom<T>(serializer.FromBinary(bytes, serializer.Manifest(value))));
    }
}

[AkkaSerializer<IProtocol>("fsharp-bridge", 130103)]
public sealed partial class FSharpBridgeSerializer : AkkaSerializer
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}

[AkkaSerializer<IOriginal>("fsharp-original", 130104)]
public sealed partial class FSharpOriginalSerializer : AkkaSerializer
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}

[AkkaSerializer<IReordered>("fsharp-reordered", 130105)]
public sealed partial class FSharpReorderedSerializer : AkkaSerializer
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}
