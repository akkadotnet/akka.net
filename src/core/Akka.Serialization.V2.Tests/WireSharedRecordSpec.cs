//-----------------------------------------------------------------------
// <copyright file="WireSharedRecordSpec.cs" company="Akka.NET Project">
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

public sealed class WireSharedRecordSpec
{
    // A domain built from small shared types: Money and Currency appear at many sites, the union
    // cases share nested types, and the Country of a shipment's party sits six levels deep.
    internal const string Shop = """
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
        """;

    internal const string Contract = """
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

        """;

    // Written by the 1.6.0-rc.2 generator for the same source.
    internal const string Rc2Contract = """
        serializer-id = 130010
        message history = Shop.History: map
        field history 1 = Events: Array<Union> reject-null required
        case history 1[0]{paid} = Shop.OrderPaid: Map
        field history 1[0]{paid}.1 = Amount: Map required
        field history 1[0]{paid}.1.1 = Amount: Int64 required
        field history 1[0]{paid}.1.2 = Currency: Int32 required
        enum history 1[0]{paid}.1.2 USD = 0
        enum history 1[0]{paid}.1.2 EUR = 1
        enum history 1[0]{paid}.1.2 GBP = 2
        field history 1[0]{paid}.2 = Payer: Map reject-null required
        field history 1[0]{paid}.2.1 = Name: String reject-null required
        field history 1[0]{paid}.2.2 = Address: Map reject-null required
        field history 1[0]{paid}.2.2.1 = Street: String reject-null required
        field history 1[0]{paid}.2.2.2 = Country: Int32 required
        enum history 1[0]{paid}.2.2.2 US = 1
        enum history 1[0]{paid}.2.2.2 DE = 49
        enum history 1[0]{paid}.2.2.2 GB = 44
        field history 1[0]{paid}.2.2.3 = Floor: Int32 default(0)
        case history 1[0]{placed} = Shop.OrderPlaced: Map
        field history 1[0]{placed}.1 = Shipment: Map reject-null required
        field history 1[0]{placed}.1.1 = To: Map reject-null required
        field history 1[0]{placed}.1.1.1 = Name: String reject-null required
        field history 1[0]{placed}.1.1.2 = Address: Map reject-null required
        field history 1[0]{placed}.1.1.2.1 = Street: String reject-null required
        field history 1[0]{placed}.1.1.2.2 = Country: Int32 required
        enum history 1[0]{placed}.1.1.2.2 US = 1
        enum history 1[0]{placed}.1.1.2.2 DE = 49
        enum history 1[0]{placed}.1.1.2.2 GB = 44
        field history 1[0]{placed}.1.1.2.3 = Floor: Int32 default(0)
        field history 1[0]{placed}.1.2 = Lines: Array<Map?> reject-null required
        field history 1[0]{placed}.1.2[0].1 = Sku: String reject-null required
        field history 1[0]{placed}.1.2[0].2 = Price: Map required
        field history 1[0]{placed}.1.2[0].2.1 = Amount: Int64 required
        field history 1[0]{placed}.1.2[0].2.2 = Currency: Int32 required
        enum history 1[0]{placed}.1.2[0].2.2 USD = 0
        enum history 1[0]{placed}.1.2[0].2.2 EUR = 1
        enum history 1[0]{placed}.1.2[0].2.2 GBP = 2
        field history 1[0]{placed}.1.2[0].3 = Tax: Map required
        field history 1[0]{placed}.1.2[0].3.1 = Amount: Int64 required
        field history 1[0]{placed}.1.2[0].3.2 = Currency: Int32 required
        enum history 1[0]{placed}.1.2[0].3.2 USD = 0
        enum history 1[0]{placed}.1.2[0].3.2 EUR = 1
        enum history 1[0]{placed}.1.2[0].3.2 GBP = 2
        field history 1[0]{placed}.2 = Total: Map required
        field history 1[0]{placed}.2.1 = Amount: Int64 required
        field history 1[0]{placed}.2.2 = Currency: Int32 required
        enum history 1[0]{placed}.2.2 USD = 0
        enum history 1[0]{placed}.2.2 EUR = 1
        enum history 1[0]{placed}.2.2 GBP = 2
        case history 1[0]{refunded} = Shop.Refunded: Map
        field history 1[0]{refunded}.1 = Amount: Map required
        field history 1[0]{refunded}.1.1 = Amount: Int64 required
        field history 1[0]{refunded}.1.2 = Currency: Int32 required
        enum history 1[0]{refunded}.1.2 USD = 0
        enum history 1[0]{refunded}.1.2 EUR = 1
        enum history 1[0]{refunded}.1.2 GBP = 2
        field history 1[0]{refunded}.2 = Currency: Int32 required
        enum history 1[0]{refunded}.2 USD = 0
        enum history 1[0]{refunded}.2 EUR = 1
        enum history 1[0]{refunded}.2 GBP = 2
        field history 2 = Balances: Map<String,Map> reject-null required
        field history 2[1].1 = Amount: Int64 required
        field history 2[1].2 = Currency: Int32 required
        enum history 2[1].2 USD = 0
        enum history 2[1].2 EUR = 1
        enum history 2[1].2 GBP = 2
        message paid = Shop.OrderPaid: map
        field paid 1 = Amount: Map required
        field paid 1.1 = Amount: Int64 required
        field paid 1.2 = Currency: Int32 required
        enum paid 1.2 USD = 0
        enum paid 1.2 EUR = 1
        enum paid 1.2 GBP = 2
        field paid 2 = Payer: Map reject-null required
        field paid 2.1 = Name: String reject-null required
        field paid 2.2 = Address: Map reject-null required
        field paid 2.2.1 = Street: String reject-null required
        field paid 2.2.2 = Country: Int32 required
        enum paid 2.2.2 US = 1
        enum paid 2.2.2 DE = 49
        enum paid 2.2.2 GB = 44
        field paid 2.2.3 = Floor: Int32 default(0)
        message placed = Shop.OrderPlaced: map
        field placed 1 = Shipment: Map reject-null required
        field placed 1.1 = To: Map reject-null required
        field placed 1.1.1 = Name: String reject-null required
        field placed 1.1.2 = Address: Map reject-null required
        field placed 1.1.2.1 = Street: String reject-null required
        field placed 1.1.2.2 = Country: Int32 required
        enum placed 1.1.2.2 US = 1
        enum placed 1.1.2.2 DE = 49
        enum placed 1.1.2.2 GB = 44
        field placed 1.1.2.3 = Floor: Int32 default(0)
        field placed 1.2 = Lines: Array<Map?> reject-null required
        field placed 1.2[0].1 = Sku: String reject-null required
        field placed 1.2[0].2 = Price: Map required
        field placed 1.2[0].2.1 = Amount: Int64 required
        field placed 1.2[0].2.2 = Currency: Int32 required
        enum placed 1.2[0].2.2 USD = 0
        enum placed 1.2[0].2.2 EUR = 1
        enum placed 1.2[0].2.2 GBP = 2
        field placed 1.2[0].3 = Tax: Map required
        field placed 1.2[0].3.1 = Amount: Int64 required
        field placed 1.2[0].3.2 = Currency: Int32 required
        enum placed 1.2[0].3.2 USD = 0
        enum placed 1.2[0].3.2 EUR = 1
        enum placed 1.2[0].3.2 GBP = 2
        field placed 2 = Total: Map required
        field placed 2.1 = Amount: Int64 required
        field placed 2.2 = Currency: Int32 required
        enum placed 2.2 USD = 0
        enum placed 2.2 EUR = 1
        enum placed 2.2 GBP = 2

        """;

