//-----------------------------------------------------------------------
// <copyright file="GenericFormatterSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Serialization;
using Akka.Serialization.V2.Tests.Harness;
using FluentAssertions;
using MessagePack;
using Microsoft.CodeAnalysis;
using SerializerFoundation;
using Xunit;

namespace Akka.Serialization.V2.Tests;

/// <summary>
/// Regression coverage for issue 8821: a closed generic formatter, and a non-generic formatter
/// nested in a generic containing type, must keep every type argument in the generated serializer.
/// Dropping those arguments produces CS0305 in the generated file.
/// </summary>
public sealed class GenericFormatterSpec : IAsyncLifetime
{
    private ActorSystem _system = null!;
    private GenericFormatterRoundTripSerializer _serializer = null!;

    public ValueTask InitializeAsync()
    {
        _system = ActorSystem.Create("generic-formatter-spec");
        _serializer = new GenericFormatterRoundTripSerializer((ExtendedActorSystem)_system);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _system.Terminate();
    }

    [Fact(DisplayName = "Should_CompileAndEmitTypeArguments_When_FormatterIsClosedGeneric")]
    public void Should_CompileAndEmitTypeArguments_When_FormatterIsClosedGeneric()
    {
        var result = GeneratorTestHarness.Run(ClosedGenericFormatterSource);

        result.AllDiagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(diagnostic => diagnostic.ToString()).Should().BeEmpty();
        result.CompileDiagnostics.Should().NotContain(diagnostic => diagnostic.Id == "CS0305");

        var generated = result.GeneratedSources.Values.Should().ContainSingle().Subject;
        generated.Should().Contain("private readonly global::GenericFormatterSample.StringValueFormatter<global::GenericFormatterSample.Sku>");
        generated.Should().Contain("new global::GenericFormatterSample.StringValueFormatter<global::GenericFormatterSample.Sku>()");
        generated.Should().NotContain("global::GenericFormatterSample.StringValueFormatter _akkaFormatter");
        generated.Should().NotContain("new global::GenericFormatterSample.StringValueFormatter()");
    }

    [Fact(DisplayName = "Should_CompileAndEmitContainingTypeArguments_When_FormatterIsNestedInGenericType")]
    public void Should_CompileAndEmitContainingTypeArguments_When_FormatterIsNestedInGenericType()
    {
        var result = GeneratorTestHarness.Run(NestedGenericFormatterSource);

        result.AllDiagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(diagnostic => diagnostic.ToString()).Should().BeEmpty();
        result.CompileDiagnostics.Should().NotContain(diagnostic => diagnostic.Id == "CS0305");

        var generated = result.GeneratedSources.Values.Should().ContainSingle().Subject;
        generated.Should().Contain("private readonly global::GenericFormatterSample.Formatters<global::GenericFormatterSample.Sku>.Closed");
        generated.Should().Contain("new global::GenericFormatterSample.Formatters<global::GenericFormatterSample.Sku>.Closed()");
        generated.Should().NotContain("global::GenericFormatterSample.Formatters.Closed");
    }

    [Fact(DisplayName = "Should_RoundTrip_When_FieldUsesClosedGenericFormatter")]
    public void Should_RoundTrip_When_FieldUsesClosedGenericFormatter()
    {
        var message = new GenericFormatterPlaceOrder(new GenericFormatterSku("ABC-123"), Quantity: 2);

        var bytes = _serializer.ToBinary(message);
        var roundTripped = (GenericFormatterPlaceOrder)_serializer.FromBinary(bytes, _serializer.Manifest(message));

        roundTripped.Should().Be(message);
    }

