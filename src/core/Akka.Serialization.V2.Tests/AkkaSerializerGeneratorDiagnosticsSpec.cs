//-----------------------------------------------------------------------
// <copyright file="AkkaSerializerGeneratorDiagnosticsSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Immutable;
using System.Linq;
using Akka.Serialization.V2.Tests.Harness;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Akka.Serialization.V2.Tests;

public sealed class AkkaSerializerGeneratorDiagnosticsSpec
{
    [Fact(DisplayName = "Generator should fail compilation when nested value object lacks serialization definition")]
    public void Generator_should_fail_compilation_when_nested_value_object_lacks_serialization_definition()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 120501)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            public sealed record Outer([property: AkkaField(1)] Inner Inner) : IProtocol;

            public sealed record Inner([property: AkkaField(1)] string Value);
            """;

        var diagnostics = RunGenerator(source);

        var diagnostic = diagnostics.FirstOrDefault(diagnostic =>
            diagnostic.Id == "AKKASG007" &&
            diagnostic.Severity == DiagnosticSeverity.Error &&
            diagnostic.GetMessage(null).Contains("must be annotated with [AkkaSerializable]", StringComparison.Ordinal));

        diagnostic.Should().NotBeNull();
    }

    [Fact(DisplayName = "Generator should fail compilation when deep nested value object lacks serialization definition")]
    public void Generator_should_fail_compilation_when_deep_nested_value_object_lacks_serialization_definition()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 120502)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            public sealed record Outer([property: AkkaField(1)] Middle Middle) : IProtocol;

            [AkkaSerializable]
            public sealed record Middle([property: AkkaField(1)] Inner Inner);

            public sealed record Inner([property: AkkaField(1)] string Value);
            """;

        var diagnostics = RunGenerator(source);

        var diagnostic = diagnostics.FirstOrDefault(diagnostic =>
            diagnostic.Id == "AKKASG007" &&
            diagnostic.Severity == DiagnosticSeverity.Error &&
            diagnostic.GetMessage(null).Contains("must be annotated with [AkkaSerializable]", StringComparison.Ordinal));

        diagnostic.Should().NotBeNull();
    }

    // "Generator should report AKKASG008 when a registered formatter does not implement
    // IAkkaMessagePackFormatter<T>" was deleted here: with AkkaSerializerFormatterAttribute<TTarget,
    // TFormatter> constrained `where TFormatter : IAkkaMessagePackFormatter<TTarget>`, a formatter
    // that does not implement the interface for the target type is now a compile-time error
    // (CS0311) at the attribute usage site -- [AkkaSerializerFormatter<Foreign, NotAFormatter>]
    // cannot compile, so the generator diagnostic this test asserted on can never fire.

    [Fact(DisplayName = "Generator should report AKKASG008 when a registered formatter is abstract")]
    public void Generator_should_report_AKKASG008_when_formatter_is_abstract()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;
            using MessagePack;
            using SerializerFoundation;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            public sealed record Foreign(string Value);

            public abstract class AbstractFormatter : IAkkaMessagePackFormatter<Foreign>
            {
                public abstract void Write(ref BufferWriterWriteBuffer writer, Foreign value);
                public abstract Foreign Read(ref MessagePackReader reader);
                public abstract int SizeOf(Foreign value);
            }

            [AkkaSerializer<IProtocol>("sample", 120602)]
            [AkkaSerializerFormatter<Foreign, AbstractFormatter>]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            public sealed record Outer([property: AkkaField(1)] Foreign Value) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().Contain(diagnostic => diagnostic.Id == "AKKASG008" && diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Theory(DisplayName = "Should_ReportAKKASG009_When_OneScopeDeclaresMultipleFormattersForAnExactTarget")]
    [InlineData("AkkaSerializerFormatter")]
    [InlineData("AkkaMessageFormatter")]
    public void Should_ReportAKKASG009_When_OneScopeDeclaresMultipleFormattersForAnExactTarget(string attribute)
    {
        var registrations = $"[{attribute}<Foreign, FirstFormatter>] [{attribute}<Foreign, SecondFormatter>]";
        var source = $$"""
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;
            using MessagePack;
            using SerializerFoundation;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            public sealed record Foreign(string Value);

            public sealed class FirstFormatter : IAkkaMessagePackFormatter<Foreign>
            {
                public void Write(ref BufferWriterWriteBuffer writer, Foreign value) => writer.WriteString(value.Value);
                public Foreign Read(ref MessagePackReader reader) => new Foreign(reader.ReadString() ?? string.Empty);
                public int SizeOf(Foreign value) => Akka.Serialization.SerializerV2.UnknownSize;
            }

            public sealed class SecondFormatter : IAkkaMessagePackFormatter<Foreign>
            {
                public void Write(ref BufferWriterWriteBuffer writer, Foreign value) => writer.WriteString(value.Value);
                public Foreign Read(ref MessagePackReader reader) => new Foreign(reader.ReadString() ?? string.Empty);
                public int SizeOf(Foreign value) => Akka.Serialization.SerializerV2.UnknownSize;
            }

            [AkkaSerializer<IProtocol>("sample", 120603)]
            {{(attribute == "AkkaSerializerFormatter" ? registrations : string.Empty)}}
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            {{(attribute == "AkkaMessageFormatter" ? registrations : string.Empty)}}
            public sealed record Outer([property: AkkaField(1)] Foreign Value) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().ContainSingle(diagnostic => diagnostic.Id == "AKKASG009" && diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Fact(DisplayName = "Generator should report AKKASG010 when a registered formatter has no usable constructor")]
    public void Generator_should_report_AKKASG010_when_formatter_has_no_usable_constructor()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;
            using MessagePack;
            using SerializerFoundation;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            public sealed record Foreign(string Value);

            public sealed class NoUsableCtorFormatter : IAkkaMessagePackFormatter<Foreign>
            {
                public NoUsableCtorFormatter(string unused)
                {
                }

                public void Write(ref BufferWriterWriteBuffer writer, Foreign value) => writer.WriteString(value.Value);
                public Foreign Read(ref MessagePackReader reader) => new Foreign(reader.ReadString() ?? string.Empty);
                public int SizeOf(Foreign value) => Akka.Serialization.SerializerV2.UnknownSize;
            }

            [AkkaSerializer<IProtocol>("sample", 120604)]
            [AkkaSerializerFormatter<Foreign, NoUsableCtorFormatter>]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            public sealed record Outer([property: AkkaField(1)] Foreign Value) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().Contain(diagnostic => diagnostic.Id == "AKKASG010" && diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Fact(DisplayName = "Generator should not report AKKASG007 and should succeed when a formatter is registered for a previously-unsupported nested foreign type")]
    public void Generator_should_succeed_when_formatter_registered_for_foreign_nested_type()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;
            using MessagePack;
            using SerializerFoundation;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            public sealed record Foreign(string Value);

            public sealed class ForeignFormatter : IAkkaMessagePackFormatter<Foreign>
            {
                public void Write(ref BufferWriterWriteBuffer writer, Foreign value) => writer.WriteString(value.Value);
                public Foreign Read(ref MessagePackReader reader) => new Foreign(reader.ReadString() ?? string.Empty);
                public int SizeOf(Foreign value) => Akka.Serialization.SerializerV2.UnknownSize;
            }

            [AkkaSerializer<IProtocol>("sample", 120605)]
            [AkkaSerializerFormatter<Foreign, ForeignFormatter>]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            public sealed record Outer([property: AkkaField(1)] Foreign Value) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().NotContain(diagnostic => diagnostic.Id == "AKKASG007");
        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Theory(DisplayName = "Should_ReportAKKASG011_When_FormatterTargetIsNotSupported")]
    [InlineData("int[]")]
    [InlineData("System.Nullable<int>")]
    [InlineData("object")]
    [InlineData("object", "[AkkaSerializerIncludes<object>(Manifest = \"object\")]")]
    [InlineData("object", "", "[AkkaMessageFormatter<object, UnsupportedFormatter>]")]
    public void Should_ReportAKKASG011_When_FormatterTargetIsNotSupported(string target, string include = "",
        string? messageFormatter = null)
    {
        var source = $$"""
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;
            using MessagePack;
            using SerializerFoundation;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            public sealed class UnsupportedFormatter : IAkkaMessagePackFormatter<{{target}}>
            {
                public void Write(ref BufferWriterWriteBuffer writer, {{target}} value) => writer.WriteNil();
                public {{target}} Read(ref MessagePackReader reader) => default;
                public int SizeOf({{target}} value) => 1;
            }

            [AkkaSerializer<IProtocol>("sample", 120606)]
            {{include}}
            {{(messageFormatter is null ? $"[AkkaSerializerFormatter<{target}, UnsupportedFormatter>]" : "")}}
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            {{messageFormatter}}
            public sealed record Outer([property: AkkaField(1)] string Value) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().Contain(diagnostic => diagnostic.Id == "AKKASG011" && diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Fact(DisplayName = "Should_CompileGeneratedCode_When_AFormatterTargetsAClosedCollection")]
    public void Should_CompileGeneratedCode_When_AFormatterTargetsAClosedCollection()
    {
        const string source = """
            #nullable enable
            using System.Collections.Generic;
            using Akka.Actor;
            using Akka.Serialization.V2;
            using MessagePack;
            using SerializerFoundation;

            namespace DiagnosticSample;

            public interface IProtocol;

            public sealed class @event;
            public sealed class Holder<T>
            {
                public sealed class Item;
            }

            [AkkaSerializer<IProtocol>("sample", 120607)]
            [AkkaSerializerFormatter<List<Holder<@event>.Item>, SampleSerializer.ListFormatter<Holder<@event>.Item>>]
            [AkkaSerializerFormatter<List<Holder<int>.Item>, SampleSerializer.ListFormatter<Holder<int>.Item>>]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);

                private sealed class ListFormatter<T> : IAkkaMessagePackFormatter<List<T>>
                {
                    public void Write(ref BufferWriterWriteBuffer writer, List<T> value) => writer.WriteInt32(value.Count);
                    public List<T> Read(ref MessagePackReader reader) => new List<T>(reader.ReadInt32());
                    public int SizeOf(List<T> value) => Akka.Serialization.SerializerV2.UnknownSize;
                }
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            public sealed record Outer(
                [property: AkkaField(1)] List<Holder<@event>.Item> Value,
                [property: AkkaField(2)] List<Holder<int>.Item> Other) : IProtocol;
            """;

        var result = GeneratorTestHarness.Run(source);

        result.AllDiagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        result.GeneratedSources.Values.Should().ContainSingle().Subject.Should()
            .Contain("new global::DiagnosticSample.SampleSerializer.ListFormatter<global::DiagnosticSample.Holder<global::DiagnosticSample.@event>.Item>()")
            .And.Contain("new global::DiagnosticSample.SampleSerializer.ListFormatter<global::DiagnosticSample.Holder<int>.Item>()");
    }

    [Fact(DisplayName = "Should_CompileGeneratedCode_When_AFormatterIsNestedInAGenericType")]
    public void Should_CompileGeneratedCode_When_AFormatterIsNestedInAGenericType()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;
            using MessagePack;
            using SerializerFoundation;

            namespace DiagnosticSample;

            public interface IProtocol;

            public readonly record struct Sku(string Value);

            public static class Formatters<T>
            {
                public sealed class Closed : IAkkaMessagePackFormatter<Sku>
                {
                    public void Write(ref BufferWriterWriteBuffer writer, Sku value) => writer.WriteString(value.Value);
                    public Sku Read(ref MessagePackReader reader) => new Sku(reader.ReadString() ?? string.Empty);
                    public int SizeOf(Sku value) => Akka.Serialization.SerializerV2.UnknownSize;
                }
            }

            [AkkaSerializer<IProtocol>("sample", 120882)]
            [AkkaSerializerFormatter<Sku, Formatters<Sku>.Closed>]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            public sealed record Outer([property: AkkaField(1)] Sku Value) : IProtocol;
            """;

        var result = GeneratorTestHarness.Run(source);

        result.AllDiagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        result.GeneratedSources.Values.Should().ContainSingle().Subject.Should()
            .Contain("global::DiagnosticSample.Formatters<global::DiagnosticSample.Sku>.Closed")
            .And.Contain("new global::DiagnosticSample.Formatters<global::DiagnosticSample.Sku>.Closed()");
    }

    [Fact(DisplayName = "Generator should report AKKASG003 when a generic field type shares its name with a non-generic formatter target")]
    public void Generator_should_report_AKKASG003_when_generic_field_type_shares_name_with_formatter_target()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;
            using MessagePack;
            using SerializerFoundation;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            public sealed class Result
            {
            }

            public sealed class Result<T>
            {
            }

            public sealed class ResultFormatter : IAkkaMessagePackFormatter<Result>
            {
                public void Write(ref BufferWriterWriteBuffer writer, Result value) => writer.WriteNil();
                public Result Read(ref MessagePackReader reader) { if (!reader.TryReadNil()) throw new MessagePackSerializationException("Expected nil."); return new Result(); }
                public int SizeOf(Result value) => Akka.Serialization.SerializerV2.UnknownSize;
            }

            [AkkaSerializer<IProtocol>("sample", 120608)]
            [AkkaSerializerFormatter<Result, ResultFormatter>]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            public sealed record Outer([property: AkkaField(1)] Result<int> Value) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        // The Result<int> field must NOT match the formatter registered for the non-generic
        // Result (formatter matching is on the arity-less type name): it stays unsupported and
        // fails with AKKASG003 instead of emitting ill-typed formatter code (CS1503).
        diagnostics.Should().Contain(diagnostic => diagnostic.Id == "AKKASG003" && diagnostic.Severity == DiagnosticSeverity.Error);
        diagnostics.Should().NotContain(diagnostic => diagnostic.Id == "CS1503");
    }

    // "Generator should report AKKASG011 when a formatter target argument is null" was deleted
    // here: TTarget is now a generic type argument of AkkaSerializerFormatterAttribute<TTarget,
    // TFormatter>, and a type argument can never be null -- there is no syntax to write "no type"
    // where a type argument is expected, so [AkkaSerializerFormatter<null, ...>] cannot even be
    // written, let alone compile. AKKASG011's former null-target check is unreachable and was
    // removed from ExtractFormatters along with it.

    [Fact(DisplayName = "Generator should still report AKKASG004 for a fieldless message that does not opt into AllowEmpty")]
    public void Generator_should_report_AKKASG004_for_fieldless_message_without_AllowEmpty()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 120701)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "heartbeat-v1")]
            public sealed record ArteryHeartbeatRepro : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        // The AllowEmpty opt-in exists specifically so this guardrail can stay strict by default:
        // a fieldless type is almost always a forgotten [AkkaField], so AKKASG004 must still fire
        // unless the author deliberately opts in.
        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "AKKASG004" &&
            diagnostic.Severity == DiagnosticSeverity.Error &&
            diagnostic.GetMessage(null).Contains("AllowEmpty", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Generator should not report AKKASG004 and should compile cleanly when a fieldless message opts into AllowEmpty")]
    public void Generator_should_not_report_AKKASG004_when_fieldless_message_opts_into_AllowEmpty()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 120703)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "heartbeat-v1", AllowEmpty = true)]
            public sealed record ArteryHeartbeatRepro : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().NotContain(diagnostic => diagnostic.Id == "AKKASG004");
        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Fact(DisplayName = "Generator should not emit CS1503 for a required [AkkaSerializable] struct nested field")]
    public void Generator_should_not_emit_CS1503_for_required_struct_nested_field()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 120702)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            public sealed record Outer([property: AkkaField(1)] Inner InnerValue) : IProtocol;

            [AkkaSerializable]
            public readonly record struct Inner([property: AkkaField(1)] string Value);
            """;

        var diagnostics = RunGenerator(source);

        // IsReferenceLike used to return true unconditionally for FieldKind.Object, generating an
        // `Inner?`-vs-`Inner` mismatch (CS1503) for a value-type nested message used as a required
        // field. It must now thread the annotated type's is-value-type through, exactly like the
        // formatter escape hatch already does for FieldKind.Formatted.
        diagnostics.Should().NotContain(diagnostic => diagnostic.Id == "CS1503");
        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Fact(DisplayName = "Generator should not emit CS1503 for an optional [AkkaSerializable] struct nested field")]
    public void Generator_should_not_emit_CS1503_for_optional_struct_nested_field()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 120704)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            public sealed record Outer([property: AkkaField(1)] Inner? InnerValue) : IProtocol;

            [AkkaSerializable]
            public readonly record struct Inner([property: AkkaField(1)] string Value);
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().NotContain(diagnostic => diagnostic.Id == "CS1503");
        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Fact(DisplayName = "Generator should report AKKASG012 when top-level messages duplicate manifest")]
    public void Generator_should_report_AKKASG012_when_top_level_messages_duplicate_manifest()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 120901)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "shared-v1")]
            public sealed record MessageA([property: AkkaField(1)] string Value) : IProtocol;

            [AkkaSerializable(Manifest = "shared-v1")]
            public sealed record MessageB([property: AkkaField(1)] string Value) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "AKKASG012" &&
            diagnostic.Severity == DiagnosticSeverity.Error &&
            diagnostic.GetMessage(null).Contains("shared-v1", StringComparison.Ordinal) &&
            diagnostic.GetMessage(null).Contains("MessageA", StringComparison.Ordinal) &&
            diagnostic.GetMessage(null).Contains("MessageB", StringComparison.Ordinal));

        // Guards against a control-flow regression: if AKKASG012 stopped suppressing emission, the
        // generated deserializer would switch on the same manifest string constant twice, which the
        // C# compiler flags as an unreachable pattern (CS8510).
        diagnostics.Should().NotContain(diagnostic => diagnostic.Id == "CS8510");
    }

    [Fact(DisplayName = "Generator should not report AKKASG012 when the same manifest is reused across different serializers")]
    public void Generator_should_not_report_AKKASG012_when_manifest_reused_across_serializers()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocolA
            {
            }

            public interface IProtocolB
            {
            }

            [AkkaSerializer<IProtocolA>("sample-a", 120902)]
            public sealed partial class SampleSerializerA : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializer<IProtocolB>("sample-b", 120903)]
            public sealed partial class SampleSerializerB : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "shared-v1")]
            public sealed record MessageA([property: AkkaField(1)] string Value) : IProtocolA;

            [AkkaSerializable(Manifest = "shared-v1")]
            public sealed record MessageB([property: AkkaField(1)] string Value) : IProtocolB;
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().NotContain(diagnostic => diagnostic.Id == "AKKASG012");
        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Fact(DisplayName = "Generator should report AKKASG013 when two serializers duplicate the same serializer id")]
    public void Generator_should_report_AKKASG013_when_serializers_duplicate_serializer_id()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocolA
            {
            }

            public interface IProtocolB
            {
            }

            [AkkaSerializer<IProtocolA>("sample-a", 120904)]
            public sealed partial class SampleSerializerA : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializer<IProtocolB>("sample-b", 120904)]
            public sealed partial class SampleSerializerB : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "message-a-v1")]
            public sealed record MessageA([property: AkkaField(1)] string Value) : IProtocolA;

            [AkkaSerializable(Manifest = "message-b-v1")]
            public sealed record MessageB([property: AkkaField(1)] string Value) : IProtocolB;
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "AKKASG013" &&
            diagnostic.Severity == DiagnosticSeverity.Error &&
            diagnostic.GetMessage(null).Contains("120904", StringComparison.Ordinal) &&
            diagnostic.GetMessage(null).Contains(" SampleSerializerA, SampleSerializerB", StringComparison.Ordinal));

        diagnostics.Count(d => d.Id == "AKKASG013").Should().Be(1);
    }

    [Fact(DisplayName = "Generator should not report AKKASG003 and should compile cleanly for natively-supported collection shapes")]
    public void Generator_should_not_report_AKKASG003_for_supported_collection_shapes()
    {
        const string source = """
            #nullable enable
            using System.Collections.Generic;
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 121001)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable]
            public sealed record Reading([property: AkkaField(1)] string SensorId, [property: AkkaField(2)] double Value);

            [AkkaSerializable(Manifest = "collections-v1")]
            public sealed record Collections(
                [property: AkkaField(1)] int[] Ints,
                [property: AkkaField(2)] List<string> Names,
                [property: AkkaField(3)] IReadOnlyList<Reading> Readings,
                [property: AkkaField(4)] Dictionary<int, string> Map,
                [property: AkkaField(5)] List<List<int>> Matrix,
                [property: AkkaField(6)] Dictionary<string, List<Reading>> Grouped,
                [property: AkkaField(7)] List<int>? MaybeInts,
                [property: AkkaField(8)] List<int?> OptionalInts) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        // The old ReadingBatch workaround existed because List<Reading> and friends hit AKKASG003; they
        // are now natively supported, so AKKASG003 must not fire and the generated collection code must
        // compile inside the in-memory compilation.
        diagnostics.Should().NotContain(diagnostic => diagnostic.Id == "AKKASG003");
        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Fact(DisplayName = "Generator should not report AKKASG003 for a List of a nested [AkkaSerializable] type")]
    public void Generator_should_not_report_AKKASG003_for_list_of_serializable_type()
    {
        const string source = """
            #nullable enable
            using System.Collections.Generic;
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 121002)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable]
            public sealed record Reading([property: AkkaField(1)] string SensorId, [property: AkkaField(2)] double Value);

            [AkkaSerializable(Manifest = "batch-v1")]
            public sealed record Batch([property: AkkaField(1)] List<Reading> Readings) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().NotContain(diagnostic => diagnostic.Id == "AKKASG003");
        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    // HashSet<T> is deliberately outside the supported set. System.Missing does not exist, and because
    // several assemblies contribute to the System namespace, Roslyn gives it no containing assembly.
    [Theory(DisplayName = "Generator should report AKKASG003 for an unsupported or missing field type")]
    [InlineData("HashSet<int>")]
    [InlineData("System.Missing")]
    [InlineData("System.Missing<int>")]
    public void Generator_should_report_AKKASG003_for_unsupported_exotic_type(string fieldType)
    {
        var source = $$"""
            #nullable enable
            using System.Collections.Generic;
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 121003)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "exotic-v1")]
            public sealed record Exotic([property: AkkaField(1)] {{fieldType}} Value) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().Contain(diagnostic => diagnostic.Id == "AKKASG003" && diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Fact(DisplayName = "Generator should still generate the serializer when a message names a missing interface")]
    public void Generator_should_not_crash_when_message_names_a_missing_interface()
    {
        const string source = """
            #nullable enable
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 121005)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
            }

            [AkkaSerializable(Manifest = "message-v1")]
            public sealed record Message([property: AkkaField(1)] int Value) : IProtocol, IMissing;
            """;

        var result = GeneratorTestHarness.Run(source);

        result.GeneratorDiagnostics.Should().BeEmpty();
        result.GeneratedSources.Should().ContainSingle();
    }

    [Fact(DisplayName = "Generator should report AKKASG003 for a collection whose element type is unsupported")]
    public void Generator_should_report_AKKASG003_for_collection_of_unsupported_element()
    {
        const string source = """
            #nullable enable
            using System.Collections.Generic;
            using System.Text;
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 121004)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "bad-element-v1")]
            public sealed record BadElement([property: AkkaField(1)] List<StringBuilder> Values) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        // A collection whose element is unsupported collapses to unsupported so AKKASG003 fires with the
        // full field type -- it must not silently emit ill-typed code or an incorrect encoding.
        diagnostics.Should().Contain(diagnostic => diagnostic.Id == "AKKASG003" && diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Fact(DisplayName = "Generator should report AKKASG014 for a long-backed enum scalar field")]
    public void Generator_should_report_AKKASG014_for_long_backed_enum_scalar_field()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            public enum LongStatus : long
            {
                A = 0,
                Big = long.MaxValue
            }

            [AkkaSerializer<IProtocol>("sample", 121005)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "long-enum-v1")]
            public sealed record LongEnumMessage([property: AkkaField(1)] LongStatus Status) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        // Enums encode as int32; a long-backed enum value outside int32 range would silently truncate,
        // so it must be rejected at compile time -- naming both the enum and its backing type.
        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "AKKASG014" &&
            diagnostic.Severity == DiagnosticSeverity.Error &&
            diagnostic.GetMessage(null).Contains("LongStatus", StringComparison.Ordinal) &&
            diagnostic.GetMessage(null).Contains("long", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Generator should report AKKASG014 for a uint-backed enum inside a List<>")]
    public void Generator_should_report_AKKASG014_for_uint_backed_enum_inside_list()
    {
        const string source = """
            #nullable enable
            using System.Collections.Generic;
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            public enum UIntStatus : uint
            {
                A = 0,
                Big = uint.MaxValue
            }

            [AkkaSerializer<IProtocol>("sample", 121006)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "uint-enum-list-v1")]
            public sealed record UIntEnumListMessage([property: AkkaField(1)] List<UIntStatus> Statuses) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        // The unsupported enum backing must propagate OUT of the collection so AKKASG014 fires naming
        // the enum -- not collapse to the generic AKKASG003.
        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "AKKASG014" &&
            diagnostic.Severity == DiagnosticSeverity.Error &&
            diagnostic.GetMessage(null).Contains("UIntStatus", StringComparison.Ordinal) &&
            diagnostic.GetMessage(null).Contains("uint", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Generator should not report AKKASG014 for int32-representable enum backings")]
    public void Generator_should_not_report_AKKASG014_for_int32_representable_enum_backings()
    {
        const string source = """
            #nullable enable
            using System.Collections.Generic;
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            public enum IntStatus
            {
                A = 0,
                B = 1
            }

            public enum ShortStatus : short
            {
                A = 0,
                B = 1
            }

            [AkkaSerializer<IProtocol>("sample", 121007)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "ok-enum-v1")]
            public sealed record OkEnumMessage(
                [property: AkkaField(1)] IntStatus IntStatus,
                [property: AkkaField(2)] ShortStatus ShortStatus,
                [property: AkkaField(3)] List<ShortStatus> ShortStatuses) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().NotContain(diagnostic => diagnostic.Id == "AKKASG014");
        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Fact(DisplayName = "Generator should report AKKASG016 when a union member has no manifest")]
    public void Generator_should_report_AKKASG016_when_union_member_has_no_manifest()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            public interface IEvent
            {
            }

            [AkkaSerializable]
            public sealed record ManifestlessMember([property: AkkaField(1)] string Value) : IEvent;

            [AkkaSerializer<IProtocol>("sample", 120702)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            public sealed record Outer(
                [property: AkkaField(1)] IEvent Event) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().Contain(diagnostic => diagnostic.Id == "AKKASG016" && diagnostic.Severity == DiagnosticSeverity.Error);
    }

    private const string NonGenericIncludeSource = """
        #nullable enable
        using Akka.Actor;
        using Akka.Serialization.V2;

        namespace DiagnosticSample;

        public interface IProtocol
        {
        }

        [AkkaSerializable(Manifest = "plain-v1")]
        public sealed record Plain([property: AkkaField(1)] string Value);

        [AkkaSerializer<IProtocol>("sample", 120705)]
        INCLUDE
        public sealed partial class SampleSerializer : AkkaSerializer
        {
            public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
        }
        """;

    [Fact(DisplayName = "Generator should include a non-generic, non-protocol type under its own Manifest, with no AKKASG020 (Decision 18)")]
    public void Generator_should_include_a_non_generic_type_under_its_own_manifest()
    {
        // Decision 18: [AkkaSerializerIncludes<T>] ADOPTS the type, generic or not; AKKASG020 does
        // not reject a non-generic type argument. `Plain` implements no protocol, and its manifest
        // comes from its own [AkkaSerializable], the only place a non-generic type declares one.
        var source = NonGenericIncludeSource.Replace("INCLUDE", "[AkkaSerializerIncludes<Plain>]");

        var result = GeneratorTestHarness.Run(source);

        result.GeneratorDiagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        result.CompileDiagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        result.GeneratedSources.Values.Should().Contain(text => text.Contains("\"plain-v1\""));
    }

    [Fact(DisplayName = "Generator should report AKKASG053 when an include of a non-generic type sets its own Manifest")]
    public void Generator_should_report_AKKASG053_when_non_generic_include_sets_manifest()
    {
        var source = NonGenericIncludeSource.Replace("INCLUDE", "[AkkaSerializerIncludes<Plain>(Manifest = \"plain-again-v1\")]");

        var diagnostics = RunGenerator(source);

        var error = diagnostics.Should().ContainSingle(diagnostic => diagnostic.Id == "AKKASG053").Which;
        error.Severity.Should().Be(DiagnosticSeverity.Error);
        error.Location.Should().NotBe(Location.None);
        error.GetMessage().Should().Contain("Manifest = \"plain-again-v1\"")
            .And.Contain("which currently declares \"plain-v1\"")
            .And.Contain("Remove Manifest from [AkkaSerializerIncludes<DiagnosticSample.Plain>]");
    }

    [Fact(DisplayName = "Generator should report AKKASG053 when a non-generic include carries the only Manifest")]
    public void Generator_should_report_AKKASG053_when_manifest_is_only_on_the_include()
    {
        // The manifest written on the include instead of the type. The error says the type declares
        // none yet, and points at the fix: declare it there.
        var source = NonGenericIncludeSource
            .Replace("[AkkaSerializable(Manifest = \"plain-v1\")]", "[AkkaSerializable]")
            .Replace("INCLUDE", "[AkkaSerializerIncludes<Plain>(Manifest = \"other-msg\")]");

        var diagnostics = RunGenerator(source);

        diagnostics.Should().ContainSingle(diagnostic => diagnostic.Id == "AKKASG053")
            .Which.GetMessage().Should().Contain("which declares none yet").And.Contain("declare it on 'DiagnosticSample.Plain'");
    }

    [Fact(DisplayName = "Generator should report AKKASG022 when a generic protocol message has no closed generic registrations")]
    public void Generator_should_report_AKKASG022_when_generic_message_has_no_closed_generic_registrations()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializable]
            public sealed record Wrapper<T>(
                [property: AkkaField(1)] string Id,
                [property: AkkaField(2)] T Payload) : IProtocol;

            [AkkaSerializer<IProtocol>("sample", 120706)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().Contain(diagnostic => diagnostic.Id == "AKKASG022" && diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Fact(DisplayName = "Generator should report AKKASG023 when a closed generic field type is not registered")]
    public void Generator_should_report_AKKASG023_when_closed_generic_field_not_registered()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializable]
            public sealed record Wrapper<T>(
                [property: AkkaField(1)] string Id,
                [property: AkkaField(2)] T Payload);

            [AkkaSerializable]
            public sealed record Payload([property: AkkaField(1)] string Value);

            [AkkaSerializer<IProtocol>("sample", 120707)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            public sealed record Outer(
                [property: AkkaField(1)] Wrapper<Payload> Inner) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().Contain(diagnostic => diagnostic.Id == "AKKASG023" && diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Fact(DisplayName = "Generator should report AKKASG025 as a warning when a union member is not sealed")]
    public void Generator_should_report_AKKASG025_when_union_member_not_sealed()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            public interface IEvent
            {
            }

            [AkkaSerializable(Manifest = "open-v1")]
            public record OpenMember([property: AkkaField(1)] string Value) : IEvent;

            [AkkaSerializable(Manifest = "sealed-v1")]
            public sealed record SealedMember([property: AkkaField(1)] string Value) : IEvent;

            [AkkaSerializer<IProtocol>("sample", 120708)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            public sealed record Outer(
                [property: AkkaField(1)] IEvent Event) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        // A warning, so it shows in normal build output, but not an error: the union still
        // generates and no errors are produced.
        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "AKKASG025" &&
            diagnostic.Severity == DiagnosticSeverity.Warning &&
            diagnostic.GetMessage(null).Contains("OpenMember", StringComparison.Ordinal));
        diagnostics.Should().NotContain(diagnostic =>
            diagnostic.Id == "AKKASG025" &&
            diagnostic.GetMessage(null).Contains("SealedMember", StringComparison.Ordinal));
        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Fact(DisplayName = "Generator should report AKKASG026 when no constructor maps every required parameter to an [AkkaField] property")]
    public void Generator_should_report_AKKASG026_when_no_constructor_matches_fields()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 121101)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "no-ctor-v1")]
            public sealed class NoMatchingCtorMessage : IProtocol
            {
                public NoMatchingCtorMessage(int notAField)
                {
                }

                [AkkaField(1)] public string Value { get; set; } = string.Empty;
            }
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "AKKASG026" &&
            diagnostic.Severity == DiagnosticSeverity.Error &&
            diagnostic.GetMessage(null).Contains("NoMatchingCtorMessage", StringComparison.Ordinal));
    }

    // CONSTRUCTOR and MEMBER are replaced per scenario.
    private const string FieldlessSourceTemplate = """
        #nullable enable
        using Akka.Actor;
        using Akka.Serialization.V2;

        namespace DiagnosticSample;

        public interface IProtocol
        {
        }

        [AkkaSerializer<IProtocol>("sample", 121101)]
        public sealed partial class SampleSerializer : AkkaSerializer
        {
            public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
        }

        [AkkaSerializable(Manifest = "ping-v1", AllowEmpty = true)]
        public sealed class Ping : IProtocol
        {
            CONSTRUCTOR

            MEMBER
        }
        """;

    [Theory(DisplayName = "Generator should still report AKKASG026 when the Instance member cannot be shared")]
    [InlineData("")]
    [InlineData("public static object Instance { get; } = new object();")]
    [InlineData("public Ping Instance { get; } = null!;")]
    [InlineData("private static Ping Instance { get; } = new();")]
    [InlineData("public static Ping? Instance { get; } = new();")]
    [InlineData("public static Ping Instance { private get; set; } = new();")]
    [InlineData("public static Ping Instance { get; set; } = new();")]
    [InlineData("public static Ping Instance = new();")]
    public void Generator_should_still_report_AKKASG026_when_instance_member_is_unusable(string member)
    {
        var diagnostics = RunGenerator(FieldlessSourceTemplate.Replace("CONSTRUCTOR", "private Ping() { }").Replace("MEMBER", member));

        diagnostics.Should().Contain(diagnostic => diagnostic.Id == "AKKASG026", member);
    }

    [Fact(DisplayName = "Generator should not use an Instance declared on an abstract type")]
    public void Generator_should_not_use_an_instance_on_an_abstract_type()
    {
        var generated = GeneratorTestHarness.Run(FieldlessSourceTemplate
            .Replace("public sealed class Ping", "public abstract class Ping")
            .Replace("CONSTRUCTOR", string.Empty)
            .Replace("MEMBER", "public static Ping Instance { get; } = new Concrete(); private sealed class Concrete : Ping { }"));

        string.Concat(generated.GeneratedSources.Values).Contains("Ping.Instance", StringComparison.Ordinal).Should().BeFalse();
    }

    private const string ReferencedLibrary = """
        #nullable enable
        using Akka.Serialization.V2;

        namespace ExternalLibrary;

        public interface IExternalProtocol
        {
        }

        [AkkaSerializable(Manifest = "external-ping-v1", AllowEmpty = true)]
        public sealed class ExternalPing : IExternalProtocol
        {
            private ExternalPing()
            {
            }

            MEMBER
        }
        """;

    private const string ReferencingSerializer = """
        #nullable enable
        using Akka.Actor;
        using Akka.Serialization.V2;
        using ExternalLibrary;

        namespace DiagnosticSample;

        [AkkaSerializer<IExternalProtocol>("external", 121102)]
        [AkkaSerializerIncludes<ExternalPing>]
        public sealed partial class ExternalSerializer : AkkaSerializer
        {
            public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
        }
        """;

    [Theory(DisplayName = "Generator should use an Instance on a type from a referenced assembly only when it is accessible and cannot be replaced")]
    [InlineData("public static ExternalPing Instance { get; } = new();", true, "ExternalLibraryPublic")]
    [InlineData("internal static ExternalPing Instance { get; } = new();", false, "ExternalLibraryInternal")]
    [InlineData("public static ExternalPing Instance { get; set; } = new();", false, "ExternalLibrarySettable")]
    public void Generator_should_use_an_instance_on_a_referenced_assembly_type_only_when_usable(string member, bool expectUsed, string libraryName)
    {
        var library = GeneratorTestHarness.CompileToReference(ReferencedLibrary.Replace("MEMBER", member), libraryName);

        var generated = GeneratorTestHarness.Run(ReferencingSerializer, library);

        string.Concat(generated.GeneratedSources.Values).Contains("ExternalPing.Instance", StringComparison.Ordinal).Should().Be(expectUsed);
        generated.AllDiagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().Be(!expectUsed);
    }

    [Theory(DisplayName = "Generator should report AKKASG026 when a member not covered by the constructor cannot be assigned")]
    [InlineData("[AkkaField(2)] public string B { get; } = string.Empty;", "")]
    [InlineData("[AkkaField(2)] public readonly string B = string.Empty;", "")]
    [InlineData("", "[AkkaField(2)] public string B { get; } = string.Empty;")]
    public void Generator_should_report_AKKASG026_when_leftover_property_is_unsettable(string declaration, string baseDeclaration)
    {
        var source = $$"""
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 121102)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            public class UnsettableBase
            {
                {{baseDeclaration}}
            }

            [AkkaSerializable(Manifest = "unsettable-v1")]
            public sealed class UnsettableLeftoverMessage : UnsettableBase, IProtocol
            {
                public UnsettableLeftoverMessage(string a)
                {
                    A = a;
                }

                [AkkaField(1)] public string A { get; }

                {{declaration}}
            }
            """;

        var diagnostics = RunGenerator(source);

        // "a" maps to "A" (unique case-insensitive match); "B" is left over and cannot be assigned.
        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "AKKASG026" &&
            diagnostic.Severity == DiagnosticSeverity.Error &&
            diagnostic.GetMessage(null).Contains("'B'", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Generator should report AKKASG026 when a constructor parameter ambiguously matches multiple fields case-insensitively")]
    public void Generator_should_report_AKKASG026_when_case_insensitive_mapping_is_ambiguous()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 121103)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "ambiguous-v1")]
            public sealed class AmbiguousMappingMessage : IProtocol
            {
                public AmbiguousMappingMessage(string id)
                {
                    Id = id;
                    ID = id;
                }

                [AkkaField(1)] public string Id { get; }

                [AkkaField(2)] public string ID { get; }
            }
            """;

        var diagnostics = RunGenerator(source);

        // "id" matches both "Id" and "ID" case-insensitively -- ambiguous, so it maps to neither;
        // the parameter has no default value, so the (only) constructor is not eligible at all.
        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "AKKASG026" &&
            diagnostic.Severity == DiagnosticSeverity.Error &&
            diagnostic.GetMessage(null).Contains("AmbiguousMappingMessage", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Generator should report AKKASG027 when the selected constructor has a defaulted parameter not covered by any [AkkaField]")]
    public void Generator_should_report_AKKASG027_when_defaulted_parameter_uncovered()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 121104)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "defaulted-param-v1")]
            public sealed class DefaultedParameterMessage : IProtocol
            {
                public DefaultedParameterMessage(string id, int maxRetries = 3)
                {
                    Id = id;
                    MaxRetries = maxRetries;
                }

                [AkkaField(1)] public string Id { get; }

                public int MaxRetries { get; }
            }
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "AKKASG027" &&
            diagnostic.Severity == DiagnosticSeverity.Warning &&
            diagnostic.GetMessage(null).Contains("maxRetries", StringComparison.Ordinal) &&
            diagnostic.GetMessage(null).Contains("DefaultedParameterMessage", StringComparison.Ordinal));

        // Advisory only: the constructor is still eligible (maxRetries simply keeps its default), so
        // the type still generates and compiles cleanly.
        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Fact(DisplayName = "Generator should report AKKASG028 when an [AkkaField] property is static")]
    public void Generator_should_report_AKKASG028_when_field_property_is_static()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 121105)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "static-field-v1")]
            public sealed class StaticFieldMessage : IProtocol
            {
                [AkkaField(1)] public static string StaticValue { get; set; } = string.Empty;

                [AkkaField(2)] public string Value { get; set; } = string.Empty;
            }
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "AKKASG028" &&
            diagnostic.Severity == DiagnosticSeverity.Error &&
            diagnostic.GetMessage(null).Contains("StaticValue", StringComparison.Ordinal) &&
            diagnostic.GetMessage(null).Contains("static", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Generator should report AKKASG028 when an [AkkaField] property has no accessible getter")]
    public void Generator_should_report_AKKASG028_when_field_property_is_private()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 121106)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "private-field-v1")]
            public sealed class PrivateFieldMessage : IProtocol
            {
                public PrivateFieldMessage(string other)
                {
                    Other = other;
                }

                [AkkaField(1)] private string PrivateValue { get; set; } = string.Empty;

                [AkkaField(2)] public string Other { get; }
            }
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "AKKASG028" &&
            diagnostic.Severity == DiagnosticSeverity.Error &&
            diagnostic.GetMessage(null).Contains("PrivateValue", StringComparison.Ordinal) &&
            diagnostic.GetMessage(null).Contains("accessible getter", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Generator should report AKKASG029 when a protocol message forgets [AkkaSerializable]")]
    public void Generator_should_report_AKKASG029_when_protocol_message_missing_attribute()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 130001)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            public record Outer([property: AkkaField(1)] string Value) : IProtocol;

            public sealed record Forgotten(string Value) : Outer(Value);
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "AKKASG029" &&
            diagnostic.Severity == DiagnosticSeverity.Error &&
            diagnostic.GetMessage(null).Contains("Forgotten", StringComparison.Ordinal) &&
            diagnostic.GetMessage(null).Contains("sending it throws", StringComparison.Ordinal) &&
            diagnostic.GetMessage(null).Contains("SampleSerializer", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Generator should not report AKKASG029 for an abstract base implementing the protocol")]
    public void Generator_should_not_report_AKKASG029_for_abstract_base()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 130002)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            // Never a concrete runtime message type; its concrete subtypes are checked individually.
            public abstract class AbstractBase : IProtocol
            {
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            public sealed record Outer([property: AkkaField(1)] string Value) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().NotContain(diagnostic => diagnostic.Id == "AKKASG029");
    }

    [Fact(DisplayName = "Generator should not report AKKASG029 for an [AkkaSerializable]-marked generic definition with a registration")]
    public void Generator_should_not_report_AKKASG029_for_marked_generic_definition()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializable]
            public sealed record Wrapper<T>(
                [property: AkkaField(1)] string Id,
                [property: AkkaField(2)] T Payload) : IProtocol;

            [AkkaSerializer<IProtocol>("sample", 130003)]
            [AkkaSerializerIncludes<Wrapper<int>>(Manifest = "wrapper-int-v1")]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }
            """;

        var diagnostics = RunGenerator(source);

        // Governed entirely by AKKASG022's registration machinery -- this compiles fully clean.
        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Fact(DisplayName = "Generator should report AKKASG029 for an unmarked generic definition implementing the protocol")]
    public void Generator_should_report_AKKASG029_for_unmarked_generic_definition()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 130004)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            // No [AkkaSerializable]: none of its closed constructions could ever be registered.
            public sealed record UnmarkedWrapper<T>(T Payload) : IProtocol;

            [AkkaSerializable(Manifest = "outer-v1")]
            public sealed record Outer([property: AkkaField(1)] string Value) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "AKKASG029" &&
            diagnostic.Severity == DiagnosticSeverity.Error &&
            diagnostic.GetMessage(null).Contains("UnmarkedWrapper", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Generator observes the compiler reject multiple [AkkaSerializer<T>] attributes on one class (CS0579, no AKKASG030 needed)")]
    public void Generator_observes_compiler_rejects_multiple_serializer_attributes()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocolA
            {
            }

            public interface IProtocolB
            {
            }

            [AkkaSerializer<IProtocolA>("sample-a", 130005)]
            [AkkaSerializer<IProtocolB>("sample-b", 130006)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }
            """;

        var diagnostics = RunGenerator(source);

        // AkkaSerializerAttribute<TProtocol> declares AllowMultiple = false; the C# compiler
        // enforces that against the OPEN generic attribute definition, not each closed
        // construction, so two [AkkaSerializer<T>] attributes with DIFFERENT protocol types on
        // one class are already rejected at the language level (CS0579) -- pinning this so a
        // future compiler/language change that silently admits it does not go unnoticed.
        diagnostics.Should().Contain(diagnostic => diagnostic.Id == "CS0579");
    }

    [Fact(DisplayName = "Generator should report AKKASG031 when two [AkkaSerializer] classes bind the same protocol")]
    public void Generator_should_report_AKKASG031_when_protocol_bound_by_multiple_serializers()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample-a", 130007)]
            public sealed partial class SerializerA : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializer<IProtocol>("sample-b", 130008)]
            public sealed partial class SerializerB : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            public sealed record Outer([property: AkkaField(1)] string Value) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "AKKASG031" &&
            diagnostic.Severity == DiagnosticSeverity.Error &&
            diagnostic.GetMessage(null).Contains("SerializerA", StringComparison.Ordinal) &&
            diagnostic.GetMessage(null).Contains("SerializerB", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Generator should not report AKKASG031 when two [AkkaSerializer] classes bind different protocols")]
    public void Generator_should_not_report_AKKASG031_for_distinct_protocols()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocolA
            {
            }

            public interface IProtocolB
            {
            }

            [AkkaSerializer<IProtocolA>("sample-a", 130009)]
            public sealed partial class SerializerA : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializer<IProtocolB>("sample-b", 130010)]
            public sealed partial class SerializerB : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "outer-a-v1")]
            public sealed record OuterA([property: AkkaField(1)] string Value) : IProtocolA;

            [AkkaSerializable(Manifest = "outer-b-v1")]
            public sealed record OuterB([property: AkkaField(1)] string Value) : IProtocolB;
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().NotContain(diagnostic => diagnostic.Id == "AKKASG031");
    }

    [Fact(DisplayName = "Generator should report AKKASG032 when the [AkkaSerializer] class is not partial")]
    public void Generator_should_report_AKKASG032_when_not_partial()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 130011)]
            public sealed class NotPartialSerializer : AkkaSerializer
            {
                public NotPartialSerializer(ExtendedActorSystem system) : base(system)
                {
                }
            }
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "AKKASG032" &&
            diagnostic.Severity == DiagnosticSeverity.Error &&
            diagnostic.GetMessage(null).Contains("NotPartialSerializer", StringComparison.Ordinal) &&
            diagnostic.GetMessage(null).Contains("partial", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Generator should report AKKASG032 when the [AkkaSerializer] class does not derive from AkkaSerializer")]
    public void Generator_should_report_AKKASG032_when_wrong_base_class()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 130012)]
            public sealed partial class WrongBaseSerializer
            {
            }
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "AKKASG032" &&
            diagnostic.Severity == DiagnosticSeverity.Error &&
            diagnostic.GetMessage(null).Contains("WrongBaseSerializer", StringComparison.Ordinal) &&
            diagnostic.GetMessage(null).Contains("AkkaSerializer", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Generator should report AKKASG032 when the [AkkaSerializer] class is generic")]
    public void Generator_should_report_AKKASG032_when_generic()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 130013)]
            public sealed partial class GenericSerializer<T> : AkkaSerializer
            {
                public GenericSerializer(ExtendedActorSystem system) : base(system)
                {
                }
            }
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "AKKASG032" &&
            diagnostic.Severity == DiagnosticSeverity.Error &&
            diagnostic.GetMessage(null).Contains("GenericSerializer", StringComparison.Ordinal) &&
            diagnostic.GetMessage(null).Contains("generic", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Generator should report AKKASG032 and emit nothing when the [AkkaSerializer] class is nested")]
    public void Generator_should_report_AKKASG032_when_nested()
    {
        const string source = """
            #nullable enable
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            public partial class Outer
            {
                [AkkaSerializer<IProtocol>("sample", 130016)]
                public sealed partial class NestedSerializer : AkkaSerializer
                {
                }
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            public sealed record Message([property: AkkaField(1)] string Value) : IProtocol;
            """;

        var result = GeneratorTestHarness.Run(source);

        result.GeneratorDiagnostics.Should().ContainSingle(diagnostic =>
            diagnostic.Id == "AKKASG032" &&
            diagnostic.Severity == DiagnosticSeverity.Error &&
            diagnostic.GetMessage(null).Contains("NestedSerializer", StringComparison.Ordinal) &&
            diagnostic.GetMessage(null).Contains("nested inside another type", StringComparison.Ordinal));
        result.GeneratedSources.Should().BeEmpty();
    }

    [Fact(DisplayName = "Generator should not report AKKASG032 for a well-formed [AkkaSerializer] class")]
    public void Generator_should_not_report_AKKASG032_for_valid_shape()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 130014)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            public sealed record Outer([property: AkkaField(1)] string Value) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().NotContain(diagnostic => diagnostic.Id == "AKKASG032");
    }

    [Fact(DisplayName = "Generator should report AKKASG033 when the protocol type is not an interface")]
    public void Generator_should_report_AKKASG033_when_protocol_type_not_interface()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public class ClassProtocol
            {
            }

            [AkkaSerializer<ClassProtocol>("sample", 130015)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "AKKASG033" &&
            diagnostic.Severity == DiagnosticSeverity.Error &&
            diagnostic.GetMessage(null).Contains("SampleSerializer", StringComparison.Ordinal) &&
            diagnostic.GetMessage(null).Contains("ClassProtocol", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Generator should not report AKKASG033 when the protocol type is an interface")]
    public void Generator_should_not_report_AKKASG033_for_interface_protocol()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 130016)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            public sealed record Outer([property: AkkaField(1)] string Value) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().NotContain(diagnostic => diagnostic.Id == "AKKASG033");
    }

    [Fact(DisplayName = "Generator should adopt a closed generic registration that neither implements the protocol nor is referenced anywhere (AKKASG034 retired, Decision 18)")]
    public void Generator_should_adopt_an_orphaned_closed_generic_registration()
    {
        // Before Decision 18 this exact shape was AKKASG034 ("the registration has no effect"), and
        // it suppressed emission of the whole serializer. Decision 18 retires that check: a
        // registration on the serializer ADOPTS the construction unconditionally, so Wrapper<int>
        // becomes its own top-level message, dispatched by its own manifest, with no error.
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializable]
            public sealed record Wrapper<T>(
                [property: AkkaField(1)] string Id,
                [property: AkkaField(2)] T Payload);

            [AkkaSerializer<IProtocol>("sample", 130017)]
            [AkkaSerializerIncludes<Wrapper<int>>(Manifest = "wrapper-int-v1")]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            public sealed record Outer([property: AkkaField(1)] string Value) : IProtocol;
            """;

        var result = GeneratorTestHarness.Run(source);

        result.AllDiagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        var generatedSource = result.GeneratedSources.Single(pair => pair.Key.Contains("SampleSerializer", StringComparison.Ordinal)).Value;
        generatedSource.Should().Contain("wrapper-int-v1");
        generatedSource.Should().Contain("typeof(global::DiagnosticSample.Wrapper<int>)");
    }

    [Fact(DisplayName = "Generator should not report an error when a closed generic registration is reachable as a nested field")]
    public void Generator_should_not_report_an_error_when_registration_reachable_as_nested_field()
    {
        // Decision 18: a registration on the serializer is now unconditionally a top-level message
        // too (the adoption rule), not merely "reachable if some field happens to need it" -- so,
        // unlike before Decision 18, this registration needs its own Manifest even though Wrapper<Payload>
        // is also reachable as Outer's nested field.
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializable]
            public sealed record Wrapper<T>(
                [property: AkkaField(1)] string Id,
                [property: AkkaField(2)] T Payload);

            [AkkaSerializable]
            public sealed record Payload([property: AkkaField(1)] string Value);

            [AkkaSerializer<IProtocol>("sample", 130018)]
            [AkkaSerializerIncludes<Wrapper<Payload>>(Manifest = "wrapper-payload-v1")]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            public sealed record Outer(
                [property: AkkaField(1)] Wrapper<Payload> Inner) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Fact(DisplayName = "Generator should not report an error when a closed generic registration implements the protocol")]
    public void Generator_should_not_report_an_error_when_registration_implements_protocol()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializable]
            public sealed record Wrapper<T>(
                [property: AkkaField(1)] string Id,
                [property: AkkaField(2)] T Payload) : IProtocol;

            [AkkaSerializer<IProtocol>("sample", 130019)]
            [AkkaSerializerIncludes<Wrapper<int>>(Manifest = "wrapper-int-v1")]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Fact(DisplayName = "Generator should report advisory AKKASG036 when a union member is abstract")]
    public void Generator_should_report_AKKASG036_when_union_member_is_abstract()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            public interface IEvent
            {
            }

            [AkkaSerializable(Manifest = "abstract-v1")]
            public abstract record AbstractMember([property: AkkaField(1)] string Value) : IEvent;

            [AkkaSerializable(Manifest = "open-v1")]
            public record OpenMember([property: AkkaField(1)] string Value) : IEvent;

            [AkkaSerializable(Manifest = "sealed-v1")]
            public sealed record SealedMember([property: AkkaField(1)] string Value) : IEvent;

            [AkkaSerializer<IProtocol>("sample", 140201)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            public sealed record Outer(
                [property: AkkaField(1)] IEvent Event) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        // Exact-runtime-type dispatch can never select an abstract member -- Warning.
        // (Other, pre-existing errors fire alongside it here: an abstract record cannot be
        // reconstructed on deserialize either, so AKKASG026 also triggers -- 036 exists precisely
        // to name the root cause of that confusing combination.)
        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "AKKASG036" &&
            diagnostic.Severity == DiagnosticSeverity.Warning &&
            diagnostic.GetMessage(null).Contains("AbstractMember", StringComparison.Ordinal));

        // An abstract member fires AKKASG036 ONLY -- stacking the weaker unsealed advisory on the
        // same member would be noise; the merely-unsealed member keeps its AKKASG025.
        diagnostics.Should().NotContain(diagnostic =>
            diagnostic.Id == "AKKASG025" &&
            diagnostic.GetMessage(null).Contains("AbstractMember", StringComparison.Ordinal));
        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "AKKASG025" &&
            diagnostic.Severity == DiagnosticSeverity.Warning &&
            diagnostic.GetMessage(null).Contains("OpenMember", StringComparison.Ordinal));
        diagnostics.Should().NotContain(diagnostic =>
            (diagnostic.Id == "AKKASG025" || diagnostic.Id == "AKKASG036") &&
            diagnostic.GetMessage(null).Contains("SealedMember", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Generator should not report AKKASG036 when every union member is concrete")]
    public void Generator_should_not_report_AKKASG036_for_concrete_members()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            public interface IEvent
            {
            }

            [AkkaSerializable(Manifest = "open-v1")]
            public record OpenMember([property: AkkaField(1)] string Value) : IEvent;

            [AkkaSerializable(Manifest = "sealed-v1")]
            public sealed record SealedMember([property: AkkaField(1)] string Value) : IEvent;

            [AkkaSerializer<IProtocol>("sample", 140202)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            public sealed record Outer(
                [property: AkkaField(1)] IEvent Event) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().NotContain(diagnostic => diagnostic.Id == "AKKASG036");
        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Fact(DisplayName = "Generator should report advisory AKKASG037 when a generic [AkkaSerializable] definition specifies Manifest")]
    public void Generator_should_report_AKKASG037_when_generic_definition_specifies_manifest()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializable(Manifest = "wrapper-v1")]
            public sealed record Wrapper<T>(
                [property: AkkaField(1)] string Id,
                [property: AkkaField(2)] T Payload) : IProtocol;

            [AkkaSerializer<IProtocol>("sample", 140301)]
            [AkkaSerializerIncludes<Wrapper<int>>(Manifest = "wrapper-int-v1")]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }
            """;

        var diagnostics = RunGenerator(source);

        // Advisory only: the definition's Manifest is silently ignored (each registered closed
        // construction supplies its own), and the serializer still generates without errors.
        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "AKKASG037" &&
            diagnostic.Severity == DiagnosticSeverity.Info &&
            diagnostic.GetMessage(null).Contains("Wrapper", StringComparison.Ordinal) &&
            diagnostic.GetMessage(null).Contains("wrapper-v1", StringComparison.Ordinal));
        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Fact(DisplayName = "Generator should not report AKKASG037 for a manifest-less generic definition or a non-generic message with Manifest")]
    public void Generator_should_not_report_AKKASG037_without_manifest_on_definition()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializable]
            public sealed record Wrapper<T>(
                [property: AkkaField(1)] string Id,
                [property: AkkaField(2)] T Payload) : IProtocol;

            [AkkaSerializer<IProtocol>("sample", 140302)]
            [AkkaSerializerIncludes<Wrapper<int>>(Manifest = "wrapper-int-v1")]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            public sealed record Outer([property: AkkaField(1)] string Value) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().NotContain(diagnostic => diagnostic.Id == "AKKASG037");
        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    // ------------------------------------------------------------------------------------------
    // Immutable / read-only collection shapes (openspec task 5.7): ImmutableArray<T>,
    // ImmutableList<T>, ImmutableHashSet<T>, ImmutableDictionary<TKey,TValue>,
    // IReadOnlyCollection<T>, IReadOnlyDictionary<TKey,TValue>. Round-trip/wire-format coverage
    // lives in ImmutableCollectionFieldSpec.cs; these tests are the AKKASG003 scope-boundary
    // checks (compiles cleanly when supported, still collapses to Unsupported when the
    // element/value type is not).
    // ------------------------------------------------------------------------------------------

    [Fact(DisplayName = "Generator should not report AKKASG003 and should compile cleanly for immutable/read-only collection shapes")]
    public void Generator_should_not_report_AKKASG003_for_immutable_collection_shapes()
    {
        const string source = """
            #nullable enable
            using System.Collections.Generic;
            using System.Collections.Immutable;
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 121005)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable]
            public sealed record Reading([property: AkkaField(1)] string SensorId, [property: AkkaField(2)] double Value);

            [AkkaSerializable(Manifest = "immutable-collections-v1")]
            public sealed record ImmutableCollections(
                [property: AkkaField(1)] ImmutableArray<int> Ints,
                [property: AkkaField(2)] ImmutableList<string> Names,
                [property: AkkaField(3)] ImmutableHashSet<int> UniqueInts,
                [property: AkkaField(4)] ImmutableDictionary<int, string> Map,
                [property: AkkaField(5)] IReadOnlyCollection<Reading> Readings,
                [property: AkkaField(6)] IReadOnlyDictionary<string, int> Counts,
                [property: AkkaField(7)] ImmutableList<Reading> NestedReadings,
                [property: AkkaField(8)] ImmutableDictionary<string, List<int>> Grouped,
                [property: AkkaField(9)] ImmutableList<int>? MaybeInts,
                [property: AkkaField(10)] ImmutableList<int?> OptionalInts) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().NotContain(diagnostic => diagnostic.Id == "AKKASG003");
        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Fact(DisplayName = "Generator should report AKKASG003 for each immutable/read-only collection shape when its element or value type is unsupported")]
    public void Generator_should_report_AKKASG003_for_immutable_collection_of_unsupported_element()
    {
        const string source = """
            #nullable enable
            using System.Collections.Generic;
            using System.Collections.Immutable;
            using System.Text;
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 121006)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "bad-elements-v1")]
            public sealed record BadElements(
                [property: AkkaField(1)] ImmutableArray<StringBuilder> ImmutableArrayValues,
                [property: AkkaField(2)] ImmutableList<StringBuilder> ImmutableListValues,
                [property: AkkaField(3)] ImmutableHashSet<StringBuilder> ImmutableHashSetValues,
                [property: AkkaField(4)] ImmutableDictionary<string, StringBuilder> ImmutableDictionaryValues,
                [property: AkkaField(5)] IReadOnlyCollection<StringBuilder> ReadOnlyCollectionValues,
                [property: AkkaField(6)] IReadOnlyDictionary<string, StringBuilder> ReadOnlyDictionaryValues) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        // Every one of the six shapes must independently collapse its field to Unsupported so
        // AKKASG003 fires once per field -- none may silently emit ill-typed code instead.
        diagnostics.Count(diagnostic => diagnostic.Id == "AKKASG003" && diagnostic.Severity == DiagnosticSeverity.Error).Should().Be(6);
    }

    [Fact(DisplayName = "Generator should still report AKKASG003 for a mutable HashSet<T>/Dictionary<K,V>-adjacent type outside the immutable scope boundary")]
    public void Generator_should_report_AKKASG003_for_types_outside_immutable_scope_boundary()
    {
        const string source = """
            #nullable enable
            using System.Collections.Immutable;
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 121007)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            // ImmutableSortedSet<T>/ImmutableSortedDictionary/ImmutableQueue/ImmutableStack are
            // deliberately outside the approved scope (ImmutableArray<T>, ImmutableList<T>,
            // ImmutableHashSet<T>, ImmutableDictionary<TKey,TValue> only) -- the boundary must still
            // fail with AKKASG003 rather than silently widening support.
            [AkkaSerializable(Manifest = "exotic-immutable-v1")]
            public sealed record ExoticImmutable([property: AkkaField(1)] ImmutableSortedSet<int> Value) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        diagnostics.Should().Contain(diagnostic => diagnostic.Id == "AKKASG003" && diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Fact(DisplayName = "Generator should append the union/object hint to AKKASG003 when the unsupported field type is a framework interface")]
    public void Generator_should_append_polymorphism_hint_to_AKKASG003_for_interface_field()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 199001)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            public sealed record Outer([property: AkkaField(1)] System.IComparable Value) : IProtocol;
            """;

        var diagnostics = RunGenerator(source);

        // A framework interface is never inferred as a union (no one means System.IComparable as a
        // closed set of their own messages), so it keeps AKKASG003 with the union/object hint.
        // Same id/title/severity as every other AKKASG003 -- this is a second descriptor variant,
        // not a format-string branch, so a genuinely unrepresentable type's message (asserted
        // elsewhere in this file) stays byte-identical to before this hint existed.
        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "AKKASG003" &&
            diagnostic.Severity == DiagnosticSeverity.Error &&
            diagnostic.GetMessage(null).Contains("A property typed as an interface or abstract class is a union of its [AkkaSerializable] implementations, which does not apply to framework types, dictionary keys, or type parameters; type the property as object for an envelope payload.", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Generator should not append the cross-assembly hint to AKKASG007 when the nested type is declared in this same compilation")]
    public void Generator_should_not_append_cross_assembly_hint_to_AKKASG007_for_same_assembly_type()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 199002)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            [AkkaSerializable(Manifest = "outer-v1")]
            public sealed record Outer([property: AkkaField(1)] Inner Inner) : IProtocol;

            public sealed record Inner([property: AkkaField(1)] string Value);
            """;

        var diagnostics = RunGenerator(source);

        var diagnostic = diagnostics.FirstOrDefault(d => d.Id == "AKKASG007" && d.Severity == DiagnosticSeverity.Error);
        diagnostic.Should().NotBeNull();

        // The cross-assembly descriptor variant only fires when the nested type's ContainingAssembly
        // differs from the compilation being generated for; Inner is declared right here, so the
        // message must stay exactly the pre-hint text -- no assembly name, no formatter suggestion.
        diagnostic!.GetMessage(null).Contains("is declared in assembly", StringComparison.Ordinal).Should().BeFalse();
        diagnostic.GetMessage(null).Contains("AkkaSerializerFormatter<", StringComparison.Ordinal).Should().BeFalse();
    }

    private const string PrivateNestedMessageSource = """
        #nullable enable
        using Akka.Actor;
        using Akka.Serialization.V2;

        namespace DiagnosticSample;

        public interface IProtocol
        {
        }

        [AkkaSerializer<IProtocol>("sample", 199101)]
        public sealed partial class SampleSerializer : AkkaSerializer
        {
            public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
        }

        public static class Holder
        {
            [AkkaSerializable(Manifest = "hidden-v1")]
            private sealed record Hidden([property: AkkaField(1)] string Value) : IProtocol;
        }
        """;

    [Fact(DisplayName = "Should_ReportAKKASG045_When_MessageTypeIsPrivateNested")]
    public void Should_ReportAKKASG045_When_MessageTypeIsPrivateNested()
    {
        var result = GeneratorTestHarness.Run(PrivateNestedMessageSource);

        var diagnostic = result.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG045").Subject;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(null).Should().Contain("DiagnosticSample.Holder.Hidden is private");
        diagnostic.GetMessage(null).Should().Contain("internal or public");

        // The diagnostic reports at the type declaration, not on the serializer.
        diagnostic.Location.Should().NotBe(Location.None);
        var expectedLine = PrivateNestedMessageSource.Split('\n')
            .Select((text, index) => (text, index))
            .First(x => x.text.Contains("private sealed record Hidden", StringComparison.Ordinal)).index;
        diagnostic.Location.GetLineSpan().StartLinePosition.Line.Should().Be(expectedLine);

        // With AKKASG045 reported, the generator emits nothing that fails with CS0122.
        result.AllDiagnostics.Should().NotContain(d => d.Id == "CS0122");
    }

    [Fact(DisplayName = "Should_ReportAKKASG045_When_MessageTypeIsPublicNestedInPrivateType")]
    public void Should_ReportAKKASG045_When_MessageTypeIsPublicNestedInPrivateType()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 199102)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            public static class Holder
            {
                private static class Inner
                {
                    [AkkaSerializable(Manifest = "deep-v1")]
                    public sealed record Deep([property: AkkaField(1)] string Value) : IProtocol;
                }
            }
            """;

        var result = GeneratorTestHarness.Run(source);

        var diagnostic = result.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG045").Subject;
        diagnostic.GetMessage(null).Should().Contain("DiagnosticSample.Holder.Inner is private");
        result.AllDiagnostics.Should().NotContain(d => d.Id == "CS0122");
    }

    [Fact(DisplayName = "Should_NotReportAKKASG045_When_NestedMessageTypesAreInternalOrPublic")]
    public void Should_NotReportAKKASG045_When_NestedMessageTypesAreInternalOrPublic()
    {
        const string source = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;

            namespace DiagnosticSample;

            public interface IProtocol
            {
            }

            [AkkaSerializer<IProtocol>("sample", 199103)]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            public static class Holder
            {
                [AkkaSerializable(Manifest = "visible-v1")]
                internal sealed record Visible([property: AkkaField(1)] string Value) : IProtocol;

                [AkkaSerializable(Manifest = "open-v1")]
                public sealed record Open([property: AkkaField(1)] string Value) : IProtocol;
            }
            """;

        var result = GeneratorTestHarness.Run(source);

        result.AllDiagnostics.Should().NotContain(d => d.Id == "AKKASG045");
        result.AllDiagnostics.Should().NotContain(d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact(DisplayName = "Should_NotClaimCrossAssemblyTypesUnsupported_When_ReportingAKKASG007ForReferencedType")]
    public void Should_NotClaimCrossAssemblyTypesUnsupported_When_ReportingAKKASG007ForReferencedType()
    {
        const string assemblyA = """
            #nullable enable
            namespace DiagnosticSample.AssemblyA;

            public sealed record Money(long Cents);
            """;

        const string assemblyB = """
            #nullable enable
            using Akka.Actor;
            using Akka.Serialization.V2;
            using DiagnosticSample.AssemblyA;

            namespace DiagnosticSample.AssemblyB;

            public interface IShop
            {
            }

            [AkkaSerializable(Manifest = "pay-v1")]
            public sealed record Pay([property: AkkaField(1)] Money Amount) : IShop;

            [AkkaSerializer<IShop>("shop", 199104)]
            public sealed partial class ShopSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }
            """;

        var reference = GeneratorTestHarness.CompileToReference(assemblyA, "DiagnosticSampleAssemblyA");
        var result = GeneratorTestHarness.Run(assemblyB, reference);

        var message = result.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG007").Subject.GetMessage(null);
        message.Should().Contain("is declared in assembly 'DiagnosticSampleAssemblyA'");
        message.Should().Contain("[AkkaSerializable]");
        message.Should().NotContain("cannot read a schema from a referenced assembly");
    }

    // Delegates to the shared harness (Harness/GeneratorTestHarness.cs), which builds the base
    // metadata reference set once per process instead of once per test. Return shape/semantics are
    // unchanged: generator diagnostics followed by post-generation compile diagnostics.
    private static ImmutableArray<Diagnostic> RunGenerator(string source)
    {
        return GeneratorTestHarness.Run(source).AllDiagnostics;
    }
}
