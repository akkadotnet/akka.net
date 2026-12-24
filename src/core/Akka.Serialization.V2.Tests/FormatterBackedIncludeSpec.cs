//-----------------------------------------------------------------------
// <copyright file="FormatterBackedIncludeSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Serialization;
using Akka.Serialization.V2.Tests.Harness;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using MessagePack;
using SerializerFoundation;
using Xunit;

namespace Akka.Serialization.V2.Tests;

/// <summary>
/// <c>[AkkaSerializerIncludes&lt;T&gt;]</c> on a type with no <c>[AkkaSerializable]</c>, accepted when the
/// same serializer registers <c>[AkkaSerializerFormatter&lt;T, TFormatter&gt;]</c> for exactly <c>T</c>
/// (issue 9087). Covers the diagnostics, the generated dispatch at runtime, and the golden output.
/// </summary>
public sealed class FormatterBackedIncludeSpec : IAsyncLifetime
{
    private const string HintName = "OrdersFormatterSerializer.AkkaSerialization.g.cs";

    // MONEY_INCLUDE / MONEY_FORMATTER are replaced per scenario.
    private const string SourceTemplate = """
        #nullable enable
        using Akka.Actor;
        using Akka.Serialization.V2;
        using MessagePack;
        using SerializerFoundation;

        namespace FormatterBackedSample;

        public interface IOrderProtocol
        {
        }

        public sealed record Money(string Currency, long Cents);

        public sealed class MoneyFormatter : IAkkaMessagePackFormatter<Money>
        {
            public void Write(ref BufferWriterWriteBuffer writer, Money value)
            {
                writer.WriteArrayHeader(2);
                writer.WriteString(value.Currency);
                writer.WriteInt64(value.Cents);
            }

            public Money Read(ref MessagePackReader reader)
            {
                reader.ReadArrayHeader();
                return new Money(reader.ReadString() ?? string.Empty, reader.ReadInt64());
            }

            public int SizeOf(Money value) => 1 + MessagePackSizes.SizeOfString(value.Currency) + MessagePackSizes.SizeOfInt64(value.Cents);
        }

        [AkkaSerializable(Manifest = "order-v1")]
        public sealed record Order([property: AkkaField(1)] string Id) : IOrderProtocol;

        [AkkaSerializable(Manifest = "money-clash")]
        public sealed record Clash([property: AkkaField(1)] string Id) : IOrderProtocol;

        // Money has no [AkkaField] fields either, but its formatter owns its bytes, so it must not take the fieldless path.
        [AkkaSerializable(Manifest = "ping-v1", AllowEmpty = true)]
        public sealed record Ping : IOrderProtocol;

        [AkkaSerializer<IOrderProtocol>("orders-formatter", 150104)]
        MONEY_INCLUDE
        MONEY_FORMATTER
        public sealed partial class OrdersFormatterSerializer : AkkaSerializer
        {
            public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
        }
        """;

    private const string Include = "[AkkaSerializerIncludes<Money>(Manifest = \"money\")]";
    private const string Formatter = "[AkkaSerializerFormatter<Money, MoneyFormatter>]";

    private const string ObjectSourceTemplate = """
        #nullable enable
        using Akka.Actor;
        using Akka.Serialization.V2;
        using MessagePack;
        using SerializerFoundation;

        namespace ObjectTargetSample;

        public interface IProto
        {
        }

        public sealed class ObjectFormatter : IAkkaMessagePackFormatter<object>
        {
            public void Write(ref BufferWriterWriteBuffer writer, object value)
            {
                writer.WriteNil();
            }

            public object Read(ref MessagePackReader reader)
            {
                reader.Skip();
                return new object();
            }

            public int SizeOf(object value) => 1;
        }

        [AkkaSerializer<IProto>("repro", 150998)]
        OBJECT_INCLUDE
        OBJECT_FORMATTER
        public sealed partial class ReproSerializer : AkkaSerializer
        {
            public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
        }
        """;

