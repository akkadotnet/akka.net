//-----------------------------------------------------------------------
// <copyright file="FSharpBridgeSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Serialization.V2.FSharp.Bridge;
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

    private static readonly ProtocolEvent Created =
        ProtocolEvent.NewCreated(new Person("Ada", new FSharp.TestTypes.Address("London")), 42);

    public static TheoryData<string, object> Values => new()
    {
        { "nested record", new Person("Ada", new FSharp.TestTypes.Address("London")) },
        { "case with fields", Created },
        { "fieldless case", ProtocolEvent.Heartbeat },
        { "struct union, fieldless", Position.Unknown },
        { "struct union, fields", Position.NewRelative(3, 4) },
        { "unions nested in a record", new Nested(Created, Token.NewToken(new TokenValue("abc")),
            Chain.NewLink(1, Chain.NewLink(2, Chain.End)), Position.NewRelative(3, 4), new[] { ProtocolEvent.Heartbeat, Created }) },
        { "self-nesting union at the depth limit", new Nested(Created, Token.NewToken(new TokenValue("abc")),
            Enumerable.Range(1, 99).Aggregate(Chain.End, (tail, head) => Chain.NewLink(head, tail)), Position.Unknown, Array.Empty<ProtocolEvent>()) },
        { "union behind an interface field", new ProtocolEnvelope(Created) },
        { "F# collections", new Collections(ListModule.OfSeq(new[] { ProtocolEvent.Heartbeat, Created }),
            MapModule.OfSeq(new[] { Tuple.Create("events", ListModule.OfSeq(new[] { Created })),
                Tuple.Create("empty", FSharpList<ProtocolEvent>.Empty) }),
            SetModule.OfSeq(new[] { 3, 1, 3 })) },
        { "empty F# collections", new Collections(FSharpList<ProtocolEvent>.Empty,
            MapModule.Empty<string, FSharpList<ProtocolEvent>>(), SetModule.Empty<int>()) },
        { "result list with options", CoreValues.NewOutcomes(ListModule.OfSeq(new[]
        {
            FSharpResult<FSharpOption<int>, string>.NewOk(FSharpOption<int>.Some(3)),
            FSharpResult<FSharpOption<int>, string>.NewOk(null!),
            FSharpResult<FSharpOption<int>, string>.NewError("missing")
        })) },
        { "F# struct tuple", CoreValues.NewStructPair((7, "x")) },
        { "F# reference tuple with Rest", CoreValues.NewLongTuple(Tuple.Create(1, 2, 3, 4, 5, 6, 7, 8)) },
        { "struct tuple in Result", CoreValues.NewTupleOutcome(FSharpResult<(int, string), string>.NewOk((5, "x"))) },
        { "referenced interface in Result", CoreValues.NewInterfaceOutcome(
            FSharpResult<IOutcomePayload, string>.NewOk(new OutcomePayload(5))) },
        { "C# named tuple with Rest", new CSharpTuple((1, 2, 3, 4, 5, 6, 7, null)) },
        { "C# nullable tuple", new CSharpTuple(null) },
    };

    [Fact(DisplayName = "Should_ThrowSerializationException_When_AnFSharpUnionNestsTooDeeply")]
    public void Should_ThrowSerializationException_When_AnFSharpUnionNestsTooDeeply()
    {
        var tooDeep = new Nested(Created, Token.NewToken(new TokenValue("abc")),
            Enumerable.Range(1, 100).Aggregate(Chain.End, (tail, head) => Chain.NewLink(head, tail)), Position.Unknown, Array.Empty<ProtocolEvent>());
        Assert.Throws<SerializationException>(() => Sys.Serialization.FindSerializerFor(tooDeep).ToBinary(tooDeep));
    }

    [Theory(DisplayName = "Should_RoundTrip_When_ProtocolIsDeclaredInFSharp")]
    [MemberData(nameof(Values))]
    public void Should_RoundTrip_When_ProtocolIsDeclaredInFSharp(string shape, object value)
    {
        _ = shape;
        var serializer = Assert.IsType<FSharpBridgeSerializer>(Sys.Serialization.FindSerializerFor(value));
        var bytes = serializer.ToBinary(value);
        Assert.Equal(bytes.Length, serializer.SizeHint(value));
        Assert.Equal(value, serializer.FromBinary(bytes, serializer.Manifest(value)));
    }

    public static TheoryData<string, object, string> CoreWireValues => new()
    {
        { "None", CoreValues.NewMaybe(null!), "8201A54D61796265028101C0" },
        { "Some", CoreValues.NewMaybe(FSharpOption<string>.Some("Ada")), "8201A54D6179626502810191A3416461" },
        { "Some null", CoreValues.NewMaybe(FSharpOption<string>.Some(null!)), "8201A54D6179626502810191C0" },
        { "unit", CoreValues.NewDone(null!), "8201A4446F6E65028101C0" },
        { "tuple", CoreValues.NewPair(Tuple.Create(7, "x")), "8201A4506169720281019207A178" },
        { "ValueNone", CoreValues.NewMaybeValue(FSharpValueOption<int>.ValueNone), "8201AA4D6179626556616C75650281018201A956616C75654E6F6E650280" },
        { "ValueSome", CoreValues.NewMaybeValue(FSharpValueOption<int>.NewValueSome(42)), "8201AA4D6179626556616C75650281018201A956616C7565536F6D650281012A" },
        { "Error", CoreValues.NewOutcomes(ListModule.OfSeq(new[] { FSharpResult<FSharpOption<int>, string>.NewError("x") })),
            "8201A84F7574636F6D6573028101918201A54572726F72028101A178" },
    };

    [Theory(DisplayName = "Should_MatchGoldenBytes_When_WritingBuiltInShapes")]
    [MemberData(nameof(CoreWireValues))]
    public void Should_MatchGoldenBytes_When_WritingBuiltInShapes(string shape, object value, string hex)
    {
        _ = shape;
        var serializer = Assert.IsType<FSharpBridgeSerializer>(Sys.Serialization.FindSerializerFor(value));
        var expected = Convert.FromHexString(hex);
        Assert.Equal(expected.Length, serializer.SizeHint(value));
        Assert.Equal(expected, serializer.ToBinary(value));
        Assert.Equal(value, serializer.FromBinary(expected, serializer.Manifest(value)));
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

        Assert.Equal(golden, originalSerializer.ToBinary(original));
        Assert.Equal(golden, reorderedSerializer.ToBinary(reordered));
        Assert.Equal(reordered, reorderedSerializer.FromBinary(golden, "versioned"));
    }

    [Theory(DisplayName = "Should_ReportDiagnostic_When_FSharpSchemaIsUnsupported")]
    [InlineData(nameof(Opaque), "AKKASG026", "F# union cases must have a public representation")]
    [InlineData(nameof(NullUnion), "AKKASG026", "Unions compiled with UseNullAsTrueValue are unsupported")]
    [InlineData(nameof(InvalidOption), "AKKASG014", nameof(WideEnum))]
    [InlineData(nameof(InvalidValueOption), "AKKASG014", nameof(WideEnum))]
    [InlineData(nameof(InvalidResult), "AKKASG014", nameof(WideEnum))]
    [InlineData(nameof(InvalidTuple), "AKKASG014", nameof(WideEnum))]
    public void Should_ReportDiagnostic_When_FSharpSchemaIsUnsupported(string type, string id, string reason)
    {
        var result = RunDiagnostic(type);

        var diagnostic = Assert.Single(result.GeneratorDiagnostics);
        Assert.Equal(id, diagnostic.Id);
        Assert.Contains(reason, diagnostic.GetMessage());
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
