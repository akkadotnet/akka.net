//-----------------------------------------------------------------------
// <copyright file="CrossAssemblyBaselineSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Immutable;
using System.Linq;
using Akka.Serialization.V2.Generators;
using Akka.Serialization.V2.Tests.Harness;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Akka.Serialization.V2.Tests;

/// <summary>
/// These tests pin what <see cref="AkkaSerializerGenerator"/> does today when a serializable type
/// lives in a referenced assembly, not in the compilation that hosts the serializer. They check
/// real behavior, not ideal behavior. See design.md Decision 13.
/// </summary>
/// <remarks>
/// The harness builds a small "assembly A" from source into an in-memory
/// <see cref="MetadataReference"/>. Assembly A never runs the generator. It only supplies types.
/// The harness then builds "assembly B", which references A and runs the generator, using the
/// same base references as <see cref="AkkaSerializerGeneratorDiagnosticsSpec"/>.
/// </remarks>
public sealed class CrossAssemblyBaselineSpec
{
    [Fact(DisplayName = "Cross-assembly baseline: a nested field type declared and [AkkaSerializable] in a referenced assembly now compiles clean, its schema read straight from A's metadata")]
    public void Nested_field_type_from_referenced_assembly()
    {
        const string sourceA = """
            #nullable enable
            using Akka.Serialization.V2;

            namespace CrossAssemblyBaseline.Case1.AssemblyA;

            [AkkaSerializable]
            public sealed record Money([property: AkkaField(1)] long Cents);

            [AkkaSerializable]
            public sealed class Stamp
            {
                public Stamp(string issuer, int serial) { Issuer = issuer; Serial = serial; }
                [AkkaField(1)] public readonly string Issuer;
                [AkkaField(2)] public readonly int Serial;
            }
            """;

        const string sourceB = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;
            using CrossAssemblyBaseline.Case1.AssemblyA;

            namespace CrossAssemblyBaseline.Case1.AssemblyB;

            public interface IShop { }

            [AkkaSerializable(Manifest = "pay-v1")]
            public sealed record Pay([property: AkkaField(1)] Money Amount, [property: AkkaField(2)] Stamp Stamp) : IShop;

            [AkkaSerializer<IShop>("shop", 130001)]
            public sealed partial class ShopSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }
            """;

        var assemblyA = CompileAssemblyAToReference(sourceA, "CrossAssemblyBaseline.Case1.A");
        var (generatorDiagnostics, compileDiagnostics, generatedSource) = RunGeneratorAgainstB(sourceB, assemblyA, "CrossAssemblyBaseline.Case1.B");
        var all = generatorDiagnostics.AddRange(compileDiagnostics);

        // Why this case now compiles clean (Decision 16).
        //
        //   Assembly A (referenced)             Assembly B (this compilation)
        //   +-------------------------+         +-------------------------------+
        //   | [AkkaSerializable]      |         | [AkkaSerializable] Pay        |
        //   | record Money(...)       | <------ |   [AkkaField(1)] Money Amount |
        //   +-------------------------+ property+-------------------------------+
        //            ^ type symbol                        ^ syntax tree
        //            |                                    |
        //   Money maps to FieldKind.Object,        Pay.Amount's Object mapping names Money.
        //   with ForeignAssemblyName set to A.      messagesByType (local + closed-generic
        //                                            schemas) has no entry for it.
        //                     |                                |
        //                     +---------------+----------------+
        //                                     v
        //             ComputeMetadataSchemas (a per-compilation stage, before
        //             validation runs): resolves Money's SYMBOL from A's metadata,
        //             checks it is accessible and [AkkaSerializable], then runs it
        //             through the SAME ExtractMessageCore local types use. The
        //             result is merged into the message table Pay.Amount looks up
        //             against, so the lookup that used to miss now hits.
        //
        // Before this decision, Money was not in ANY table this compilation built from syntax,
        // so this case failed -- AKKASG007 (previously AKKASG023, a mislabel already fixed on
        // an earlier branch; see design.md Decision 16's own characterization notes). Now the
        // metadata schema fills that gap: no diagnostic fires, and ShopSerializer emits
        // WriteMoney/ReadMoney helpers built from A's metadata, byte-identical to what A's own
        // generator run would have produced for the same declaration.
        all.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        all.Should().NotContain(d => d.Id == "AKKASG007" || d.Id == "AKKASG023" || d.Id == "AKKASG039");
        generatedSource.Should().Contain("WriteMoney").And.Contain("ReadMoney");
        // A's readonly [AkkaField] fields are read from metadata like properties.
        generatedSource.Should().Contain("ReadStamp").And.Contain("Issuer").And.Contain("Serial");
    }

    [Fact(DisplayName = "Cross-assembly baseline: an interface field whose [AkkaSerializable] implementors live in a referenced assembly discovers and serializes them")]
    public void Union_members_from_referenced_assembly()
    {
        const string sourceA = """
            #nullable enable
            using Akka.Serialization.V2;

