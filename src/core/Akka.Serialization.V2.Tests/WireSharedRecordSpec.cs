//-----------------------------------------------------------------------
// <copyright file="WireSharedRecordSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System.Linq;
using System.Threading;
using Akka.Serialization.V2.Tests.Harness;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Akka.Serialization.V2.Tests;

public sealed class WireSharedRecordSpec
{
    // A domain built from small shared types: Money and Currency appear at many sites, the union
    // cases share nested types, and the Country of a shipment's party sits six levels deep.
    // A raw literal has the line endings of the checkout (CRLF on Windows). The generator and the tool write
    // \n, and tests compare and edit these two as text, so both are normalised.
    internal static readonly string Shop = """
        #nullable enable
        using System.Collections.Generic;
        using Akka.Serialization.V2;
        namespace Shop;

        public interface IOrderProtocol;
        public interface IOrderEvent;
        public enum Currency { USD = 0, EUR = 1, GBP = 2 }
        public enum Country { US = 1, DE = 49, GB = 44 }

        [AkkaSerializable]
        public readonly record struct Money([property: AkkaField(1)] long Amount, [property: AkkaField(2)] Currency Currency);
        [AkkaSerializable]
        public sealed record Address([property: AkkaField(1)] string Street, [property: AkkaField(2)] Country Country, [property: AkkaField(3)] int Floor = 0);
        [AkkaSerializable]
        public sealed record Party([property: AkkaField(1)] string Name, [property: AkkaField(2)] Address Address);
        [AkkaSerializable]
        public sealed record Line([property: AkkaField(1)] string Sku, [property: AkkaField(2)] Money Price, [property: AkkaField(3)] Money Tax);
        [AkkaSerializable]
        public sealed record Shipment([property: AkkaField(1)] Party To, [property: AkkaField(2)] List<Line> Lines);
        [AkkaSerializable]
        public sealed record TaxRate([property: AkkaField(1)] int Percent);

        [AkkaSerializable(Manifest = "placed")]
        public sealed record OrderPlaced([property: AkkaField(1)] Shipment Shipment, [property: AkkaField(2)] Money Total) : IOrderProtocol, IOrderEvent;
        [AkkaSerializable(Manifest = "paid")]
        public sealed record OrderPaid([property: AkkaField(1)] Money Amount, [property: AkkaField(2)] Party Payer) : IOrderProtocol, IOrderEvent;
        [AkkaSerializable(Manifest = "refunded")]
        public sealed record Refunded([property: AkkaField(1)] Money Amount, [property: AkkaField(2)] Currency Currency) : IOrderEvent;
        [AkkaSerializable(Manifest = "history")]
        public sealed record History([property: AkkaField(1)] List<IOrderEvent> Events, [property: AkkaField(2)] Dictionary<string, Money> Balances) : IOrderProtocol;

        [AkkaSerializer<IOrderProtocol>("orders", 130010)]
        public sealed partial class OrderSerializer : AkkaSerializer;
        """.ReplaceLineEndings("\n");

