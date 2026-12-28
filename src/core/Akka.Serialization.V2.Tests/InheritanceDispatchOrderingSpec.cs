//-----------------------------------------------------------------------
// <copyright file="InheritanceDispatchOrderingSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System.Linq;
using Akka.Serialization.V2.Tests.Harness;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Akka.Serialization.V2.Tests;

/// <summary>
/// Regression coverage for issue 9103: when a serializer handles both a base type and a subtype,
/// every type-test dispatch arm for the subtype must precede the base type's arm. The C# compiler
/// rejects the opposite order as unreachable code.
/// </summary>
public sealed class InheritanceDispatchOrderingSpec
{
    private const string FormatterSource = """
        #nullable enable
        using Akka.Actor;
        using Akka.Serialization.V2;
        using MessagePack;
        using SerializerFoundation;

        namespace InheritanceOrdering;

        public interface IReproProtocol
        {
        }

        public class FormatterBase
        {
        }

        public sealed class FormatterSub : FormatterBase
        {
        }

        public sealed class FormatterBaseFormatter : IAkkaMessagePackFormatter<FormatterBase>
        {
            public void Write(ref BufferWriterWriteBuffer writer, FormatterBase value) => writer.WriteByte(0);
            public FormatterBase Read(ref MessagePackReader reader)
            {
                reader.ReadByte();
                return new FormatterBase();
            }
            public int SizeOf(FormatterBase value) => 1;
        }

        public sealed class FormatterSubFormatter : IAkkaMessagePackFormatter<FormatterSub>
        {
            public void Write(ref BufferWriterWriteBuffer writer, FormatterSub value) => writer.WriteByte(0);
            public FormatterSub Read(ref MessagePackReader reader)
            {
                reader.ReadByte();
                return new FormatterSub();
            }
            public int SizeOf(FormatterSub value) => 1;
        }

        [AkkaSerializer<IReproProtocol>("inheritance-formatter-repro", 150990)]
        [AkkaSerializerIncludes<FormatterBase>(Manifest = "base")]
        [AkkaSerializerIncludes<FormatterSub>(Manifest = "sub")]
        [AkkaSerializerFormatter<FormatterBase, FormatterBaseFormatter>]
        [AkkaSerializerFormatter<FormatterSub, FormatterSubFormatter>]
        public sealed partial class InheritanceFormatterSerializer : AkkaSerializer
        {
            public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
        }
        """;

    private const string SerializableSource = """
        #nullable enable
        using Akka.Actor;
        using Akka.Serialization.V2;

        namespace InheritanceOrdering;

        public interface IReproProtocol
        {
        }

        [AkkaSerializable(Manifest = "base", AllowEmpty = true)]
        public class SerializableBase : IReproProtocol
        {
        }

        [AkkaSerializable(Manifest = "sub", AllowEmpty = true)]
        public sealed class SerializableSub : SerializableBase
        {
        }

        [AkkaSerializer<IReproProtocol>("inheritance-serializable-repro", 150991)]
        public sealed partial class InheritanceSerializableSerializer : AkkaSerializer
        {
            public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
        }
        """;

    [Fact(DisplayName = "Should_Compile_When_FormatterBackedBaseTypeIsIncludedBeforeSubtype")]
    public void Should_Compile_When_FormatterBackedBaseTypeIsIncludedBeforeSubtype()
    {
        var result = GeneratorTestHarness.Run(FormatterSource);

        result.CompileDiagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(diagnostic => diagnostic.ToString()).Should().BeEmpty();
        AssertSubtypeArmPrecedesBaseArm(
            result.GeneratedSources["InheritanceOrdering.InheritanceFormatterSerializer.AkkaSerialization.g.cs"],
            "global::InheritanceOrdering.FormatterSub",
            "global::InheritanceOrdering.FormatterBase");
    }

    [Fact(DisplayName = "Should_Compile_When_AkkaSerializableBaseTypeIsDeclaredBeforeSubtype")]
    public void Should_Compile_When_AkkaSerializableBaseTypeIsDeclaredBeforeSubtype()
    {
        var result = GeneratorTestHarness.Run(SerializableSource);

        result.CompileDiagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(diagnostic => diagnostic.ToString()).Should().BeEmpty();
        AssertSubtypeArmPrecedesBaseArm(
            result.GeneratedSources["InheritanceOrdering.InheritanceSerializableSerializer.AkkaSerialization.g.cs"],
            "global::InheritanceOrdering.SerializableSub",
            "global::InheritanceOrdering.SerializableBase");
    }

    private static void AssertSubtypeArmPrecedesBaseArm(string generated, string subtype, string baseType)
    {
        var methods = CSharpSyntaxTree.ParseText(generated).GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>();
        foreach (var name in new[] { "Manifest", "SerializeMessagePack", "SizeHint" })
        {
            var method = methods.Single(candidate => candidate.Identifier.ValueText == name);
            var types = method.DescendantNodes().OfType<PatternSyntax>()
                .Where(pattern => pattern.Parent is SwitchExpressionArmSyntax or CasePatternSwitchLabelSyntax)
                .Select(pattern => pattern is DeclarationPatternSyntax declaration ? declaration.Type.ToString() : pattern.ToString())
                .Where(type => type == subtype || type == baseType).ToList();

            types.Should().Contain(subtype, "{0} must dispatch the subtype", name);
            types.IndexOf(baseType).Should().BeGreaterThan(types.LastIndexOf(subtype),
                "{0} must dispatch all subtype arms before its first base arm", name);
        }
    }
}