    private static Harness.GeneratorRunResult Validate(string source, string shipped, string pending = "", string serializer = "Shop.OrderSerializer") =>
        GeneratorTestHarness.RunWithAdditionalTexts(source,
            new TextFile(serializer + ".WireFormat.Shipped.txt", shipped),
            new TextFile(serializer + ".WireFormat.Unshipped.txt", pending));

    private static string Describe(string source, string id = "130010") =>
        GeneratorTestHarness.RunWithAdditionalTexts(source, new TextFile("Akka.WireFormat.Inspect", id))
            .GeneratorDiagnostics.Single(d => d.Id == "AKKASG064").Properties["schema"]!;

    private static Migration Migrate(string source, string shipped, string pending = "", string serializer = "Shop.OrderSerializer", string id = "130010")
    {
        var result = GeneratorTestHarness.RunWithAdditionalTexts(source, new TextFile("Akka.WireFormat.Inspect", "migrate:" + id),
            new TextFile(serializer + ".WireFormat.Shipped.txt", shipped),
            new TextFile(serializer + ".WireFormat.Unshipped.txt", pending));
        return new(result.GeneratorDiagnostics.Single(d => d.Id == "AKKASG064").Properties,
            result.GeneratorDiagnostics.Where(d => d.Id == "AKKASG061").ToArray());
    }