            namespace CrossAssemblyBaseline.Case2.AssemblyA;

            public interface IOrderEvent { }

            [AkkaSerializable(Manifest = "placed-v1")]
            public sealed record Placed([property: AkkaField(1)] string OrderId) : IOrderEvent;

            [AkkaSerializable(Manifest = "cancelled-v1")]
            public sealed record Cancelled([property: AkkaField(1)] string OrderId) : IOrderEvent;
            """;

        const string sourceB = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;
            using CrossAssemblyBaseline.Case2.AssemblyA;

            namespace CrossAssemblyBaseline.Case2.AssemblyB;

            public interface IOrders { }

            [AkkaSerializable(Manifest = "order-notice-v1")]
            public sealed record OrderNotice([property: AkkaField(1)] IOrderEvent Event) : IOrders;

            [AkkaSerializer<IOrders>("orders", 130002)]
            public sealed partial class OrdersSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }
            """;

        var assemblyA = CompileAssemblyAToReference(sourceA, "CrossAssemblyBaseline.Case2.A");
        var (generatorDiagnostics, compileDiagnostics, generatedSource) = RunGeneratorAgainstB(sourceB, assemblyA, "CrossAssemblyBaseline.Case2.B");
        var all = generatorDiagnostics.AddRange(compileDiagnostics);

