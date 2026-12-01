//-----------------------------------------------------------------------
// <copyright file="UnionCollectionElementSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;
using Akka.Actor;
using Akka.Configuration;
using Akka.Serialization.V2.Tests.Harness;
using Akka.TestKit;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Akka.Serialization.V2.Tests;

/// <summary>
/// A union as a collection element or dictionary value: every supported collection kind accepts an
/// inferred union (an interface or abstract class) or a C# 15 union there, writes each element
/// exactly as a union-typed property is written, and validates the member set exactly as the
/// property form does. A dictionary KEY is never a union. The round-trip specs below run against
/// types the build itself generated serializers for.
/// </summary>
public sealed class UnionCollectionElementSpec : AkkaSpec
{
    private readonly ElementUnionSerializer _serializer;

    public UnionCollectionElementSpec(ITestOutputHelper output) : base(ConfigurationFactory.Empty, output)
    {
        _serializer = new ElementUnionSerializer((ExtendedActorSystem)Sys);
    }

    // ----- round trips against the build-time generated serializer -----

    private static readonly IElementShape[] Mixed =
    [
        new ElementCircle(1.5),
        new ElementSquare(2),
        new ElementDot(7),
        new ElementCircle(3)
    ];

    private static string DescribeShape(IElementShape? shape) => shape switch
    {
        null => "null",
        ElementCircle c => $"circle:{c.Radius}",
        ElementSquare s => $"square:{s.Side}",
        ElementDot d => $"dot:{d.X}",
        _ => "?"
    };

    private static string DescribeAnimal(ElementAnimal animal) => animal switch
    {
        ElementDog d => $"dog:{d.Name}",
        ElementCat c => $"cat:{c.Lives}",
        _ => "?"
    };

    private static string Join(IEnumerable<string> parts) => "[" + string.Join(",", parts) + "]";

