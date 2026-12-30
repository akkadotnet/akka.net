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

    private static Harness.GeneratorRunResult Validate(string source, string shipped, string pending = "") =>
        GeneratorTestHarness.RunWithAdditionalTexts(source,
            new TextFile("Shop.OrderSerializer.WireFormat.Shipped.txt", shipped),
            new TextFile("Shop.OrderSerializer.WireFormat.Unshipped.txt", pending));

    private static Migration Migrate(string source, string shipped, string pending = "")
    {
        var result = GeneratorTestHarness.RunWithAdditionalTexts(source, new TextFile("Akka.WireFormat.Inspect", "migrate:130010"),
            new TextFile("Shop.OrderSerializer.WireFormat.Shipped.txt", shipped),
            new TextFile("Shop.OrderSerializer.WireFormat.Unshipped.txt", pending));
        return new(result.GeneratorDiagnostics.Single(d => d.Id == "AKKASG064").Properties,
            result.GeneratorDiagnostics.Where(d => d.Id == "AKKASG061").ToArray());
    }

    private sealed record Migration(ImmutableDictionary<string, string?> Properties, Diagnostic[] Breaks);

    [Fact(DisplayName = "Each nested type and enum is recorded once, however many fields and union cases use it")]
    public void Should_RecordEachTypeAndEnumOnce_When_ManyFieldsShareThem()
    {
        var contract = GeneratorTestHarness.RunWithAdditionalTexts(Shop, new TextFile("Akka.WireFormat.Inspect", "130010"))
            .GeneratorDiagnostics.Single(d => d.Id == "AKKASG064").Properties["schema"];
        contract.Should().Be(Contract);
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

        var accepted = Contract.Replace("Tax: Type<Shop.Money>", "Tax: Type<Shop.Price>");
        Validate(switched, accepted).GeneratorDiagnostics.Should().OnlyContain(d => d.Id == "AKKASG062");
        Validate(switched.Replace("Money([property: AkkaField(1)] long", "Money([property: AkkaField(1)] int"), accepted)
            .GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG061" && d.GetMessage(null).Contains("'field Shop.Money 1' (used by 3 messages)"));
    }

    [Theory(DisplayName = "Renaming a shared type or enum fails once and says which name to replace")]
    [InlineData("Money", "Cash", "type")]
    [InlineData("Currency ", "Coin ", "enum")]
    public void Should_ReportOneRename_When_SharedTypeOrEnumIsRenamed(string before, string after, string kind)
    {
        var renamed = Shop.Replace(before, after);
        string from = "Shop." + before.Trim(), to = "Shop." + after.Trim();
        Validate(renamed, Contract).GeneratorDiagnostics.Should().ContainSingle().Which.GetMessage(null).Should()
            .Contain($"renamed shipped {kind} '{from}' to '{to}' (used by 3 messages)").And.Contain($"replace '{from}' with '{to}' throughout");

        Validate(renamed, Contract.Replace(from, to)).GeneratorDiagnostics.Should().BeEmpty();
        Validate(renamed.Replace("long Amount", "int Amount"), Contract).GeneratorDiagnostics.Should().HaveCount(2)
            .And.OnlyContain(d => d.Id == "AKKASG061");
    }

    [Fact(DisplayName = "A baseline in the rc.2 format asks for migration instead of failing at every row")]
    public void Should_AskForMigration_When_BaselineHasTheRc2Format()
    {
        Validate(Shop, Rc2Contract).GeneratorDiagnostics.Should().ContainSingle().Which.GetMessage(null)
            .Should().Contain("format of 1.6.0-rc.2").And.Contain("Run 'dotnet akka-wire migrate'");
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