    private const string ObjectInclude = "[AkkaSerializerIncludes<object>(Manifest = \"o\")]";
    private const string ObjectFormatter = "[AkkaSerializerFormatter<object, ObjectFormatter>]";

    private static string Build(string include, string formatter) =>
        SourceTemplate.Replace("MONEY_INCLUDE", include).Replace("MONEY_FORMATTER", formatter);

    private static string BuildObject(string include, string formatter) =>
        ObjectSourceTemplate.Replace("OBJECT_INCLUDE", include).Replace("OBJECT_FORMATTER", formatter);

    private ActorSystem _system = null!;
    private FormatterBackedOrdersSerializer _serializer = null!;

    public ValueTask InitializeAsync()
    {
        _system = ActorSystem.Create("formatter-backed-include-spec");
        _serializer = new FormatterBackedOrdersSerializer((ExtendedActorSystem)_system);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await _system.Terminate();

    // ----- diagnostics -------------------------------------------------------------------------

    [Fact(DisplayName = "Should_AcceptInclude_When_UnannotatedTypeHasFormatterAndManifest")]
    public void Should_AcceptInclude_When_UnannotatedTypeHasFormatterAndManifest()
    {
        var result = GeneratorTestHarness.Run(Build(Include, Formatter));

        result.GeneratorDiagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        result.CompileDiagnostics.Where(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning && diagnostic.Id != "CS1701")
            .Select(diagnostic => diagnostic.ToString()).Should().BeEmpty();
    }

    // The target is an unannotated class in a referenced assembly (the case the docs describe), a struct,
    // an abstract class or an interface. For the last three the generated serializer also round-trips.
    // The referenced assembly only exists as metadata, so that case is compile-only.
    [Theory(DisplayName = "Should_AcceptInclude_When_TargetIsAReferencedStructAbstractOrInterfaceType")]
    [InlineData("", "default!")]
    [InlineData("public readonly struct Target { }", "default")]
    [InlineData("public abstract class Target { } public sealed class Impl : Target { }", "new Impl()")]
    [InlineData("public interface Target { } public sealed class Impl : Target { }", "new Impl()")]
    public void Should_AcceptInclude_When_TargetIsAReferencedStructAbstractOrInterfaceType(string declaration, string created)
    {
        var referenced = declaration.Length == 0;
        var references = referenced
            ? new[] { GeneratorTestHarness.CompileToReference("namespace Pkg; public sealed class Target { }", "Pkg") }
            : Array.Empty<MetadataReference>();
        var source = $$"""
            #nullable enable
            {{(referenced ? "using Pkg;" : string.Empty)}}
            using Akka.Actor;
            using Akka.Serialization.V2;
            using MessagePack;
            using SerializerFoundation;

            namespace TargetKindSample;

            public interface IProto { }

            {{declaration}}

            public sealed class TargetFormatter : IAkkaMessagePackFormatter<Target>
            {
                public void Write(ref BufferWriterWriteBuffer writer, Target value) => writer.WriteInt32(1);

                public Target Read(ref MessagePackReader reader)
                {
                    reader.ReadInt32();
                    return {{created}};
                }

                public int SizeOf(Target value) => 1;
            }

            [AkkaSerializable(Manifest = "other")]
            public sealed record Other([property: AkkaField(1)] string Id) : IProto;

            [AkkaSerializer<IProto>("target-kinds", 150106)]
            [AkkaSerializerIncludes<Target>(Manifest = "target")]
            [AkkaSerializerFormatter<Target, TargetFormatter>]
            public sealed partial class TargetSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }
            """;

        var result = GeneratorTestHarness.Run(source, references);

        result.GeneratorDiagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        result.CompileDiagnostics.Where(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning && diagnostic.Id != "CS1701")
            .Select(diagnostic => diagnostic.ToString()).Should().BeEmpty();
        if (referenced)
            return;

        var assembly = GeneratorTestHarness.EmitAndLoad(result);
        var serializer = (AkkaSerializer)Activator.CreateInstance(assembly.GetType("TargetKindSample.TargetSerializer")!, (ExtendedActorSystem)_system)!;
        var instance = Activator.CreateInstance(assembly.GetType(created == "new Impl()" ? "TargetKindSample.Impl" : "TargetKindSample.Target")!)!;
        serializer.Manifest(instance).Should().Be("target");
        serializer.FromBinary(serializer.ToBinary(instance), "target").GetType().Should().Be(instance.GetType());
    }

    [Fact(DisplayName = "Should_ReportMissingManifest_When_FormatterBackedIncludeHasNoManifest")]
    public void Should_ReportMissingManifest_When_FormatterBackedIncludeHasNoManifest()
    {
        var diagnostics = GeneratorTestHarness.Run(Build("[AkkaSerializerIncludes<Money>]", Formatter)).AllDiagnostics;

        diagnostics.Should().ContainSingle(diagnostic => diagnostic.Id == "AKKASG006")
            .Which.Location.Should().NotBe(Location.None);
        diagnostics.Should().NotContain(diagnostic => diagnostic.Id == "AKKASG020" || diagnostic.Id == "AKKASG053");
    }

    [Fact(DisplayName = "Should_ReportAKKASG020MentioningFormatter_When_UnannotatedIncludeHasNoFormatter")]
    public void Should_ReportAKKASG020MentioningFormatter_When_UnannotatedIncludeHasNoFormatter()
    {
        var diagnostics = GeneratorTestHarness.Run(Build(Include, string.Empty)).AllDiagnostics;

        diagnostics.Should().ContainSingle(diagnostic => diagnostic.Id == "AKKASG020")
            .Which.GetMessage().Should().Contain("AkkaSerializerFormatter");
    }

    [Fact(DisplayName = "Should_StillReportAKKASG053_When_AnnotatedNonGenericIncludeSetsManifest")]
    public void Should_StillReportAKKASG053_When_AnnotatedNonGenericIncludeSetsManifest()
    {
        var source = Build("[AkkaSerializerIncludes<Order>(Manifest = \"other\")]", string.Empty);

        var diagnostics = GeneratorTestHarness.Run(source).AllDiagnostics;

        diagnostics.Should().ContainSingle(diagnostic => diagnostic.Id == "AKKASG053");
    }

    [Fact(DisplayName = "Should_ReportDuplicateManifest_When_FormatterBackedIncludeClashesWithTopLevelMessage")]
    public void Should_ReportDuplicateManifest_When_FormatterBackedIncludeClashesWithTopLevelMessage()
    {
        var source = Build("[AkkaSerializerIncludes<Money>(Manifest = \"money-clash\")]", Formatter);

        var diagnostics = GeneratorTestHarness.Run(source).AllDiagnostics;

        diagnostics.Should().ContainSingle(diagnostic => diagnostic.Id == "AKKASG012");
    }

    [Fact(DisplayName = "Should_ReportAKKASG060AtBothAttributes_When_FormatterBackedIncludeTargetsObject")]
    public void Should_ReportAKKASG060AtBothAttributes_When_FormatterBackedIncludeTargetsObject()
    {
        var result = GeneratorTestHarness.Run(BuildObject(ObjectInclude, ObjectFormatter));

        result.GeneratorDiagnostics.Where(diagnostic => diagnostic.Id == "AKKASG060").Should().HaveCount(2)
            .And.OnlyContain(diagnostic => diagnostic.Location != Location.None);
        result.GeneratedSources.Should().BeEmpty();
    }

    [Fact(DisplayName = "Should_ReportAKKASG060_When_FormatterTargetsObject")]
    public void Should_ReportAKKASG060_When_FormatterTargetsObject()
    {
        var result = GeneratorTestHarness.Run(BuildObject(string.Empty, ObjectFormatter));

        result.GeneratorDiagnostics.Should().ContainSingle(diagnostic => diagnostic.Id == "AKKASG060")
            .Which.Location.Should().NotBe(Location.None);
        result.GeneratedSources.Should().BeEmpty();
    }

    [Fact(DisplayName = "Should_ReportAKKASG060_When_IncludeTargetsObject")]
    public void Should_ReportAKKASG060_When_IncludeTargetsObject()
    {
        var result = GeneratorTestHarness.Run(BuildObject(ObjectInclude, string.Empty));

        result.GeneratorDiagnostics.Should().ContainSingle(diagnostic => diagnostic.Id == "AKKASG060")
            .Which.Location.Should().NotBe(Location.None);
        result.GeneratedSources.Should().BeEmpty();
    }

    // ----- generated golden output -------------------------------------------------------------

    [Fact(DisplayName = "Should_EmitByteIdenticalOutput_When_IncludeIsBackedByFormatter")]
    public void Should_EmitByteIdenticalOutput_When_IncludeIsBackedByFormatter()
    {
        var result = GeneratorTestHarness.Run(Build(Include, Formatter));

        result.GeneratedSources.Keys.Should().BeEquivalentTo(new[] { HintName });
        GoldenBaseline.Compare(HintName, result.GeneratedSources[HintName]).Should().BeNull();
    }

    // ----- runtime -----------------------------------------------------------------------------

    [Fact(DisplayName = "Should_ReturnIncludeManifest_When_ObjectIsFormatterBackedType")]
    public void Should_ReturnIncludeManifest_When_ObjectIsFormatterBackedType()
    {
        _serializer.Manifest(new RuntimeMoney("EUR", 1250)).Should().Be("runtime-money");
    }

    [Fact(DisplayName = "Should_WriteExactlyTheFormatterBytes_When_SerializingFormatterBackedType")]
    public void Should_WriteExactlyTheFormatterBytes_When_SerializingFormatterBackedType()
    {
        var money = new RuntimeMoney("EUR", 1250);
        var expected = new ArrayBufferWriter<byte>();
        var expectedWriter = new BufferWriterWriteBuffer(expected);
        new RuntimeMoneyFormatter().Write(ref expectedWriter, money);
        expectedWriter.Flush();

        var buffer = new ArrayBufferWriter<byte>();
        var written = _serializer.Serialize(money, buffer);

        written.Should().Be(buffer.WrittenCount);
        buffer.WrittenSpan.ToArray().Should().Equal(expected.WrittenSpan.ToArray(), "no map header wraps a formatter-backed message");
        _serializer.SizeHint(money).Should().Be(buffer.WrittenCount);
    }

    [Fact(DisplayName = "Should_RoundTrip_When_DeserializingWithStringAndUtf8Manifest")]
    public void Should_RoundTrip_When_DeserializingWithStringAndUtf8Manifest()
    {
        var money = new RuntimeMoney("USD", -42);
        var payload = new ReadOnlySequence<byte>(_serializer.ToBinary(money));

        _serializer.Deserialize(payload, "runtime-money").Should().Be(money);
        _serializer.Deserialize(payload, new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes("runtime-money"))).Should().Be(money);
    }