    private static string DescribeMessage(IUnionElementProtocol message) => message switch
    {
        ElementArrayHolder h => "array" + Join(h.Shapes.Select(DescribeShape)),
        ElementListHolder h => "list" + Join(h.Shapes.Select(DescribeShape)),
        ElementImmutableArrayHolder h => "immutableArray" + Join(h.Shapes.Select(DescribeShape)),
        ElementReadOnlyListHolder h => "readOnlyList" + Join(h.Shapes.Select(DescribeShape)),
        ElementReadOnlyCollectionHolder h => "readOnlyCollection" + Join(h.Shapes.Select(DescribeShape)),
        ElementImmutableListHolder h => "immutableList" + Join(h.Shapes.Select(DescribeShape)),
        ElementImmutableHashSetHolder h => "immutableHashSet" + Join(h.Shapes.Select(DescribeShape).OrderBy(x => x, StringComparer.Ordinal)),
        ElementDictionaryHolder h => "dictionary" + Join(h.Shapes.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + DescribeShape(p.Value))),
        ElementAnimalArrayHolder h => "animalArray" + Join(h.Animals.Select(DescribeAnimal)),
        ElementAnimalDictionaryHolder h => "animalDictionary" + Join(h.Animals.OrderBy(p => p.Key).Select(p => p.Key + "=" + DescribeAnimal(p.Value))),
        ElementNestedHolder h => "nested" + Join(h.Groups.Select(g => Join(g.Select(DescribeShape)))),
        ElementPropertyAndArrayHolder h => "both:" + DescribeShape(h.Single) + "+" + Join(h.Many.Select(DescribeShape)),
        _ => throw new InvalidOperationException("Unexpected message " + message.GetType())
    };

    public static IEnumerable<object[]> EveryCollectionKind()
    {
        yield return [new ElementArrayHolder(Mixed)];
        yield return [new ElementListHolder(Mixed.ToList())];
        yield return [new ElementImmutableArrayHolder(Mixed.ToImmutableArray())];
        yield return [new ElementReadOnlyListHolder(Mixed.ToList())];
        yield return [new ElementReadOnlyListHolder(Mixed)];
        yield return [new ElementReadOnlyCollectionHolder(Mixed.ToList())];
        yield return [new ElementImmutableListHolder(Mixed.ToImmutableList())];
        yield return [new ElementImmutableHashSetHolder(Mixed.ToImmutableHashSet())];
        yield return [new ElementDictionaryHolder(new Dictionary<string, IElementShape?> { ["a"] = new ElementCircle(1), ["b"] = new ElementDot(2), ["c"] = new ElementSquare(3) })];
        yield return [new ElementAnimalArrayHolder([new ElementDog("rex"), new ElementCat(9), new ElementDog("fido")])];
        yield return [new ElementAnimalDictionaryHolder(new Dictionary<int, ElementAnimal> { [1] = new ElementCat(3), [2] = new ElementDog("max") })];
        yield return [new ElementNestedHolder([new List<IElementShape> { new ElementCircle(1), new ElementDot(2) }, new List<IElementShape>(), new List<IElementShape> { new ElementSquare(4) }])];
    }

    [Theory(DisplayName = "Should_RoundTripEveryMember_When_UnionIsElementOfCollection")]
    [MemberData(nameof(EveryCollectionKind))]
    public void Should_RoundTripEveryMember_When_UnionIsElementOfCollection(IUnionElementProtocol original)
    {
        var bytes = _serializer.ToBinary(original);
        var restored = (IUnionElementProtocol)_serializer.FromBinary(bytes, _serializer.Manifest(original));

        restored.GetType().Should().Be(original.GetType());
        DescribeMessage(restored).Should().Be(DescribeMessage(original));
    }

    [Theory(DisplayName = "Should_ReportSizeHintEqualToWrittenBytes_When_UnionIsElementOfCollection")]
    [MemberData(nameof(EveryCollectionKind))]
    public void Should_ReportSizeHintEqualToWrittenBytes_When_UnionIsElementOfCollection(IUnionElementProtocol original)
    {
        _serializer.SizeHint(original).Should().Be(_serializer.ToBinary(original).Length);
    }

    [Fact(DisplayName = "Should_RoundTripNullElementsAndEmptyCollections_When_UnionIsElementOfCollection")]
    public void Should_RoundTripNullElementsAndEmptyCollections_When_UnionIsElementOfCollection()
    {
        IUnionElementProtocol[] messages =
        [
            new ElementArrayHolder([new ElementCircle(1), null, new ElementDot(2), null]),
            new ElementArrayHolder([]),
            new ElementListHolder([]),
            new ElementImmutableArrayHolder(ImmutableArray<IElementShape>.Empty),
            new ElementDictionaryHolder(new Dictionary<string, IElementShape?> { ["present"] = new ElementSquare(5), ["absent"] = null }),
            new ElementDictionaryHolder(new Dictionary<string, IElementShape?>())
        ];

        foreach (var original in messages)
        {
            var bytes = _serializer.ToBinary(original);
            var restored = (IUnionElementProtocol)_serializer.FromBinary(bytes, _serializer.Manifest(original));

            DescribeMessage(restored).Should().Be(DescribeMessage(original));
            _serializer.SizeHint(original).Should().Be(bytes.Length);
        }
    }

    [Fact(DisplayName = "Should_RestoreNullElementAsNull_When_ArrayHoldsNull")]
    public void Should_RestoreNullElementAsNull_When_ArrayHoldsNull()
    {
        var original = new ElementArrayHolder([null, new ElementCircle(2)]);

        var restored = (ElementArrayHolder)_serializer.FromBinary(_serializer.ToBinary(original), _serializer.Manifest(original));

        restored.Shapes.Should().HaveCount(2);
        restored.Shapes[0].Should().BeNull();
        restored.Shapes[1].Should().Be(new ElementCircle(2));
    }

    [Fact(DisplayName = "Should_EncodeElementWithSameBytesAsUnionProperty_When_ArrayHoldsOneElement")]
    public void Should_EncodeElementWithSameBytesAsUnionProperty_When_ArrayHoldsOneElement()
    {
        foreach (IElementShape shape in new IElementShape[] { new ElementCircle(1.5), new ElementDot(7) })
        {
            var propertyBytes = _serializer.ToBinary(new ElementPropertyHolder(shape));
            var arrayBytes = _serializer.ToBinary(new ElementArrayHolder([shape]));

            // fixmap(1) {1: <value>}; the array form wraps the very same value bytes in a one-element array header.
            propertyBytes[0].Should().Be(0x81);
            propertyBytes[1].Should().Be(0x01);
            arrayBytes[0].Should().Be(0x81);
            arrayBytes[1].Should().Be(0x01);
            arrayBytes[2].Should().Be(0x91);
            arrayBytes.Skip(3).Should().Equal(propertyBytes.Skip(2));
        }
    }

    [Fact(DisplayName = "Should_RoundTripBothForms_When_UnionIsPropertyAndElementOfSameMessage")]
    public void Should_RoundTripBothForms_When_UnionIsPropertyAndElementOfSameMessage()
    {
        var original = new ElementPropertyAndArrayHolder(new ElementSquare(9), [new ElementDot(1), new ElementCircle(2)]);

        var restored = (IUnionElementProtocol)_serializer.FromBinary(_serializer.ToBinary(original), _serializer.Manifest(original));

        DescribeMessage(restored).Should().Be(DescribeMessage(original));
    }

    [Fact(DisplayName = "Should_ThrowSerializationException_When_ElementIsUndeclaredRuntimeType")]
    public void Should_ThrowSerializationException_When_ElementIsUndeclaredRuntimeType()
    {
        var message = new ElementArrayHolder([new ElementCircle(1), UndeclaredElementShapes.Create()]);

        var write = () => _serializer.ToBinary(message);

        write.Should().Throw<SerializationException>();
    }

    [Fact(DisplayName = "Should_ReportUnknownSize_When_ElementIsUndeclaredRuntimeType")]
    public void Should_ReportUnknownSize_When_ElementIsUndeclaredRuntimeType()
    {
        var message = new ElementListHolder([UndeclaredElementShapes.Create()]);

        _serializer.SizeHint(message).Should().Be(SerializerV2.UnknownSize);
    }

    // ----- generator-level specs -----

    private const string SerializerSource = """

        public interface IProtocol;

        [AkkaSerializer<IProtocol>("elements", 161001)]
        public sealed partial class ElementsSerializer : AkkaSerializer
        { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }
        """;

    private const string ShapeSource = """
        #nullable enable
        using System.Collections.Generic;
        using System.Collections.Immutable;
        using Akka.Serialization.V2;

        namespace Elements;

        public interface IShape;

        [AkkaSerializable(Manifest = "circle")]
        public sealed record Circle([property: AkkaField(1)] double Radius) : IShape;

        [AkkaSerializable(Manifest = "square")]
        public sealed record Square([property: AkkaField(1)] double Side) : IShape;

        public abstract record Animal;

        [AkkaSerializable(Manifest = "dog")]
        public sealed record Dog([property: AkkaField(1)] string Name) : Animal;

        [AkkaSerializable(Manifest = "cat")]
        public sealed record Cat([property: AkkaField(1)] int Lives) : Animal;
        """;

    [Fact(DisplayName = "Should_EmitOneHelperPerUnion_When_UnionIsPropertyAndElementInSameSerializer")]
    public void Should_EmitOneHelperPerUnion_When_UnionIsPropertyAndElementInSameSerializer()
    {
        var result = GeneratorTestHarness.Run(ShapeSource + """

            [AkkaSerializable(Manifest = "holder")]
            public sealed record Holder(
                [property: AkkaField(1)] IShape Single,
                [property: AkkaField(2)] IShape[] Array,
                [property: AkkaField(3)] List<IShape?> List,
                [property: AkkaField(4)] ImmutableArray<IShape> Immutable,
                [property: AkkaField(5)] Dictionary<string, IShape> Map,
                [property: AkkaField(6)] IReadOnlyList<List<IShape>> Nested,
                [property: AkkaField(7)] Animal[] Animals) : IProtocol;
            """ + SerializerSource);

        result.GeneratorDiagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning).Should().BeEmpty();
        result.CompileDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        var source = result.GeneratedSources.Single().Value;
        // One helper trio for IShape (property + five element positions) and one for Animal.
        Regex.Matches(source, @"private void WriteUnion_\w+\(").Count.Should().Be(2);
        Regex.Matches(source, @"private \S+ ReadUnion_\w+\(").Count.Should().Be(2);
        Regex.Matches(source, @"private int SizeOfUnion_\w+\(").Count.Should().Be(2);
    }

    [Fact(DisplayName = "Should_ReportAKKASG003_When_UnionIsDictionaryKey")]
    public void Should_ReportAKKASG003_When_UnionIsDictionaryKey()
    {
        var result = GeneratorTestHarness.Run(ShapeSource + """

            [AkkaSerializable(Manifest = "holder")]
            public sealed record Holder([property: AkkaField(1)] Dictionary<IShape, string> ByShape) : IProtocol;
            """ + SerializerSource);

        result.GeneratorDiagnostics.Should().Contain(d => d.Id == "AKKASG003" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact(DisplayName = "Should_StillAcceptUnionValue_When_DictionaryKeyIsScalar")]
    public void Should_StillAcceptUnionValue_When_DictionaryKeyIsScalar()
    {
        var result = GeneratorTestHarness.Run(ShapeSource + """

            [AkkaSerializable(Manifest = "holder")]
            public sealed record Holder([property: AkkaField(1)] Dictionary<string, Animal> ByName) : IProtocol;
            """ + SerializerSource);

        result.GeneratorDiagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning).Should().BeEmpty();
        result.CompileDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    // The member-set diagnostics must read the same whether the union is the property or its element.
    [Theory(DisplayName = "Should_ReportSameDiagnostic_When_ElementUnionHasInvalidMemberSet")]
    [InlineData("AKKASG019", """
        public interface IOrphan;
        """)]
    [InlineData("AKKASG016", """
        public interface IOrphan;

        [AkkaSerializable]
        public sealed record NoManifest([property: AkkaField(1)] int Value) : IOrphan;
        """)]
    [InlineData("AKKASG017", """
        public interface IOrphan;

        [AkkaSerializable(Manifest = "twin")]
        public sealed record TwinA([property: AkkaField(1)] int Value) : IOrphan;

        [AkkaSerializable(Manifest = "twin")]
        public sealed record TwinB([property: AkkaField(1)] int Value) : IOrphan;
        """)]
    [InlineData("AKKASG048", """
        public interface IOrphan;

        [AkkaSerializable(Manifest = "known")]
        public sealed record Known([property: AkkaField(1)] int Value) : IOrphan;

        public sealed record Forgotten(int Value) : IOrphan;
        """)]
    public void Should_ReportSameDiagnostic_When_ElementUnionHasInvalidMemberSet(string expectedId, string members)
    {
        string Source(string fieldType) => """
            #nullable enable
            using System.Collections.Generic;
            using System.Collections.Immutable;
            using Akka.Serialization.V2;

            namespace Elements.Invalid;

            """ + members + $$"""


            [AkkaSerializable(Manifest = "holder")]
            public sealed record Holder([property: AkkaField(1)] {{fieldType}} Items) : IProtocol;
            """ + SerializerSource;

        var property = GeneratorTestHarness.Run(Source("IOrphan")).GeneratorDiagnostics.Where(d => d.Id == expectedId).ToList();
        property.Should().NotBeEmpty($"the property form must report {expectedId}");

        foreach (var elementType in new[] { "IOrphan[]", "List<IOrphan>", "ImmutableArray<IOrphan>", "Dictionary<string, IOrphan>" })
        {
            var element = GeneratorTestHarness.Run(Source(elementType)).GeneratorDiagnostics.Where(d => d.Id == expectedId).ToList();

            element.Select(d => d.GetMessage(null)).Should().Equal(property.Select(d => d.GetMessage(null)), $"{elementType} must report what the property form reports");
            element.Should().OnlyContain(d => d.Location.Kind != LocationKind.None, "the diagnostic is reported at the field");
        }
    }

    // ----- C# 15 unions -----

    private const string Polyfills = """
        namespace System.Runtime.CompilerServices
        {
            [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false)]
            internal sealed class UnionAttribute : Attribute { }

            internal interface IUnion { object? Value { get; } }

            [AttributeUsage(AttributeTargets.Class)]
            internal sealed class IsClosedTypeAttribute : Attribute { }
        }
        """;

    [Fact(DisplayName = "Should_RoundTripCSharpUnionElements_When_UnionIsCollectionElement")]
    public void Should_RoundTripCSharpUnionElements_When_UnionIsCollectionElement()
    {
        const string source = """
            #nullable enable
            using System;
            using System.Collections.Generic;
            using System.Collections.Immutable;
            using System.Linq;
            using Akka.Serialization.V2;

            namespace Elements.CSharp;

            [AkkaSerializable(Manifest = "paid")]
            public sealed record Paid([property: AkkaField(1)] long Invoice);

            [AkkaSerializable(Manifest = "trial", AllowEmpty = true)]
            public sealed record Trial;

            public union Coverage(Paid, Trial);

            public interface IEvents;

            [AkkaSerializable(Manifest = "holder")]
            public sealed record Holder(
                [property: AkkaField(1)] Coverage Single,
                [property: AkkaField(2)] Coverage[] Array,
                [property: AkkaField(3)] List<Coverage?> Nullable,
                [property: AkkaField(4)] Dictionary<string, Coverage> Map,
                [property: AkkaField(5)] ImmutableArray<Coverage> Immutable) : IEvents;

            [AkkaSerializer<IEvents>("events", 161002)]
            public sealed partial class EventsSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }

            public static class Samples
            {
                public static object Make() => new Holder(
                    new Coverage(new Paid(1)),
                    [new Coverage(new Paid(2)), new Coverage(new Trial()), default],
                    [new Coverage(new Trial()), null, default, new Coverage(new Paid(3))],
                    new Dictionary<string, Coverage> { ["x"] = new Coverage(new Paid(4)), ["y"] = new Coverage(new Trial()) },
                    [new Coverage(new Paid(5))]);

                public static string Describe(object message)
                {
                    var h = (Holder)message;
                    static string C(Coverage c) => c.Value is null ? "none" : c.Value.GetType().Name + ":" + (c.Value is Paid p ? p.Invoice.ToString() : "");
                    return string.Join("|", C(h.Single), string.Join(",", h.Array.Select(C)),
                        string.Join(",", h.Nullable.Select(c => c is null ? "null" : C(c.Value))),
                        string.Join(",", h.Map.OrderBy(p => p.Key).Select(p => p.Key + "=" + C(p.Value))),
                        string.Join(",", h.Immutable.Select(C)));
                }
            }
            """;

        var files = new List<SourceFile> { new("Source0.cs", source), new("Polyfills.cs", Polyfills) };
        var result = GeneratorTestHarness.Run(files, GeneratorTestHarness.PreviewParseOptions);

        result.GeneratorDiagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning).Should().BeEmpty();
        result.CompileDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        var assembly = GeneratorTestHarness.EmitAndLoad(result);
        var serializer = (SerializerWithStringManifest)Activator.CreateInstance(assembly.GetType("Elements.CSharp.EventsSerializer", throwOnError: true)!, (ExtendedActorSystem)Sys)!;
        var samples = assembly.GetType("Elements.CSharp.Samples", throwOnError: true)!;
        var original = samples.GetMethod("Make")!.Invoke(null, null)!;
        var describe = samples.GetMethod("Describe")!;

        var bytes = serializer.ToBinary(original);
        var restored = serializer.FromBinary(bytes, serializer.Manifest(original));

        describe.Invoke(null, [restored]).Should().Be((string)describe.Invoke(null, [original])!);
        ((SerializerV2)serializer).SizeHint(original).Should().Be(bytes.Length);
        Regex.Matches(result.GeneratedSources.Single().Value, @"private void WriteUnion_\w+\(").Count.Should().Be(1, "the property and every element share one Coverage helper");
    }

    // ----- positions, registrations and shapes around element unions -----

    private const string Usings = """
        #nullable enable
        using System;
        using System.Collections.Generic;
        using System.Collections.Immutable;
        using System.Linq;
        using Akka.Serialization.V2;

        """;

    private const string FormatterUsings = """
        using MessagePack;

        """;

    private SerializerWithStringManifest BuildAndLoad(Harness.GeneratorRunResult result, string serializerTypeName, out Assembly assembly)
    {
        result.GeneratorDiagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning).Should().BeEmpty();
        result.CompileDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        assembly = GeneratorTestHarness.EmitAndLoad(result);
        return (SerializerWithStringManifest)Activator.CreateInstance(assembly.GetType(serializerTypeName, throwOnError: true)!, (ExtendedActorSystem)Sys)!;
    }

    private static string RoundTripDescription(SerializerWithStringManifest serializer, Assembly assembly, string samplesType, bool sizeIsKnown = true)
    {
        var samples = assembly.GetType(samplesType, throwOnError: true)!;
        var original = samples.GetMethod("Make")!.Invoke(null, null)!;
        var describe = samples.GetMethod("Describe")!;

        var bytes = serializer.ToBinary(original);
        var restored = serializer.FromBinary(bytes, serializer.Manifest(original));

        if (sizeIsKnown)
            ((SerializerV2)serializer).SizeHint(original).Should().Be(bytes.Length);

        var before = (string)describe.Invoke(null, [original])!;
        ((string)describe.Invoke(null, [restored])!).Should().Be(before);
        return before;
    }

    [Fact(DisplayName = "Should_RoundTripReadOnlyAndImmutableDictionaryValues_When_ValueIsUnionOrListOfUnion")]
    public void Should_RoundTripReadOnlyAndImmutableDictionaryValues_When_ValueIsUnionOrListOfUnion()
    {
        var result = GeneratorTestHarness.Run(Usings + """

            namespace Elements.Maps;

            public interface IProtocol;
            public interface IShape;

            [AkkaSerializable(Manifest = "circle")]
            public sealed record Circle([property: AkkaField(1)] double Radius) : IShape;

            [AkkaSerializable(Manifest = "square")]
            public sealed record Square([property: AkkaField(1)] double Side) : IShape;

            [AkkaSerializable(Manifest = "holder")]
            public sealed record Holder(
                [property: AkkaField(1)] IReadOnlyDictionary<string, IShape> ReadOnly,
                [property: AkkaField(2)] ImmutableDictionary<string, IShape> Immutable,
                [property: AkkaField(3)] Dictionary<string, List<IShape>> Lists) : IProtocol;

            [AkkaSerializer<IProtocol>("maps", 161101)]
            public sealed partial class MapsSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }

            public static class Samples
            {
                public static object Make() => new Holder(
                    new Dictionary<string, IShape> { ["a"] = new Circle(1), ["b"] = new Square(2) },
                    ImmutableDictionary<string, IShape>.Empty.Add("c", new Square(3)).Add("d", new Circle(4)),
                    new Dictionary<string, List<IShape>> { ["x"] = [new Circle(5), new Square(6)], ["y"] = [] });

                static string S(IShape s) => s switch { Circle c => "c" + c.Radius, Square q => "s" + q.Side, _ => "?" };

                public static string Describe(object message)
                {
                    var h = (Holder)message;
                    return string.Join("|",
                        string.Join(",", h.ReadOnly.OrderBy(p => p.Key).Select(p => p.Key + "=" + S(p.Value))),
                        string.Join(",", h.Immutable.OrderBy(p => p.Key).Select(p => p.Key + "=" + S(p.Value))),
                        string.Join(",", h.Lists.OrderBy(p => p.Key).Select(p => p.Key + "=[" + string.Join(";", p.Value.Select(S)) + "]")));
                }
            }
            """);

        var serializer = BuildAndLoad(result, "Elements.Maps.MapsSerializer", out var assembly);

        RoundTripDescription(serializer, assembly, "Elements.Maps.Samples").Should().Contain("a=c1").And.Contain("y=[]");
    }

    [Fact(DisplayName = "Should_RoundTripRecursiveUnion_When_MemberHoldsListOfSameUnion")]
    public void Should_RoundTripRecursiveUnion_When_MemberHoldsListOfSameUnion()
    {
        var result = GeneratorTestHarness.Run(Usings + """

            namespace Elements.Recursive;

            public interface IProtocol;
            public interface INode;

            [AkkaSerializable(Manifest = "leaf")]
            public sealed record Leaf([property: AkkaField(1)] int Value) : INode;

            [AkkaSerializable(Manifest = "branch")]
            public sealed record Branch([property: AkkaField(1)] List<INode> Children) : INode;

            [AkkaSerializable(Manifest = "tree")]
            public sealed record Tree([property: AkkaField(1)] INode Root) : IProtocol;

            [AkkaSerializer<IProtocol>("tree", 161102)]
            public sealed partial class TreeSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }

            public static class Samples
            {
                public static object Make() => new Tree(new Branch([new Leaf(1), new Branch([new Leaf(2), new Branch([])]), new Leaf(3)]));

                static string D(INode n) => n switch { Leaf l => "L" + l.Value, Branch b => "B(" + string.Join(",", b.Children.Select(D)) + ")", _ => "?" };

                public static string Describe(object message) => D(((Tree)message).Root);
            }
            """);

        var serializer = BuildAndLoad(result, "Elements.Recursive.TreeSerializer", out var assembly);

        RoundTripDescription(serializer, assembly, "Elements.Recursive.Samples").Should().Be("B(L1,B(L2,B()),L3)");
    }

    [Fact(DisplayName = "Should_RoundTripElementUnion_When_ClosedGenericElementBecomesUnionAfterSubstitution")]
    public void Should_RoundTripElementUnion_When_ClosedGenericElementBecomesUnionAfterSubstitution()
    {
        var result = GeneratorTestHarness.Run(Usings + """

            namespace Elements.Generic;

            public interface IProtocol;
            public interface IShape;

            [AkkaSerializable(Manifest = "circle")]
            public sealed record Circle([property: AkkaField(1)] double Radius) : IShape;

            [AkkaSerializable(Manifest = "square")]
            public sealed record Square([property: AkkaField(1)] double Side) : IShape;

            [AkkaSerializable]
            public sealed record Box<T>([property: AkkaField(1)] List<T> Items);

            [AkkaSerializer<IProtocol>("generic", 161103)]
            [AkkaSerializerIncludes<Box<IShape>>(Manifest = "box-of-shape")]
            public sealed partial class GenericSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }

            public static class Samples
            {
                public static object Make() => new Box<IShape>([new Circle(1), new Square(2), new Circle(3)]);

                public static string Describe(object message) => string.Join(",", ((Box<IShape>)message).Items.Select(i => i switch { Circle c => "c" + c.Radius, Square s => "s" + s.Side, _ => "?" }));
            }
            """);

        var serializer = BuildAndLoad(result, "Elements.Generic.GenericSerializer", out var assembly);

        RoundTripDescription(serializer, assembly, "Elements.Generic.Samples").Should().Be("c1,s2,c3");
    }

    [Fact(DisplayName = "Should_PreferRegisteredFormatter_When_UnionTypeIsCollectionElementAndDictionaryValue")]
    public void Should_PreferRegisteredFormatter_When_UnionTypeIsCollectionElementAndDictionaryValue()
    {
        var result = GeneratorTestHarness.Run(Usings + FormatterUsings + """

            namespace Elements.Formatted;

            public interface IProtocol;
            public interface IShape;

            [AkkaSerializable(Manifest = "circle")]
            public sealed record Circle([property: AkkaField(1)] double Radius) : IShape;

            public sealed class ShapeFormatter : IAkkaMessagePackFormatter<IShape>
            {
                public void Write(ref MessagePackWriter writer, IShape value) => writer.Write(((Circle)value).Radius);
                public IShape Read(ref MessagePackReader reader) => new Circle(reader.ReadDouble());
                public int SizeOf(IShape value) => Akka.Serialization.SerializerV2.UnknownSize;
            }

            [AkkaSerializable(Manifest = "holder")]
            public sealed record Holder(
                [property: AkkaField(1)] List<IShape> Shapes,
                [property: AkkaField(2)] Dictionary<string, IShape> ByName) : IProtocol;

            [AkkaSerializer<IProtocol>("formatted", 161104)]
            [AkkaSerializerFormatter<IShape, ShapeFormatter>]
            public sealed partial class FormattedSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }

            public static class Samples
            {
                public static object Make() => new Holder([new Circle(1), new Circle(2)], new Dictionary<string, IShape> { ["k"] = new Circle(3) });

                public static string Describe(object message)
                {
                    var h = (Holder)message;
                    return string.Join(",", h.Shapes.Select(s => ((Circle)s).Radius)) + "|" + string.Join(",", h.ByName.Select(p => p.Key + ((Circle)p.Value).Radius));
                }
            }
            """);

        var serializer = BuildAndLoad(result, "Elements.Formatted.FormattedSerializer", out var assembly);

        var generated = result.GeneratedSources.Single().Value;
        generated.Should().Contain("ShapeFormatter");
        Regex.IsMatch(generated, @"Union_\w*IShape").Should().BeFalse("the registered formatter wins over union handling");
        RoundTripDescription(serializer, assembly, "Elements.Formatted.Samples", sizeIsKnown: false).Should().Be("1,2|k3");
    }

    [Fact(DisplayName = "Should_AcceptProtocolInterfaceElements_When_CollectionHoldsTheSerializersOwnProtocol")]
    public void Should_AcceptProtocolInterfaceElements_When_CollectionHoldsTheSerializersOwnProtocol()
    {
        var result = GeneratorTestHarness.Run(Usings + """

            namespace Elements.Protocol;

            public interface IProtocol;

            [AkkaSerializable(Manifest = "leaf")]
            public sealed record Leaf([property: AkkaField(1)] int Value) : IProtocol;

            [AkkaSerializable(Manifest = "batch")]
            public sealed record Batch([property: AkkaField(1)] List<IProtocol> Items) : IProtocol;

            [AkkaSerializer<IProtocol>("protocol", 161105)]
            public sealed partial class ProtocolSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }

            public static class Samples
            {
                public static object Make() => new Batch([new Leaf(1), new Batch([new Leaf(2)])]);

                static string D(IProtocol p) => p switch { Leaf l => "L" + l.Value, Batch b => "B(" + string.Join(",", b.Items.Select(D)) + ")", _ => "?" };

                public static string Describe(object message) => D((IProtocol)message);
            }
            """);

        var serializer = BuildAndLoad(result, "Elements.Protocol.ProtocolSerializer", out var assembly);

        RoundTripDescription(serializer, assembly, "Elements.Protocol.Samples").Should().Be("B(L1,B(L2))");
    }

    [Fact(DisplayName = "Should_ReportAKKASG029Only_When_ProtocolInterfaceElementHasUnmarkedImplementor")]
    public void Should_ReportAKKASG029Only_When_ProtocolInterfaceElementHasUnmarkedImplementor()
    {
        var result = GeneratorTestHarness.Run(Usings + """

            namespace Elements.ProtocolUnmarked;

            public interface IProtocol;

            [AkkaSerializable(Manifest = "batch")]
            public sealed record Batch([property: AkkaField(1)] List<IProtocol> Items) : IProtocol;

            public sealed record Forgotten(int Value) : IProtocol;

            [AkkaSerializer<IProtocol>("protocol", 161106)]
            public sealed partial class ProtocolSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }
            """);

        result.GeneratorDiagnostics.Should().Contain(d => d.Id == "AKKASG029" && d.GetMessage(null).Contains("Forgotten"));
        result.GeneratorDiagnostics.Should().NotContain(d => d.Id == "AKKASG048");
    }

    [Fact(DisplayName = "Should_ReportOnlyAKKASG052WithoutUnionAdvice_When_SubclassedTypeIsOnlyADictionaryKey")]
    public void Should_ReportOnlyAKKASG052WithoutUnionAdvice_When_SubclassedTypeIsOnlyADictionaryKey()
    {
        var result = GeneratorTestHarness.Run(Usings + """

            namespace Elements.KeyOnly;

            public interface IProtocol;

            [AkkaSerializable]
            public record Address([property: AkkaField(1)] string Street);

            [AkkaSerializable]
            public sealed record PoBoxAddress([property: AkkaField(1)] string Street, [property: AkkaField(2)] int Box) : Address(Street);

            [AkkaSerializable(Manifest = "holder")]
            public sealed record Holder([property: AkkaField(1)] Dictionary<Address, string> ByAddress) : IProtocol;

            [AkkaSerializer<IProtocol>("keyonly", 161107)]
            public sealed partial class KeyOnlySerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }
            """);

        var message = result.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG052").Which.GetMessage();
        message.Should().Contain("Seal 'Elements.KeyOnly.Address'").And.NotContain("make it abstract").And.NotContain("becomes a union");
    }

    [Fact(DisplayName = "Should_KeepUnionAdvice_When_SubclassedTypeIsDictionaryKeyAndValue")]
    public void Should_KeepUnionAdvice_When_SubclassedTypeIsDictionaryKeyAndValue()
    {
        var result = GeneratorTestHarness.Run(Usings + """

            namespace Elements.KeyAndValue;

            public interface IProtocol;

            [AkkaSerializable]
            public record Address([property: AkkaField(1)] string Street);

            [AkkaSerializable]
            public sealed record PoBoxAddress([property: AkkaField(1)] string Street, [property: AkkaField(2)] int Box) : Address(Street);

            [AkkaSerializable(Manifest = "holder")]
            public sealed record Holder([property: AkkaField(1)] Dictionary<Address, List<Address>> ByAddress) : IProtocol;

            [AkkaSerializer<IProtocol>("keyvalue", 161108)]
            public sealed partial class KeyValueSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }
            """);

        // One report per nested position (the key and the value), each with the union advice because
        // the type also appears as a value.
        var messages = result.GeneratorDiagnostics.Where(d => d.Id == "AKKASG052").Select(d => d.GetMessage()).ToList();
        messages.Should().NotBeEmpty();
        messages.Should().OnlyContain(m => m.Contains("a collection element or dictionary value becomes a union"));
    }

    [Fact(DisplayName = "Should_ReferenceReferencedAssemblyMembers_When_ElementUnionMembersLiveInAnotherAssembly")]
    public void Should_ReferenceReferencedAssemblyMembers_When_ElementUnionMembersLiveInAnotherAssembly()
    {
        var assemblyA = GeneratorTestHarness.CompileToReference("""
            #nullable enable
            using Akka.Serialization.V2;

            namespace Elements.CrossAssembly.AssemblyA;

            public interface IOrderEvent { }

            [AkkaSerializable(Manifest = "placed-v1")]
            public sealed record Placed([property: AkkaField(1)] string OrderId) : IOrderEvent;

            [AkkaSerializable(Manifest = "cancelled-v1")]
            public sealed record Cancelled([property: AkkaField(1)] string OrderId) : IOrderEvent;
            """, "Elements.CrossAssembly.A");

        var result = GeneratorTestHarness.Run(Usings + """

            using Elements.CrossAssembly.AssemblyA;

            namespace Elements.CrossAssembly.AssemblyB;

            public interface IOrders { }

            [AkkaSerializable(Manifest = "notice-v1")]
            public sealed record Notice(
                [property: AkkaField(1)] List<IOrderEvent> Events,
                [property: AkkaField(2)] Dictionary<string, IOrderEvent?> ByOrder,
                [property: AkkaField(3)] ImmutableArray<List<IOrderEvent>> Groups) : IOrders;

            [AkkaSerializer<IOrders>("orders", 161109)]
            public sealed partial class OrdersSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }
            """, assemblyA);

        result.GeneratorDiagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning).Should().BeEmpty();
        result.CompileDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var generated = result.GeneratedSources.Single().Value;
        generated.Should().Contain("WritePlaced").And.Contain("WriteCancelled").And.Contain("ReadPlaced").And.Contain("ReadCancelled");
        Regex.Matches(generated, @"private void WriteUnion_\w+\(").Count.Should().Be(1, "every element position shares one IOrderEvent helper");
    }

    [Fact(DisplayName = "Should_ReportAKKASG019_When_ElementUnionHasOnlyInternalMembersInAnotherAssembly")]
    public void Should_ReportAKKASG019_When_ElementUnionHasOnlyInternalMembersInAnotherAssembly()
    {
        var assemblyA = GeneratorTestHarness.CompileToReference("""
            #nullable enable
            using Akka.Serialization.V2;

            namespace Elements.CrossAssemblyInternal.AssemblyA;

            public interface IOrderEvent { }

            [AkkaSerializable(Manifest = "secret-v1")]
            internal sealed record Secret([property: AkkaField(1)] string OrderId) : IOrderEvent;
            """, "Elements.CrossAssemblyInternal.A");

        var result = GeneratorTestHarness.Run(Usings + """

            using Elements.CrossAssemblyInternal.AssemblyA;

            namespace Elements.CrossAssemblyInternal.AssemblyB;

            public interface IOrders { }

            [AkkaSerializable(Manifest = "notice-v1")]
            public sealed record Notice([property: AkkaField(1)] List<IOrderEvent> Events) : IOrders;

            [AkkaSerializer<IOrders>("orders", 161110)]
            public sealed partial class OrdersSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }
            """, assemblyA);

        result.GeneratorDiagnostics.Should().Contain(d => d.Id == "AKKASG019" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact(DisplayName = "Should_RoundTripDefaultUnionElement_When_ListHoldsNullableCSharpUnion")]
    public void Should_RoundTripDefaultUnionElement_When_ListHoldsNullableCSharpUnion()
    {
        const string source = """
            #nullable enable
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using Akka.Serialization.V2;

            namespace Elements.NullableUnion;

            [AkkaSerializable(Manifest = "paid")]
            public sealed record Paid([property: AkkaField(1)] long Invoice);

            [AkkaSerializable(Manifest = "trial", AllowEmpty = true)]
            public sealed record Trial;

            public union Coverage(Paid, Trial);

            public interface IEvents;

            [AkkaSerializable(Manifest = "holder")]
            public sealed record Holder([property: AkkaField(1)] List<Coverage?> Items) : IEvents;

            [AkkaSerializer<IEvents>("events", 161111)]
            public sealed partial class EventsSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }

            public static class Samples
            {
                public static object Make() => new Holder([new Coverage(new Paid(1)), null, default(Coverage), new Coverage(new Trial())]);

                public static string Describe(object message) => string.Join(",", ((Holder)message).Items.Select(i => i.HasValue ? (i.Value.Value is null ? "default" : i.Value.Value.GetType().Name) : "null"));
            }
            """;

        var result = GeneratorTestHarness.Run(new List<SourceFile> { new("Source0.cs", source), new("Polyfills.cs", Polyfills) }, GeneratorTestHarness.PreviewParseOptions);
        var serializer = BuildAndLoad(result, "Elements.NullableUnion.EventsSerializer", out var assembly);

        // PIN: the nullable wrapper is the nil marker. A default(Coverage) element (no case held) comes
        // back as absent, exactly as a default union property comes back nil.
        var samples = assembly.GetType("Elements.NullableUnion.Samples", throwOnError: true)!;
        var original = samples.GetMethod("Make")!.Invoke(null, null)!;
        var restored = serializer.FromBinary(serializer.ToBinary(original), serializer.Manifest(original));
        var describe = samples.GetMethod("Describe")!;

        describe.Invoke(null, [original]).Should().Be("Paid,null,default,Trial");
        describe.Invoke(null, [restored]).Should().Be("Paid,null,null,Trial");
    }

    // The shapes List<IShape?>?, ImmutableArray<IShape?> and Dictionary<string, IShape?>? still raise
    // CS8620 in the generated code. That is the existing generator gap #8728 (it affects any
    // nullable reference element, a plain string as well as a union), so they are not pinned here.
    [Theory(DisplayName = "Should_NotWarnAboutNullability_When_NullableUnionElementsLiveInNullableCollections")]
    [InlineData("IShape?[]?")]
    [InlineData("List<IShape?>")]
    [InlineData("IReadOnlyList<IShape?>")]
    [InlineData("Dictionary<string, IShape?>")]
    public void Should_NotWarnAboutNullability_When_NullableUnionElementsLiveInNullableCollections(string fieldType)
    {
        var result = GeneratorTestHarness.Run(Usings + $$"""

            namespace Elements.NullableShapes;

            public interface IProtocol;
            public interface IShape;

            [AkkaSerializable(Manifest = "circle")]
            public sealed record Circle([property: AkkaField(1)] double Radius) : IShape;

            [AkkaSerializable(Manifest = "holder")]
            public sealed record Holder([property: AkkaField(1)] {{fieldType}} Items) : IProtocol;

            [AkkaSerializer<IProtocol>("nullable", 161112)]
            public sealed partial class NullableSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }
            """);

        result.GeneratorDiagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning).Select(d => d.Id).Should().BeEmpty();
        result.CompileDiagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning && d.Id != "CS1701").Select(d => d.Id).Should().BeEmpty();
    }

    // ----- golden output -----

    private const string GoldenHintName = "UnionElementsSerializer.AkkaSerialization.g.cs";

    private const string GoldenSource = """
        #nullable enable
        using System.Collections.Generic;
        using System.Collections.Immutable;
        using Akka.Serialization.V2;

        namespace UnionElementsGolden;

        public interface IProtocol
        {
        }

        public interface IShape
        {
        }

        [AkkaSerializable(Manifest = "circle-v1")]
        public sealed record Circle([property: AkkaField(1)] double Radius) : IShape;

        [AkkaSerializable(Manifest = "square-v1")]
        public readonly record struct Square([property: AkkaField(1)] double Side) : IShape;

        public abstract record Animal;

        [AkkaSerializable(Manifest = "dog-v1")]
        public sealed record Dog([property: AkkaField(1)] string Name) : Animal;

        [AkkaSerializable(Manifest = "cat-v1")]
        public sealed record Cat([property: AkkaField(1)] int Lives) : Animal;

        [AkkaSerializable(Manifest = "elements-v1")]
        public sealed record Elements(
            [property: AkkaField(1)] IShape Shape,
            [property: AkkaField(2)] IShape?[] ShapeArray,
            [property: AkkaField(3)] ImmutableArray<Animal> Animals,
            [property: AkkaField(4)] Dictionary<string, IShape?> ShapesByName,
            [property: AkkaField(5)] IReadOnlyList<List<Animal>> AnimalGroups) : IProtocol;

        [AkkaSerializer<IProtocol>("union-elements", 150301)]
        public sealed partial class UnionElementsSerializer : AkkaSerializer
        {
            public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
        }
        """;

    [Fact(DisplayName = "Should_EmitByteIdenticalOutput_When_UnionsAppearInCollectionPositions")]
    public void Should_EmitByteIdenticalOutput_When_UnionsAppearInCollectionPositions()
    {
        var result = GeneratorTestHarness.Run(GoldenSource);

        result.GeneratorDiagnostics.Should().BeEmpty("the union-element corpus is designed to be diagnostics-clean");
        result.GeneratedSources.Keys.Should().BeEquivalentTo(new[] { GoldenHintName });
        result.CompileDiagnostics
            .Where(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning && diagnostic.Id != "CS1701")
            .Select(diagnostic => diagnostic.ToString())
            .Should().BeEmpty("generated code must compile with no errors and no warnings under #nullable enable");

        var failure = GoldenBaseline.Compare(GoldenHintName, result.GeneratedSources[GoldenHintName]);
        failure.Should().BeNull();
    }
}

