//-----------------------------------------------------------------------
// <copyright file="InheritanceDispatchOrderingSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Linq;
using Akka.Serialization.V2.Tests.Harness;
using FluentAssertions;
using Microsoft.CodeAnalysis;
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
            public void Write(ref MessagePackWriter writer, FormatterBase value) => writer.Write(0);
            public FormatterBase Read(ref MessagePackReader reader) => new FormatterBase();
            public int SizeOf(FormatterBase value) => 1;
        }

        public sealed class FormatterSubFormatter : IAkkaMessagePackFormatter<FormatterSub>
        {
            public void Write(ref MessagePackWriter writer, FormatterSub value) => writer.Write(0);
            public FormatterSub Read(ref MessagePackReader reader) => new FormatterSub();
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
            result.GeneratedSources["InheritanceFormatterSerializer.AkkaSerialization.g.cs"],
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
            result.GeneratedSources["InheritanceSerializableSerializer.AkkaSerialization.g.cs"],
            "global::InheritanceOrdering.SerializableSub",
            "global::InheritanceOrdering.SerializableBase");
    }

    private static void AssertSubtypeArmPrecedesBaseArm(string generated, string subtype, string baseType)
    {
        AssertArmOrder(generated, subtype + " => ", baseType + " => ");
        AssertArmOrder(generated, "case " + subtype + " message:", "case " + baseType + " message:");
        AssertArmOrder(generated, subtype + " message => SizeOf", baseType + " message => SizeOf");
    }

    private static void AssertArmOrder(string generated, string subtypeArm, string baseArm)
    {
        var subtypeIndex = generated.IndexOf(subtypeArm, StringComparison.Ordinal);
        var baseIndex = generated.IndexOf(baseArm, StringComparison.Ordinal);

        subtypeIndex.Should().BeGreaterOrEqualTo(0, "the generated serializer should contain the subtype dispatch arm");
        baseIndex.Should().BeGreaterOrEqualTo(0, "the generated serializer should contain the base type dispatch arm");
        subtypeIndex.Should().BeLessThan(baseIndex, "the subtype type-test arm must precede the base type's arm");
    }
}