    internal static readonly string Contract = """
        serializer-id = 130010
        message history = Shop.History: map
        field history 1 = Events: Array<Union> reject-null required
        case history 1[0]{paid} = Shop.OrderPaid: Type<paid>
        case history 1[0]{placed} = Shop.OrderPlaced: Type<placed>
        case history 1[0]{refunded} = Shop.Refunded: Type<Shop.Refunded>
        field history 2 = Balances: Map<String,Type<Shop.Money>> reject-null required
        message paid = Shop.OrderPaid: map
        field paid 1 = Amount: Type<Shop.Money> required
        field paid 2 = Payer: Type<Shop.Party> reject-null required
        message placed = Shop.OrderPlaced: map
        field placed 1 = Shipment: Type<Shop.Shipment> reject-null required
        field placed 2 = Total: Type<Shop.Money> required
        type Shop.Address = Map
        field Shop.Address 1 = Street: String reject-null required
        field Shop.Address 2 = Country: Enum<Shop.Country> required
        field Shop.Address 3 = Floor: Int32 default(0)
        type Shop.Line = Map
        field Shop.Line 1 = Sku: String reject-null required
        field Shop.Line 2 = Price: Type<Shop.Money> required
        field Shop.Line 3 = Tax: Type<Shop.Money> required
        type Shop.Money = Map
        field Shop.Money 1 = Amount: Int64 required
        field Shop.Money 2 = Currency: Enum<Shop.Currency> required
        type Shop.Party = Map
        field Shop.Party 1 = Name: String reject-null required
        field Shop.Party 2 = Address: Type<Shop.Address> reject-null required
        type Shop.Refunded = Map
        field Shop.Refunded 1 = Amount: Type<Shop.Money> required
        field Shop.Refunded 2 = Currency: Enum<Shop.Currency> required
        type Shop.Shipment = Map
        field Shop.Shipment 1 = To: Type<Shop.Party> reject-null required
        field Shop.Shipment 2 = Lines: Array<Type<Shop.Line>?> reject-null required
        enum Shop.Country US = 1
        enum Shop.Country DE = 49
        enum Shop.Country GB = 44
        enum Shop.Currency USD = 0
        enum Shop.Currency EUR = 1
        enum Shop.Currency GBP = 2

        """.ReplaceLineEndings("\n");

    private static Harness.GeneratorRunResult Validate(string source, string shipped, string pending = "", string serializer = "Shop.OrderSerializer") =>
        GeneratorTestHarness.RunWithAdditionalTexts(source,
            new TextFile(serializer + ".WireFormat.Shipped.txt", shipped),
            new TextFile(serializer + ".WireFormat.Unshipped.txt", pending));

    private static string Describe(string source, string id = "130010") =>
        GeneratorTestHarness.RunWithAdditionalTexts(source, new TextFile("Akka.WireFormat.Inspect", id))
            .GeneratorDiagnostics.Single(d => d.Id == "AKKASG064").Properties["schema"]!;

    [Fact(DisplayName = "Each nested type and enum is recorded once, however many fields and union cases use it")]
    public void Should_RecordEachTypeAndEnumOnce_When_ManyFieldsShareThem()
    {
        Describe(Shop).Should().Be(Contract);
        Validate(Shop, Contract).GeneratorDiagnostics.Should().BeEmpty();
    }

    [Theory(DisplayName = "An incompatible change to a shared type fails once and names the type")]
    [InlineData("long Amount", "int Amount", 1, "changed shipped entry 'field Shop.Money 1' (used by 3 messages)")]
    [InlineData("AkkaField(2)] Country", "AkkaField(4)] Country", 2, "'field Shop.Address 2'")]
    [InlineData(", [property: AkkaField(2)] Address Address", "", 3, "removed shipped entry 'field Shop.Party 2'")]
    [InlineData("Currency Currency);", "Currency Currency, [property: AkkaField(3)] int Scale);", 1,
        "added required 'field Shop.Money 3' to shipped 'type Shop.Money' (used by 3 messages)")]
    [InlineData("int Floor = 0", "int Floor = 1", 1, "'field Shop.Address 3'")]
    [InlineData("GBP = 2", "GBP = 3", 1, "changed shipped entry 'enum Shop.Currency GBP' (used by 3 messages) from '2' to '3'")]
    [InlineData(", GBP = 2", "", 1, "removed shipped entry 'enum Shop.Currency GBP'")]
    [InlineData("Manifest = \"paid\"", "Manifest = \"payment\"", 4, "removed shipped entry 'message paid'")]
    [InlineData("Money Tax", "TaxRate Tax", 1, "changed shipped entry 'field Shop.Line 3'")]
    public void Should_FailOnce_When_SharedTypeChangesIncompatibly(string before, string after, int count, string expected)
    {
        var breaks = Validate(Shop.Replace(before, after), Contract).GeneratorDiagnostics.Where(d => d.Id == "AKKASG061").ToArray();
        breaks.Should().HaveCount(count).And.ContainSingle(d => d.GetMessage(null).Contains(expected));
    }

