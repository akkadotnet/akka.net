//-----------------------------------------------------------------------
// <copyright file="FieldlessAndStructFieldSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Text;
using System.Threading.Tasks;
using Akka.Actor;
using FluentAssertions;
using MessagePack;
using Xunit;

namespace Akka.Serialization.V2.Tests;

/// <summary>
/// Covers two source-generator gaps found while attempting to swap Artery's control messages
/// (handshake, heartbeat) onto generated serializers:
/// <list type="bullet">
/// <item>
/// A deliberately fieldless top-level protocol message ("arrival IS the signal" -- Artery's
/// <c>ArteryHeartbeat</c>/<c>ArteryHeartbeatRsp</c>) used to be hard-rejected by AKKASG004 with no
/// opt-in. <see cref="AkkaSerializableAttribute.AllowEmpty"/> lifts that for messages that opt in,
/// while keeping AKKASG004 as a guardrail for everyone else (a forgotten <c>[AkkaField]</c> is far
/// more likely than a genuinely empty message).
/// </item>
/// <item>
/// An <c>[AkkaSerializable]</c> value type (a <c>readonly record struct</c>, mirroring Artery's
/// <c>UniqueAddress</c>) used as a required nested field used to generate an <c>Inner?</c>-vs-<c>Inner</c>
/// mismatch (CS1503) because the generator treated every <see cref="FieldKind"/>-equivalent
/// "Object" field as reference-like unconditionally.
/// </item>
/// </list>
/// </summary>
public sealed class FieldlessAndStructFieldSpec : IAsyncLifetime
{
    private ActorSystem _system = null!;
    private GapFixSerializer _serializer = null!;

    public ValueTask InitializeAsync()
    {
        _system = ActorSystem.Create("fieldless-and-struct-field-spec");
        _serializer = new GapFixSerializer((ExtendedActorSystem)_system);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _system.Terminate();
    }

    [Fact(DisplayName = "AllowEmpty fieldless messages should round-trip and write a bare empty map header")]
    public void AllowEmpty_fieldless_messages_should_round_trip_and_write_a_bare_empty_map_header()
    {
        var heartbeat = new GapHeartbeat();
        var heartbeatRsp = new GapHeartbeatRsp();

        RoundTrip(heartbeat).Should().Be(heartbeat);
        RoundTrip(heartbeatRsp).Should().Be(heartbeatRsp);

        var bytes = _serializer.ToBinary(heartbeat);
        using var reader = new MessagePackReader(new ReadOnlySequence<byte>(bytes));
        reader.ReadMapHeader().Should().Be(0);
        reader.BytesConsumed.Should().Be(bytes.Length);
        bytes.Should().HaveCount(1, because: "an empty MessagePack map header is a single byte (0x80)");
        _serializer.Serialize(heartbeat, new ArrayBufferWriter<byte>()).Should().Be(1);

        // A static Instance that cannot be replaced (property or readonly field) is returned by both
        // Deserialize overloads; a replaceable one is not shared.
        var empty = new ReadOnlySequence<byte>(new byte[] { 0x80 });
        foreach (var (manifest, shared) in new (string, object)[] { (GapSharedPing.ManifestName, GapSharedPing.Instance), ("gap-field-ping-v1", GapFieldPing.Instance) })
        {
            _serializer.Deserialize(empty, manifest).Should().BeSameAs(shared, manifest);
            _serializer.Deserialize(empty, new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(manifest))).Should().BeSameAs(shared, manifest);
        }

