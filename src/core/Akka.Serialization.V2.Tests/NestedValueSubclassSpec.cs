//-----------------------------------------------------------------------
// <copyright file="NestedValueSubclassSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Configuration;
using Akka.Serialization.V2.Tests.Harness;
using Akka.TestKit;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Akka.Serialization.V2.Tests;

/// <summary>
/// A property typed as a concrete, non-sealed <c>[AkkaSerializable]</c> class is a nested value: it
/// is written as that class's own fields, never as a union. A subclass value written there would
/// lose its own fields, so a subclass anywhere in the compilation fails the build (AKKASG052).
/// </summary>
public sealed class NestedValueSubclassSpec(ITestOutputHelper output) : AkkaSpec(ConfigurationFactory.Empty, output)
{
    private const string Prelude = """
        #nullable enable
        using Akka.Serialization.V2;

        namespace NestedValues;

        public interface IShippingEvent { }

        [AkkaSerializer<IShippingEvent>("shipping", 152101)]
        public sealed partial class ShippingSerializer : AkkaSerializer
        { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }

        """;

    private static string Source(string addressDeclaration, string extraTypes = "", string fieldType = "Address") => Prelude + $$"""
        {{addressDeclaration}}

        {{extraTypes}}

        [AkkaSerializable(Manifest = "shipped")]
        public sealed record Shipped([property: AkkaField(1)] string OrderId, [property: AkkaField(2)] {{fieldType}} Destination) : IShippingEvent;
        """;

    private const string UnsealedAddress = """
        [AkkaSerializable]
        public record Address([property: AkkaField(1)] string Street);
        """;

    [Fact(DisplayName = "Should_ReportAKKASG052_When_NestedValueClassHasMarkedSubclass")]
    public void Should_ReportAKKASG052_When_NestedValueClassHasMarkedSubclass()
    {
        var source = Source(UnsealedAddress, """
            [AkkaSerializable]
            public sealed record PoBoxAddress([property: AkkaField(1)] string Street, [property: AkkaField(2)] int Box) : Address(Street);
            """);

        var result = GeneratorTestHarness.Run(source);

        var error = result.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG052").Which;
        result.GeneratorDiagnostics.Should().NotContain(d => d.Id == "AKKASG059");
        error.Severity.Should().Be(DiagnosticSeverity.Error);
        error.Location.Kind.Should().NotBe(LocationKind.None, "AKKASG052 reports at the field");
        var message = error.GetMessage();
        message.Should().Contain("'Destination'").And.Contain("'NestedValues.Address'").And.Contain("'NestedValues.PoBoxAddress'");
        message.Should().Contain("Seal 'NestedValues.Address'").And.Contain("make it abstract and remove its [AkkaSerializable]");
    }

    [Fact(DisplayName = "Should_ReportAKKASG052_When_NestedValueClassHasUnmarkedSubclass")]
    public void Should_ReportAKKASG052_When_NestedValueClassHasUnmarkedSubclass()
    {
        // An unmarked subclass is just as dangerous: it converts to Address implicitly, and the
        // generated write would drop its extra state just the same.
        var source = Source(UnsealedAddress, """
            public sealed record GeocodedAddress(string Street, double Latitude) : Address(Street);
            """);

        var result = GeneratorTestHarness.Run(source);

        result.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG052")
            .Which.GetMessage().Should().Contain("'NestedValues.GeocodedAddress'");
    }

    [Fact(DisplayName = "Should_NameEverySubclass_When_NestedValueClassHasSeveral")]
    public void Should_NameEverySubclass_When_NestedValueClassHasSeveral()
    {
        // An abstract intermediate class and the concrete type below it both count.
        var source = Source(UnsealedAddress, """
            public abstract record RuralAddress(string Street) : Address(Street);

            public sealed record FarmAddress(string Street, string Parcel) : RuralAddress(Street);
            """);

        var result = GeneratorTestHarness.Run(source);

        var message = result.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG052").Which.GetMessage();
        message.Should().Contain("'NestedValues.FarmAddress'").And.Contain("'NestedValues.RuralAddress'");
    }

    [Fact(DisplayName = "Should_ReportAKKASG052_When_NullableFieldIsTypedAsSubclassedNestedValue")]
    public void Should_ReportAKKASG052_When_NullableFieldIsTypedAsSubclassedNestedValue()
    {
        var source = Source(UnsealedAddress, """
            public sealed record GeocodedAddress(string Street, double Latitude) : Address(Street);
            """, fieldType: "Address?");

        var result = GeneratorTestHarness.Run(source);

        result.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG052");
    }