// ----- types the build generates a serializer for -----

public interface IUnionElementProtocol
{
}

[AkkaSerializer<IUnionElementProtocol>("union-element-test", 120411)]
public sealed partial class ElementUnionSerializer : AkkaSerializer
{
    public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
}

/// <summary>An inferred union: an interface whose <c>[AkkaSerializable]</c> implementors are its members.</summary>
public interface IElementShape
{
}

[AkkaSerializable(Manifest = "element-circle-v1")]
public sealed record ElementCircle([property: AkkaField(1)] double Radius) : IElementShape;

[AkkaSerializable(Manifest = "element-square-v1")]
public sealed record ElementSquare([property: AkkaField(1)] double Side) : IElementShape;

/// <summary>A value-type member, dispatched by exact boxed runtime type.</summary>
[AkkaSerializable(Manifest = "element-dot-v1")]
public readonly record struct ElementDot([property: AkkaField(1)] int X) : IElementShape;

/// <summary>An inferred union over an abstract base class.</summary>
public abstract record ElementAnimal;

[AkkaSerializable(Manifest = "element-dog-v1")]
public sealed record ElementDog([property: AkkaField(1)] string Name) : ElementAnimal;

[AkkaSerializable(Manifest = "element-cat-v1")]
public sealed record ElementCat([property: AkkaField(1)] int Lives) : ElementAnimal;