        _serializer.Deserialize(empty, "gap-settable-ping-v1").Should().NotBeSameAs(GapSettablePing.Instance);
    }

    [Fact(DisplayName = "Fieldless fast path should match an unsealed type by exact type")]
    public void Fieldless_fast_path_should_match_unsealed_types_by_exact_type()
    {
        var emptyMap = new byte[] { 0x80 };
        var buffer = new ArrayBufferWriter<byte>();

        _serializer.Serialize(new GapOpenPing(), buffer).Should().Be(1);
        buffer.WrittenSpan.ToArray().Should().Equal(emptyMap);
        var child = new GapOpenPingChild { Note = "hello" };
        _serializer.ToBinary(child).Should().NotEqual(emptyMap);
        RoundTrip(child).Note.Should().Be("hello");
    }

    [Fact(DisplayName = "Fieldless fast path should write an empty map for more types than the write check limit")]
    public void Fieldless_fast_path_should_cover_types_past_the_write_check_limit()
    {
        var emptyMap = new byte[] { 0x80 };

        // Eleven fieldless types (one a struct, boxed here) are registered: the write check covers the first eight, the rest take the ordinary arm.
        foreach (IGapFixProtocol message in new IGapFixProtocol[]
                 {
                     new GapHeartbeat(), new GapHeartbeatRsp(), GapSharedPing.Instance, GapFieldPing.Instance,
                     GapSettablePing.Instance, new GapOpenPing(), new GapFillerPing1(), new GapFillerPing2(),
                     new GapFillerPing3(), new GapFillerPing4(), new GapStructPing()
                 })
        {
            var buffer = new ArrayBufferWriter<byte>();

            _serializer.Serialize(message, buffer).Should().Be(1, message.GetType().Name);
            _serializer.FromBinary(emptyMap, _serializer.Manifest(message)).Should().BeOfType(message.GetType());
        }
    }

    [Fact(DisplayName = "AllowEmpty fieldless messages should report exact size hints")]
    public void AllowEmpty_fieldless_messages_should_report_exact_size_hints()
    {
        var heartbeat = new GapHeartbeat();

        _serializer.SizeHint(heartbeat).Should().Be(_serializer.ToBinary(heartbeat).Length);
    }

    [Fact(DisplayName = "AllowEmpty fieldless messages should tolerate a forward-compatible map with unknown fields")]
    public void AllowEmpty_fieldless_messages_should_tolerate_unknown_fields()
    {
        // A future sender version adds fields to what is, on this reader, still a fieldless
        // message. The skip-loop read must tolerate them rather than choke on a non-zero map header.
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new MessagePackWriter();
        writer.WriteMapHeader(2);
        writer.WriteInt32(1);
        writer.WriteString("future-field-value");
        writer.WriteInt32(99);
        writer.WriteArrayHeader(2);
        writer.WriteString("nested");
        writer.WriteInt32(7);
        writer.WriteTo(buffer);

        var deserialized = _serializer.Deserialize(new ReadOnlySequence<byte>(buffer.WrittenMemory), GapHeartbeat.ManifestName);

        deserialized.Should().Be(new GapHeartbeat());

        // The non-empty map takes the slow path and still returns a shared Instance.
        _serializer.Deserialize(new ReadOnlySequence<byte>(buffer.WrittenMemory), GapSharedPing.ManifestName)
            .Should().BeSameAs(GapSharedPing.Instance);
        _serializer.Deserialize(new ReadOnlySequence<byte>(buffer.WrittenMemory), new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(GapSharedPing.ManifestName)))
            .Should().BeSameAs(GapSharedPing.Instance);
    }

    [Fact(DisplayName = "Fieldless message without AllowEmpty behavior is unaffected: existing non-empty messages still round-trip")]
    public void Existing_non_empty_messages_should_still_round_trip()
    {
        var message = new GapPlainMessage("hello");

        RoundTrip(message).Should().Be(message);

        // 0x80 is only special for fieldless manifests: a message with a required field still reports it missing.
        Action empty = () => _serializer.Deserialize(new ReadOnlySequence<byte>(new byte[] { 0x80 }), "gap-plain-v1");
        empty.Should().Throw<System.Runtime.Serialization.SerializationException>();

        // A type whose only [AkkaField] is a FIELD is not fieldless, even with a shareable Instance:
        // it writes its value (not the bare 0x80) and reads back a new object, not the Instance.
        var withField = new GapFieldOnlyMessage("kept");
        _serializer.ToBinary(withField).Should().NotEqual(new byte[] { 0x80 });
        var readBack = RoundTrip(withField);
        readBack.Value.Should().Be("kept");
        readBack.Should().NotBeSameAs(GapFieldOnlyMessage.Instance);

        // Likewise a type whose only [AkkaField] member is inherited.
        var inherited = new InhOnlyInherited { Name = "only" };
        _serializer.ToBinary(inherited).Should().NotEqual(new byte[] { 0x80 });
        RoundTrip(inherited).Name.Should().Be("only");
    }

    [Fact(DisplayName = "Required [AkkaSerializable] struct nested field should compile and round-trip")]
    public void Required_struct_nested_field_should_round_trip()
    {
        var withHostPort = new GapUniqueAddress(new Address("akka", "sys", "localhost", 2552), 17L);
        var withoutHostPort = new GapUniqueAddress(new Address("akka", "sys"), 42L);

        RoundTrip(new GapHandshakeMessage(withHostPort)).Should().Be(new GapHandshakeMessage(withHostPort));
        RoundTrip(new GapHandshakeMessage(withoutHostPort)).Should().Be(new GapHandshakeMessage(withoutHostPort));
    }

    [Fact(DisplayName = "Required [AkkaSerializable] struct nested field should write inline without a nil wrapper")]
    public void Required_struct_nested_field_should_write_inline()
    {
        var from = new GapUniqueAddress(new Address("akka", "sys", "localhost", 2552), 17L);
        var message = new GapHandshakeMessage(from);

        var bytes = _serializer.ToBinary(message);
        using var reader = new MessagePackReader(new ReadOnlySequence<byte>(bytes));

        reader.ReadMapHeader().Should().Be(1);
        reader.ReadInt32().Should().Be(1);
        // GapUniqueAddress is [AkkaSerializable] like any other nested message: it writes its own
        // explicit field-id map (2 fields: Address at index 1, Uid at index 2), NOT an array --
        // only the AddressFormatter escape hatch composed inside it uses an array convention.
        reader.ReadMapHeader().Should().Be(2);
        reader.ReadInt32().Should().Be(1);
        reader.ReadArrayHeader().Should().Be(4); // Address (via AddressFormatter): [protocol, system, host, port]
        reader.ReadString().Should().Be("akka");
        reader.ReadString().Should().Be("sys");
        reader.ReadString().Should().Be("localhost");
        reader.ReadInt32().Should().Be(2552);
        reader.ReadInt32().Should().Be(2);
        reader.ReadInt64().Should().Be(17L);
        reader.BytesConsumed.Should().Be(bytes.Length);
    }

    [Fact(DisplayName = "Required [AkkaSerializable] struct nested field should report exact size hints")]
    public void Required_struct_nested_field_should_report_exact_size_hints()
    {
        var message = new GapHandshakeMessage(new GapUniqueAddress(new Address("akka", "sys", "localhost", 2552), 17L));

        _serializer.SizeHint(message).Should().Be(_serializer.ToBinary(message).Length);
    }

    [Fact(DisplayName = "Optional [AkkaSerializable] struct nested field should round-trip with and without a value")]
    public void Optional_struct_nested_field_should_round_trip()
    {
        var withValue = new GapOptionalHandshakeMessage(new GapUniqueAddress(new Address("akka", "sys"), 3L));
        var withoutValue = new GapOptionalHandshakeMessage(null);

        RoundTrip(withValue).Should().Be(withValue);
        RoundTrip(withoutValue).Should().Be(withoutValue);
    }

    [Fact(DisplayName = "Optional [AkkaSerializable] struct nested field should write nil when absent and keep exact size hints")]
    public void Optional_struct_nested_field_should_write_nil_when_absent()
    {
        var message = new GapOptionalHandshakeMessage(null);
        var bytes = _serializer.ToBinary(message);
        using var reader = new MessagePackReader(new ReadOnlySequence<byte>(bytes));

        reader.ReadMapHeader().Should().Be(1);
        reader.ReadInt32().Should().Be(1);
        reader.TryReadNil().Should().BeTrue();
        reader.BytesConsumed.Should().Be(bytes.Length);

        _serializer.SizeHint(message).Should().Be(bytes.Length);

        var withValue = new GapOptionalHandshakeMessage(new GapUniqueAddress(new Address("akka", "sys"), 3L));
        _serializer.SizeHint(withValue).Should().Be(_serializer.ToBinary(withValue).Length);
    }

    [Fact(DisplayName = "Optional [AkkaSerializable] struct nested field should tolerate missing entries on read")]
    public void Optional_struct_nested_field_should_allow_missing_field_on_read()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new MessagePackWriter();
        writer.WriteMapHeader(0);
        writer.WriteTo(buffer);

        var deserialized = _serializer.Deserialize(new ReadOnlySequence<byte>(buffer.WrittenMemory), GapOptionalHandshakeMessage.ManifestName);

        deserialized.Should().Be(new GapOptionalHandshakeMessage(null));
    }

    [Fact(DisplayName = "Documented SessionId should round-trip when its generated property carries AkkaField")]
    public void Should_RoundTripSessionId_When_GeneratedPropertyCarriesAkkaField()
    {
        var message = new GapSessionMessage((SessionId)"session-123");

        var deserialized = RoundTrip(message);

        deserialized.Id.Value.Should().Be("session-123");
        deserialized.Id.Should().Be(message.Id);
        deserialized.Id.ToString().Should().Be("session-123");
    }

    private TMessage RoundTrip<TMessage>(TMessage message)
        where TMessage : class, IGapFixProtocol
    {
        var bytes = _serializer.ToBinary(message);
        var manifest = _serializer.Manifest(message);
        return _serializer.FromBinary(bytes, manifest).Should().BeOfType<TMessage>().Subject;
    }
}