    [Fact(DisplayName = "When one of two fields of the same type switches to another type, the other field still checks that type")]
    public void Should_KeepCheckingTheType_When_OnlyOneOfItsFieldsSwitches()
    {
        var switched = Shop.Replace("Money Tax", "Price Tax").Replace("namespace Shop;", """
            namespace Shop;
            [AkkaSerializable]
            public readonly record struct Price([property: AkkaField(1)] long Amount, [property: AkkaField(2)] Currency Currency);
            """);
        // Price has the same fields as Money, but the baseline names the type each field uses.
        Validate(switched, Contract).GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG061")
            .Which.GetMessage(null).Should().Contain("in place of shipped type 'Shop.Money', which is still in use: 'field Shop.Line 3 = Tax: Type<Shop.Price> required'");

        // Shipped that names Price must also hold Price.
        var accepted = Contract.Replace("Tax: Type<Shop.Money>", "Tax: Type<Shop.Price>");
        Validate(switched, accepted).GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG060");
        accepted += """
            type Shop.Price = Map
            field Shop.Price 1 = Amount: Int64 required
            field Shop.Price 2 = Currency: Enum<Shop.Currency> required

            """;
        Validate(switched, accepted).GeneratorDiagnostics.Should().BeEmpty();
        Validate(switched.Replace("Money([property: AkkaField(1)] long", "Money([property: AkkaField(1)] int"), accepted)
            .GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG061" && d.GetMessage(null).Contains("'field Shop.Money 1' (used by 3 messages)"));
    }

    [Theory(DisplayName = "Renaming a nested type or enum passes with either name in Shipped, and a real change with it still fails")]
    [InlineData("Money", "Cash", "type", "long Amount", "int Amount", "field Shop.Cash 1")]
    [InlineData("Currency ", "Coin ", "enum", "GBP = 2", "GBP = 3", "enum Shop.Coin GBP")]
    public void Should_AcceptRename_When_NestedTypeOrEnumIsRenamed(string before, string after, string kind,
        string change, string changed, string key)
    {
        var renamed = Shop.Replace(before, after);
        string from = "Shop." + before.Trim(), to = "Shop." + after.Trim();
        var info = Validate(renamed, Contract).GeneratorDiagnostics.Should().ContainSingle().Which;
        info.Id.Should().Be("AKKASG065");
        info.Severity.Should().Be(DiagnosticSeverity.Info);
        info.GetMessage(null).Should().Contain($"renamed shipped {kind} '{from}' to '{to}' (used by 3 messages)")
            .And.Contain("dotnet akka-wire update");

        Validate(renamed, Contract.Replace(from, to)).GeneratorDiagnostics.Should().BeEmpty();
        Validate(renamed.Replace(change, changed), Contract).GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
            .Should().ContainSingle(d => d.Id == "AKKASG061").Which.GetMessage(null).Should().Contain($"'{key}'");
    }

    private const string ShippedFile = "Shop.OrderSerializer.WireFormat.Shipped.txt";

