//-----------------------------------------------------------------------
// <copyright file="AkkaOptionFieldSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Serialization.V2.Tests.Harness;
using Akka.Util;
using FluentAssertions;
using MessagePack;
using Microsoft.CodeAnalysis;
using Xunit;
using static Akka.Serialization.V2.Tests.Harness.DiagnosticSource;

namespace Akka.Serialization.V2.Tests;

/// <summary>
/// <c>Akka.Util.Option&lt;T&gt;</c> fields are written exactly as an optional <c>T</c>: None is nil and
/// Some(v) is whatever a non-nullable <c>T</c> field writes. These specs pin that equivalence byte for
/// byte against a <c>T?</c> twin, plus round trips, size hints and constructor reconstruction.
/// </summary>
public sealed class AkkaOptionFieldSpec : IAsyncLifetime
{
    private ActorSystem _system = null!;
    private OptionFieldSerializer _serializer = null!;

    public ValueTask InitializeAsync()
    {
        _system = ActorSystem.Create("akka-option-field-spec");
        _serializer = new OptionFieldSerializer((ExtendedActorSystem)_system);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _system.Terminate();
    }

    private static OptionAll Populated() => new(
        new OptNested("inner", 7),
        "text",
        42,
        new OptForeign("foreign"),
        OptKind.Second,
        new List<int> { 1, 2, 3 });

    private static OptionAll Empty() => new(
        Option<OptNested>.None,
        Option<string>.None,
        Option<int>.None,
        Option<OptForeign>.None,
        Option<OptKind>.None,
        Option<List<int>>.None);

    [Fact(DisplayName = "Should_RoundTripEveryInnerKind_When_OptionsAreSome")]
    public void Should_RoundTripEveryInnerKind_When_OptionsAreSome()
    {
        var recovered = RoundTrip(Populated());

        recovered.Nested.Should().Be(Option<OptNested>.Create(new OptNested("inner", 7)));
        recovered.Text.Should().Be(Option<string>.Create("text"));
        recovered.Number.Should().Be(Option<int>.Create(42));
        recovered.Foreign.Should().Be(Option<OptForeign>.Create(new OptForeign("foreign")));
        recovered.Kind.Should().Be(Option<OptKind>.Create(OptKind.Second));
        recovered.Numbers.HasValue.Should().BeTrue();
        recovered.Numbers.Value.Should().Equal(1, 2, 3);
    }

    [Fact(DisplayName = "Should_RoundTripEveryInnerKind_When_OptionsAreNone")]
    public void Should_RoundTripEveryInnerKind_When_OptionsAreNone()
    {
        var recovered = RoundTrip(Empty());

        recovered.Nested.HasValue.Should().BeFalse();
        recovered.Text.HasValue.Should().BeFalse();
        recovered.Number.HasValue.Should().BeFalse();
        recovered.Foreign.HasValue.Should().BeFalse();
        recovered.Kind.HasValue.Should().BeFalse();
        recovered.Numbers.HasValue.Should().BeFalse();
    }

    [Fact(DisplayName = "Should_ReadMissingOptionFieldsAsNone_When_TheWireOmitsThem")]
    public void Should_ReadMissingOptionFieldsAsNone_When_TheWireOmitsThem()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        writer.WriteMapHeader(0);
        writer.Flush();

        var recovered = _serializer.Deserialize(new ReadOnlySequence<byte>(buffer.WrittenMemory), OptionAll.ManifestName)
            .Should().BeOfType<OptionAll>().Subject;