    private sealed record Migration(ImmutableDictionary<string, string?> Properties, Diagnostic[] Breaks);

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
            .Which.GetMessage(null).Should().Contain("from 'Tax: Type<Shop.Money> required' to 'Tax: Type<Shop.Price> required'");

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

    [Fact(DisplayName = "Two records with one name cannot be tracked")]
    public void Should_RejectBaseline_When_ManifestEqualsANestedTypeName()
    {
        GeneratorTestHarness.RunWithAdditionalTexts(Shop.Replace("Manifest = \"paid\"", "Manifest = \"Shop.Money\""),
                new TextFile("Akka.WireFormat.Inspect", "130010"))
            .GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG063")
            .Which.GetMessage(null).Should().Contain("two records named 'Shop.Money'");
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

        // 1.6.0-rc.2 wrote each case out under the field that used it, so the names never met.
        const string rc2 = """
            serializer-id = 130099
            message m = Probe.M: map
            field m 1 = A: Union reject-null required
            case m 1{Move} = Move: Map
            field m 1{Move}.1 = dx: Int32 required
            field m 1{Move}.2 = dy: Int32 required
            case m 1{Stop} = Stop: Map
            field m 2 = B: Union reject-null required
            case m 2{Move} = Move: Map
            field m 2{Move}.1 = dx: Int32 required
            field m 2{Move}.2 = dy: Int32 required
            case m 2{Stop} = Stop: Map
            """;
        var migrated = Migrate(FSharpProbe, rc2, serializer: "Probe.ProbeSerializer", id: "130099");
        migrated.Breaks.Should().BeEmpty();
        migrated.Properties["shipped"].Should().Be(contract);
    }

    private const string Zed = """
        using Akka.Serialization.V2;
        namespace Z;
        public interface IZ;
        public enum Kind { }
        [AkkaSerializable(Manifest = "z")]
        public sealed record Zed([property: AkkaField(1)] Kind K) : IZ;
        [AkkaSerializer<IZ>("z", 130098)]
        public sealed partial class ZSerializer : AkkaSerializer;
        """;

    [Fact(DisplayName = "An rc.2 baseline whose only enum has no members still asks for migration")]
    public void Should_AskForMigration_When_Rc2EnumHasNoMembers()
    {
        const string rc2 = "serializer-id = 130098\nmessage z = Z.Zed: map\nfield z 1 = K: Int32 required\n";
        Validate(Zed, rc2, serializer: "Z.ZSerializer").GeneratorDiagnostics.Should().ContainSingle()
            .Which.GetMessage(null).Should().Contain("Run 'dotnet akka-wire migrate'");

        var migrated = Migrate(Zed, rc2, serializer: "Z.ZSerializer", id: "130098");
        migrated.Breaks.Should().BeEmpty();
        var shipped = migrated.Properties["shipped"]!;
        shipped.Should().Contain("field z 1 = K: Enum<Z.Kind> required");

        // The enum shipped with no members, so the members it gains are additions.
        Validate(Zed.Replace("Kind { }", "Kind { A = 0 }"), shipped, "enum Z.Kind A = 0", serializer: "Z.ZSerializer")
            .GeneratorDiagnostics.Should().BeEmpty();
    }