[AkkaSerializable(Manifest = "element-array-v1")]
public sealed record ElementArrayHolder([property: AkkaField(1)] IElementShape?[] Shapes) : IUnionElementProtocol;

[AkkaSerializable(Manifest = "element-list-v1")]
public sealed record ElementListHolder([property: AkkaField(1)] List<IElementShape> Shapes) : IUnionElementProtocol;

[AkkaSerializable(Manifest = "element-immutable-array-v1")]
public sealed record ElementImmutableArrayHolder([property: AkkaField(1)] ImmutableArray<IElementShape> Shapes) : IUnionElementProtocol;

[AkkaSerializable(Manifest = "element-readonly-list-v1")]
public sealed record ElementReadOnlyListHolder([property: AkkaField(1)] IReadOnlyList<IElementShape> Shapes) : IUnionElementProtocol;

[AkkaSerializable(Manifest = "element-readonly-collection-v1")]
public sealed record ElementReadOnlyCollectionHolder([property: AkkaField(1)] IReadOnlyCollection<IElementShape> Shapes) : IUnionElementProtocol;

[AkkaSerializable(Manifest = "element-immutable-list-v1")]
public sealed record ElementImmutableListHolder([property: AkkaField(1)] ImmutableList<IElementShape> Shapes) : IUnionElementProtocol;