public interface IGapFixProtocol
{
}

#region SessionId
/// <summary>
/// Strongly-typed session identity. Wraps the entity key string used for
/// actor routing and persistence identity.
/// </summary>
[Serializable]
[AkkaSerializable]
public readonly record struct SessionId([property: AkkaField(0)] string Value)
{
    public static explicit operator SessionId(string value) => new(value);

    public override string ToString() => Value;
}
#endregion

[AkkaSerializable(Manifest = "gap-session-v1")]
public sealed record GapSessionMessage([property: AkkaField(0)] SessionId Id) : IGapFixProtocol;

/// <summary>
/// Mirrors Artery's <c>ArteryHeartbeat</c>: a deliberately fieldless message where arrival IS the
/// signal, with nothing to carry.
/// </summary>
[AkkaSerializable(Manifest = GapHeartbeat.ManifestName, AllowEmpty = true)]
public sealed record GapHeartbeat : IGapFixProtocol
{
    public const string ManifestName = "gap-heartbeat-v1";
}

/// <summary>
/// Mirrors Artery's <c>ArteryHeartbeatRsp</c>: also deliberately fieldless.
/// </summary>
[AkkaSerializable(Manifest = GapHeartbeatRsp.ManifestName, AllowEmpty = true)]
public sealed record GapHeartbeatRsp : IGapFixProtocol
{
    public const string ManifestName = "gap-heartbeat-rsp-v1";
}

