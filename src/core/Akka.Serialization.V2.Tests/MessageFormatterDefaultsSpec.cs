//-----------------------------------------------------------------------
// <copyright file="MessageFormatterDefaultsSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Serialization.V2.Tests.Harness;
using Akka.Util;
using FluentAssertions;
using MessagePack;
using SerializerFoundation;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Akka.Serialization.V2.Tests;

public sealed class MessageFormatterDefaultsSpec
{
    [Theory(DisplayName = "Should_WriteExactFormatterBytes_When_SerializerOrDeclaringMessageSelectsTheFormatter")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Should_WriteExactFormatterBytes_When_SerializerOrDeclaringMessageSelectsTheFormatter(bool useOverride)
    {
        var system = (ExtendedActorSystem)ActorSystem.Create("message-formatter-defaults");
        try
        {
            var message = new MessageFormatterScope(
                new FormatterValue<int>(1),
                new Dictionary<FormatterValue<int>, List<FormatterValue<int>>> { [new(2)] = [new(3)] },
                new MessageFormatterNested(new(4)),
                new FormatterValue<string>(5));

            SerializerV2 serializer = useOverride
                ? new MessageFormatterOverrideSerializer(system)
                : new MessageFormatterDefaultSerializer(system);
            object envelope = useOverride
                ? new MessageFormatterOverrideEnvelope(message)
                : new MessageFormatterDefaultEnvelope(message);

            var bytes = serializer.ToBinary(envelope);
            AssertWire(bytes, useOverride);
            serializer.SizeHint(envelope).Should().Be(bytes.Length);

            var decoded = serializer.FromBinary(bytes, serializer.Manifest(envelope));
            var decodedMessage = useOverride
                ? ((MessageFormatterOverrideEnvelope)decoded).Message
                : ((MessageFormatterDefaultEnvelope)decoded).Message;
            decodedMessage.Value.Should().Be(message.Value);
            decodedMessage.Values.Should().BeEquivalentTo(message.Values);
            decodedMessage.Nested.Should().Be(message.Nested);
            decodedMessage.Other.Should().Be(message.Other);

            if (!useOverride)
            {
                var closed = new MessageFormatterClosed<string>(new(6));
                var closedBytes = serializer.ToBinary(closed);
                closedBytes.Should().Equal(0x81, 0x01, 0x10);
                serializer.FromBinary(closedBytes, serializer.Manifest(closed)).Should().Be(closed);
            }
        }
        finally
        {
            await system.Terminate();
        }
    }

    private static void AssertWire(byte[] bytes, bool useOverride)
    {
        using var reader = new MessagePackReader(new ReadOnlySequence<byte>(bytes));
        reader.ReadMapHeader().Should().Be(1);
        reader.ReadInt32().Should().Be(1);
        reader.ReadMapHeader().Should().Be(4);
        reader.ReadInt32().Should().Be(1);
        reader.ReadInt32().Should().Be(useOverride ? 101 : 11);
        reader.ReadInt32().Should().Be(2);
        reader.ReadMapHeader().Should().Be(1);
        reader.ReadInt32().Should().Be(useOverride ? 102 : 12);
        reader.ReadArrayHeader().Should().Be(1);
        reader.ReadInt32().Should().Be(useOverride ? 103 : 13);
        reader.ReadInt32().Should().Be(3);
        reader.ReadMapHeader().Should().Be(1);
        reader.ReadInt32().Should().Be(1);
        if (useOverride)
            reader.ReadInt32().Should().Be(104);
        else
            reader.ReadString().Should().Be("4");
        reader.ReadInt32().Should().Be(4);
        reader.ReadInt32().Should().Be(15);
        reader.End.Should().BeTrue();
    }

    [Theory(DisplayName = "Should_ResolveImportedMessageFormatter_When_ConsumerChoosesFallbackOrOverride")]
    [InlineData("public", false, null)]
    [InlineData("internal", false, "AKKASG054")]
    [InlineData("internal", true, null)]
    [InlineData(null, false, "AKKASG039")]
    [InlineData(null, true, null)]
    public void Should_ResolveImportedMessageFormatter_When_ConsumerChoosesFallbackOrOverride(
        string? formatterAccessibility, bool useOverride, string? expectedDiagnostic)
    {
        var declaration = formatterAccessibility == null
            ? string.Empty
            : "[AkkaMessageFormatter<Foreign, ImportedFormatter>]";
        var source = $$"""
            using Akka.Serialization.V2;
            using MessagePack;
            using SerializerFoundation;

            namespace ImportedFormatters;

            [AkkaSerializable]
            public sealed record Foreign([property: AkkaField(1)] int Value)
            {
                [AkkaField(2)] public string Secret { internal get; init; } = "";
            }

            {{formatterAccessibility ?? "public"}} sealed class ImportedFormatter : IAkkaMessagePackFormatter<Foreign>
            {
                public void Write(ref BufferWriterWriteBuffer writer, Foreign value) => writer.WriteInt32(value.Value);
                public Foreign Read(ref MessagePackReader reader) => new(reader.ReadInt32());
                public int SizeOf(Foreign value) => MessagePackSizes.SizeOfInt32(value.Value);
            }

            [AkkaSerializable]
            {{declaration}}
            public sealed record Imported([property: AkkaField(1)] Foreign Value);
            """;

        var registration = useOverride ? "[AkkaSerializerFormatter<Foreign, ConsumerFormatter>]" : string.Empty;
        var consumer = $$"""
            using Akka.Actor;
            using Akka.Serialization.V2;
            using ImportedFormatters;
            using MessagePack;
            using SerializerFoundation;

            namespace ConsumerFormatters;

            public sealed class ConsumerFormatter : IAkkaMessagePackFormatter<Foreign>
            {
                public void Write(ref BufferWriterWriteBuffer writer, Foreign value) => writer.WriteInt32(value.Value);
                public Foreign Read(ref MessagePackReader reader) => new(reader.ReadInt32());
                public int SizeOf(Foreign value) => MessagePackSizes.SizeOfInt32(value.Value);
            }

            public interface IProtocol;

            [AkkaSerializable(Manifest = "imported")]
            public sealed record Envelope([property: AkkaField(1)] Imported Message) : IProtocol;

            [AkkaSerializer<IProtocol>("consumer", 120608)]
            {{registration}}
            public sealed partial class ConsumerSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
            }
            """;

        var reference = GeneratorTestHarness.CompileToReference(source, "ImportedFormatters");
        var result = GeneratorTestHarness.Run(consumer, reference);
        if (expectedDiagnostic != null)
        {
            var diagnostic = result.GeneratorDiagnostics.Should().ContainSingle(d => d.Severity == DiagnosticSeverity.Error).Subject;
            diagnostic.Id.Should().Be(expectedDiagnostic);
            diagnostic.GetMessage().Should().Contain(formatterAccessibility == null ? "Secret" : "ImportedFormatter")
                .And.Contain("ConsumerSerializer");
            diagnostic.Location.Should().NotBe(Location.None);
            result.GeneratedSources.Should().BeEmpty();
            return;
        }

        result.AllDiagnostics.Should().NotContain(d => d.Severity == DiagnosticSeverity.Error);
        var generated = result.GeneratedSources.Values.Should().ContainSingle().Subject;
        generated.Should().Contain(useOverride ? "new global::ConsumerFormatters.ConsumerFormatter()" : "new global::ImportedFormatters.ImportedFormatter()");
        generated.Should().NotContain("WriteForeign");
    }

    [Fact(DisplayName = "Should_InheritBaseClassMessageFormatters_When_DerivedMessageOmitsOrOverridesDefaults")]
    public async Task Should_InheritBaseClassMessageFormatters_When_DerivedMessageOmitsOrOverridesDefaults()
    {
        var system = (ExtendedActorSystem)ActorSystem.Create("inherited-message-formatter-defaults");
        try
        {
            var serializer = new InheritedMessageFormatterSerializer(system);

            var inherited = new DerivedInheritedMessage(
                new FormatterValue<int>(1),
                new SerializableSubValue(2));
            var inheritedBytes = serializer.ToBinary(inherited);
            serializer.SizeHint(inherited).Should().Be(inheritedBytes.Length);
            AssertInheritedWire(inheritedBytes, isOverride: false, expectedFirst: 11, expectedSecond: 202);
            serializer.FromBinary(inheritedBytes, serializer.Manifest(inherited)).Should().Be(inherited);

            var overridden = new DerivedOverridingMessage(
                new FormatterValue<int>(4),
                new SerializableSubValue(5));
            var overriddenBytes = serializer.ToBinary(overridden);
            serializer.SizeHint(overridden).Should().Be(overriddenBytes.Length);
            AssertInheritedWire(overriddenBytes, isOverride: true, expectedFirst: 4, expectedSecond: 205);
            serializer.FromBinary(overriddenBytes, serializer.Manifest(overridden)).Should().Be(overridden);
        }
        finally
        {
            await system.Terminate();
        }
    }

    private static void AssertInheritedWire(byte[] bytes, bool isOverride, int expectedFirst, int expectedSecond)
    {
        using var reader = new MessagePackReader(new ReadOnlySequence<byte>(bytes));
        reader.ReadMapHeader().Should().Be(2);
        reader.ReadInt32().Should().Be(1);
        if (isOverride)
            reader.ReadString().Should().Be(expectedFirst.ToString(CultureInfo.InvariantCulture));
        else
            reader.ReadInt32().Should().Be(expectedFirst);
        reader.ReadInt32().Should().Be(2);
        reader.ReadInt32().Should().Be(expectedSecond);
        reader.End.Should().BeTrue();
    }

    [Theory(DisplayName = "Should_ValidateBaseClassMessageFormatters_When_DuplicateOrCrossAssembly")]
    [InlineData("public", false, null)]
    [InlineData("internal", false, "AKKASG054")]
    [InlineData("internal", true, null)]
    public void Should_ValidateBaseClassMessageFormatters_When_DuplicateOrCrossAssembly(
        string formatterAccessibility, bool useOverride, string? expectedDiagnostic)
    {
        var source = $$"""
            using Akka.Serialization.V2;
            using MessagePack;
            using SerializerFoundation;

            namespace ImportedBaseFormatters;

            public sealed record ForeignValue(int Value);

            {{formatterAccessibility}} sealed class ImportedBaseFormatter : IAkkaMessagePackFormatter<ForeignValue>
            {
                public void Write(ref BufferWriterWriteBuffer writer, ForeignValue value) => writer.WriteInt32(value.Value);
                public ForeignValue Read(ref MessagePackReader reader) => new(reader.ReadInt32());
                public int SizeOf(ForeignValue value) => MessagePackSizes.SizeOfInt32(value.Value);
            }

            [AkkaMessageFormatter<ForeignValue, ImportedBaseFormatter>]
            public abstract class ForeignBase
            {
                [AkkaField(1)] public ForeignValue Value { get; init; } = new(0);
            }
            """;

        var registration = useOverride ? "[AkkaSerializerFormatter<ForeignValue, ConsumerOverrideFormatter>]" : string.Empty;
        var consumer = $$"""
            using Akka.Actor;
            using Akka.Serialization.V2;
            using ImportedBaseFormatters;
            using MessagePack;
            using SerializerFoundation;

            namespace ConsumerBaseFormatters;

            public sealed class ConsumerOverrideFormatter : IAkkaMessagePackFormatter<ForeignValue>
            {
                public void Write(ref BufferWriterWriteBuffer writer, ForeignValue value) => writer.WriteInt32(value.Value);
                public ForeignValue Read(ref MessagePackReader reader) => new(reader.ReadInt32());
                public int SizeOf(ForeignValue value) => MessagePackSizes.SizeOfInt32(value.Value);
            }

            public interface IProtocol;

            [AkkaSerializable(Manifest = "derived")]
            public sealed class DerivedMessage : ForeignBase, IProtocol;

            [AkkaSerializer<IProtocol>("consumer-base", 120611)]
            {{registration}}
            public sealed partial class ConsumerBaseSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
            }
            """;

        var reference = GeneratorTestHarness.CompileToReference(source, "ImportedBaseFormatters");
        var result = GeneratorTestHarness.Run(consumer, reference);
        if (expectedDiagnostic != null)
        {
            var diagnostic = result.GeneratorDiagnostics.Should().ContainSingle(d => d.Severity == DiagnosticSeverity.Error).Subject;
            diagnostic.Id.Should().Be(expectedDiagnostic);
            diagnostic.GetMessage().Should().Contain("ImportedBaseFormatter").And.Contain("ConsumerBaseSerializer");
            return;
        }

        result.AllDiagnostics.Should().NotContain(d => d.Severity == DiagnosticSeverity.Error);
        var generated = result.GeneratedSources.Values.Should().ContainSingle().Subject;
        generated.Should().Contain(useOverride ? "new global::ConsumerBaseFormatters.ConsumerOverrideFormatter()" : "new global::ImportedBaseFormatters.ImportedBaseFormatter()");
    }

    [Fact(DisplayName = "Should_ReportDuplicateFormatter_When_BaseClassDeclaresDuplicateMessageFormatters")]
    public void Should_ReportDuplicateFormatter_When_BaseClassDeclaresDuplicateMessageFormatters()
    {
        var source = """
            using Akka.Actor;
            using Akka.Serialization.V2;
            using MessagePack;
            using SerializerFoundation;

            namespace DuplicateBaseFormatters;

            public sealed record Target(int Value);

            public sealed class FormatterA : IAkkaMessagePackFormatter<Target>
            {
                public void Write(ref BufferWriterWriteBuffer writer, Target value) => writer.WriteInt32(value.Value);
                public Target Read(ref MessagePackReader reader) => new(reader.ReadInt32());
                public int SizeOf(Target value) => MessagePackSizes.SizeOfInt32(value.Value);
            }

            public sealed class FormatterB : IAkkaMessagePackFormatter<Target>
            {
                public void Write(ref BufferWriterWriteBuffer writer, Target value) => writer.WriteInt32(value.Value);
                public Target Read(ref MessagePackReader reader) => new(reader.ReadInt32());
                public int SizeOf(Target value) => MessagePackSizes.SizeOfInt32(value.Value);
            }

            [AkkaMessageFormatter<Target, FormatterA>]
            [AkkaMessageFormatter<Target, FormatterB>]
            public abstract class BaseMessage
            {
                [AkkaField(1)] public Target Value { get; init; } = new(0);
            }

            public interface IProtocol;

            [AkkaSerializable(Manifest = "derived")]
            public sealed class DerivedMessage : BaseMessage, IProtocol;

            [AkkaSerializer<IProtocol>("dup-base", 120612)]
            public sealed partial class DupBaseSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
            }
            """;

        var result = GeneratorTestHarness.Run(source);
        var diagnostic = result.GeneratorDiagnostics.Should().ContainSingle(d => d.Severity == DiagnosticSeverity.Error).Subject;
        diagnostic.Id.Should().Be("AKKASG009");
        diagnostic.GetMessage().Should().Contain("DerivedMessage").And.Contain("Target");
    }

    [Theory(DisplayName = "Should_UseOptionFormatterAtPlainFieldPosition_When_OptionTargetIsRegistered")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Should_UseOptionFormatterAtPlainFieldPosition_When_OptionTargetIsRegistered(bool useSerializerOverride)
    {
        var system = (ExtendedActorSystem)ActorSystem.Create("option-formatter-defaults");
        try
        {
            SerializerV2 serializer = useSerializerOverride
                ? new OptionFormatterOverrideSerializer(system)
                : new OptionFormatterDefaultSerializer(system);

            var present = new OptionFormatterMessage(
                Option<FormatterValue<int>>.Create(new(7)),
                [Option<FormatterValue<int>>.None, Option<FormatterValue<int>>.Create(new(8))],
                Option<FormatterValue<string>>.Create(new(9)));
            object presentEnvelope = useSerializerOverride
                ? new OptionFormatterOverrideEnvelope(present)
                : new OptionFormatterDefaultEnvelope(present);
            var presentBytes = serializer.ToBinary(presentEnvelope);
            serializer.SizeHint(presentEnvelope).Should().Be(presentBytes.Length);
            AssertOptionWire(presentBytes, useSerializerOverride, present: true);
            var decodedPresentEnvelope = serializer.FromBinary(presentBytes, serializer.Manifest(presentEnvelope));
            var decodedPresent = useSerializerOverride
                ? ((OptionFormatterOverrideEnvelope)decodedPresentEnvelope).Message
                : ((OptionFormatterDefaultEnvelope)decodedPresentEnvelope).Message;
            decodedPresent.Direct.Should().Be(present.Direct);
            decodedPresent.Items.Should().Equal(present.Items);
            decodedPresent.InnerOnly.Should().Be(present.InnerOnly);

            var absent = new OptionFormatterMessage(
                Option<FormatterValue<int>>.None,
                [Option<FormatterValue<int>>.None],
                Option<FormatterValue<string>>.None);
            object absentEnvelope = useSerializerOverride
                ? new OptionFormatterOverrideEnvelope(absent)
                : new OptionFormatterDefaultEnvelope(absent);
            var absentBytes = serializer.ToBinary(absentEnvelope);
            serializer.SizeHint(absentEnvelope).Should().Be(absentBytes.Length);
            AssertOptionWire(absentBytes, useSerializerOverride, present: false);
            var decodedAbsentEnvelope = serializer.FromBinary(absentBytes, serializer.Manifest(absentEnvelope));
            var decodedAbsent = useSerializerOverride
                ? ((OptionFormatterOverrideEnvelope)decodedAbsentEnvelope).Message
                : ((OptionFormatterDefaultEnvelope)decodedAbsentEnvelope).Message;
            decodedAbsent.Direct.Should().Be(absent.Direct);
            decodedAbsent.Items.Should().Equal(absent.Items);
            decodedAbsent.InnerOnly.Should().Be(absent.InnerOnly);

            // A sender that predates field 1 leaves it out: {1: {2: [], 3: nil}}.
            var omitted = serializer.FromBinary(Convert.FromHexString("810182029003C0"), serializer.Manifest(absentEnvelope));
            var decodedOmitted = useSerializerOverride
                ? ((OptionFormatterOverrideEnvelope)omitted).Message
                : ((OptionFormatterDefaultEnvelope)omitted).Message;
            decodedOmitted.Direct.Should().Be(Option<FormatterValue<int>>.None);
        }
        finally
        {
            await system.Terminate();
        }
    }

    private static void AssertOptionWire(byte[] bytes, bool useSerializerOverride, bool present)
    {
        using var reader = new MessagePackReader(new ReadOnlySequence<byte>(bytes));
        reader.ReadMapHeader().Should().Be(1);
        reader.ReadInt32().Should().Be(1);
        reader.ReadMapHeader().Should().Be(3);
        reader.ReadInt32().Should().Be(1);
        if (present)
        {
            reader.ReadInt32().Should().Be(useSerializerOverride ? 1007 : 107);
            reader.ReadInt32().Should().Be(2);
            reader.ReadArrayHeader().Should().Be(2);
            reader.ReadInt32().Should().Be(useSerializerOverride ? -1000 : -1);
            reader.ReadInt32().Should().Be(useSerializerOverride ? 1008 : 108);
            reader.ReadInt32().Should().Be(3);
            reader.ReadInt32().Should().Be(19);
        }
        else
        {
            reader.ReadInt32().Should().Be(useSerializerOverride ? -1000 : -1);
            reader.ReadInt32().Should().Be(2);
            reader.ReadArrayHeader().Should().Be(1);
            reader.ReadInt32().Should().Be(useSerializerOverride ? -1000 : -1);
            reader.ReadInt32().Should().Be(3);
            reader.TryReadNil().Should().BeTrue();
        }

        reader.End.Should().BeTrue();
    }

    [Fact(DisplayName = "Should_NotRequireForeignSchema_When_OptionFieldUsesOptionFormatter")]
    public void Should_NotRequireForeignSchema_When_OptionFieldUsesOptionFormatter()
    {
        var foreign = """
            using Akka.Serialization.V2;

            namespace ForeignOptionTypes;

            [AkkaSerializable]
            public sealed record ForeignPayload([property: AkkaField(1)] int Value)
            {
                [AkkaField(2)] public string Secret { internal get; init; } = "";
            }
            """;

        var consumer = """
            using Akka.Actor;
            using Akka.Serialization.V2;
            using Akka.Util;
            using ForeignOptionTypes;
            using MessagePack;
            using SerializerFoundation;

            namespace ConsumerOptionFormatters;

            public sealed class ForeignOptionFormatter : IAkkaMessagePackFormatter<Option<ForeignPayload>>
            {
                public void Write(ref BufferWriterWriteBuffer writer, Option<ForeignPayload> value)
                    => writer.WriteInt32(value.HasValue ? value.Value.Value : -1);

                public Option<ForeignPayload> Read(ref MessagePackReader reader)
                {
                    var v = reader.ReadInt32();
                    return v < 0 ? Option<ForeignPayload>.None : Option<ForeignPayload>.Create(new ForeignPayload(v));
                }

                public int SizeOf(Option<ForeignPayload> value)
                    => MessagePackSizes.SizeOfInt32(value.HasValue ? value.Value.Value : -1);
            }

            public interface IProtocol;

            [AkkaSerializable(Manifest = "msg")]
            [AkkaMessageFormatter<Option<ForeignPayload>, ForeignOptionFormatter>]
            public sealed record OptionWrapper([property: AkkaField(1)] Option<ForeignPayload> Payload) : IProtocol;

            [AkkaSerializer<IProtocol>("consumer-option", 120613)]
            public sealed partial class ConsumerOptionSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
            }
            """;

        var reference = GeneratorTestHarness.CompileToReference(foreign, "ForeignOptionTypes");
        var result = GeneratorTestHarness.Run(consumer, reference);
        result.AllDiagnostics.Should().NotContain(d => d.Severity == DiagnosticSeverity.Error);
        var generated = result.GeneratedSources.Values.Should().ContainSingle().Subject;
        generated.Should().Contain("new global::ConsumerOptionFormatters.ForeignOptionFormatter()");
        generated.Should().NotContain("WriteForeignPayload");
    }
}

internal readonly record struct FormatterValue<T>(int Value);

internal sealed class MessageOffsetFormatter<T> : IAkkaMessagePackFormatter<FormatterValue<T>>
{
    public void Write(ref BufferWriterWriteBuffer writer, FormatterValue<T> value) => writer.WriteInt32(value.Value + 10);
    public FormatterValue<T> Read(ref MessagePackReader reader) => new(reader.ReadInt32() - 10);
    public int SizeOf(FormatterValue<T> value) => MessagePackSizes.SizeOfInt32(value.Value + 10);
}

internal sealed class MessageTextFormatter<T> : IAkkaMessagePackFormatter<FormatterValue<T>>
{
    public void Write(ref BufferWriterWriteBuffer writer, FormatterValue<T> value) => writer.WriteString(value.Value.ToString(CultureInfo.InvariantCulture));
    public FormatterValue<T> Read(ref MessagePackReader reader) => new(int.Parse(reader.ReadString()!, CultureInfo.InvariantCulture));
    public int SizeOf(FormatterValue<T> value) => MessagePackSizes.SizeOfString(value.Value.ToString(CultureInfo.InvariantCulture));
}

internal sealed class MessageOverrideFormatter : IAkkaMessagePackFormatter<FormatterValue<int>>
{
    public void Write(ref BufferWriterWriteBuffer writer, FormatterValue<int> value) => writer.WriteInt32(value.Value + 100);
    public FormatterValue<int> Read(ref MessagePackReader reader) => new(reader.ReadInt32() - 100);
    public int SizeOf(FormatterValue<int> value) => MessagePackSizes.SizeOfInt32(value.Value + 100);
}

[AkkaSerializable]
[AkkaMessageFormatter<FormatterValue<int>, MessageOffsetFormatter<int>>]
[AkkaMessageFormatter<FormatterValue<string>, MessageOffsetFormatter<string>>]
internal sealed record MessageFormatterScope(
    [property: AkkaField(1)] FormatterValue<int> Value,
    [property: AkkaField(2)] Dictionary<FormatterValue<int>, List<FormatterValue<int>>> Values,
    [property: AkkaField(3)] MessageFormatterNested Nested,
    [property: AkkaField(4)] FormatterValue<string> Other);

[AkkaSerializable]
[AkkaMessageFormatter<FormatterValue<int>, MessageTextFormatter<int>>]
internal readonly record struct MessageFormatterNested([property: AkkaField(1)] FormatterValue<int> Value);

[AkkaSerializable]
[AkkaMessageFormatter<FormatterValue<string>, MessageOffsetFormatter<string>>]
internal sealed record MessageFormatterClosed<T>([property: AkkaField(1)] FormatterValue<T> Value);

internal interface IMessageFormatterDefault;

[AkkaSerializable(Manifest = "defaults")]
internal sealed record MessageFormatterDefaultEnvelope([property: AkkaField(1)] MessageFormatterScope Message) : IMessageFormatterDefault;

[AkkaSerializer<IMessageFormatterDefault>("message-defaults", 120609)]
[AkkaSerializerIncludes<MessageFormatterClosed<string>>(Manifest = "closed")]
internal sealed partial class MessageFormatterDefaultSerializer : AkkaSerializer
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}

internal interface IMessageFormatterOverride;

[AkkaSerializable(Manifest = "override")]
internal sealed record MessageFormatterOverrideEnvelope([property: AkkaField(1)] MessageFormatterScope Message) : IMessageFormatterOverride;

[AkkaSerializer<IMessageFormatterOverride>("message-override", 120610)]
[AkkaSerializerFormatter<FormatterValue<int>, MessageOverrideFormatter>]
internal sealed partial class MessageFormatterOverrideSerializer : AkkaSerializer
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}