    private const string SharedTypes = """
        public interface IGenericFormatterProtocol
        {
        }

        public readonly record struct Sku(string Value) : IStringValue<Sku>
        {
            public static Sku From(string value) => new(value);
        }

        public interface IStringValue<TSelf> where TSelf : IStringValue<TSelf>
        {
            string Value { get; }
            static abstract TSelf From(string value);
        }

        [AkkaSerializable(Manifest = "place-order-v1")]
        public sealed record PlaceOrder(
            [property: AkkaField(0)] Sku Sku,
            [property: AkkaField(1)] int Quantity) : IGenericFormatterProtocol;
        """;

    private const string ClosedGenericFormatterSource = """
        #nullable enable
        using Akka.Actor;
        using Akka.Serialization.V2;
        using MessagePack;
        using SerializerFoundation;

        namespace GenericFormatterSample;

        """ + SharedTypes + """

        public sealed class StringValueFormatter<T> : IAkkaMessagePackFormatter<T> where T : IStringValue<T>
        {
            public void Write(ref BufferWriterWriteBuffer writer, T value) => writer.WriteString(value.Value);
            public T Read(ref MessagePackReader reader) => T.From(reader.ReadString() ?? string.Empty);
            public int SizeOf(T value) => Akka.Serialization.SerializerV2.UnknownSize;
        }

        [AkkaSerializer<IGenericFormatterProtocol>("generic-formatter", 188211)]
        [AkkaSerializerFormatter<Sku, StringValueFormatter<Sku>>]
        public sealed partial class GenericFormatterSerializer : AkkaSerializer
        {
            public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
        }
        """;

    private const string NestedGenericFormatterSource = """
        #nullable enable
        using Akka.Actor;
        using Akka.Serialization.V2;
        using MessagePack;
        using SerializerFoundation;

        namespace GenericFormatterSample;

        """ + SharedTypes + """

        public static class Formatters<T> where T : IStringValue<T>
        {
            public sealed class Closed : IAkkaMessagePackFormatter<T>
            {
                public void Write(ref BufferWriterWriteBuffer writer, T value) => writer.WriteString(value.Value);
                public T Read(ref MessagePackReader reader) => T.From(reader.ReadString() ?? string.Empty);
                public int SizeOf(T value) => Akka.Serialization.SerializerV2.UnknownSize;
            }
        }

        [AkkaSerializer<IGenericFormatterProtocol>("nested-generic-formatter", 188212)]
        [AkkaSerializerFormatter<Sku, Formatters<Sku>.Closed>]
        public sealed partial class NestedGenericFormatterSerializer : AkkaSerializer
        {
            public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
        }
        """;
}

internal interface IGenericFormatterRoundTripProtocol
{
}

internal readonly record struct GenericFormatterSku(string Value) : IGenericFormatterStringValue<GenericFormatterSku>
{
    public static GenericFormatterSku From(string value) => new(value);
}

internal interface IGenericFormatterStringValue<TSelf> where TSelf : IGenericFormatterStringValue<TSelf>
{
    string Value { get; }
    static abstract TSelf From(string value);
}

internal sealed class GenericFormatterStringValueFormatter<T> : IAkkaMessagePackFormatter<T>
    where T : IGenericFormatterStringValue<T>
{
    public void Write(ref BufferWriterWriteBuffer writer, T value) => writer.WriteString(value.Value);

    public T Read(ref MessagePackReader reader) => T.From(reader.ReadString() ?? string.Empty);

    public int SizeOf(T value) => SerializerV2.UnknownSize;
}

[AkkaSerializable(Manifest = "generic-formatter-place-order-v1")]
internal sealed record GenericFormatterPlaceOrder(
    [property: AkkaField(0)] GenericFormatterSku Sku,
    [property: AkkaField(1)] int Quantity) : IGenericFormatterRoundTripProtocol;

[AkkaSerializer<IGenericFormatterRoundTripProtocol>("generic-formatter-round-trip", 188213)]
[AkkaSerializerFormatter<GenericFormatterSku, GenericFormatterStringValueFormatter<GenericFormatterSku>>]
internal sealed partial class GenericFormatterRoundTripSerializer : AkkaSerializer
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}
