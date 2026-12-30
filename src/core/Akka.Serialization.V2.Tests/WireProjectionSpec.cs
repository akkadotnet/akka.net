//-----------------------------------------------------------------------
// <copyright file="WireProjectionSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Akka.Serialization.V2.Tests.Harness;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Akka.Serialization.V2.Tests;

public sealed class WireProjectionSpec
{
    private static string Source(string type, string definitions = "", string attributes = "") => $$"""
        #nullable enable
        using System.Collections.Generic;
        using Akka.Serialization.V2;
        using MessagePack;
        using SerializerFoundation;
        namespace Events;

        public interface IProtocol;
        {{definitions}}

        [AkkaSerializable(Manifest = "batch")]
        public sealed record Batch([property: AkkaField(1)] {{type}} Items) : IProtocol;

        [AkkaSerializer<IProtocol>("events", 130007)]
        {{attributes}}
        public sealed partial class EventSerializer : AkkaSerializer;
        """;

    private const string Item = """
        [AkkaSerializable]
        public sealed record Item([property: AkkaField(2)] int Value);
        """;

    private static readonly AdditionalText Inspect = new TextFile("Akka.WireFormat.Inspect", "130007");

    private static string Describe(string source)
    {
        var result = GeneratorTestHarness.RunWithAdditionalTexts(source, Inspect);
        result.CompileDiagnostics.Should().NotContain(d => d.Severity == DiagnosticSeverity.Error);
        var snapshot = result.GeneratorDiagnostics.Should().ContainSingle().Which;
        snapshot.Id.Should().Be("AKKASG064");
        return snapshot.Properties["schema"]!;
    }

    private static Harness.GeneratorRunResult Validate(string source, string shipped, string pending = "") =>
        GeneratorTestHarness.RunWithAdditionalTexts(source,
            new TextFile("Events.EventSerializer.WireFormat.Shipped.txt", shipped),
            new TextFile("Events.EventSerializer.WireFormat.Unshipped.txt", pending));

    [Fact(DisplayName = "Nested collection contracts depend on framing, field numbers and field names, independent of the collection types")]
    public void Should_KeepSameContract_When_CollectionImplementationChanges()
    {
        var contract = Describe(Source("Dictionary<string, Item[]>?", Item));
        contract.Should().Be("serializer-id = 130007\nmessage batch = Events.Batch: map\n" +
            "field batch 1 = Items: Map<String,Array<Type<Events.Item>?>> nullable optional\n" +
            "type Events.Item = Map\nfield Events.Item 2 = Value: Int32 required\n");
        Describe(Source("IReadOnlyDictionary<string, List<Item>>?", Item)).Should().Be(contract);
    }