[AkkaSerializable(Manifest = ManifestName, AllowEmpty = true)]
public sealed class GapSharedPing : IGapFixProtocol
{
    public const string ManifestName = "gap-shared-ping-v1";

    private GapSharedPing()
    {
    }

    public static GapSharedPing Instance { get; } = new();
}

[AkkaSerializable(Manifest = "gap-field-ping-v1", AllowEmpty = true)]
public sealed class GapFieldPing : IGapFixProtocol
{
    internal static readonly GapFieldPing Instance = new();

    private GapFieldPing()
    {
    }
}

/// <summary>The only [AkkaField] is a readonly field: not fieldless, so the shared Instance and the 0x80 fast path must not apply.</summary>
[AkkaSerializable(Manifest = "gap-field-only-v1")]
public sealed class GapFieldOnlyMessage : IGapFixProtocol
{
    public static readonly GapFieldOnlyMessage Instance = new(string.Empty);

    public GapFieldOnlyMessage(string value)
    {
        Value = value;
    }

    [AkkaField(1)] public readonly string Value;
}

/// <summary>An Instance anyone can replace is not shared.</summary>
[AkkaSerializable(Manifest = "gap-settable-ping-v1", AllowEmpty = true)]
public sealed class GapSettablePing : IGapFixProtocol
{
    public static GapSettablePing Instance { get; set; } = new();
}