    [Fact(DisplayName = "Should_UseFormatterForField_When_FormatterBackedTypeIsAlsoAFieldType")]
    public void Should_UseFormatterForField_When_FormatterBackedTypeIsAlsoAFieldType()
    {
        var invoice = new RuntimeInvoice(new RuntimeMoney("GBP", 99));

        var bytes = _serializer.ToBinary(invoice);

        _serializer.Deserialize(new ReadOnlySequence<byte>(bytes), _serializer.Manifest(invoice)).Should().Be(invoice);
        _serializer.SizeHint(invoice).Should().Be(bytes.Length);
    }

    [Fact(DisplayName = "Should_RoundTripThroughFormatter_When_FormatterWritesAnEmptyMap")]
    public void Should_RoundTripThroughFormatter_When_FormatterWritesAnEmptyMap()
    {
        var stamp = new RuntimeStamp("sent");

        var bytes = _serializer.ToBinary(stamp);

        // Both a fieldless message and the formatter-backed type write an empty map.
        // Their manifests distinguish them when reading.
        _serializer.FromBinary(new byte[] { 0x80 }, "runtime-heartbeat").Should().Be(new RuntimeHeartbeat());
        bytes.Should().Equal(new byte[] { 0x80 });
        _serializer.Deserialize(new ReadOnlySequence<byte>(bytes), "runtime-stamp").Should().Be(new RuntimeStamp("from-formatter"));
        _serializer.Deserialize(new ReadOnlySequence<byte>(bytes), new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes("runtime-stamp")))
            .Should().Be(new RuntimeStamp("from-formatter"));
    }

    [Fact(DisplayName = "Should_BindFormatterBackedType_When_CreatingSerializerDetails")]
    public void Should_BindFormatterBackedType_When_CreatingSerializerDetails()
    {
        var details = FormatterBackedOrdersSerializer.CreateSerializerDetails((ExtendedActorSystem)_system);

        details.UseFor.Should().Contain(typeof(RuntimeMoney));
        details.UseFor.Should().Contain(typeof(IRuntimeOrderProtocol));
    }
}