        recovered.Nested.HasValue.Should().BeFalse();
        recovered.Number.HasValue.Should().BeFalse();
    }

    [Fact(DisplayName = "Should_WriteTheSameBytesAsANullableTwin_When_OptionsAreSome")]
    public void Should_WriteTheSameBytesAsANullableTwin_When_OptionsAreSome()
    {
        var option = Populated();
        var twin = new OptionTwin(new OptNested("inner", 7), "text", 42, new OptForeign("foreign"), OptKind.Second, new List<int> { 1, 2, 3 });

        _serializer.ToBinary(option).Should().Equal(_serializer.ToBinary(twin));
    }

    [Fact(DisplayName = "Should_WriteTheSameBytesAsANullableTwin_When_OptionsAreNone")]
    public void Should_WriteTheSameBytesAsANullableTwin_When_OptionsAreNone()
    {
        var twin = new OptionTwin(null, null, null, null, null, null);

        _serializer.ToBinary(Empty()).Should().Equal(_serializer.ToBinary(twin));
    }

    [Fact(DisplayName = "Should_WriteTheSameBytesAsANullableTwin_When_OptionsAreMixed")]
    public void Should_WriteTheSameBytesAsANullableTwin_When_OptionsAreMixed()
    {
        var option = new OptionAll(
            Option<OptNested>.None, "only-text", Option<int>.None, new OptForeign("f"),
            Option<OptKind>.None, Option<List<int>>.None);
        var twin = new OptionTwin(null, "only-text", null, new OptForeign("f"), null, null);

        _serializer.ToBinary(option).Should().Equal(_serializer.ToBinary(twin));
    }

    [Fact(DisplayName = "Should_WriteNilForNoneAndTheBareValueForSome_When_AnOptionIsSerialized")]
    public void Should_WriteNilForNoneAndTheBareValueForSome_When_AnOptionIsSerialized()
    {
        var some = _serializer.ToBinary(new OptionSingle(5));
        var none = _serializer.ToBinary(new OptionSingle(Option<int>.None));

        some.Should().Equal(0x81, 0x01, 0x05); // map(1), key 1, positive fixint 5
        none.Should().Equal(0x81, 0x01, 0xc0); // map(1), key 1, nil
    }

    [Fact(DisplayName = "Should_ReportExactSizeHints_When_OptionsAreSomeOrNone")]
    public void Should_ReportExactSizeHints_When_OptionsAreSomeOrNone()
    {
        _serializer.SizeHint(Populated()).Should().Be(_serializer.ToBinary(Populated()).Length);
        _serializer.SizeHint(Empty()).Should().Be(_serializer.ToBinary(Empty()).Length);
    }

    [Fact(DisplayName = "Should_ReconstructThroughTheConstructor_When_TheDomainTypeHasGetOnlyOptionProperties")]
    public void Should_ReconstructThroughTheConstructor_When_TheDomainTypeHasGetOnlyOptionProperties()
    {
        var withValues = RoundTrip(new OptionDomain(new OptNested("n", 1), 9));
        var withoutValues = RoundTrip(new OptionDomain(Option<OptNested>.None, Option<int>.None));

        withValues.Nested.Should().Be(Option<OptNested>.Create(new OptNested("n", 1)));
        withValues.Number.Should().Be(Option<int>.Create(9));
        withoutValues.Nested.HasValue.Should().BeFalse();
        withoutValues.Number.HasValue.Should().BeFalse();
        _serializer.SizeHint(withValues).Should().Be(_serializer.ToBinary(withValues).Length);
    }

    [Fact(DisplayName = "Should_UseTheRegisteredFormatterForTheInnerValue_When_TheOptionIsSome")]
    public void Should_UseTheRegisteredFormatterForTheInnerValue_When_TheOptionIsSome()
    {
        var bytes = _serializer.ToBinary(new OptionForeignOnly(new OptForeign("abc")));
        var reader = new MessagePackReader(new ReadOnlySequence<byte>(bytes));

        reader.ReadMapHeader().Should().Be(1);
        reader.ReadInt32().Should().Be(1);
        reader.ReadString().Should().Be("foreign:abc"); // OptForeignFormatter's own encoding
        reader.Consumed.Should().Be(bytes.Length);
    }

    private T RoundTrip<T>(T message)
        where T : class, IOptionProtocol
    {
        var bytes = _serializer.ToBinary(message);
        return _serializer.FromBinary(bytes, _serializer.Manifest(message)).Should().BeOfType<T>().Subject;
    }

    // ------------------------------------------------------------------------------------------
    // Diagnostics
    // ------------------------------------------------------------------------------------------

    [Theory(DisplayName = "Should_ReportAKKASG003_When_TheOptionShapeCannotBeAnOptionalValue")]
    [InlineData("Akka.Util.Option<Akka.Util.Option<int>>")]
    [InlineData("Akka.Util.Option<string?>")]
    [InlineData("Akka.Util.Option<int?>")]
    [InlineData("Akka.Util.Option<object>")]
    [InlineData("List<Akka.Util.Option<int>>")]
    [InlineData("Dictionary<string, Akka.Util.Option<int>>")]
    public void Should_ReportAKKASG003_When_TheOptionShapeCannotBeAnOptionalValue(string fieldType)
    {
        var run = Run(string.Empty, $"[property: AkkaField(1)] {fieldType} Value");

        run.Errors.Should().ContainSingle(d => d.Id == "AKKASG003");
    }

    [Fact(DisplayName = "Should_GenerateCompilableCode_When_OptionFieldsHoldEverySupportedInnerKind")]
    public void Should_GenerateCompilableCode_When_OptionFieldsHoldEverySupportedInnerKind()
    {
        var run = Run(
            ForeignFormatterAttribute,
            "[property: AkkaField(1)] Akka.Util.Option<string> A, [property: AkkaField(2)] Akka.Util.Option<int> B, " +
            "[property: AkkaField(3)] Akka.Util.Option<Foreign> C, [property: AkkaField(4)] Akka.Util.Option<IActorRef> D, " +
            "[property: AkkaField(5)] Akka.Util.Option<List<string>> E, [property: AkkaField(6)] Akka.Util.Option<Guid> F, " +
            "[property: AkkaField(7)] Akka.Util.Option<ImmutableArray<int>> G, [property: AkkaField(8)] Akka.Util.Option<byte[]> H");

        run.Errors.Should().BeEmpty();
        run.Result.CompileDiagnostics
            .Where(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning && diagnostic.Id != "CS1701")
            .Select(diagnostic => diagnostic.ToString())
            .Should().BeEmpty("generated option code must compile without warnings under #nullable enable");
    }
}