    // Price: Money split into Price and Fee, which have its fields. Cash: Money renamed to Cash, and a new Money with
    // other fields takes the old name and one of its fields. The rest switch to a type or enum whose lines differ.
    private static string Unpaired(string change) => change switch
    {
        "Price" => Shop.Replace("Money Tax", "Fee Tax").Replace("Money Amount, [property: AkkaField(2)] Currency Currency) : IOrderEvent",
                "Fee Amount, [property: AkkaField(2)] Currency Currency) : IOrderEvent").Replace("<string, Money>", "<string, Fee>")
            .Replace("Money", "Price").Replace("namespace Shop;", "namespace Shop;\n[AkkaSerializable]\npublic readonly record struct " +
                "Fee([property: AkkaField(1)] long Amount, [property: AkkaField(2)] Currency Currency);"),
        "Cash" => Shop.Replace("Money", "Cash").Replace("Cash Tax", "Money Tax").Replace("namespace Shop;",
            "namespace Shop;\n[AkkaSerializable]\npublic readonly record struct Money([property: AkkaField(1)] string Code);"),
        "required" => Shop.Replace("Money Tax", "Fee Tax").Replace("namespace Shop;", "namespace Shop;\n[AkkaSerializable]\npublic readonly " +
            "record struct Fee([property: AkkaField(1)] long Amount, [property: AkkaField(2)] Currency Currency, [property: AkkaField(3)] long Extra);"),
        "shape" => Shop.Replace("Money Tax", "Fee Tax").Replace("namespace Shop;", "namespace Shop;\n[AkkaSerializable]\npublic readonly " +
            "record struct Fee([property: AkkaField(1)] long Amount, [property: AkkaField(2)] string Note);"),
        "enum" => Shop.Replace("Currency Currency) : IOrderEvent", "Coin Currency) : IOrderEvent")
            .Replace("namespace Shop;", "namespace Shop;\npublic enum Coin { USD = 0, EUR = 5, GBP = 2 }"),
        _ => Shop.Replace(" Money ", " Address ").Replace("<string, Money>", "<string, Address>")
            .Replace("[AkkaSerializable]\npublic readonly record struct Money([property: AkkaField(1)] long Amount, [property: AkkaField(2)] Currency Currency);\n", "")
            .Replace("int Floor = 0)", "int Floor = 0, [property: AkkaField(4)] string? Note = null)"),
    };

    [Theory(DisplayName = "A type whose lines now name types with the same lines, which is not taken as a rename, fails once and says how to accept it")]
    [InlineData("Price", 1, "field Shop.Line 2 = Price: Type<Shop.Price> required", "field Shop.Line 3 = Tax: Type<Shop.Fee> required")]
    [InlineData("Cash", 3, "field Shop.Line 2 = Price: Type<Shop.Cash> required", "field paid 1 = Amount: Type<Shop.Cash> required")]
    public void Should_FailOnce_When_RenameCannotBePairedAndTheLinesAreTheSame(string change, int count, string line, string other)
    {
        var errors = Validate(Unpaired(change), Contract).GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        errors.Should().HaveCount(count).And.OnlyContain(d => d.Id == "AKKASG061");
        errors.Should().ContainSingle(d => d.GetMessage(null).Contains(ShippedFile)).Which.GetMessage(null).Should()
            .Contain($"'{line}'").And.Contain($"'{other}'");
    }

    [Theory(DisplayName = "A type whose lines now name a type or enum with other lines shows each line that differs and gives no way to accept it")]
    [InlineData("required", "field Shop.Fee 3 = Extra: Int64 required")]
    [InlineData("shape", "field Shop.Fee 2 = Note: String reject-null required")]
    [InlineData("enum", "enum Shop.Coin EUR = 5")]
    [InlineData("shipped", "field Shop.Address 4 = Note: String nullable optional")]
    public void Should_ShowEachLine_When_RenameCannotBePairedAndTheLinesDiffer(string change, string line)
    {
        // shipped: Money is deleted, its fields switch to the shipped Address, and Address gains a field.
        var errors = Validate(Unpaired(change), Contract).GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        errors.Should().Contain(d => d.Id == "AKKASG062" && d.Location.GetLineSpan().Path.EndsWith(".cs") && d.GetMessage(null).EndsWith(": " + line))
            .And.NotContain(d => d.GetMessage(null).Contains(ShippedFile));
    }

    [Fact(DisplayName = "Following the advice for a type split into two with the same lines passes the build")]
    public void Should_Pass_When_SplitIsAcceptedAsAdvised()
    {
        var split = Unpaired("Price");
        var message = Validate(split, Contract).GeneratorDiagnostics.Single().GetMessage(null);
        var written = System.Text.RegularExpressions.Regex.Matches(message, "'([^']+ = [^']+)'").Select(match => match.Groups[1].Value)
            .ToDictionary(line => line.Substring(0, line.IndexOf(" = ")));
        var lines = Contract.Split('\n').Where(line => line.Length > 0).ToArray();
        bool IsMoney(string line) => line.StartsWith("type Shop.Money ") || line.StartsWith("field Shop.Money ");
        var shipped = lines.Where(line => !IsMoney(line))
            .Select(line => written.TryGetValue(line.Substring(0, line.IndexOf(" = ")), out var now) ? now : line)
            .Concat(lines.Where(IsMoney).Select(line => line.Replace("Shop.Money", "Shop.Fee")))
            .Concat(lines.Where(IsMoney).Select(line => line.Replace("Shop.Money", "Shop.Price")));
        written.Should().HaveCount(6);
        Validate(split, string.Concat(shipped.Select(line => line + "\n"))).GeneratorDiagnostics.Should().BeEmpty();
    }