[AkkaSerializable(Manifest = "element-immutable-hashset-v1")]
public sealed record ElementImmutableHashSetHolder([property: AkkaField(1)] ImmutableHashSet<IElementShape> Shapes) : IUnionElementProtocol;

[AkkaSerializable(Manifest = "element-dictionary-v1")]
public sealed record ElementDictionaryHolder([property: AkkaField(1)] Dictionary<string, IElementShape?> Shapes) : IUnionElementProtocol;

[AkkaSerializable(Manifest = "element-animal-array-v1")]
public sealed record ElementAnimalArrayHolder([property: AkkaField(1)] ElementAnimal[] Animals) : IUnionElementProtocol;

[AkkaSerializable(Manifest = "element-animal-dictionary-v1")]
public sealed record ElementAnimalDictionaryHolder([property: AkkaField(1)] Dictionary<int, ElementAnimal> Animals) : IUnionElementProtocol;

[AkkaSerializable(Manifest = "element-nested-v1")]
public sealed record ElementNestedHolder([property: AkkaField(1)] List<List<IElementShape>> Groups) : IUnionElementProtocol;

[AkkaSerializable(Manifest = "element-property-v1")]
public sealed record ElementPropertyHolder([property: AkkaField(1)] IElementShape Shape) : IUnionElementProtocol;

[AkkaSerializable(Manifest = "element-both-v1")]
public sealed record ElementPropertyAndArrayHolder(
    [property: AkkaField(1)] IElementShape Single,
    [property: AkkaField(2)] IElementShape[] Many) : IUnionElementProtocol;

/// <summary>
/// An implementor of <see cref="IElementShape"/> the build never saw (a plugin, or a newer build of
/// another assembly). Declared in source it would fail the build, so it is emitted at run time.
/// </summary>
internal static class UndeclaredElementShapes
{
    private static readonly Type UndeclaredType = Define();

    public static IElementShape Create() => (IElementShape)Activator.CreateInstance(UndeclaredType)!;

    private static Type Define()
    {
        var module = AssemblyBuilder
            .DefineDynamicAssembly(new AssemblyName("UndeclaredElementShapes"), AssemblyBuilderAccess.Run)
            .DefineDynamicModule("UndeclaredElementShapes");
        var type = module.DefineType("UndeclaredElementShape", TypeAttributes.Public | TypeAttributes.Sealed, typeof(object), new[] { typeof(IElementShape) });
        type.DefineDefaultConstructor(MethodAttributes.Public);
        return type.CreateType();
    }
}