public interface IRuntimeOrderProtocol
{
}

/// <summary>A type with no <c>[AkkaSerializable]</c>, standing in for a type the author does not own.</summary>
public sealed record RuntimeMoney(string Currency, long Cents);

public sealed class RuntimeMoneyFormatter : IAkkaMessagePackFormatter<RuntimeMoney>
{
    public void Write(ref BufferWriterWriteBuffer writer, RuntimeMoney value)
    {
        writer.WriteArrayHeader(2);
        writer.WriteString(value.Currency);
        writer.WriteInt64(value.Cents);
    }

    public RuntimeMoney Read(ref MessagePackReader reader)
    {
        reader.ReadArrayHeader();
        return new RuntimeMoney(reader.ReadString() ?? string.Empty, reader.ReadInt64());
    }

    public int SizeOf(RuntimeMoney value) =>
        1 + MessagePackSizes.SizeOfString(value.Currency) + MessagePackSizes.SizeOfInt64(value.Cents);
}

/// <summary>
/// A formatter-backed type whose formatter writes an empty map (0x80), the same bytes a fieldless message
/// has. It has a parameterless constructor, so a mistaken <c>new T()</c> read compiles and returns the
/// wrong value instead of the formatter's.
/// </summary>
public sealed record RuntimeStamp(string Name)
{
    public RuntimeStamp() : this("default-ctor")
    {
    }
}