public interface IOptionProtocol
{
}

public enum OptKind
{
    First = 1,
    Second = 2
}

[AkkaSerializable]
public sealed record OptNested(
    [property: AkkaField(1)] string Name,
    [property: AkkaField(2)] int Count);

/// <summary>An unannotated type served by <see cref="OptForeignFormatter"/>.</summary>
public sealed record OptForeign(string Value);

public sealed class OptForeignFormatter : IAkkaMessagePackFormatter<OptForeign>
{
    private const string Prefix = "foreign:";

    public void Write(ref MessagePackWriter writer, OptForeign value) => writer.Write(Prefix + value.Value);

    public OptForeign Read(ref MessagePackReader reader) => new((reader.ReadString() ?? string.Empty).Substring(Prefix.Length));

    public int SizeOf(OptForeign value) => MessagePackSizes.SizeOfString(Prefix + value.Value);
}

[AkkaSerializable(Manifest = ManifestName)]
public sealed record OptionAll(
    [property: AkkaField(1)] Option<OptNested> Nested,
    [property: AkkaField(2)] Option<string> Text,
    [property: AkkaField(3)] Option<int> Number,
    [property: AkkaField(4)] Option<OptForeign> Foreign,
    [property: AkkaField(5)] Option<OptKind> Kind,
    [property: AkkaField(6)] Option<List<int>> Numbers) : IOptionProtocol
{
    public const string ManifestName = "opt-all-v1";
}

/// <summary>Same field indices as <see cref="OptionAll"/>, with <c>T?</c> where that has <c>Option&lt;T&gt;</c>.</summary>
[AkkaSerializable(Manifest = "opt-twin-v1")]
public sealed record OptionTwin(
    [property: AkkaField(1)] OptNested? Nested,
    [property: AkkaField(2)] string? Text,
    [property: AkkaField(3)] int? Number,
    [property: AkkaField(4)] OptForeign? Foreign,
    [property: AkkaField(5)] OptKind? Kind,
    [property: AkkaField(6)] List<int>? Numbers) : IOptionProtocol;

[AkkaSerializable(Manifest = "opt-single-v1")]
public sealed record OptionSingle(
    [property: AkkaField(1)] Option<int> Number) : IOptionProtocol;

[AkkaSerializable(Manifest = "opt-foreign-only-v1")]
public sealed record OptionForeignOnly(
    [property: AkkaField(1)] Option<OptForeign> Foreign) : IOptionProtocol;

/// <summary>The Akka domain shape: a sealed class with get-only option properties assigned in its constructor.</summary>
[AkkaSerializable(Manifest = "opt-domain-v1")]
public sealed class OptionDomain : IOptionProtocol
{
    public OptionDomain(Option<OptNested> nested, Option<int> number)
    {
        Nested = nested;
        Number = number;
    }

    [AkkaField(1)]
    public Option<OptNested> Nested { get; }

    [AkkaField(2)]
    public Option<int> Number { get; }
}

[AkkaSerializer<IOptionProtocol>("option-fields", 120850)]
[AkkaSerializerFormatter<OptForeign, OptForeignFormatter>]
public sealed partial class OptionFieldSerializer : AkkaSerializer
{
    public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
}
