//-----------------------------------------------------------------------
// <copyright file="FieldShapeRoundTripSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Akka.Configuration;
using Akka.Serialization.V2.Tests.Harness;
using Akka.TestKit;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Akka.Serialization.V2.Tests;

/// <summary>
/// One corpus of field shapes that combine features the focused specs cover one at a time: nullable
/// value types inside collections and dictionaries, <c>Option&lt;T&gt;</c> around collections and
/// structs, immutable collections holding unions or envelope payloads, actor references in
/// collections, out-of-range enum values, and closed generics that use <c>T?</c> in every position.
/// Every shape must compile without errors, and every sample must round-trip with an exact size hint
/// and byte-identical re-serialization.
/// </summary>
public sealed class FieldShapeRoundTripSpec : AkkaSpec
{
    public FieldShapeRoundTripSpec(ITestOutputHelper output) : base(ConfigurationFactory.Empty, output)
    {
    }

    private const string ShapeSource = """
        #nullable enable
        using System;
        using System.Collections.Generic;
        using System.Collections.Immutable;
        using Akka.Actor;
        using Akka.Util;
        using Akka.Serialization.V2;
        namespace FieldShapes;
        public interface IProto { }
        public enum SampleKind { A, B }
        [AkkaSerializable] public readonly record struct NStruct([property: AkkaField(1)] int X);
        [AkkaSerializable] public sealed record NClass([property: AkkaField(1)] int X);
        public interface IShape { }
        [AkkaSerializable(Manifest = "circle")] public sealed record Circle([property: AkkaField(1)] double R) : IShape;
        [AkkaSerializable(Manifest = "square")] public sealed record Square([property: AkkaField(1)] double S) : IShape;
        [AkkaSerializable(Manifest = "s5")] public sealed record S5([property: AkkaField(1)] Option<NStruct> V) : IProto;
        [AkkaSerializable(Manifest = "s7")] public sealed record S7([property: AkkaField(1)] Option<TimeSpan> V) : IProto;
        [AkkaSerializable(Manifest = "s8")] public sealed record S8([property: AkkaField(1)] Option<char> V) : IProto;
        [AkkaSerializable(Manifest = "s9")] public sealed record S9([property: AkkaField(1)] Option<Dictionary<string,int>> V) : IProto;
        [AkkaSerializable(Manifest = "s10")] public sealed record S10([property: AkkaField(1)] Dictionary<string, int?> V) : IProto;
        [AkkaSerializable(Manifest = "s11")] public sealed record S11([property: AkkaField(1)] Dictionary<Guid, List<string?>?> V) : IProto;
        [AkkaSerializable(Manifest = "s12")] public sealed record S12([property: AkkaField(1)] int?[] V) : IProto;
        [AkkaSerializable(Manifest = "s13")] public sealed record S13([property: AkkaField(1)] ImmutableArray<int>? V) : IProto;
        [AkkaSerializable(Manifest = "s14")] public sealed record S14([property: AkkaField(1)] ImmutableArray<int?> V) : IProto;
        [AkkaSerializable(Manifest = "s15")] public sealed record S15([property: AkkaField(1)] List<ImmutableArray<string?>> V) : IProto;
        [AkkaSerializable(Manifest = "s16")] public sealed record S16([property: AkkaField(1)] List<object?> V) : IProto;
        [AkkaSerializable(Manifest = "s17")] public sealed record S17([property: AkkaField(1)] Dictionary<string, object> V) : IProto;
        [AkkaSerializable(Manifest = "s18")] public sealed record S18([property: AkkaField(1)] IReadOnlyDictionary<int, IShape?> V) : IProto;
        [AkkaSerializable(Manifest = "s19")] public sealed record S19([property: AkkaField(1)] List<NStruct?> V) : IProto;
        [AkkaSerializable(Manifest = "s20")] public sealed record S20([property: AkkaField(1)] NStruct? V) : IProto;
        [AkkaSerializable(Manifest = "s21")] public sealed record S21([property: AkkaField(1)] TimeSpan? V) : IProto;
        [AkkaSerializable(Manifest = "s22")] public sealed record S22([property: AkkaField(1)] char? V) : IProto;
        [AkkaSerializable(Manifest = "s23")] public sealed record S23([property: AkkaField(1)] DateTimeOffset? V) : IProto;
        [AkkaSerializable(Manifest = "s24")] public sealed record S24([property: AkkaField(1)] decimal? V) : IProto;
        [AkkaSerializable(Manifest = "s25")] public sealed record S25([property: AkkaField(1)] List<byte[]?> V) : IProto;
        [AkkaSerializable(Manifest = "s26")] public sealed record S26([property: AkkaField(1)] byte[]?[] V) : IProto;
        [AkkaSerializable(Manifest = "s27")] public sealed record S27([property: AkkaField(1)] IImmutableDictionary<string, IImmutableList<int>> V) : IProto;
        [AkkaSerializable(Manifest = "s30")] public sealed record S30([property: AkkaField(1)] List<NClass?> V) : IProto;
        [AkkaSerializable(Manifest = "s31")] public sealed record S31([property: AkkaField(1)] NClass?[] V) : IProto;
        [AkkaSerializable(Manifest = "s32")] public sealed record S32([property: AkkaField(1)] Dictionary<NStruct, int> V) : IProto;
        [AkkaSerializable(Manifest = "s33")] public sealed record S33([property: AkkaField(1)] Dictionary<string, NStruct?> V) : IProto;
        [AkkaSerializable(Manifest = "s34")] public sealed record S34([property: AkkaField(1)] ImmutableDictionary<string, IShape> V) : IProto;
        [AkkaSerializable(Manifest = "s35")] public sealed record S35([property: AkkaField(1)] IImmutableSet<IShape> V) : IProto;
        [AkkaSerializable(Manifest = "s36")] public sealed record S36([property: AkkaField(1)] List<IShape>? V) : IProto;
        [AkkaSerializable(Manifest = "s37")] public sealed record S37([property: AkkaField(1)] IShape?[]? V) : IProto;
        [AkkaSerializable(Manifest = "s38")] public sealed record S38([property: AkkaField(1)] ImmutableArray<IShape?> V) : IProto;
        [AkkaSerializable(Manifest = "s39")] public sealed record S39([property: AkkaField(1)] ImmutableArray<object> V) : IProto;
        [AkkaSerializable(Manifest = "s40")] public sealed record S40([property: AkkaField(1)] List<List<object>> V) : IProto;
        [AkkaSerializable(Manifest = "s42")] public sealed record S42([property: AkkaField(1)] Option<List<IShape?>> V) : IProto;
        [AkkaSerializable(Manifest = "s44")] public sealed record S44([property: AkkaField(1)] List<IActorRef?> V) : IProto;
        [AkkaSerializable(Manifest = "s45")] public sealed record S45([property: AkkaField(1)] Dictionary<string, IActorRef> V) : IProto;
        [AkkaSerializable(Manifest = "s46")] public sealed record S46([property: AkkaField(1)] SampleKind? V) : IProto;
        [AkkaSerializable(Manifest = "s47")] public sealed record S47([property: AkkaField(1)] List<SampleKind?> V) : IProto;
        [AkkaSerializable(Manifest = "s48")] public sealed record S48([property: AkkaField(1)] Dictionary<SampleKind, string> V) : IProto;
        [AkkaSerializable(Manifest = "s50")] public sealed record S50([property: AkkaField(1)] uint? V) : IProto;
        [AkkaSerializable(Manifest = "s51")] public sealed record S51([property: AkkaField(1)] ulong[] V) : IProto;
        [AkkaSerializable(Manifest = "s52")] public sealed record S52([property: AkkaField(1)] Dictionary<ulong, sbyte?> V) : IProto;
        [AkkaSerializable(Manifest = "s53")] public sealed record S53([property: AkkaField(1)] List<float?> V) : IProto;
        [AkkaSerializable(Manifest = "s54")] public sealed record S54([property: AkkaField(1)] Option<float> V) : IProto;

        [AkkaSerializable] public sealed record G1<T>([property: AkkaField(1)] T? V, [property: AkkaField(2)] List<T?> L, [property: AkkaField(3)] Dictionary<string, T?> D) : IProto;
        [AkkaSerializable] public sealed record G2<T>([property: AkkaField(1)] Option<T> V, [property: AkkaField(2)] T[] A) : IProto;
        [AkkaSerializable] public sealed record G3<T>([property: AkkaField(1)] ImmutableArray<T?> V) : IProto;


        public static class Samples
        {
            public static object[] All(IActorRef r) => new object[]
            {
                new S5(Option<NStruct>.None), new S5(Option<NStruct>.Create(new NStruct(300))),
                new S7(Option<TimeSpan>.Create(TimeSpan.FromDays(-3))), new S8(Option<char>.Create('€')),
                new S9(Option<Dictionary<string,int>>.Create(new Dictionary<string,int>{{"a",1},{"b",-70000}})), new S9(Option<Dictionary<string,int>>.None),
                new S10(new Dictionary<string,int?>{{"x",null},{"y",5}}),
                new S11(new Dictionary<Guid, List<string?>?>{{Guid.NewGuid(), null},{Guid.NewGuid(), new List<string?>{null,"q"}}}),
                new S12(new int?[]{null, 1, int.MinValue}),
                new S13(null), new S13(ImmutableArray<int>.Empty), new S13(ImmutableArray.Create(1,2)), new S13(default(ImmutableArray<int>)),
                new S14(ImmutableArray.Create<int?>(null, 4)),
                new S15(new List<ImmutableArray<string?>>{ default, ImmutableArray<string?>.Empty, ImmutableArray.Create<string?>(null, "z")}),
                new S16(new List<object?>{null, new S20(null), new S20(new NStruct(1))}),
                new S17(new Dictionary<string, object>{{"k", new S22('c')}}),
                new S18(new Dictionary<int, IShape?>{{1, null},{2, new Circle(2.5)}}),
                new S19(new List<NStruct?>{null, new NStruct(-1)}),
                new S20(null), new S20(new NStruct(9)),
                new S21(null), new S21(TimeSpan.MaxValue), new S22(null), new S22('￿'),
                new S23(null), new S23(new DateTimeOffset(2020,1,2,3,4,5, TimeSpan.FromMinutes(-330))),
                new S24(null), new S24(-79228162514264337593543950335m), new S24(0.0000000001m),
                new S25(new List<byte[]?>{null, new byte[0], new byte[300]}),
                new S26(new byte[]?[]{null, new byte[]{1}}),
                new S27(ImmutableDictionary<string, IImmutableList<int>>.Empty.Add("a", ImmutableList.Create(1,2)).Add("b", null!)),
                new S30(new List<NClass?>{null, new NClass(1)}),
                new S31(new NClass?[]{null, new NClass(2)}),
                new S32(new Dictionary<NStruct,int>{{new NStruct(1), 2}}),
                new S33(new Dictionary<string, NStruct?>{{"n", null},{"v", new NStruct(4)}}),
                new S34(ImmutableDictionary<string, IShape>.Empty.Add("c", new Circle(1)).Add("s", new Square(2))),
                new S35(ImmutableHashSet.Create<IShape>(new Circle(1), new Square(3))),
                new S36(null), new S36(new List<IShape>{new Square(1)}),
                new S37(null), new S37(new IShape?[]{null, new Circle(0)}),
                new S38(ImmutableArray.Create<IShape?>(null, new Circle(3))), new S38(default),
                new S39(ImmutableArray.Create<object>(new S46(SampleKind.B))),
                new S40(new List<List<object>>{ new List<object>{ new S46(null) } }),
                new S42(Option<List<IShape?>>.Create(new List<IShape?>{null, new Circle(1)})),
                new S44(new List<IActorRef?>{null, r}),
                new S45(new Dictionary<string, IActorRef>{{"r", r}}),
                new S46(null), new S46((SampleKind)77),
                new S47(new List<SampleKind?>{null, SampleKind.B}),
                new S48(new Dictionary<SampleKind,string>{{SampleKind.A, "a"}}),
                new S50(null), new S50(uint.MaxValue),
                new S51(new ulong[]{0, ulong.MaxValue, 128}),
                new S52(new Dictionary<ulong, sbyte?>{{ulong.MaxValue, null},{1, sbyte.MinValue}}),
                new S53(new List<float?>{null, float.NaN, float.MaxValue}),
                new S54(Option<float>.Create(float.Epsilon)),
                new G1<int>(0, new List<int>{1}, new Dictionary<string,int>{{"a",2}}),
                new G1<string>(null, new List<string?>{null,"x"}, new Dictionary<string,string?>{{"a",null}}),
                new G1<int?>(null, new List<int?>{null,1}, new Dictionary<string,int?>{{"a",null}}),
                new G1<NStruct>(new NStruct(1), new List<NStruct>{new NStruct(2)}, new Dictionary<string,NStruct>{{"a",new NStruct(3)}}),
                new G2<string>(Option<string>.Create("s"), new []{"a"}), new G2<int>(Option<int>.None, new []{1}),
                new G3<int>(ImmutableArray.Create(1)), new G3<string>(ImmutableArray.Create<string?>(null, "a")),
            };
        }
        [AkkaSerializer<IProto>("field-shapes", 139903)]
        [AkkaSerializerIncludes<G1<int>>(Manifest = "g1i")]
        [AkkaSerializerIncludes<G1<string>>(Manifest = "g1s")]
        [AkkaSerializerIncludes<G1<int?>>(Manifest = "g1ni")]
        [AkkaSerializerIncludes<G1<NStruct>>(Manifest = "g1ns")]
        [AkkaSerializerIncludes<G2<string>>(Manifest = "g2s")]
        [AkkaSerializerIncludes<G2<int>>(Manifest = "g2i")]
        [AkkaSerializerIncludes<G3<int>>(Manifest = "g3i")]
        [AkkaSerializerIncludes<G3<string>>(Manifest = "g3s")]
        public sealed partial class Serializer : AkkaSerializer
        {
            public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
        }
        """;