    [Fact(DisplayName = "A type and an enum that shipped with the same name are renamed apart")]
    public void Should_RenameEach_When_TypeAndEnumShareAName()
    {
        var shipped = Contract.Replace("Enum<Shop.Currency>", "Enum<Shop.Money>").Replace("enum Shop.Currency ", "enum Shop.Money ");
        Validate(Shop.Replace("Money", "Cash").Replace("Currency ", "Coin "), shipped).GeneratorDiagnostics.Should().HaveCount(2)
            .And.OnlyContain(d => d.Id == "AKKASG065").And.Contain(d => d.GetMessage(null).Contains("type 'Shop.Money' to 'Shop.Cash'"))
            .And.Contain(d => d.GetMessage(null).Contains("enum 'Shop.Money' to 'Shop.Coin'"));
    }

    [Fact(DisplayName = "An enum with no members has a line, so Shipped cannot drop an enum that shipped with members")]
    public void Should_RecordEmptyEnum_When_EnumHasNoMembers()
    {
        var empty = Shop.Replace("USD = 0, EUR = 1, GBP = 2", "");
        var shipped = Describe(empty);
        shipped.Should().Contain("enum Shop.Currency = Empty\n").And.NotContain("enum Shop.Currency USD");

        // An enum that shipped empty may gain members.
        Validate(Shop, shipped, "enum Shop.Currency USD = 0\nenum Shop.Currency EUR = 1\nenum Shop.Currency GBP = 2").GeneratorDiagnostics.Should().BeEmpty();

        // An enum that shipped with members cannot be emptied by dropping its lines from Shipped.
        var dropped = string.Concat(Contract.Split('\n').Where(line => line.Length > 0 && !line.StartsWith("enum Shop.Currency ")).Select(line => line + "\n"));
        Validate(empty, dropped, "enum Shop.Currency = Empty").GeneratorDiagnostics.Should().ContainSingle()
            .Which.Should().Match<Diagnostic>(d => d.Id == "AKKASG060" && d.GetMessage(null).Contains("'Shop.Currency'"));
    }

    [Fact(DisplayName = "A namespace move pairs each nested type and enum through the rows that use it, even when shapes repeat")]
    public void Should_PairEachTypeByTheRowsThatUseIt_When_NamespaceMoves()
    {
        // Money and Refunded have the same field names, so their shapes alone cannot tell them apart.
        var moved = Shop.Replace("namespace Shop;", "namespace Store;");
        var messages = Contract.Replace("Shop.History:", "Store.History:").Replace("Shop.OrderPaid:", "Store.OrderPaid:")
            .Replace("Shop.OrderPlaced:", "Store.OrderPlaced:");
        var diagnostics = Validate(moved, messages, serializer: "Store.OrderSerializer").GeneratorDiagnostics;
        diagnostics.Should().HaveCount(8).And.OnlyContain(d => d.Id == "AKKASG065");
        diagnostics.Select(d => d.GetMessage(null)).Should()
            .Contain(m => m.Contains("type 'Shop.Money' to 'Store.Money'")).And.Contain(m => m.Contains("type 'Shop.Refunded' to 'Store.Refunded'"))
            .And.Contain(m => m.Contains("enum 'Shop.Currency' to 'Store.Currency'"));

        // A top-level message keeps its CLR name in its row, so each of those rows asks to be confirmed.
        Validate(moved, Contract, serializer: "Store.OrderSerializer").GeneratorDiagnostics.Where(d => d.Id == "AKKASG061")
            .Should().HaveCount(5).And.OnlyContain(d => d.GetMessage(null).Contains("If you only renamed it, write '"));
    }

