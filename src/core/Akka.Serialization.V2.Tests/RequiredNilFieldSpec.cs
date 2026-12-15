//-----------------------------------------------------------------------
// <copyright file="RequiredNilFieldSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Collections;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Serialization.V2.Tests.Harness;
using FluentAssertions;
using MessagePack;
using SerializerFoundation;
using Xunit;

namespace Akka.Serialization.V2.Tests;

/// <summary>
/// Reading a required reference-typed member: a key that holds nil reads as null, because such bytes are
/// stored and cannot be repaired, while a missing key is still an error.
/// </summary>
public sealed class RequiredNilFieldSpec : IAsyncLifetime
{
    private ActorSystem _system = null!;

    public ValueTask InitializeAsync()
    {
        _system = ActorSystem.Create("required-nil-field-spec");
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _system.Terminate();
    }

    [Theory(DisplayName = "Should_ReadNilAsNullAndRejectAMissingKey_When_ReferenceFieldIsRequired")]
    [InlineData("object", "enable")]
    [InlineData("object", "disable")]
    [InlineData("string", "enable")]
    [InlineData("byte[]", "enable")]
    [InlineData("Nested", "enable")]
    [InlineData("Shape", "enable")]
    [InlineData("IActorRef", "enable")]
    [InlineData("Opaque", "enable")]
    [InlineData("List<int>", "enable")]
    public void Should_ReadNilAsNullAndRejectAMissingKey_When_ReferenceFieldIsRequired(string type, string nullableContext)
    {
        var (serializer, messageType) = Build(type, nullableContext);

        var read = serializer.Deserialize(Bytes(includeNil: true), "message");
        var missing = () => serializer.Deserialize(Bytes(includeNil: false), "message");

        messageType.GetProperty("Value")!.GetValue(read).Should().BeNull();
        messageType.GetProperty("Tag")!.GetValue(read).Should().Be(7);
        missing.Should().Throw<SerializationException>();
    }

    [Theory(DisplayName = "Should_RejectNullOnWriteOnlyForNonNullableMembers_When_NullableAnnotationsAreEnabled")]
    [InlineData("string", "enable", true)]
    [InlineData("object", "enable", true)]
    [InlineData("List<int>", "enable", true)]
    [InlineData("Nested", "enable", true)]
    [InlineData("Wrapper<string>", "enable", false)]
    [InlineData("string?", "enable", false)]
    [InlineData("byte[]?", "enable", false)]
    [InlineData("object?", "enable", false)]
    [InlineData("IActorRef?", "enable", false)]
    [InlineData("List<int>?", "enable", false)]
    [InlineData("Nested?", "enable", false)]
    [InlineData("Shape?", "enable", false)]
    [InlineData("string", "disable", false)]
    [InlineData("byte[]", "disable", false)]
    [InlineData("object", "disable", false)]
    [InlineData("IActorRef", "disable", false)]
    [InlineData("List<int>", "disable", false)]
    [InlineData("Nested", "disable", false)]
    [InlineData("Shape", "disable", false)]
    [InlineData("field:string", "enable", true)]
    [InlineData("field:List<int>", "enable", true)]
    [InlineData("field:string?", "enable", false)]
    [InlineData("field:string", "disable", false)]
    public void Should_RejectNullOnWriteOnlyForNonNullableMembers_When_NullableAnnotationsAreEnabled(string type, string nullableContext, bool throws)
    {
        var (serializer, messageType) = Build(type, nullableContext);
        var buffer = new ArrayBufferWriter<byte>();
        var message = Activator.CreateInstance(messageType, null, 7)!;

        if (throws)
        {
            var write = () => serializer.Serialize(message, buffer);
            write.Should().Throw<SerializationException>().Which.Message.Should().Contain("Field [Value] on [").And.Contain("is null but is not declared nullable. Declare it");
            return;
        }

        serializer.Serialize(message, buffer);
        var roundTripped = serializer.Deserialize(new ReadOnlySequence<byte>(buffer.WrittenMemory), "message");
        GetMemberValue(messageType, roundTripped, "Value").Should().BeNull();
        GetMemberValue(messageType, roundTripped, "Tag").Should().Be(7);
    }

    private static object? GetMemberValue(Type type, object instance, string name)
        => type.GetProperty(name)?.GetValue(instance) ?? type.GetField(name)?.GetValue(instance);

    [Fact(DisplayName = "Should_ReadBackANullElement_When_ObjectElementIsNotNullable")]
    public void Should_ReadBackANullElement_When_ObjectElementIsNotNullable()
    {
        var (serializer, messageType) = Build("List<object>", "enable");
        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize(Activator.CreateInstance(messageType, new System.Collections.Generic.List<object?> { null }, 7)!, buffer);

        var read = messageType.GetProperty("Value")!.GetValue(
            serializer.Deserialize(new ReadOnlySequence<byte>(buffer.WrittenMemory), "message"));

        ((IEnumerable)read!).Cast<object?>().Should().ContainSingle().Which.Should().BeNull();
    }