    [Theory(DisplayName = "Should_ReportAKKASG052_When_CollectionElementIsSubclassedNestedValue")]
    [InlineData("System.Collections.Generic.IReadOnlyList<Address>", true)]
    [InlineData("System.Collections.Generic.IReadOnlyDictionary<string, Address>", true)]
    [InlineData("System.Collections.Generic.Dictionary<Address, string>", false)]
    [InlineData("System.Collections.Generic.Dictionary<Address, System.Collections.Generic.List<Address>>", true)]
    public void Should_ReportAKKASG052_When_CollectionElementIsSubclassedNestedValue(string fieldType, bool expectsUnionAdvice)
    {
        // Each element (or dictionary value) is written as Address's own fields too, so a subclass
        // element loses its fields exactly as a subclass property value would. A union is supported
        // as an element or dictionary value, so the abstract-base fix is offered next to sealing,
        // but a type used only as a dictionary key can never become a union.
        var source = Source(UnsealedAddress, """
            [AkkaSerializable]
            public sealed record PoBoxAddress([property: AkkaField(1)] string Street, [property: AkkaField(2)] int Box) : Address(Street);
            """, fieldType: fieldType);

        var result = GeneratorTestHarness.Run(source);

        var messages = result.GeneratorDiagnostics.Where(d => d.Id == "AKKASG052").Select(d => d.GetMessage()).ToList();
        messages.Should().NotBeEmpty();
        messages.Should().OnlyContain(m => m.Contains("'NestedValues.PoBoxAddress'") && m.Contains("Seal 'NestedValues.Address'"));
        messages.Should().OnlyContain(m => m.Contains("a collection element or dictionary value becomes a union") == expectsUnionAdvice);
    }

    [Fact(DisplayName = "Should_Warn_When_NestedValueClassIsUnsealedAndHasNoKnownSubclass")]
    public void Should_Warn_When_NestedValueClassIsUnsealedAndHasNoKnownSubclass()
    {
        var result = GeneratorTestHarness.Run(Source(UnsealedAddress));

        var warning = result.GeneratorDiagnostics.Should().ContainSingle(d => d.Severity >= DiagnosticSeverity.Warning).Which;
        warning.Id.Should().Be("AKKASG059");
        warning.Severity.Should().Be(DiagnosticSeverity.Warning);
        warning.GetMessage().Should().Contain("Destination").And.Contain("Seal 'NestedValues.Address'");
        warning.Location.Kind.Should().NotBe(LocationKind.None);
        result.CompileDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Fact(DisplayName = "Should_EmitNoSubclassCheck_When_NestedValueTypeIsSealed")]
    public void Should_EmitNoSubclassCheck_When_NestedValueTypeIsSealed()
    {
        var result = GeneratorTestHarness.Run(Source("""
            [AkkaSerializable]
            public sealed record Address([property: AkkaField(1)] string Street);
            """));

        result.GeneratorDiagnostics.Should().NotContain(d => d.Id == "AKKASG052" || d.Id == "AKKASG059");
        result.CompileDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        result.RunResult.GeneratedTrees.Single().ToString().Should().NotContain("typeof(global::NestedValues.Address)");
    }