    [Theory(DisplayName = "Changing an inner type, tuple position, nullability or collection framing breaks the contract")]
    [InlineData("List<int>", "List<int?>")]
    [InlineData("List<int>", "List<long>")]
    [InlineData("byte[]", "List<byte>")]
    [InlineData("Dictionary<int, string>", "Dictionary<string, int>")]
    [InlineData("(long, int)", "(int, long)")]
    [InlineData("(long From, long To)", "(long To, long From)")]
    [InlineData("List<(long From, long To)?>", "List<(long To, long From)?>")]
    public void Should_RejectChanges_When_CompoundFieldHasShipped(string before, string after)
    {
        var result = Validate(Source(after), Describe(Source(before)));
        result.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG061"
            && d.GetMessage(null).EndsWith("Restore the contract"));
    }

    [Theory(DisplayName = "A change that keeps the bytes prints the line that accepts it")]
    [InlineData("#nullable disable", "#nullable enable", "no existing data has null here")]
    [InlineData(" Items)", " Items = default)", "you only added a default")]
    [InlineData("(int A, int)", "(int First, int)", "you only renamed tuple elements")]
    [InlineData("(int A, int)", "(int, int)", "you only renamed tuple elements")]
    public void Should_PrintReplacement_When_ChangeKeepsTheBytes(string before, string after, string reason)
    {
        var type = before.StartsWith("(") ? before : before.StartsWith("#") ? "Item" : "int";
        var source = Source(type, Item);
        if (before.StartsWith("#"))
            source = source.Replace("#nullable enable", before);
        var contract = Describe(source);

        var changed = source.Replace(before, after);
        var message = Validate(changed, contract).GeneratorDiagnostics.Should().ContainSingle().Which.GetMessage(null);
        message.Should().Contain($"If {reason}, write 'field batch 1 = ");

        var line = message.Split("write '")[1].Split("' in its place")[0];
        var accepted = contract.Split('\n').Select(row => row.StartsWith("field batch 1 = ") ? line : row);
        Validate(changed, string.Join("\n", accepted)).GeneratorDiagnostics.Should().BeEmpty();
    }

    [Fact(DisplayName = "Members of .NET enums are left out, but not those of a user enum in a System namespace")]
    public void Should_SkipMembers_When_EnumBelongsToDotNet()
    {
        Describe(Source("System.Diagnostics.ActivityTraceFlags")).Should().EndWith("field batch 1 = Items: Int32 required\n");

        var source = Source("Priority", "public enum Priority { High = 7 }").Replace("namespace Events;", "namespace System.Events;");
        GeneratorTestHarness.RunWithAdditionalTexts(source,
                new TextFile("System.Events.EventSerializer.WireFormat.Shipped.txt", ""),
                new TextFile("System.Events.EventSerializer.WireFormat.Unshipped.txt", ""))
            .GeneratorDiagnostics.Should().ContainSingle(d => d.GetMessage(null).EndsWith("enum System.Events.Priority High = 7"));
    }

    [Fact(DisplayName = "Changing a reference element annotation leaves its nil encoding intact")]
    public void Should_KeepSameContract_When_ReferenceElementChangesAnnotation()
    {
        var original = Describe(Source("List<string>"));
        Describe(Source("List<string?>")).Should().Be(original);
    }

    [Theory(DisplayName = "Akka options, nullable fields and explicit null defaults have identical contracts")]
    [InlineData("int")]
    [InlineData("string")]
    [InlineData("Item")]
    [InlineData("List<int?>")]
    public void Should_KeepSameContract_When_OnlyTheOptionalFieldSyntaxChanges(string type)
    {
        var nullable = Source(type + "?", Item);
        var contract = Describe(nullable);
        contract.Should().Contain(" nullable optional");
        Describe(nullable.Replace(" Items)", " Items = null)")).Should().Be(contract);
        Describe(Source($"Akka.Util.Option<{type}>", Item)).Should().Be(contract);
    }

    [Fact(DisplayName = "Option normalization preserves missing-key defaults, required fields and element framing")]
    public void Should_RejectChanges_When_OptionalFieldsDifferOnTheWire()
    {
        var shipped = Describe(Source("Akka.Util.Option<int>"));
        Validate(Source("int"), shipped).GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG061");
        Validate(Source("int?").Replace(" Items)", " Items = 0)"), shipped)
            .GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG061");

        var collection = Describe(Source("Akka.Util.Option<List<int?>>"));
        Validate(Source("List<int>?"), collection).GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG061");
        Describe(Source("List<Microsoft.FSharp.Core.FSharpOption<int>>?"))
            .Should().Contain("Items: Array<Option<Int32>> nullable optional");
    }

    [Fact(DisplayName = "Oblivious reference maps can contain nil where a struct map cannot")]
    public void Should_ProtectNilFraming_When_ReferenceTypeBecomesStruct()
    {
        var original = Source("Item", Item).Replace("#nullable enable", "#nullable disable");
        var changed = original.Replace("sealed record Item", "readonly record struct Item");
        Validate(changed, Describe(original)).GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG061");
    }

    [Fact(DisplayName = "Nested messages allow optional additions but reject new required keys and changed fields")]
    public void Should_ValidateEachField_When_NestedMessageHasShipped()
    {
        var shipped = Describe(Source("Item[]", Item));
        var expanded = Item.Replace("int Value", "int Value, [property: AkkaField(3)] long Offset");
        const string key = "field Events.Item 3";
        Validate(Source("Item[]", expanded), shipped, key + " = Offset: Int64 required")
            .GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG061" && d.GetMessage(null).Contains(key));

        var optional = Source("Item[]", expanded.Replace("long Offset", "long? Offset"));
        Validate(optional, shipped).GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG062");
        Validate(optional, shipped, key + " = Offset: Int64 nullable optional").GeneratorDiagnostics.Should().BeEmpty();

        Validate(Source("Item[]", Item.Replace("int Value", "long Value")), shipped)
            .GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG061" &&
                d.GetMessage(null).Contains("field Events.Item 2") && d.Location.GetLineSpan().Path == "Source.cs");
    }

    [Fact(DisplayName = "Renaming a field is not mistaken for a swap when a sibling type has a field of the old name")]
    public void Should_OfferRename_When_OnlyAnotherTypeStillHasTheOldName()
    {
        const string pair = Item + """

            [AkkaSerializable]
            public sealed record Other([property: AkkaField(2)] int Value);
            """;
        var shipped = Describe(Source("Dictionary<string, (Item, Other)>", pair));
        Validate(Source("Dictionary<string, (Item, Other)>", pair.Replace("Item([property: AkkaField(2)] int Value", "Item([property: AkkaField(2)] int Total")), shipped)
            .GeneratorDiagnostics.Should().ContainSingle().Which.GetMessage(null)
            .Should().Contain("If you only renamed it, write 'field Events.Item 2 = Total: Int32 required'");
    }

    [Fact(DisplayName = "A new optional subtree may contain required keys of its own")]
    public void Should_AcceptRequiredChild_When_ParentFieldIsNew()
    {
        var initial = Source("int", Item);
        var extended = initial.Replace("int Items", "int Items, [property: AkkaField(2)] Item? Metadata");
        Validate(extended, Describe(initial), """
            field batch 2 = Metadata: Type<Events.Item> nullable optional
            type Events.Item = Map
            field Events.Item 2 = Value: Int32 required
            """).GeneratorDiagnostics.Should().BeEmpty();
    }

    [Fact(DisplayName = "Union cases are keyed by escaped manifest independently of declaration order")]
    public void Should_ProtectUnionDispatchAndPayload_When_UnionIsAnArrayElement()
    {
        const string union = "public interface IChoice;";
        const string number = """
            [AkkaSerializable(Manifest = "n")]
            public sealed record Number([property: AkkaField(1)] int Value) : IChoice;
            """;
        const string empty = """
            [AkkaSerializable(Manifest = "a,b", AllowEmpty = true)]
            public sealed record Empty : IChoice;
            """;
        var original = Source("IChoice[]", union + number + empty);
        var contract = Describe(original);
        contract.Should().Contain("Array<Union>");
        contract.Should().Contain("case batch 1[0]{a%2Cb} = Events.Empty: Type<Events.Empty>");
        contract.Should().Contain("field Events.Number 1 = Value: Int32 required");
        Describe(Source("IChoice[]", union + empty + number)).Should().Be(contract);
        Validate(original.Replace("int Value", "long Value"), contract).GeneratorDiagnostics
            .Should().ContainSingle(d => d.Id == "AKKASG061");
        Validate(Source("IChoice[]", union + number), contract).GeneratorDiagnostics
            .Should().ContainSingle(d => d.Id == "AKKASG061" && d.GetMessage(null).Contains("case batch 1[0]{a%2Cb}"));
    }

    [Fact(DisplayName = "New top-level and field union cases allow required payloads until their types ship")]
    public void Should_ProtectEachCaseOnlyAfterPromotion_When_UnionAlreadyShipped()
    {
        const string original = """
            #nullable enable
            using Akka.Serialization.V2;
            namespace Events;
            public interface IProtocol;
            [AkkaSerializable(Manifest = "e", AllowEmpty = true)]
            public sealed record Empty;
            [AkkaSerializable(Manifest = "n")]
            public sealed record Number([property: AkkaField(1)] int Value);
            [AkkaSerializable(Manifest = "choice")]
            public union Choice(Empty) : IProtocol;
            [AkkaSerializable(Manifest = "holder")]
            public sealed record Holder([property: AkkaField(1)] Choice[]? Items) : IProtocol;
            [AkkaSerializer<IProtocol>("events", 130007)]
            public sealed partial class EventSerializer : AkkaSerializer;
            """;
        const string shipped = """
            serializer-id = 130007
            message choice = Events.Choice: Union
            case choice{e} = Events.Empty: Type<Events.Empty>
            message holder = Events.Holder: map
            field holder 1 = Items: Array<Union> nullable optional
            case holder 1[0]{e} = Events.Empty: Type<Events.Empty>
            type Events.Empty = Map
            """;
        const string cases = """
            case choice{n} = Events.Number: Type<Events.Number>
            case holder 1[0]{n} = Events.Number: Type<Events.Number>
            type Events.Number = Map
            field Events.Number 1 = Value: Int32 required
            """;
        var extended = original.Replace("Choice(Empty)", "Choice(Empty, Number)");
        ValidateUnion(original, shipped).Should().BeEmpty();
        ValidateUnion(extended, shipped).Should().HaveCount(4).And.OnlyContain(d => d.Id == "AKKASG062");
        ValidateUnion(extended, shipped, cases).Should().BeEmpty();

        const string promoted = shipped + "\n" + cases;
        ValidateUnion(extended, promoted).Should().BeEmpty();
        // Both cases, and the type they share once.
        ValidateUnion(original, promoted).Should().HaveCount(3).And.OnlyContain(d => d.Id == "AKKASG061");
        ValidateUnion(extended.Replace("int Value", "long Value"), promoted)
            .Should().ContainSingle(d => d.Id == "AKKASG061").Which.GetMessage(null).Should().Contain("(used by 2 messages)");

        var required = extended.Replace("int Value", "int Value, [property: AkkaField(2)] int Extra");
        ValidateUnion(required, promoted, "field Events.Number 2 = Extra: Int32 required")
            .Should().ContainSingle(d => d.Id == "AKKASG061");
    }

    private static ImmutableArray<Diagnostic> ValidateUnion(string source, string shipped, string pending = "")
    {
        // Use real C# union syntax with the .NET 10 polyfills and run the driver with both files.
        const string polyfills = """
            namespace System.Runtime.CompilerServices;
            internal sealed class UnionAttribute : System.Attribute { }
            internal interface IUnion { object? Value { get; } }
            """;
        var result = GeneratorTestHarness.Run([new SourceFile("Source.cs", source), new SourceFile("Polyfills.cs", polyfills)],
            GeneratorTestHarness.PreviewParseOptions);
        result.CompileDiagnostics.Should().NotContain(d => d.Severity == DiagnosticSeverity.Error);
        var driver = result.Driver.AddAdditionalTexts([
            new TextFile("Events.EventSerializer.WireFormat.Shipped.txt", shipped),
            new TextFile("Events.EventSerializer.WireFormat.Unshipped.txt", pending)]);
        driver.RunGeneratorsAndUpdateCompilation(result.InputCompilation, out _, out var diagnostics);
        return diagnostics;
    }

    [Fact(DisplayName = "Recursive maps refer to their own record and still check its other fields")]
    public void Should_StopAtBackEdge_When_MessageIsRecursive()
    {
        const string node = """
            [AkkaSerializable]
            public sealed record Node([property: AkkaField(1)] Node? Next, [property: AkkaField(2)] int Value);
            """;
        var contract = Describe(Source("Node", node));
        contract.Should().Contain("field Events.Node 1 = Next: Type<Events.Node> nullable optional");
        Validate(Source("Node", node.Replace("int Value", "long Value")), contract)
            .GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG061");
    }

    [Fact(DisplayName = "Recursive unions keep their dispatch set and check fields on non-recursive cases")]
    public void Should_KeepUnionCasePaths_When_OneCaseReferencesItsParent()
    {
        const string leaf = """
            [AkkaSerializable(Manifest = "leaf")]
            public sealed record Leaf([property: AkkaField(2)] long Sequence) : IProtocol;
            """;
        var source = Source("IProtocol[]", leaf);
        var contract = Describe(source);
        contract.Should().Contain("field batch 1 = Items: Array<Union>");
        contract.Should().Contain("case batch 1[0]{batch} = Events.Batch: Type<batch>");
        contract.Should().Contain("case batch 1[0]{leaf} = Events.Leaf: Type<leaf>");
        contract.Should().Contain("field leaf 2 = Sequence: Int64 required").And.NotContain("{leaf}.2");
        Validate(source, contract).GeneratorDiagnostics.Should().BeEmpty();
    }

    [Fact(DisplayName = "Enum defaults use the underlying value without a CLR cast, and an enum rename is reported once")]
    public void Should_KeepEnumNumber_When_EnumIsRenamed()
    {
        const string definition = "public enum Priority { High = 7 }";
        var source = Source("Priority", definition).Replace("Priority Items", "Priority Items = Priority.High");
        var contract = Describe(source);
        contract.Should().Contain("field batch 1 = Items: Enum<Events.Priority> default(7)");
        Validate(source.Replace("Priority", "Level"), contract).GeneratorDiagnostics.Should().ContainSingle().Which.GetMessage(null)
            .Should().Contain("renamed shipped enum 'Events.Priority' to 'Events.Level'");
        Validate(source.Replace("High = 7", "High = 8"), contract).GeneratorDiagnostics
            .Should().HaveCount(2).And.OnlyContain(d => d.Id == "AKKASG061");
    }

    [Theory(DisplayName = "Enum members keep their shipped numbers wherever the enum appears in a field")]
    [InlineData("Priority")]
    [InlineData("Dictionary<string, Priority?>")]
    public void Should_ProtectEnumNumbers_When_MemberIsInsertedOrRenamed(string type)
    {
        const string key = "enum Events.Priority";
        var source = Source(type, "public enum Priority : byte { Low, High }");
        var contract = Describe(source);
        contract.Should().Contain($"{key} Low = 0\n{key} High = 1\n");

        Validate(source.Replace("Low, High", "Low, Medium, High"), contract, $"{key} Medium = 1")
            .GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG061")
            .Which.GetMessage(null).Should().Contain($"changed shipped entry '{key} High' (used by 1 message) from '1' to '2'");
        Validate(source.Replace("Low, High", "Low, High, Urgent"), contract, $"{key} Urgent = 2")
            .GeneratorDiagnostics.Should().BeEmpty();

        var renamed = source.Replace("High", "Top");
        Validate(renamed, contract).GeneratorDiagnostics.Should().ContainSingle().Which.GetMessage(null)
            .Should().Contain($"If you only renamed the enum member, write '{key} Top = 1' in its place");
        Validate(source.Replace("Low, High", "Low"), contract).GeneratorDiagnostics.Should().ContainSingle()
            .Which.GetMessage(null).Should().EndWith($"removed shipped entry '{key} High' (used by 1 message). Restore the contract");
        Validate(renamed, contract.Replace(" High", " Top")).GeneratorDiagnostics.Should().BeEmpty();
    }

    [Fact(DisplayName = "A handwritten formatter is recorded by name and the rest of the contract is still checked")]
    public void Should_NameFormatter_When_ValuesAreOpaque()
    {
        const string definitions = """
            public sealed record Token(int Value);
            public sealed class Codec : IAkkaMessagePackFormatter<Token>
            {
                public void Write(ref BufferWriterWriteBuffer writer, Token value) => writer.WriteInt32(value.Value);
                public Token Read(ref MessagePackReader reader) => new(reader.ReadInt32());
                public int SizeOf(Token value) => Akka.Serialization.SerializerV2.UnknownSize;
            }
            """;
        const string attributes = """
            [AkkaSerializerFormatter<Token, Codec>]
            [AkkaSerializerIncludes<Token>(Manifest = "token")]
            """;
        var source = Source("List<Token>", definitions, attributes)
            .Replace(" Items)", " Items, [property: AkkaField(2)] Token? Last, [property: AkkaField(3)] int Count)");
        var contract = Describe(source);
        contract.Should().Be("""
            serializer-id = 130007
            message batch = Events.Batch: map
            field batch 1 = Items: Array<Formatter<Events.Codec>?> reject-null required
            field batch 2 = Last: Formatter<Events.Codec> nullable optional
            field batch 3 = Count: Int32 required
            message token = Events.Token: Formatter<Events.Codec>

            """.ReplaceLineEndings("\n"));

        Validate(source.Replace("int Count", "long Count"), contract).GeneratorDiagnostics
            .Should().ContainSingle(d => d.Id == "AKKASG061" && d.GetMessage(null).Contains("field batch 3"));

        var replaced = source.Replace("Codec", "TokenCodec");
        Validate(replaced, contract).GeneratorDiagnostics.Should().HaveCount(3).And.OnlyContain(d => d.Id == "AKKASG061"
            && d.GetMessage(null).Contains("reads and writes the same bytes"));
        Validate(replaced, contract.Replace("Codec", "TokenCodec")).GeneratorDiagnostics.Should().BeEmpty();
    }

    private sealed class TextFile(string path, string text) : AdditionalText
    {
        public override string Path => path;
        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(text);
    }
}
