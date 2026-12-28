//-----------------------------------------------------------------------
// <copyright file="IgnoredFieldAnnotationsSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System.Linq;
using Akka.Serialization.V2.Tests.Harness;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Akka.Serialization.V2.Tests;

public sealed class IgnoredFieldAnnotationsSpec
{
    [Theory(DisplayName = "Should warn about ignored field annotations on unmarked public and internal types")]
    [InlineData("public sealed record Payload([property: AkkaField(0)] int Value);")]
    [InlineData("internal sealed record Payload([property: AkkaField(0)] int Value);")]
    [InlineData("public sealed class Payload { [AkkaField(0)] public int Value; }")]
    [InlineData("using Field = Akka.Serialization.V2.AkkaFieldAttribute; public readonly record struct Payload([property: Field(0)] int Value);")]
    public void Should_Warn_When_ContainingTypeIsUnmarked(string declaration)
    {
        var source = $$"""
            using Akka.Serialization.V2;
            {{declaration}}
            """;

        var result = GeneratorTestHarness.Run(source);

        var diagnostic = result.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG047").Subject;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostic.GetMessage().Should().Contain("Payload").And.Contain("[AkkaSerializable]");
        source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length).Should().Be("Payload");
        result.CompileDiagnostics.Should().NotContain(d => d.Severity == DiagnosticSeverity.Error);
    }

    [Theory(DisplayName = "Should not warn about annotations that a marked type declares or inherits, or on enum members")]
    [InlineData("public abstract class Base { [AkkaField(0)] public int Value { get; set; } }")]
    [InlineData("public class Base { [AkkaField(0)] public int Value { get; set; } } [AkkaSerializable] public sealed class Sub : Base { [AkkaField(1)] public int Other { get; set; } }")]
    [InlineData("public enum Payload { [AkkaField(0)] First, Second }")]
    [InlineData("[AkkaSerializable] public sealed partial record Payload; public sealed partial record Payload([property: AkkaField(0)] int Value);")]
    public void Should_NotWarn_When_AnnotationsAreNotIgnoredFields(string declaration)
    {
        var result = GeneratorTestHarness.Run("using Akka.Serialization.V2;\n" + declaration);

        result.GeneratorDiagnostics.Should().NotContain(d => d.Id == "AKKASG047");
    }

    [Theory(DisplayName = "Should warn once per derived type about inherited annotated members that are serialized or hidden")]
    [InlineData("public abstract class Base { [AkkaField(1)] public int A { get; set; } } [AkkaSerializable(Manifest = \"m\")] public sealed class Derived : Base { [AkkaField(2)] public int B { get; set; } }", "AKKASG056", "Base: A")]
    [InlineData("public abstract class Base { [AkkaField(1)] public abstract int A { get; } } [AkkaSerializable(Manifest = \"m\")] public sealed class Derived : Base { public Derived(int a) { A = a; } public override int A { get; } }", "AKKASG056", "Base: A")]
    // Two levels and two serializers: still one warning, listing each member under its declaring type and not the type's own.
    [InlineData("public interface IOne { } public interface ITwo { } public abstract class Root { [AkkaField(1)] public int RootA { get; set; } } public abstract class Mid : Root { [AkkaField(2)] public string? MidB { get; set; } } [AkkaSerializable(Manifest = \"m\")] public sealed class Leaf : Mid, IOne, ITwo { [AkkaField(3)] public int Own { get; set; } } [AkkaSerializer<IOne>(\"one\", 130201)] public sealed partial class SerOne : AkkaSerializer { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); } [AkkaSerializer<ITwo>(\"two\", 130202)] public sealed partial class SerTwo : AkkaSerializer { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }", "AKKASG056", "Leaf|Root: RootA|Mid: MidB")]
    // A `new` member without [AkkaField] drops the annotated base member: warn at the hiding member.
    [InlineData("public class Base { [AkkaField(1)] public string Name { get; set; } = \"\"; } [AkkaSerializable(Manifest = \"m\")] public sealed class Derived : Base { public new string Name => \"x\"; [AkkaField(2)] public int B { get; set; } }", "AKKASG057", "Name|Derived|Base")]
    public void Should_WarnOncePerType_When_AnnotatedMembersAreInherited(string declarations, string id, string messageParts)
    {
        var result = GeneratorTestHarness.Run("#nullable enable\nusing Akka.Serialization.V2;\nnamespace InheritedFieldDiagnostics;\n" + declarations);

        var warning = result.GeneratorDiagnostics.Where(d => d.Id == id).Should().ContainSingle().Subject;
        warning.Severity.Should().Be(DiagnosticSeverity.Warning);
        foreach (var part in messageParts.Split('|'))
            warning.GetMessage().Should().Contain(part);
        warning.GetMessage().Should().NotContain("Own");
    }

    [Fact(DisplayName = "Should recognize aliased field annotations on unmarked generic indexers")]
    public void Should_Warn_When_GenericIndexerUsesAttributeAlias()
    {
        var result = GeneratorTestHarness.Run("""
            using Field = Akka.Serialization.V2.AkkaFieldAttribute;
            public sealed class Payload<T>
            {
                [Field(0)] public T this[int index] => default!;
            }
            """);

        result.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG047");
        result.CompileDiagnostics.Should().NotContain(d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact(DisplayName = "Should report ignored annotations once per partial containing type")]
    public void Should_ReportOnce_When_UnmarkedTypeIsPartial()
    {
        var result = GeneratorTestHarness.Run(new[]
        {
            new SourceFile("First.cs", """
                using Akka.Serialization.V2;
                public sealed partial class Payload
                {
                    [AkkaField(0)] public int First { get; init; }
                }
                """),
            new SourceFile("Second.cs", """
                using Akka.Serialization.V2;
                public sealed partial class Payload
                {
                    [AkkaField(1)] public int Second { get; init; }
                }
                """)
        });

        result.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG047");
    }

    [Fact(DisplayName = "Should accept field annotations on marked nested and generic payloads")]
    public void Should_NotWarn_When_ContainingTypeIsMarked()
    {
        var result = GeneratorTestHarness.Run("""
            using Akka.Serialization.V2;
            [AkkaSerializable]
            public sealed record Payload([property: AkkaField(0)] int Value);
            [AkkaSerializable]
            public sealed record Envelope<T>([property: AkkaField(0)] T Value);
            """);

        result.GeneratorDiagnostics.Should().NotContain(d => d.Id == "AKKASG047");
    }

    [Fact(DisplayName = "Should warn about unused field annotations even when a formatter handles the type")]
    public void Should_Warn_When_CustomFormatterHandlesUnmarkedType()
    {
        var result = GeneratorTestHarness.Run("""
            using Akka.Serialization.V2;
            using MessagePack;
            using SerializerFoundation;
            public interface IProtocol { }
            public sealed record Payload([property: AkkaField(0)] int Value);
            [AkkaSerializable(Manifest = "message")]
            public sealed record Message([property: AkkaField(0)] Payload Value) : IProtocol;
            public sealed class PayloadFormatter : IAkkaMessagePackFormatter<Payload>
            {
                public void Write(ref BufferWriterWriteBuffer writer, Payload value) => writer.WriteInt32(value.Value);
                public Payload Read(ref MessagePackReader reader) => new(reader.ReadInt32());
                public int SizeOf(Payload value) => 5;
            }
            [AkkaSerializer<IProtocol>("sample", 120899)]
            [AkkaSerializerFormatter<Payload, PayloadFormatter>]
            public sealed partial class SampleSerializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }
            """);

        result.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "AKKASG047");
        result.AllDiagnostics.Should().NotContain(d => d.Severity == DiagnosticSeverity.Error);
        result.GeneratedSources.Should().ContainSingle();
    }

    [Fact(DisplayName = "Should allow standard suppression of ignored field annotations")]
    public void Should_SuppressWarning_When_PragmaDisablesDiagnostic()
    {
        var result = GeneratorTestHarness.Run("""
            using Akka.Serialization.V2;
            #pragma warning disable AKKASG047
            public sealed record Payload([property: AkkaField(0)] int Value);
            #pragma warning restore AKKASG047
            """);

        CompilationWithAnalyzers.GetEffectiveDiagnostics(result.GeneratorDiagnostics, result.OutputCompilation)
            .Should().NotContain(d => d.Id == "AKKASG047" && !d.IsSuppressed);
    }
}