        // Why this case now compiles clean (Decision 16).
        // The field is typed as the interface IOrderEvent, so it maps to FieldKind.Union, not
        // Unsupported, and AKKASG003 never fires. What used to fail is the SAME lookup case 1 hit: each member
        // (Placed, Cancelled) is checked against messagesByType, which held only types declared
        // here. Both live in A, so both used to fail as AKKASG015, even though both already carry
        // [AkkaSerializable] and a manifest there.
        //
        // The fix is the same metadata-schema stage case 1 uses, applied to a union member instead
        // of a nested field: ComputeMetadataSchemas resolves Placed's and Cancelled's symbols from
        // A's metadata, confirms each is accessible and [AkkaSerializable], and extracts each
        // through ExtractMessageCore -- the schema ValidateUnionField's messagesByType lookup now
        // finds. No diagnostic fires, and OrdersSerializer emits a union dispatch helper that
        // writes/reads both members exactly as it would if Placed and Cancelled were declared
        // locally.
        all.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        all.Should().NotContain(d => d.Id == "AKKASG003" || d.Id == "AKKASG015" || d.Id == "AKKASG039");
        generatedSource.Should().Contain("WritePlaced").And.Contain("WriteCancelled");
    }

    [Fact(DisplayName = "Cross-assembly baseline: a generic [AkkaSerializable] definition from a referenced assembly compiles clean and emits Wrapper<int> helpers when closed-generic-registered in B, but still fails AKKASG023 when it is not")]
    public void Generic_definition_from_referenced_assembly()
    {
        const string sourceA = """
            #nullable enable
            using Akka.Serialization.V2;

            namespace CrossAssemblyBaseline.Case3.AssemblyA;

            [AkkaSerializable]
            public sealed record Wrapper<T>(
                [property: AkkaField(1)] string Id,
                [property: AkkaField(2)] T Body);
            """;

        const string sourceBRegistered = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;
            using CrossAssemblyBaseline.Case3.AssemblyA;

            namespace CrossAssemblyBaseline.Case3.AssemblyB;

            public interface IWrap { }

            [AkkaSerializable(Manifest = "holder-v1")]
            public sealed record Holder([property: AkkaField(1)] Wrapper<int> Count) : IWrap;

            [AkkaSerializer<IWrap>("wrap", 130003)]
            [AkkaSerializerIncludes<Wrapper<int>>(Manifest = "wrap-int-v1")]
            public sealed partial class WrapSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }
            """;

        var assemblyA = CompileAssemblyAToReference(sourceA, "CrossAssemblyBaseline.Case3.A");
        var (registeredGeneratorDiagnostics, registeredCompileDiagnostics, generatedSource) =
            RunGeneratorAgainstB(sourceBRegistered, assemblyA, "CrossAssemblyBaseline.Case3.Registered");
        var registeredAll = registeredGeneratorDiagnostics.AddRange(registeredCompileDiagnostics);

        // Why registering the closed construction works.
        // [AkkaSerializerIncludes<Wrapper<int>>] reads the Wrapper<T> definition off the type symbol,
        // not off syntax. The registration step adds Wrapper<int> to messagesByType itself.
        // This avoids the gap that cases 1 and 2 hit. No errors. The generator emits the write
        // and read helpers.
        registeredAll.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        generatedSource.Should().Contain("WriteWrapperInt");
        generatedSource.Should().Contain("ReadWrapperInt");

        // Same setup as above, but with no [AkkaSerializerIncludes<Wrapper<int>>] registration.
        const string sourceBUnregistered = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;
            using CrossAssemblyBaseline.Case3.AssemblyA;

            namespace CrossAssemblyBaseline.Case3.AssemblyB;

            public interface IWrap { }

            [AkkaSerializable(Manifest = "holder-v1")]
            public sealed record Holder([property: AkkaField(1)] Wrapper<int> Count) : IWrap;

            [AkkaSerializer<IWrap>("wrap", 130004)]
            public sealed partial class WrapSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }
            """;

        var (unregisteredGeneratorDiagnostics, unregisteredCompileDiagnostics, _) =
            RunGeneratorAgainstB(sourceBUnregistered, assemblyA, "CrossAssemblyBaseline.Case3.Unregistered");
        var unregisteredAll = unregisteredGeneratorDiagnostics.AddRange(unregisteredCompileDiagnostics);

        // Without the registration, Wrapper<int> is missing from messagesByType, and it is a
        // generic construction. So this reports AKKASG023, not AKKASG007.
        unregisteredAll.Should().Contain(d =>
            d.Id == "AKKASG023" &&
            d.Severity == DiagnosticSeverity.Error &&
            d.GetMessage(null).Contains("Wrapper", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Cross-assembly baseline: registering a closed generic construction of an unreachable, non-protocol referenced-assembly definition adopts it as its own top-level message (AKKASG034 retired, Decision 18)")]
    public void Unreachable_closed_generic_registration_of_customer_envelope()
    {
        // Before Decision 18 this exact shape -- the customer's own motivating case, Envelope<T> in
        // a referenced assembly, registered for a construction that implements no protocol and is
        // reachable from no field -- was AKKASG034, and it suppressed emission of the WHOLE
        // serializer. Decision 18 retires that check: a registration on the serializer ADOPTS its
        // construction unconditionally, so Envelope<AcceptCassette> becomes CommsSerializer's own
        // top-level message, dispatched by "env-dmac", with a concrete typeof() binding of its own
        // (Envelope<T> cannot implement IComms across the assembly boundary, so the runtime binding
        // lookup needs that extra binding to route it at all).
        const string sourceA = """
            #nullable enable
            using Akka.Serialization.V2;

            namespace CrossAssemblyBaseline.Case4.AssemblyA;

            [AkkaSerializable]
            public sealed record Envelope<T>(
                [property: AkkaField(1)] T Message,
                [property: AkkaField(2)] string TraceId);
            """;

        const string sourceB = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;
            using CrossAssemblyBaseline.Case4.AssemblyA;

            namespace CrossAssemblyBaseline.Case4.AssemblyB;

            public interface IComms { }

            [AkkaSerializable(Manifest = "dmac")]
            public sealed record AcceptCassette([property: AkkaField(1)] int Layer) : IComms;

            [AkkaSerializer<IComms>("comms", 130005)]
            [AkkaSerializerIncludes<Envelope<AcceptCassette>>(Manifest = "env-dmac")]
            public sealed partial class CommsSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }
            """;

        var assemblyA = CompileAssemblyAToReference(sourceA, "CrossAssemblyBaseline.Case4.A");
        var (generatorDiagnostics, compileDiagnostics, generatedSource) = RunGeneratorAgainstB(sourceB, assemblyA, "CrossAssemblyBaseline.Case4.B");
        var all = generatorDiagnostics.AddRange(compileDiagnostics);

        all.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        generatedSource.Should().NotBeEmpty("Decision 18 adopts the construction instead of suppressing the whole serializer");
        generatedSource.Should().Contain("env-dmac");
        generatedSource.Should().Contain("typeof(global::CrossAssemblyBaseline.Case4.AssemblyA.Envelope<global::CrossAssemblyBaseline.Case4.AssemblyB.AcceptCassette>)");
    }

    [Fact(DisplayName = "Cross-assembly baseline: a generic property substituted to object, through a referenced-assembly definition and made reachable, is still recognized as an envelope payload")]
    public void Envelope_payload_on_generic_property_from_referenced_assembly()
    {
        const string sourceA = """
            #nullable enable
            using Akka.Serialization.V2;

            namespace CrossAssemblyBaseline.Case5.AssemblyA;

            [AkkaSerializable]
            public sealed record Envelope<T>(
                [property: AkkaField(1)] T Message,
                [property: AkkaField(2)] string TraceId);
            """;

        const string sourceB = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;
            using CrossAssemblyBaseline.Case5.AssemblyA;

            namespace CrossAssemblyBaseline.Case5.AssemblyB;

            public interface IComms { }

            [AkkaSerializable(Manifest = "dmac")]
            public sealed record AcceptCassette([property: AkkaField(1)] int Layer) : IComms;

            [AkkaSerializable(Manifest = "holder-v1")]
            public sealed record Holder([property: AkkaField(1)] Envelope<object> Inner) : IComms;

            [AkkaSerializer<IComms>("comms", 130006)]
            [AkkaSerializerIncludes<Envelope<object>>(Manifest = "env-any")]
            public sealed partial class CommsSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }
            """;

        var assemblyA = CompileAssemblyAToReference(sourceA, "CrossAssemblyBaseline.Case5.A");
        var (generatorDiagnostics, compileDiagnostics, generatedSource) = RunGeneratorAgainstB(sourceB, assemblyA, "CrossAssemblyBaseline.Case5.B");
        var all = generatorDiagnostics.AddRange(compileDiagnostics);

        // Why this field is an envelope payload, not AKKASG003.
        // Envelope<object>.Message is a substituted member. After substitution its static type
        // is System.Object, no matter which assembly declared the generic definition. No
        // attribute is declared anywhere. So the generator treats the field as an envelope
        // payload from the type alone. Without this, T substituted to an interface would be
        // unsupported.
        all.Should().NotContain(d => d.Id == "AKKASG003");
        all.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        generatedSource.Should().Contain("WriteEnvelopePayload");
    }

    [Fact(DisplayName = "Cross-assembly baseline: a protocol implementor declared only in a referenced assembly is now discovered by Decision 19's referenced-assembly walk, and gets a Manifest dispatch arm")]
    public void Protocol_implementor_declared_only_in_referenced_assembly()
    {
        const string sourceA = """
            #nullable enable
            using Akka.Serialization.V2;

            namespace CrossAssemblyBaseline.Case6.AssemblyA;

            public interface IOrders { }

            [AkkaSerializable(Manifest = "placed-v1")]
            public sealed record OrderPlaced([property: AkkaField(1)] string OrderId) : IOrders;
            """;

        const string sourceB = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;
            using CrossAssemblyBaseline.Case6.AssemblyA;

            namespace CrossAssemblyBaseline.Case6.AssemblyB;

            [AkkaSerializer<IOrders>("orders", 130007)]
            public sealed partial class OrdersSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }
            """;

        var assemblyA = CompileAssemblyAToReference(sourceA, "CrossAssemblyBaseline.Case6.A");
        var (generatorDiagnostics, compileDiagnostics, generatedSource) = RunGeneratorAgainstB(sourceB, assemblyA, "CrossAssemblyBaseline.Case6.B");
        var all = generatorDiagnostics.AddRange(compileDiagnostics);

        // Why this case now compiles clean, with a dispatch arm (Decision 19).
        // The generator walks every referenced assembly that itself references
        // Akka.Serialization.V2 (CrossAssemblyBaseline.Case6.A qualifies), enumerating its public
        // types from metadata and adopting every [AkkaSerializable] implementor of OrdersSerializer's
        // protocol it finds -- OrderPlaced, even though it is declared only in A. Its full schema is
        // extracted the same way a locally-named nested field's foreign type already was (Decision
        // 16's ComputeMetadataSchemas, now also seeded from this walk), so OrdersSerializer gets a
        // real WriteOrderPlaced/ReadOrderPlaced pair, a "placed-v1" Manifest dispatch arm, and a
        // typeof(OrderPlaced) binding -- byte-identical to what a local declaration would produce.
        all.Should().NotContain(d => d.Id == "AKKASG029");
        all.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        generatedSource.Should().Contain("OrderPlaced");
        generatedSource.Should().Contain("placed-v1");
        generatedSource.Should().Contain("WriteOrderPlaced").And.Contain("ReadOrderPlaced");
    }

    // ------------------------------------------------------------------------------------------
    // AKKASG039 (Decision 16): a referenced-assembly type carries [AkkaSerializable], but this
    // compilation cannot see it or one of its members. New cases, added alongside the six
    // characterization cases above rather than folded into them -- AKKASG039 did not exist before
    // this decision, so there is no "before" behavior to pin.
    // ------------------------------------------------------------------------------------------

    [Theory(DisplayName = "AKKASG039: a nested field type whose own [AkkaField] member is internal-only (no InternalsVisibleTo) fails AKKASG039 naming that member, not just the type")]
    [InlineData("""
        public sealed class Money
        {
            [AkkaField(1)]
            public long Cents { get; init; }

            [AkkaField(2)]
            public string Secret { internal get; init; } = string.Empty;
        }
        """, "accessible getter")]
    // Roslyn imports every instance field of a struct whatever its accessibility, so only the
    // accessibility check can reject this one.
    [InlineData("""
        public readonly struct Money
        {
            public Money(long cents, string secret) { Cents = cents; Secret = secret; }

            [AkkaField(1)]
            public readonly long Cents;

            [AkkaField(2)]
            internal readonly string Secret;
        }
        """, "not accessible")]
    public void Nested_field_type_with_inaccessible_property(string money, string reason)
    {
        // Money itself is public (B's own source must be able to name it at all), and so is the
        // Secret PROPERTY -- but its getter specifically is internal to A. Roslyn's metadata importer
        // still surfaces the property itself (public overall), but its getter is invisible to a
        // compilation A has not granted InternalsVisibleTo to: IPropertySymbol.GetMethod resolves to
        // null. ExtractMessageCore already treats a null getter as "no accessible getter"
        // (InvalidFieldInfo, the same path AKKASG028 uses for a local static/inaccessible property),
        // so Money's metadata schema comes back with a non-empty InvalidFields -- exactly the shape
        // ComputeMetadataSchemas treats as an accessibility failure. (A property whose OWN
        // accessibility, not just its getter's, is too low is invisible to symbol.GetMembers()
        // entirely and cannot be diagnosed this way at all -- see ComputeMetadataSchemas's own
        // comment on that Roslyn-level limit.)
        var sourceA = $$"""
            #nullable enable
            using Akka.Serialization.V2;

            namespace CrossAssemblyBaseline.Case7.AssemblyA;

            [AkkaSerializable]
            {{money}}
            """;

        const string sourceB = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;
            using CrossAssemblyBaseline.Case7.AssemblyA;

            namespace CrossAssemblyBaseline.Case7.AssemblyB;

            public interface IShop { }

            [AkkaSerializable(Manifest = "pay-v1")]
            public sealed record Pay([property: AkkaField(1)] Money Amount) : IShop;

            [AkkaSerializer<IShop>("shop", 130008)]
            public sealed partial class ShopSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }
            """;

        var assemblyA = CompileAssemblyAToReference(sourceA, "CrossAssemblyBaseline.Case7.A");
        var (generatorDiagnostics, compileDiagnostics, generatedSource) = RunGeneratorAgainstB(sourceB, assemblyA, "CrossAssemblyBaseline.Case7.B");
        var all = generatorDiagnostics.AddRange(compileDiagnostics);

        all.Should().NotContain(d => d.Id == "AKKASG007");
        all.Should().Contain(d =>
            d.Id == "AKKASG039" &&
            d.Severity == DiagnosticSeverity.Error &&
            d.GetMessage(null).Contains("Amount", StringComparison.Ordinal) &&
            d.GetMessage(null).Contains("Money", StringComparison.Ordinal) &&
            d.GetMessage(null).Contains("CrossAssemblyBaseline.Case7.A", StringComparison.Ordinal) &&
            d.GetMessage(null).Contains("Secret", StringComparison.Ordinal) &&
            d.GetMessage(null).Contains(reason, StringComparison.Ordinal) &&
            d.GetMessage(null).Contains("ShopSerializer", StringComparison.Ordinal));
        generatedSource.Should().BeEmpty("AKKASG039 is an error, so the pipeline skips AddSource for ShopSerializer");
    }

    [Theory(DisplayName = "Cross-assembly baseline: a protected internal [AkkaField] member on a base class in a referenced assembly is serialized only with InternalsVisibleTo, else AKKASG028")]
    [InlineData(true)]
    [InlineData(false)]
    public void Inherited_protected_internal_member_needs_InternalsVisibleTo(bool visible)
    {
        // Roslyn does not import a plain internal member without InternalsVisibleTo at all, so use a
        // protected internal one: always imported, but reachable from generated code only with InternalsVisibleTo.
        var sourceA = $$"""
            using Akka.Serialization.V2;
            {{(visible ? "[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"AkkaSerializationGeneratorHarness\")]" : "")}}
            namespace InternalCross.AssemblyA;
            public abstract class InternalBase { [AkkaField(1)] protected internal int Hidden { get; set; } }
            """;
        const string sourceB = """
            #nullable enable
            using Akka.Serialization.V2;
            using InternalCross.AssemblyA;
            namespace InternalCross.AssemblyB;
            public interface IProto { }
            [AkkaSerializable(Manifest = "internal")] public sealed class Derived : InternalBase, IProto { [AkkaField(2)] public int B { get; set; } }
            [AkkaSerializer<IProto>("internal", 130213)]
            public sealed partial class InternalSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }
            """;

        var (generatorDiagnostics, compileDiagnostics, generatedSource) = RunGeneratorAgainstB(
            sourceB, CompileAssemblyAToReference(sourceA, "InternalCross.A"), "InternalCross.B");

        generatorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id).Should().Equal(visible ? Array.Empty<string>() : new[] { "AKKASG028" });
        if (visible)
            compileDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        generatedSource.Contains("Hidden", StringComparison.Ordinal).Should().Be(visible);
    }

    [Fact(DisplayName = "Cross-assembly baseline: an internal implementor in a referenced assembly is not discovered, and the public one still is")]
    public void Internal_implementor_in_referenced_assembly_is_not_discovered()
    {
        // The referenced-assembly walk reads A's PUBLIC type table only: an internal type can never
        // be named by B's generated code, so it can never be a union member there. Discovery picks
        // up the public Placed and silently leaves the internal Cancelled out -- a Cancelled value
        // reaching this field fails at write time, the same as any type the build cannot see.
        // AKKASG048 cannot catch it either: that check covers implementors declared in THIS
        // compilation only.
        const string sourceA = """
            #nullable enable
            using Akka.Serialization.V2;

            namespace CrossAssemblyBaseline.Case8.AssemblyA;

            public interface IOrderEvent { }

            [AkkaSerializable(Manifest = "placed-v1")]
            public sealed record Placed([property: AkkaField(1)] string OrderId) : IOrderEvent;

            [AkkaSerializable(Manifest = "cancelled-v1")]
            internal sealed record Cancelled([property: AkkaField(1)] string OrderId) : IOrderEvent;
            """;

        const string sourceB = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;
            using CrossAssemblyBaseline.Case8.AssemblyA;

            namespace CrossAssemblyBaseline.Case8.AssemblyB;

            public interface IOrders { }

            [AkkaSerializable(Manifest = "order-notice-v1")]
            public sealed record OrderNotice([property: AkkaField(1)] IOrderEvent Event) : IOrders;

            [AkkaSerializer<IOrders>("orders", 130009)]
            public sealed partial class OrdersSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }
            """;

        var assemblyA = CompileAssemblyAToReference(sourceA, "CrossAssemblyBaseline.Case8.A");
        var (generatorDiagnostics, compileDiagnostics, generatedSource) = RunGeneratorAgainstB(sourceB, assemblyA, "CrossAssemblyBaseline.Case8.B");
        var all = generatorDiagnostics.AddRange(compileDiagnostics);

        all.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        generatedSource.Should().Contain("WritePlaced").And.NotContain("Cancelled");
    }

    [Fact(DisplayName = "Cross-assembly baseline: a nested referenced-assembly type whose interface field has only an internal implementor fails AKKASG019")]
    public void Nested_union_with_only_internal_implementor_reports_AKKASG019()
    {
        // Money is public and nested in Pay. Its own field, Location, is typed as the public
        // interface IAddressKind, whose only implementor, SecretAddress, is internal to A. The
        // referenced-assembly walk sees only A's public types, so Money's union has no members at
        // all and fails AKKASG019, which stops emission for ShopSerializer. The diagnostic belongs
        // to Money's field in A's metadata, so it carries no source location in B.
        const string sourceA = """
            #nullable enable
            using Akka.Serialization.V2;

            namespace CrossAssemblyBaseline.Case9.AssemblyA;

            public interface IAddressKind { }

            [AkkaSerializable(Manifest = "secret-address-v1")]
            internal sealed record SecretAddress([property: AkkaField(1)] string Street) : IAddressKind;

            [AkkaSerializable]
            public sealed record Money([property: AkkaField(1)] long Cents, [property: AkkaField(2)] IAddressKind Location);
            """;

        const string sourceB = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;
            using CrossAssemblyBaseline.Case9.AssemblyA;

            namespace CrossAssemblyBaseline.Case9.AssemblyB;

            public interface IShop { }

            [AkkaSerializable(Manifest = "pay-v1")]
            public sealed record Pay([property: AkkaField(1)] Money Amount) : IShop;

            [AkkaSerializer<IShop>("shop", 130010)]
            public sealed partial class ShopSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }
            """;

        var assemblyA = CompileAssemblyAToReference(sourceA, "CrossAssemblyBaseline.Case9.A");
        var (generatorDiagnostics, compileDiagnostics, generatedSource) = RunGeneratorAgainstB(sourceB, assemblyA, "CrossAssemblyBaseline.Case9.B");
        var all = generatorDiagnostics.AddRange(compileDiagnostics);

        all.Should().Contain(d =>
            d.Id == "AKKASG019" &&
            d.Severity == DiagnosticSeverity.Error &&
            d.GetMessage(null).Contains("Location", StringComparison.Ordinal) &&
            d.GetMessage(null).Contains("IAddressKind", StringComparison.Ordinal));
        generatedSource.Should().BeEmpty("AKKASG019 is an error, so the pipeline skips AddSource for ShopSerializer");
    }

    // ------------------------------------------------------------------------------------------
    // AKKASG058: an internal [AkkaField] member of a public type is not imported into another
    // assembly at all, so a serializer generated there leaves it out with nothing to report. The
    // type's own assembly warns instead.
    // ------------------------------------------------------------------------------------------

    private const string AddressWithInternalZip = """
        #nullable enable
        using Akka.Serialization.V2;
        {0}
        namespace InternalZip.AssemblyA;
        [AkkaSerializable]
        public sealed class Address
        {
            [AkkaField(1)] public string City { get; init; } = "";
            [AkkaField(2)] internal string Zip { get; init; } = "";
        }
        """;

    [Theory(DisplayName = "Should_LeaveTheInternalMemberOutUnlessGrantedInternalsVisibleTo_When_AnotherAssemblyNestsThePublicType")]
    [InlineData(false)]
    [InlineData(true)]
    public void Should_LeaveTheInternalMemberOutUnlessGrantedInternalsVisibleTo_When_AnotherAssemblyNestsThePublicType(bool visible)
    {
        // The documented limitation AKKASG058 exists for: B gets no diagnostic of its own.
        var sourceA = AddressWithInternalZip.Replace("{0}",
            visible ? "[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"AkkaSerializationGeneratorHarness\")]" : string.Empty);
        const string sourceB = """
            #nullable enable
            using Akka.Serialization.V2;
            using InternalZip.AssemblyA;
            namespace InternalZip.AssemblyB;
            public interface IShop { }
            [AkkaSerializable(Manifest = "ship-v1")]
            public sealed record Ship([property: AkkaField(1)] Address To) : IShop;
            [AkkaSerializer<IShop>("ship", 130214)]
            public sealed partial class ShipSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }
            """;

        var (generatorDiagnostics, compileDiagnostics, generatedSource) = RunGeneratorAgainstB(
            sourceB, CompileAssemblyAToReference(sourceA, "InternalZip.A"), "InternalZip.B");

        generatorDiagnostics.Should().BeEmpty();
        compileDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var writeAddress = generatedSource.Substring(generatedSource.IndexOf("private void WriteAddress_", StringComparison.Ordinal));
        writeAddress.Should().Contain(visible ? "writer.WriteMapHeader(2);" : "writer.WriteMapHeader(1);");
        writeAddress.Substring(0, writeAddress.IndexOf("\n    }", StringComparison.Ordinal)).Contains("message.Zip", StringComparison.Ordinal)
            .Should().Be(visible);
    }

    [Theory(DisplayName = "Should_WarnAtTheMember_When_APublicSerializableTypeHasAFieldMemberOtherAssembliesCannotRead")]
    [InlineData("[AkkaField(2)] internal string Zip { get; init; } = \"\";", "is internal")]
    [InlineData("[AkkaField(2)] internal string Zip = \"\";", "is internal")]
    [InlineData("[AkkaField(2)] protected internal string Zip { get; init; } = \"\";", "is protected internal")]
    [InlineData("[AkkaField(2)] public string Zip { internal get; init; } = \"\";", "has an internal getter")]
    public void Should_WarnAtTheMember_When_APublicSerializableTypeHasAFieldMemberOtherAssembliesCannotRead(string zip, string reason)
    {
        var result = GeneratorTestHarness.Run($$"""
            #nullable enable
            using Akka.Serialization.V2;
            namespace InternalZip.Owner;
            [AkkaSerializable]
            public sealed class Address
            {
                [AkkaField(1)] public string City { get; init; } = "";
                {{zip}}
            }
            """);

        var warning = result.GeneratorDiagnostics.Should().ContainSingle().Which;
        warning.Id.Should().Be("AKKASG058");
        warning.Severity.Should().Be(DiagnosticSeverity.Warning);
        warning.GetMessage().Should().Be(
            $"Member 'Zip' of public [AkkaSerializable] type 'InternalZip.Owner.Address' {reason}, so a serializer generated in another assembly cannot read it. " +
            "Such a serializer leaves an internal member out of the bytes without an error. Make the member public, or suppress this warning " +
            "if 'InternalZip.Owner.Address' is only serialized by this assembly or by assemblies it grants [InternalsVisibleTo].");
        warning.Location.SourceTree!.ToString().Substring(warning.Location.SourceSpan.Start).Should().StartWith("Zip");
    }

    [Fact(DisplayName = "Should_WarnForEachPublicDerivedType_When_AnInternalFieldMemberIsInheritedFromABaseInTheSameAssembly")]
    public void Should_WarnForEachPublicDerivedType_When_AnInternalFieldMemberIsInheritedFromABaseInTheSameAssembly()
    {
        var result = GeneratorTestHarness.Run("""
            #nullable enable
            using Akka.Serialization.V2;
            namespace InternalZip.Inherited;
            public abstract class Located { [AkkaField(1)] internal string Zip { get; init; } = ""; }
            [AkkaSerializable] public sealed class Home : Located { [AkkaField(2)] public int Rooms { get; init; } }
            [AkkaSerializable] internal sealed class Depot : Located { [AkkaField(2)] public int Docks { get; init; } }
            """);

        result.GeneratorDiagnostics.Where(d => d.Id == "AKKASG058").Select(d => d.GetMessage())
            .Should().ContainSingle().Which.Should().Contain("'Zip' of public [AkkaSerializable] type 'InternalZip.Inherited.Home'");
    }

    [Theory(DisplayName = "Should_NotWarn_When_OtherAssembliesCannotNameTheTypeOrCanReadEveryMember")]
    [InlineData("internal sealed class Address { [AkkaField(1)] internal string Zip { get; init; } = \"\"; }")]
    [InlineData("internal static class Outer { [AkkaSerializable] public sealed class Address { [AkkaField(1)] internal string Zip { get; init; } = \"\"; } }")]
    [InlineData("public sealed class Address { [AkkaField(1)] public string Zip { get; init; } = \"\"; [AkkaField(2)] public int Number; }")]
    [InlineData("public sealed record Address([property: AkkaField(1)] string Zip);")]
    public void Should_NotWarn_When_OtherAssembliesCannotNameTheTypeOrCanReadEveryMember(string declaration)
    {
        var attribute = declaration.StartsWith("internal static", StringComparison.Ordinal) ? string.Empty : "[AkkaSerializable]\n";
        var result = GeneratorTestHarness.Run($$"""
            #nullable enable
            using Akka.Serialization.V2;
            namespace InternalZip.Quiet;
            {{attribute}}{{declaration}}
            """);

        result.GeneratorDiagnostics.Should().NotContain(d => d.Id == "AKKASG058");
    }

    // Delegates to the shared harness (Harness/GeneratorTestHarness.cs), which builds the base
    // metadata reference set once per process instead of once per test.
    private static MetadataReference CompileAssemblyAToReference(string source, string assemblyName)
    {
        return GeneratorTestHarness.CompileToReference(source, assemblyName);
    }

    private static (ImmutableArray<Diagnostic> GeneratorDiagnostics, ImmutableArray<Diagnostic> CompileDiagnostics, string GeneratedSource) RunGeneratorAgainstB(
        string sourceB, MetadataReference assemblyAReference, string assemblyName)
    {
        // assemblyName previously named the "B" compilation itself, purely for debugging -- it
        // never appears in any assertion (only assembly A's name, baked into assemblyAReference by
        // CompileAssemblyAToReference above, does). The harness names every compilation it builds
        // uniformly, so assemblyName is unused here now.
        _ = assemblyName;

        var result = GeneratorTestHarness.Run(sourceB, assemblyAReference);
        var generatedSource = string.Join(Environment.NewLine, result.RunResult.GeneratedTrees.Select(tree => tree.ToString()));
        return (result.GeneratorDiagnostics, result.CompileDiagnostics, generatedSource);
    }
}