    [Fact(DisplayName = "A field switched to another shipped type of the same shape fails, whether or not the old type is still used")]
    public void Should_Fail_When_FieldSwitchesToAnotherShippedTypeOfTheSameShape()
    {
        var both = Shop.Replace("namespace Shop;", """
            namespace Shop;
            [AkkaSerializable]
            public readonly record struct Cash([property: AkkaField(1)] long Amount, [property: AkkaField(2)] Currency Currency);
            """).Replace("Money Tax)", "Money Tax, [property: AkkaField(4)] Cash? Fee)");
        var shipped = Describe(both);
        shipped.Should().Contain("type Shop.Cash = Map");

        Validate(both.Replace("Money Tax,", "Cash Tax,"), shipped).GeneratorDiagnostics.Should().ContainSingle()
            .Which.GetMessage(null).Should().Contain("from 'Tax: Type<Shop.Money> required' to 'Tax: Type<Shop.Cash> required'");

        // Money is gone, but Cash shipped already, so Cash is not a new name for Money.
        var merged = both.Replace("public readonly record struct Money(", "public readonly record struct Unused(").Replace("Money", "Cash");
        Validate(merged, shipped).GeneratorDiagnostics.Should().Contain(d => d.Id == "AKKASG061"
            && d.GetMessage(null).Contains("removed shipped type 'Shop.Money'"));
    }

    [Fact(DisplayName = "A nested type that joins the protocol keeps its shipped fields and adds only its manifest")]
    public void Should_AddOnlyTheManifest_When_NestedTypeJoinsTheProtocol()
    {
        const string manifest = "message refunded = Shop.Refunded: map";
        var joined = Shop.Replace("Currency Currency) : IOrderEvent", "Currency Currency) : IOrderProtocol, IOrderEvent");
        Validate(joined, Contract).GeneratorDiagnostics.Should().ContainSingle()
            .Which.Should().Match<Diagnostic>(d => d.Id == "AKKASG062" && d.GetMessage(null).EndsWith(manifest));
        Validate(joined, Contract, manifest).GeneratorDiagnostics.Should().BeEmpty();

        // Its fields shipped with the nested type, so a new required field still fails.
        var required = joined.Replace("Currency Currency) : IOrderProtocol", "Currency Currency, [property: AkkaField(3)] int Reason) : IOrderProtocol");
        Validate(required, Contract, manifest + "\nfield refunded 3 = Reason: Int32 required").GeneratorDiagnostics
            .Should().ContainSingle().Which.GetMessage(null).Should().Contain("added required 'field refunded 3' to shipped 'message refunded'");

        // The reverse removes a released manifest, which fails even though the type is still used.
        Validate(Shop, Describe(joined)).GeneratorDiagnostics.Should().Contain(d => d.Id == "AKKASG061"
            && d.GetMessage(null).Contains("removed shipped entry 'message refunded'"));
    }

    [Theory(DisplayName = "Shipped must hold every nested type and enum that its rows name")]
    [InlineData("Shop.Money")]
    [InlineData("Shop.Currency")]
    public void Should_RejectShipped_When_ItNamesARecordItDoesNotHold(string record)
    {
        var incomplete = string.Concat(Contract.Split('\n').Where(line => line.Length > 0
            && !line.StartsWith("type " + record + " ") && !line.StartsWith("field " + record + " ") && !line.StartsWith("enum " + record + " "))
            .Select(line => line + "\n"));
        Validate(Shop, incomplete).GeneratorDiagnostics.Should().ContainSingle().Which.Should()
            .Match<Diagnostic>(d => d.Id == "AKKASG060" && d.GetMessage(null).Contains($"'{record}'"));
    }