[AkkaSerializable]
internal sealed record SerializableSubValue([property: AkkaField(1)] int Value);

internal sealed class SerializableSubValueFormatter : IAkkaMessagePackFormatter<SerializableSubValue>
{
    public void Write(ref BufferWriterWriteBuffer writer, SerializableSubValue value) => writer.WriteInt32(value.Value + 200);
    public SerializableSubValue Read(ref MessagePackReader reader) => new(reader.ReadInt32() - 200);
    public int SizeOf(SerializableSubValue value) => MessagePackSizes.SizeOfInt32(value.Value + 200);
}

internal interface IInheritedMessageFormatterProtocol;

[AkkaMessageFormatter<FormatterValue<int>, MessageOffsetFormatter<int>>]
[AkkaMessageFormatter<SerializableSubValue, SerializableSubValueFormatter>]
internal abstract class BaseWithFormatter
{
    [AkkaField(1)] public FormatterValue<int> Value { get; init; }
    [AkkaField(2)] public SerializableSubValue Sub { get; init; } = new(0);
}

#pragma warning disable AKKASG056
[AkkaSerializable(Manifest = "inherited")]
internal sealed class DerivedInheritedMessage : BaseWithFormatter, IInheritedMessageFormatterProtocol
{
    public DerivedInheritedMessage(FormatterValue<int> value, SerializableSubValue sub)
    {
        Value = value;
        Sub = sub;
    }