    [Fact(DisplayName = "Should_LeaveNilToTheFormatter_When_AFormattedFieldIsRequired")]
    public void Should_LeaveNilToTheFormatter_When_AFormattedFieldIsRequired()
    {
        // The generator owns nil only for nullable fields, so this formatter may use it for a real value.
        var (serializer, messageType) = Build("Foreign", "enable");

        var read = serializer.Deserialize(Bytes(includeNil: true), "message");

        var value = messageType.GetProperty("Value")!.GetValue(read)!;
        value.GetType().GetField("V")!.GetValue(value).Should().Be(0);
    }

    private static ReadOnlySequence<byte> Bytes(bool includeNil)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new MessagePackWriter();
        writer.WriteMapHeader(includeNil ? 2 : 1);
        if (includeNil)
        {
            writer.WriteInt32(1);
            writer.WriteNil();
        }

        writer.WriteInt32(2);
        writer.WriteInt32(7);
        writer.WriteTo(buffer);
        return new ReadOnlySequence<byte>(buffer.WrittenMemory);
    }

    private (SerializerV2 Serializer, Type MessageType) Build(string type, string nullableContext)
    {
        // A closed generic over an unconstrained type parameter is registered with an include and is the message itself.
        var isGeneric = type.StartsWith("Wrapper<", StringComparison.Ordinal);
        var source = $"#nullable {nullableContext}\n" + """
            using System.Collections.Generic;
            using Akka.Actor;
            using Akka.Serialization.V2;
            using MessagePack;
            using SerializerFoundation;

            namespace RequiredNil;

            public interface IProto { }

            [AkkaSerializable]
            public sealed record Nested([property: AkkaField(1)] int N);

            public abstract record Shape;

            [AkkaSerializable(Manifest = "circle")]
            public sealed record Circle([property: AkkaField(1)] int Radius) : Shape;

            public sealed class Foreign { public int V; }

            public sealed class Opaque { public int V; }

            public sealed class OpaqueFormatter : IAkkaMessagePackFormatter<Opaque>
            {
                public void Write(ref BufferWriterWriteBuffer writer, Opaque value) => writer.WriteInt32(value.V);

                public Opaque Read(ref MessagePackReader reader) => reader.TryReadNil() ? null! : new Opaque { V = reader.ReadInt32() };

                public int SizeOf(Opaque value) => global::Akka.Serialization.SerializerV2.UnknownSize;
            }

            public sealed class ForeignFormatter : IAkkaMessagePackFormatter<Foreign>
            {
                public void Write(ref BufferWriterWriteBuffer writer, Foreign value)
                {
                    if (value.V == 0)
                        writer.WriteNil();
                    else
                        writer.WriteInt32(value.V);
                }

                public Foreign Read(ref MessagePackReader reader) => new Foreign { V = reader.TryReadNil() ? 0 : reader.ReadInt32() };

                public int SizeOf(Foreign value) => global::Akka.Serialization.SerializerV2.UnknownSize;
            }

            [AkkaSerializer<IProto>("required-nil", 139998)]
            __INCLUDES__
            [AkkaSerializerFormatter<Foreign, ForeignFormatter>]
            [AkkaSerializerFormatter<Opaque, OpaqueFormatter>]
            public sealed partial class Serializer : AkkaSerializer
            {
                public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
            }

            """.Replace("__INCLUDES__", isGeneric ? $"[AkkaSerializerIncludes<{type}>(Manifest = \"message\")]" : string.Empty)
            + (isGeneric
                ? "[AkkaSerializable] public sealed record Wrapper<T>([property: AkkaField(1)] T Value, [property: AkkaField(2)] int Tag) : IProto;"
                : type.StartsWith("field:", StringComparison.Ordinal)
                    ? $"[AkkaSerializable(Manifest = \"message\")] public sealed class Message : IProto {{ [AkkaField(1)] public {type.Substring(6)} Value; [AkkaField(2)] public int Tag; public Message({type.Substring(6)} value, int tag) {{ Value = value; Tag = tag; }} }}"
                    : $"[AkkaSerializable(Manifest = \"message\")] public sealed record Message([property: AkkaField(1)] {type} Value, [property: AkkaField(2)] int Tag) : IProto;");

        var result = GeneratorTestHarness.Run(new[] { new SourceFile("Source.cs", source) }, GeneratorTestHarness.ParseOptions);
        var assembly = GeneratorTestHarness.EmitAndLoad(result);
        var serializer = (SerializerV2)Activator.CreateInstance(assembly.GetType("RequiredNil.Serializer")!, (ExtendedActorSystem)_system)!;
        var messageType = isGeneric
            ? assembly.GetType("RequiredNil.Wrapper`1")!.MakeGenericType(typeof(string))
            : assembly.GetType("RequiredNil.Message")!;
        return (serializer, messageType);
    }
}
