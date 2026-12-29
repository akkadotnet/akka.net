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

    private static List<IElementShape?> Nullable(params IElementShape?[] shapes) => shapes.ToList();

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

    private static string DescribeNode(ElementNode node) => node switch
    {
        ElementLeaf l => "L" + l.Value,
        ElementBranch b => "B(" + string.Join(",", b.Children.Select(DescribeNode)) + ")",
        _ => "?"
    };

    private static string Join(IEnumerable<string> parts) => "[" + string.Join(",", parts) + "]";

    private static string Sorted(IEnumerable<KeyValuePair<string, IElementShape>> map)
        => Join(map.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + DescribeShape(p.Value)));

    private static string Describe(object message) => message switch
    {
        ElementArrayHolder h => "array" + Join(h.Shapes!.Select(DescribeShape)),
        ElementListHolder h => "list" + Join(h.Shapes.Select(DescribeShape)),
        ElementImmutableArrayHolder h => "immutableArray" + Join(h.Shapes.Select(DescribeShape)),
        ElementReadOnlyListHolder h => "readOnlyList" + Join(h.Shapes.Select(DescribeShape)),
        ElementReadOnlyCollectionHolder h => "readOnlyCollection" + Join(h.Shapes.Select(DescribeShape)),
        ElementImmutableListHolder h => "immutableList" + Join(h.Shapes.Select(DescribeShape)),
        ElementImmutableHashSetHolder h => "immutableHashSet" + Join(h.Shapes.Select(DescribeShape).OrderBy(x => x, StringComparer.Ordinal)),
        ElementDictionaryHolder h => "dictionary" + Join(h.Shapes.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + DescribeShape(p.Value))),
        ElementMapHolder h => "maps" + Sorted(h.ReadOnly) + Sorted(h.Immutable)
            + Join(h.Lists.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + Join(p.Value.Select(DescribeShape)))),
        ElementAnimalArrayHolder h => "animalArray" + Join(h.Animals.Select(DescribeAnimal)),
        ElementAnimalDictionaryHolder h => "animalDictionary" + Join(h.Animals.OrderBy(p => p.Key).Select(p => p.Key + "=" + DescribeAnimal(p.Value))),
        ElementNestedHolder h => "nested" + Join(h.Groups.Select(g => Join(g.Select(DescribeShape)))),
        ElementPropertyAndArrayHolder h => "both:" + DescribeShape(h.Single) + "+" + Join(h.Many.Select(DescribeShape)),
        ElementTreeHolder h => "tree" + DescribeNode(h.Root),
        ElementBatch h => "batch" + Join(h.Items.Select(Describe)),
        ElementBox<IElementShape> h => "box" + Join(h.Items.Select(DescribeShape)),
        _ => throw new InvalidOperationException("Unexpected message " + message.GetType())
    };

    public static IEnumerable<object[]> EveryShape()
    {
        yield return [new ElementArrayHolder(Mixed)];
        yield return [new ElementArrayHolder([new ElementCircle(1), null, new ElementDot(2), null])];
        yield return [new ElementArrayHolder([])];
        yield return [new ElementListHolder(Nullable(Mixed))];
        yield return [new ElementListHolder([])];
        yield return [new ElementImmutableArrayHolder(Mixed.ToImmutableArray())];
        yield return [new ElementImmutableArrayHolder(ImmutableArray<IElementShape>.Empty)];
        yield return [new ElementReadOnlyListHolder(Nullable(Mixed))];
        yield return [new ElementReadOnlyListHolder(Mixed)];
        yield return [new ElementReadOnlyCollectionHolder(Mixed.ToList())];
        yield return [new ElementImmutableListHolder(Mixed.ToImmutableList())];
        yield return [new ElementImmutableHashSetHolder(Mixed.ToImmutableHashSet())];
        yield return [new ElementDictionaryHolder(new Dictionary<string, IElementShape?> { ["a"] = new ElementCircle(1), ["b"] = new ElementDot(2), ["c"] = new ElementSquare(3) })];
        yield return [new ElementDictionaryHolder(new Dictionary<string, IElementShape?> { ["present"] = new ElementSquare(5), ["absent"] = null })];
        yield return [new ElementDictionaryHolder(new Dictionary<string, IElementShape?>())];
        yield return [new ElementMapHolder(
            new Dictionary<string, IElementShape> { ["a"] = new ElementCircle(1), ["b"] = new ElementSquare(2) },
            ImmutableDictionary<string, IElementShape>.Empty.Add("c", new ElementSquare(3)).Add("d", new ElementDot(4)),
            new Dictionary<string, List<IElementShape>> { ["x"] = [new ElementCircle(5), new ElementSquare(6)], ["y"] = [] })];
        yield return [new ElementAnimalArrayHolder([new ElementDog("rex"), new ElementCat(9), new ElementDog("fido")])];
        yield return [new ElementAnimalDictionaryHolder(new Dictionary<int, ElementAnimal> { [1] = new ElementCat(3), [2] = new ElementDog("max") })];
        yield return [new ElementNestedHolder([new List<IElementShape> { new ElementCircle(1), new ElementDot(2) }, new List<IElementShape>(), new List<IElementShape> { new ElementSquare(4) }])];
        // The same union as a property and as an element of one message.
        yield return [new ElementPropertyAndArrayHolder(new ElementSquare(9), [new ElementDot(1), new ElementCircle(2)])];
        // A member that holds a list of its own union.
        yield return [new ElementTreeHolder(new ElementBranch([new ElementLeaf(1), new ElementBranch([new ElementLeaf(2), new ElementBranch([])]), new ElementLeaf(3)]))];
        // The serializer's own protocol interface as the element type.
        yield return [new ElementBatch([new ElementArrayHolder([new ElementDot(1)]), new ElementBatch([new ElementListHolder([])])])];
        // A closed generic whose type argument is a union, registered with [AkkaSerializerIncludes].
        yield return [new ElementBox<IElementShape>(Mixed.ToList())];
    }

    [Theory(DisplayName = "Should_RoundTripAndReportExactSize_When_UnionIsElementOfCollection")]
    [MemberData(nameof(EveryShape))]
    public void Should_RoundTripAndReportExactSize_When_UnionIsElementOfCollection(object original)
    {
        var bytes = _serializer.ToBinary(original);
        var restored = _serializer.FromBinary(bytes, _serializer.Manifest(original));

        restored.GetType().Should().Be(original.GetType());
        Describe(restored).Should().Be(Describe(original));
        _serializer.SizeHint(original).Should().Be(bytes.Length);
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

    [Fact(DisplayName = "Should_ReportUnknownSize_When_ElementIsUndeclaredRuntimeType")]
    public void Should_ReportUnknownSize_When_ElementIsUndeclaredRuntimeType()
    {
        var message = new ElementOrderEventsHolder([UndeclaredUnionTypes.CreateUndeclaredEvent()]);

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

        foreach (var elementType in new[] { "List<IOrphan>", "Dictionary<string, IOrphan>" })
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

            // A union that is itself a top-level message, used as an element: default(Marked) round-trips.
            [AkkaSerializable(Manifest = "marked")]
            public union Marked(Paid, Trial) : IEvents;

            [AkkaSerializable(Manifest = "holder")]
            public sealed record Holder(
                [property: AkkaField(1)] Coverage Single,
                [property: AkkaField(2)] Coverage[] Array,
                [property: AkkaField(3)] List<Coverage?> Nullable,
                [property: AkkaField(4)] Dictionary<string, Coverage> Map,
                [property: AkkaField(5)] ImmutableArray<Coverage> Immutable,
                [property: AkkaField(6)] List<Marked> MarkedList) : IEvents;

            [AkkaSerializer<IEvents>("events", 161002)]
            public sealed partial class EventsSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }

            public static class Samples
            {
                public static object Make() => new Holder(
                    new Coverage(new Paid(1)),
                    [new Coverage(new Paid(2)), new Coverage(new Trial()), default],
                    [new Coverage(new Trial()), null, default(Coverage), new Coverage(new Paid(3))],
                    new Dictionary<string, Coverage> { ["x"] = new Coverage(new Paid(4)), ["y"] = new Coverage(new Trial()) },
                    [new Coverage(new Paid(5))],
                    [new Marked(new Paid(6)), default, new Marked(new Trial())]);

                public static string Describe(object message)
                {
                    var h = (Holder)message;
                    static string C(Coverage c) => c.Value is null ? "none" : c.Value.GetType().Name + ":" + (c.Value is Paid p ? p.Invoice.ToString() : "");
                    return string.Join("|", C(h.Single), string.Join(",", h.Array.Select(C)),
                        string.Join(",", h.Nullable.Select(c => c is null || c.Value.Value is null ? "null" : C(c.Value))),
                        string.Join(",", h.Map.OrderBy(p => p.Key).Select(p => p.Key + "=" + C(p.Value))),
                        string.Join(",", h.Immutable.Select(C)),
                        string.Join(",", h.MarkedList.Select(m => m.Value is null ? "none" : m.Value.GetType().Name)));
                }

                // Tells a default(Coverage) element from an absent one.
                public static string DescribeNullable(object message)
                    => string.Join(",", ((Holder)message).Nullable.Select(c => c.HasValue ? (c.Value.Value is null ? "default" : "case") : "null"));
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

        // A Nullable<Coverage> element uses the nullable wrapper as its nil marker, as a Coverage? property
        // does: a default(Coverage) element reads back as null.
        var nullable = samples.GetMethod("DescribeNullable")!;
        nullable.Invoke(null, [original]).Should().Be("case,null,default,case");
        nullable.Invoke(null, [restored]).Should().Be("case,null,null,case");
        ((SerializerV2)serializer).SizeHint(original).Should().Be(bytes.Length);
        Regex.Matches(result.GeneratedSources.Single().Value, @"private void WriteUnion_\w+\(").Count.Should().Be(2, "the property and every element share one helper per union (Coverage and Marked)");
    }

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
        using SerializerFoundation;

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
                public void Write(ref BufferWriterWriteBuffer writer, IShape value) => writer.WriteDouble(((Circle)value).Radius);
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

    // ----- golden output -----

    private const string GoldenHintName = "UnionElementsGolden.UnionElementsSerializer.AkkaSerialization.g.cs";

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
[AkkaSerializerIncludes<ElementBox<IElementShape>>(Manifest = "element-box-v1")]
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

/// <summary>A union whose member holds a list of the same union.</summary>
public interface ElementNode
{
}

[AkkaSerializable(Manifest = "element-leaf-v1")]
public sealed record ElementLeaf([property: AkkaField(1)] int Value) : ElementNode;

[AkkaSerializable(Manifest = "element-branch-v1")]
public sealed record ElementBranch([property: AkkaField(1)] List<ElementNode> Children) : ElementNode;

[AkkaSerializable(Manifest = "element-tree-v1")]
public sealed record ElementTreeHolder([property: AkkaField(1)] ElementNode Root) : IUnionElementProtocol;

[AkkaSerializable(Manifest = "element-batch-v1")]
public sealed record ElementBatch([property: AkkaField(1)] List<IUnionElementProtocol> Items) : IUnionElementProtocol;

[AkkaSerializable]
public sealed record ElementBox<T>([property: AkkaField(1)] List<T> Items);

[AkkaSerializable(Manifest = "element-array-v1")]
public sealed record ElementArrayHolder([property: AkkaField(1)] IElementShape?[]? Shapes) : IUnionElementProtocol;

[AkkaSerializable(Manifest = "element-list-v1")]
public sealed record ElementListHolder([property: AkkaField(1)] List<IElementShape?> Shapes) : IUnionElementProtocol;

[AkkaSerializable(Manifest = "element-immutable-array-v1")]
public sealed record ElementImmutableArrayHolder([property: AkkaField(1)] ImmutableArray<IElementShape> Shapes) : IUnionElementProtocol;

[AkkaSerializable(Manifest = "element-readonly-list-v1")]
public sealed record ElementReadOnlyListHolder([property: AkkaField(1)] IReadOnlyList<IElementShape?> Shapes) : IUnionElementProtocol;

[AkkaSerializable(Manifest = "element-readonly-collection-v1")]
public sealed record ElementReadOnlyCollectionHolder([property: AkkaField(1)] IReadOnlyCollection<IElementShape> Shapes) : IUnionElementProtocol;

[AkkaSerializable(Manifest = "element-immutable-list-v1")]
public sealed record ElementImmutableListHolder([property: AkkaField(1)] ImmutableList<IElementShape> Shapes) : IUnionElementProtocol;

[AkkaSerializable(Manifest = "element-immutable-hashset-v1")]
public sealed record ElementImmutableHashSetHolder([property: AkkaField(1)] ImmutableHashSet<IElementShape> Shapes) : IUnionElementProtocol;

[AkkaSerializable(Manifest = "element-dictionary-v1")]
public sealed record ElementDictionaryHolder([property: AkkaField(1)] Dictionary<string, IElementShape?> Shapes) : IUnionElementProtocol;

[AkkaSerializable(Manifest = "element-map-v1")]
public sealed record ElementMapHolder(
    [property: AkkaField(1)] IReadOnlyDictionary<string, IElementShape> ReadOnly,
    [property: AkkaField(2)] ImmutableDictionary<string, IElementShape> Immutable,
    [property: AkkaField(3)] Dictionary<string, List<IElementShape>> Lists) : IUnionElementProtocol;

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

/// <summary>Holds elements of a union whose undeclared runtime types come from <c>UndeclaredUnionTypes</c>.</summary>
[AkkaSerializable(Manifest = "element-order-events-v1")]
public sealed record ElementOrderEventsHolder([property: AkkaField(1)] List<IOrderEvent> Events) : IUnionElementProtocol;