    public override bool Equals(object? obj) => obj is DerivedInheritedMessage other && Value == other.Value && Sub == other.Sub;
    public override int GetHashCode() => HashCode.Combine(Value, Sub);
}

[AkkaSerializable(Manifest = "overridden")]
[AkkaMessageFormatter<FormatterValue<int>, MessageTextFormatter<int>>]
internal sealed class DerivedOverridingMessage : BaseWithFormatter, IInheritedMessageFormatterProtocol
{
    public DerivedOverridingMessage(FormatterValue<int> value, SerializableSubValue sub)
    {
        Value = value;
        Sub = sub;
    }

    public override bool Equals(object? obj) => obj is DerivedOverridingMessage other && Value == other.Value && Sub == other.Sub;
    public override int GetHashCode() => HashCode.Combine(Value, Sub);
}
#pragma warning restore AKKASG056

[AkkaSerializer<IInheritedMessageFormatterProtocol>("inherited-message-defaults", 120614)]
internal sealed partial class InheritedMessageFormatterSerializer : AkkaSerializer
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}

internal sealed class OptionOffsetFormatter : IAkkaMessagePackFormatter<Option<FormatterValue<int>>>
{
    public void Write(ref BufferWriterWriteBuffer writer, Option<FormatterValue<int>> value)
        => writer.WriteInt32(value.HasValue ? value.Value.Value + 100 : -1);