    [Fact(DisplayName = "Should_TreatFieldAsUnion_When_BaseIsAbstractInstead")]
    public void Should_TreatFieldAsUnion_When_BaseIsAbstractInstead()
    {
        // The fix the diagnostic offers: an abstract base makes the field a union of its
        // [AkkaSerializable] subclasses, so every subclass keeps its own fields on the wire.
        var source = Source("""
            public abstract record Address;
            """, """
            [AkkaSerializable(Manifest = "street")]
            public sealed record StreetAddress([property: AkkaField(1)] string Street) : Address;

            [AkkaSerializable(Manifest = "po-box")]
            public sealed record PoBoxAddress([property: AkkaField(1)] string Street, [property: AkkaField(2)] int Box) : Address;
            """);

        var result = GeneratorTestHarness.Run(source);

        result.GeneratorDiagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning).Should().BeEmpty();
        result.CompileDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Fact(DisplayName = "Should_NotReportAKKASG052_When_SubclassedClassIsOnlyATopLevelMessage")]
    public void Should_NotReportAKKASG052_When_SubclassedClassIsOnlyATopLevelMessage()
    {
        // Top-level dispatch matches each message's exact type, so a subclassed message type that
        // no property uses is not a nested value and loses nothing.
        var source = Prelude + """
            [AkkaSerializable(Manifest = "base-event")]
            public record BaseEvent([property: AkkaField(1)] string Id) : IShippingEvent;

            [AkkaSerializable(Manifest = "derived-event")]
            public sealed record DerivedEvent([property: AkkaField(1)] string Id, [property: AkkaField(2)] int Extra) : BaseEvent(Id);
            """;

        var result = GeneratorTestHarness.Run(source);

        result.GeneratorDiagnostics.Should().NotContain(d => d.Id == "AKKASG052");
    }

    [Theory(DisplayName = "Should_RejectUnknownSubclass_When_WritingTopLevelOrNestedValue")]
    [InlineData(null)]
    [InlineData("Destination")]
    [InlineData("Stops")]
    public void Should_RejectUnknownSubclass_When_WritingTopLevelOrNestedValue(string? property)
    {
        var result = GeneratorTestHarness.Run("""
            #nullable enable
            using Akka.Serialization.V2;
            namespace Dispatch;

            public interface IEvent { }
            [AkkaSerializable(Manifest = "base")]
            public class BaseEvent : IEvent { [AkkaField(1)] public int Id { get; set; } }
            [AkkaSerializable(Manifest = "registered")]
            public sealed class RegisteredEvent : BaseEvent { [AkkaField(2)] public int Extra { get; set; } }
            [AkkaSerializable]
            public class Address { [AkkaField(1)] public string Street { get; set; } = "Main"; }
            [AkkaSerializable]
            public sealed class Shipped<T> : IEvent
            {
                [AkkaField(1)] public Address? Destination { get; set; }
                [AkkaField(2)] public Address[] Stops { get; set; } = [];
            }
            [AkkaSerializer<IEvent>("dispatch", 152102)]
            [AkkaSerializerIncludes<Shipped<Address>>(Manifest = "shipped")]
            public sealed partial class EventSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }
            """);
        result.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        result.CompileDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        using var upstreamImage = new MemoryStream();
        result.OutputCompilation.Emit(upstreamImage).Success.Should().BeTrue();
        var downstreamCompilation = CSharpCompilation.Create("Dispatch.Downstream",
            [CSharpSyntaxTree.ParseText("""
                namespace Downstream;
                public sealed class OtherAddress : Dispatch.Address { public int Extra { get; set; } }
                public sealed class OtherEvent : Dispatch.BaseEvent { public int Extra { get; set; } }
                """)],
            GeneratorTestHarness.BaseReferences.Add(MetadataReference.CreateFromImage(upstreamImage.ToArray())),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var downstreamImage = new MemoryStream();
        var emit = downstreamCompilation.Emit(downstreamImage);
        emit.Success.Should().BeTrue(string.Join(Environment.NewLine, emit.Diagnostics));
        upstreamImage.Position = 0;
        downstreamImage.Position = 0;

        var context = new AssemblyLoadContext("SubclassDispatch", isCollectible: true);
        var upstream = context.LoadFromStream(upstreamImage);
        var downstream = context.LoadFromStream(downstreamImage);
        var serializer = (SerializerV2)Activator.CreateInstance(upstream.GetType("Dispatch.EventSerializer")!, (ExtendedActorSystem)Sys)!;

        if (property is null)
        {
            var registered = Activator.CreateInstance(upstream.GetType("Dispatch.RegisteredEvent")!)!;
            serializer.Manifest(registered).Should().Be("registered");
            var otherEvent = Activator.CreateInstance(downstream.GetType("Downstream.OtherEvent")!)!;
            Assert.Throws<SerializationException>(() => serializer.ToBinary(otherEvent)).Message
                .Should().Contain("Downstream.OtherEvent").And.Contain("Dispatch.BaseEvent")
                .And.Contain("mark the subclass with [AkkaSerializable]").And.NotContain("union");
            Assert.Throws<SerializationException>(() => serializer.Manifest(otherEvent));
            serializer.SizeHint(otherEvent).Should().Be(SerializerV2.UnknownSize);
            return;
        }

        var addressType = upstream.GetType("Dispatch.Address")!;
        var shippedType = upstream.GetType("Dispatch.Shipped`1")!.MakeGenericType(addressType);
        var shipped = Activator.CreateInstance(shippedType)!;
        var subclass = Activator.CreateInstance(downstream.GetType("Downstream.OtherAddress")!)!;
        var stops = Array.CreateInstance(addressType, 1);
        stops.SetValue(subclass, 0);
        shippedType.GetProperty(property)!.SetValue(shipped, property == "Stops" ? stops : subclass);

        Assert.Throws<SerializationException>(() => serializer.ToBinary(shipped)).Message.Should()
            .Contain("Downstream.OtherAddress").And.Contain("Dispatch.Address")
            .And.Contain("[Dispatch.Shipped<Dispatch.Address>]").And.Contain(property).And.Contain("union");
    }
}