// Declared before its base: the generated type switch matches in declaration order.
[AkkaSerializable(Manifest = "gap-open-ping-child-v1")]
public sealed class GapOpenPingChild : GapOpenPing
{
    [AkkaField(1)]
    public string Note { get; init; } = string.Empty;
}

/// <summary>An unsealed fieldless type: the write check must match it by exact type.</summary>
[AkkaSerializable(Manifest = "gap-open-ping-v1", AllowEmpty = true)]
public class GapOpenPing : IGapFixProtocol
{
}

[AkkaSerializable(Manifest = "gap-struct-ping-v1", AllowEmpty = true)] public readonly record struct GapStructPing : IGapFixProtocol;
[AkkaSerializable(Manifest = "gap-filler-1-v1", AllowEmpty = true)] public sealed record GapFillerPing1 : IGapFixProtocol;
[AkkaSerializable(Manifest = "gap-filler-2-v1", AllowEmpty = true)] public sealed record GapFillerPing2 : IGapFixProtocol;
[AkkaSerializable(Manifest = "gap-filler-3-v1", AllowEmpty = true)] public sealed record GapFillerPing3 : IGapFixProtocol;
[AkkaSerializable(Manifest = "gap-filler-4-v1", AllowEmpty = true)] public sealed record GapFillerPing4 : IGapFixProtocol;

[AkkaSerializable(Manifest = "gap-plain-v1")]
public sealed record GapPlainMessage(
    [property: AkkaField(1)] string Value) : IGapFixProtocol;

/// <summary>
/// Mirrors Akka.Remote.Artery's <c>UniqueAddress</c> shape, but handled directly by the
/// generator's native nested-Object path (annotated with <see cref="AkkaSerializableAttribute"/>)
/// instead of the <c>[AkkaSerializerFormatter&lt;TTarget, TFormatter&gt;]</c> foreign-type escape
/// hatch.
/// </summary>
[AkkaSerializable]
public readonly record struct GapUniqueAddress(
    [property: AkkaField(1)] Address Address,
    [property: AkkaField(2)] long Uid);

[AkkaSerializable(Manifest = GapHandshakeMessage.ManifestName)]
public sealed record GapHandshakeMessage(
    [property: AkkaField(1)] GapUniqueAddress From) : IGapFixProtocol
{
    public const string ManifestName = "gap-handshake-v1";
}

[AkkaSerializable(Manifest = GapOptionalHandshakeMessage.ManifestName)]
public sealed record GapOptionalHandshakeMessage(
    [property: AkkaField(1)] GapUniqueAddress? From) : IGapFixProtocol
{
    public const string ManifestName = "gap-optional-handshake-v1";
}

#pragma warning disable AKKASG056
/// <summary>No own [AkkaField]: the inherited one makes it a message with a field, not a fieldless one.</summary>
[AkkaSerializable(Manifest = "inh-only-inherited-v1")]
public sealed class InhOnlyInherited : InhMutableBase, IGapFixProtocol
{
}
#pragma warning restore AKKASG056

[AkkaSerializer<IGapFixProtocol>("gap-fix", 120801)]
[AkkaSerializerFormatter<Address, AddressFormatter>]
public sealed partial class GapFixSerializer : AkkaSerializer
{
    public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
}