    public Option<FormatterValue<int>> Read(ref MessagePackReader reader)
    {
        var raw = reader.ReadInt32();
        return raw < 0 ? Option<FormatterValue<int>>.None : Option<FormatterValue<int>>.Create(new(raw - 100));
    }

    public int SizeOf(Option<FormatterValue<int>> value)
        => MessagePackSizes.SizeOfInt32(value.HasValue ? value.Value.Value + 100 : -1);
}

internal sealed class OptionOverrideFormatter : IAkkaMessagePackFormatter<Option<FormatterValue<int>>>
{
    public void Write(ref BufferWriterWriteBuffer writer, Option<FormatterValue<int>> value)
        => writer.WriteInt32(value.HasValue ? value.Value.Value + 1000 : -1000);

    public Option<FormatterValue<int>> Read(ref MessagePackReader reader)
    {
        var raw = reader.ReadInt32();
        return raw < 0 ? Option<FormatterValue<int>>.None : Option<FormatterValue<int>>.Create(new(raw - 1000));
    }

    public int SizeOf(Option<FormatterValue<int>> value)
        => MessagePackSizes.SizeOfInt32(value.HasValue ? value.Value.Value + 1000 : -1000);
}

[AkkaSerializable]
[AkkaMessageFormatter<Option<FormatterValue<int>>, OptionOffsetFormatter>]
[AkkaMessageFormatter<FormatterValue<string>, MessageOffsetFormatter<string>>]
internal sealed record OptionFormatterMessage(
    [property: AkkaField(1)] Option<FormatterValue<int>> Direct,
    [property: AkkaField(2)] List<Option<FormatterValue<int>>> Items,
    [property: AkkaField(3)] Option<FormatterValue<string>> InnerOnly);

internal interface IOptionFormatterDefaultProtocol;

[AkkaSerializable(Manifest = "option-msg")]
internal sealed record OptionFormatterDefaultEnvelope([property: AkkaField(1)] OptionFormatterMessage Message) : IOptionFormatterDefaultProtocol;

[AkkaSerializer<IOptionFormatterDefaultProtocol>("option-defaults", 120615)]
internal sealed partial class OptionFormatterDefaultSerializer : AkkaSerializer
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}

internal interface IOptionFormatterOverrideProtocol;

[AkkaSerializable(Manifest = "option-override-msg")]
internal sealed record OptionFormatterOverrideEnvelope([property: AkkaField(1)] OptionFormatterMessage Message) : IOptionFormatterOverrideProtocol;

[AkkaSerializer<IOptionFormatterOverrideProtocol>("option-override", 120616)]
[AkkaSerializerFormatter<Option<FormatterValue<int>>, OptionOverrideFormatter>]
internal sealed partial class OptionFormatterOverrideSerializer : AkkaSerializer
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}