public sealed class RuntimeStampFormatter : IAkkaMessagePackFormatter<RuntimeStamp>
{
    public void Write(ref BufferWriterWriteBuffer writer, RuntimeStamp value) => writer.WriteMapHeader(0);

    public RuntimeStamp Read(ref MessagePackReader reader)
    {
        reader.ReadMapHeader();
        return new RuntimeStamp("from-formatter");
    }

    public int SizeOf(RuntimeStamp value) => 1;
}

[AkkaSerializable(Manifest = "runtime-heartbeat", AllowEmpty = true)]
public sealed record RuntimeHeartbeat : IRuntimeOrderProtocol;

[AkkaSerializable(Manifest = "runtime-invoice")]
public sealed record RuntimeInvoice([property: AkkaField(1)] RuntimeMoney Total) : IRuntimeOrderProtocol;

[AkkaSerializer<IRuntimeOrderProtocol>("formatter-backed-orders", 150105)]
[AkkaSerializerIncludes<RuntimeMoney>(Manifest = "runtime-money")]
[AkkaSerializerFormatter<RuntimeMoney, RuntimeMoneyFormatter>]
[AkkaSerializerIncludes<RuntimeStamp>(Manifest = "runtime-stamp")]
[AkkaSerializerFormatter<RuntimeStamp, RuntimeStampFormatter>]
public sealed partial class FormatterBackedOrdersSerializer : AkkaSerializer
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}