    [Theory(DisplayName = "A record name that the baseline cannot hold is rejected")]
    [InlineData(false, "two records named 'Shop.Money'")]
    [InlineData(true, "the name 'Akka.Serialization.V2.FSharp.TestTypes.Odd Record', which has a space")]
    public void Should_RejectBaseline_When_RecordNameCannotBeTracked(bool spaced, string expected)
    {
        // An F# name in double backticks can have a space, which the baseline uses to split keys.
        const string fsharp = """
            using Akka.Serialization.V2;
            using Akka.Serialization.V2.FSharp.TestTypes;
            namespace Probe;
            [AkkaSerializer<ISpaced>("spaced", 130097)]
            public sealed partial class SpacedSerializer : AkkaSerializer;
            """;
        GeneratorTestHarness.RunWithAdditionalTexts(spaced ? fsharp : Shop.Replace("Manifest = \"paid\"", "Manifest = \"Shop.Money\""),
                new TextFile("Akka.WireFormat.Inspect", spaced ? "130097" : "130010"))
            .GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG063")
            .Which.GetMessage(null).Should().Contain(expected);
    }

    private const string FSharpTypes = "Akka.Serialization.V2.FSharp.TestTypes.";
    private const string FSharpProbe = """
        #nullable enable
        using Akka.Serialization.V2;
        using Akka.Serialization.V2.FSharp.TestTypes;
        namespace Probe;
        public interface IProbe;
        [AkkaSerializable(Manifest = "m")]
        public sealed record M([property: AkkaField(1)] Original A, [property: AkkaField(2)] Reordered B) : IProbe;
        [AkkaSerializer<IProbe>("probe", 130099)]
        public sealed partial class ProbeSerializer : AkkaSerializer;
        """;

    [Fact(DisplayName = "F# union cases are named by their union, so two unions may share a case name")]
    public void Should_NameEachCaseByItsUnion_When_TwoFSharpUnionsShareACaseName()
    {
        const string t = FSharpTypes;
        var contract = Describe(FSharpProbe, "130099");
        contract.Should().Contain($"case {t}Original{{Move}} = {t}Original+Move: Type<{t}Original+Move>\n")
            .And.Contain($"case {t}Reordered{{Move}} = {t}Reordered+Move: Type<{t}Reordered+Move>\n")
            .And.Contain($"field {t}Reordered+Move 1 = dx: Int32 required\n").And.Contain($"type {t}Original+Stop = Map\n");
        Validate(FSharpProbe, contract, serializer: "Probe.ProbeSerializer").GeneratorDiagnostics.Should().BeEmpty();
    }

    [Fact(DisplayName = "A type that shipped with earlier messages protects its fields, while a type only new messages use does not")]
    public void Should_ProtectOnlyShippedTypes_When_BaselineIsPartlyShipped()
    {
        // History, and with it Refunded, came after the release, and so did the optional Cents field.
        var shipped = Describe(Shop.Replace("Balances) : IOrderProtocol;", "Balances);"));
        var source = Shop.Replace("Currency Currency);", "Currency Currency, [property: AkkaField(3)] long? Cents);");
        var released = shipped.Split('\n').ToHashSet();
        string Pending(string code) => string.Concat(Describe(code).Split('\n').Where(line => !released.Contains(line)).Select(line => line + "\n"));
        shipped.Should().Contain("type Shop.Money = Map").And.NotContain("history").And.NotContain("Shop.Refunded");
        Validate(source, shipped, Pending(source)).GeneratorDiagnostics.Should().BeEmpty();

        var required = source.Replace("long? Cents", "long Cents");
        Validate(required, shipped, Pending(required)).GeneratorDiagnostics
            .Should().ContainSingle(d => d.Id == "AKKASG061" && d.GetMessage(null).Contains("'type Shop.Money'"));
        var refund = source.Replace("Currency Currency) : IOrderEvent", "Currency Currency, [property: AkkaField(3)] int Reason) : IOrderEvent");
        Validate(refund, shipped, Pending(refund)).GeneratorDiagnostics.Should().BeEmpty();
    }

    private sealed class TextFile(string path, string text) : AdditionalText
    {
        public override string Path => path;
        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(text);
    }
}