    [Theory(DisplayName = "Any one row in the rc.2 format asks for migration, at the file that holds it")]
    [InlineData("field paid 3 = Note: Map optional")]
    [InlineData("field paid 2.3 = Note: String optional")]
    [InlineData("enum paid 1.2 JPY = 3")]
    [InlineData("enum history{x}.1 A = 0")]
    [InlineData("case history 1[0]{voided} = Shop.Voided: Map")]
    public void Should_AskForMigrationAtTheFile_When_OneRowHasTheRc2Format(string row)
    {
        var diagnostic = Validate(Shop, Contract, row).GeneratorDiagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("AKKASG060");
        diagnostic.GetMessage(null).Should().Contain("format of 1.6.0-rc.2");
        diagnostic.Location.GetLineSpan().Path.Should().Be("Shop.OrderSerializer.WireFormat.Unshipped.txt");
    }

    [Fact(DisplayName = "A baseline in the rc.2 format asks for migration instead of failing at every row")]
    public void Should_AskForMigration_When_BaselineHasTheRc2Format()
    {
        var diagnostic = Validate(Shop, Rc2Contract).GeneratorDiagnostics.Should().ContainSingle().Which;
        diagnostic.GetMessage(null).Should().Contain("format of 1.6.0-rc.2").And.Contain("Run 'dotnet akka-wire migrate'");
        diagnostic.Location.GetLineSpan().Path.Should().Be("Shop.OrderSerializer.WireFormat.Shipped.txt");
        Validate(Shop, "", Rc2Contract).GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG060");
    }

    [Fact(DisplayName = "Migrating an rc.2 baseline of unchanged code ships exactly the compact contract")]
    public void Should_ShipTheSameContract_When_MigratingUnchangedCode()
    {
        var migrated = Migrate(Shop, Rc2Contract);
        migrated.Breaks.Should().BeEmpty();
        migrated.Properties["shipped"].Should().Be(Contract);
        migrated.Properties["unshipped"].Should().BeEmpty();
    }

    [Fact(DisplayName = "Migrating cannot hide an incompatible change made before the migration")]
    public void Should_RefuseToMigrate_When_CodeBreaksTheRc2Contract()
    {
        var migrated = Migrate(Shop.Replace("long Amount", "int Amount"), Rc2Contract);
        migrated.Breaks.Should().NotBeEmpty();
        migrated.Properties.Should().NotContainKey("shipped");
    }

    [Fact(DisplayName = "Migrating keeps unreleased rows pending and every released row shipped")]
    public void Should_KeepPendingRowsPending_When_MigratingPartlyShippedBaseline()
    {
        // History and the optional Cents field came after the release.
        var released = string.Concat(Rc2Contract.Split('\n').Where(line => !line.Contains(" history")).Select(line => line + "\n")).Trim() + "\n";
        var source = Shop.Replace("Currency Currency);", "Currency Currency, [property: AkkaField(3)] long? Cents);");
        var migrated = Migrate(source, released);
        var shipped = migrated.Properties["shipped"]!;
        var pending = migrated.Properties["unshipped"]!;
        shipped.Should().Contain("type Shop.Money = Map").And.NotContain("history").And.NotContain("Shop.Refunded").And.NotContain("Cents");
        pending.Should().Contain("message history").And.Contain("type Shop.Refunded = Map").And.Contain("field Shop.Money 3 = Cents");
        Validate(source, shipped, pending).GeneratorDiagnostics.Should().BeEmpty();

        // Money shipped with the earlier messages, while Refunded is used only by the new History.
        var required = source.Replace("long? Cents", "long Cents");
        Validate(required, shipped, pending.Replace("Int64 nullable optional", "Int64 required"))
            .GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG061" && d.GetMessage(null).Contains("'type Shop.Money'"));
        var refund = source.Replace("Currency Currency) : IOrderEvent", "Currency Currency, [property: AkkaField(3)] int Reason) : IOrderEvent");
        Validate(refund, shipped, pending + "field Shop.Refunded 3 = Reason: Int32 required\n").GeneratorDiagnostics.Should().BeEmpty();
    }

    private sealed class TextFile(string path, string text) : AdditionalText
    {
        public override string Path => path;
        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(text);
    }
}