    [Fact(DisplayName = "Should_CompileWithoutErrors_When_FieldShapesCombineNullabilityOptionsCollectionsAndGenerics")]
    public void Should_CompileWithoutErrors_When_FieldShapesCombineNullabilityOptionsCollectionsAndGenerics()
    {
        var result = GeneratorTestHarness.Run(ShapeSource);

        result.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        result.CompileDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Fact(DisplayName = "Should_RoundTripWithExactSizeAndStableBytes_When_FieldShapesCombineNullabilityOptionsCollectionsAndGenerics")]
    public void Should_RoundTripWithExactSizeAndStableBytes_When_FieldShapesCombineNullabilityOptionsCollectionsAndGenerics()
    {
        // Arrange: bind the serializer so envelope payloads (object-typed fields) resolve it at runtime
        var assembly = GeneratorTestHarness.EmitAndLoad(GeneratorTestHarness.Run(ShapeSource));
        var serializer = (SerializerV2)Activator.CreateInstance(assembly.GetType("FieldShapes.Serializer")!, (ExtendedActorSystem)Sys)!;
        Sys.Serialization.AddSerializer("field-shapes", serializer);
        Sys.Serialization.AddSerializationMap(assembly.GetType("FieldShapes.IProto")!, serializer);
        var samples = (object[])assembly.GetType("FieldShapes.Samples")!.GetMethod("All")!.Invoke(null, new object[] { TestActor })!;

        // Act
        var problems = new List<string>();
        foreach (var sample in samples)
        {
            try
            {
                var manifest = serializer.Manifest(sample);
                var bytes = serializer.ToBinary(sample);
                var hint = serializer.SizeHint(sample);
                if (hint >= 0 && hint != bytes.Length)
                    problems.Add($"{sample.GetType().Name}: SizeHint {hint} != {bytes.Length} ({Convert.ToHexString(bytes)})");
                var again = serializer.ToBinary(serializer.FromBinary(bytes, manifest));
                if (!again.AsSpan().SequenceEqual(bytes))
                    problems.Add($"{sample.GetType().Name}: re-serialized bytes differ: {Convert.ToHexString(bytes)} then {Convert.ToHexString(again)}");
            }
            catch (Exception ex)
            {
                problems.Add($"{sample.GetType().Name}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // Assert
        problems.Should().BeEmpty();
    }
}
