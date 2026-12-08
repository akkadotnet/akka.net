//-----------------------------------------------------------------------
// <copyright file="GeneratedMessagePackSerializerSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Setup;
using FluentAssertions;
using MessagePack;
using Xunit;

namespace Akka.Serialization.V2.Tests;

public sealed class GeneratedMessagePackSerializerSpec : IAsyncLifetime
{
    private ActorSystem _system = null!;
    private GeneratedTestSerializer _serializer = null!;

    public ValueTask InitializeAsync()
    {
        _system = ActorSystem.Create("generated-messagepack-serializer-spec");
        _serializer = new GeneratedTestSerializer((ExtendedActorSystem)_system);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _system.Terminate();
    }

    [Fact(DisplayName = "MessagePack conventions should round-trip supported built-in field types")]
    public void MessagePack_conventions_should_round_trip_supported_built_in_field_types()
    {
        var id = Guid.Parse("8f7d35c8-2931-4a48-9b84-2c008ab7f2e4");
        var timestamp = new DateTime(2026, 6, 3, 4, 45, 0, DateTimeKind.Utc);
        var timestampOffset = new DateTimeOffset(2026, 6, 3, 4, 45, 0, TimeSpan.FromHours(2));
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);

        writer.WriteMapHeader(9);
        writer.Write(1);
        writer.Write("alpha");
        writer.Write(2);
        writer.Write(42);
        writer.Write(3);
        writer.Write(9000000000L);
        writer.Write(4);
        writer.Write(true);
        writer.Write(5);
        writer.Write(12.5d);
        writer.Write(6);
        WriteDecimal(ref writer, 123.456m);
        writer.Write(7);
        WriteGuid(ref writer, id);
        writer.Write(8);
        WriteDateTime(ref writer, timestamp);
        writer.Write(9);
        WriteDateTimeOffset(ref writer, timestampOffset);
        writer.Flush();

        var reader = new MessagePackReader(new ReadOnlySequence<byte>(buffer.WrittenMemory));
        reader.ReadMapHeader().Should().Be(9);
        reader.ReadInt32().Should().Be(1);
        reader.ReadString().Should().Be("alpha");
        reader.ReadInt32().Should().Be(2);
        reader.ReadInt32().Should().Be(42);
        reader.ReadInt32().Should().Be(3);
        reader.ReadInt64().Should().Be(9000000000L);
        reader.ReadInt32().Should().Be(4);
        reader.ReadBoolean().Should().BeTrue();
        reader.ReadInt32().Should().Be(5);
        reader.ReadDouble().Should().Be(12.5d);
        reader.ReadInt32().Should().Be(6);
        ReadDecimal(ref reader).Should().Be(123.456m);
        reader.ReadInt32().Should().Be(7);
        ReadGuid(ref reader).Should().Be(id);
        reader.ReadInt32().Should().Be(8);
        ReadDateTime(ref reader).Should().Be(timestamp);
        reader.ReadInt32().Should().Be(9);
        ReadDateTimeOffset(ref reader).Should().Be(timestampOffset);
        reader.Consumed.Should().Be(buffer.WrittenCount);
    }

    [Fact(DisplayName = "Generated serializer should round-trip supported built-in field types")]
    public void Generated_serializer_should_round_trip_supported_built_in_field_types()
    {
        var message = new PrimitiveMessage(
            "order-1",
            42,
            9000000000L,
            true,
            12.5d,
            123.456m,
            Guid.Parse("8f7d35c8-2931-4a48-9b84-2c008ab7f2e4"),
            new DateTime(2026, 6, 3, 4, 45, 0, DateTimeKind.Utc),
            new DateTimeOffset(2026, 6, 3, 4, 45, 0, TimeSpan.FromHours(2)),
            SampleStatus.Accepted,
            ActorRefs.NoSender);

        RoundTrip(message).Should().Be(message);
    }

    [Fact(DisplayName = "Generated serializer should write explicit field-id maps")]
    public void Generated_serializer_should_write_explicit_field_id_maps()
    {
        var message = new SparseFieldMessage(17, "alpha");
        var bytes = _serializer.ToBinary(message);
        var reader = new MessagePackReader(new ReadOnlySequence<byte>(bytes));

        reader.ReadMapHeader().Should().Be(2);
        reader.ReadInt32().Should().Be(2);
        reader.ReadInt32().Should().Be(17);
        reader.ReadInt32().Should().Be(10);
        reader.ReadString().Should().Be("alpha");

        var buffer = new ArrayBufferWriter<byte>();
        _serializer.Serialize(message, buffer);
        bytes.Should().Equal(buffer.WrittenMemory.ToArray());
        var again = _serializer.ToBinary(message);
        again.Should().Equal(bytes);
        again.Should().NotBeSameAs(bytes);
    }

    [Fact(DisplayName = "Generated serializer should skip unknown field IDs")]
    public void Generated_serializer_should_skip_unknown_field_ids()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        writer.WriteMapHeader(3);
        writer.Write(99);
        writer.Write("ignored");
        writer.Write(1);
        writer.Write("order-1");
        writer.Write(2);
        writer.Write(42);
        writer.Flush();

        var deserialized = _serializer.Deserialize(new ReadOnlySequence<byte>(buffer.WrittenMemory), RequiredMessage.ManifestName);

        deserialized.Should().Be(new RequiredMessage("order-1", 42));
    }

    [Fact(DisplayName = "Generated serializer should skip unknown nested field values")]
    public void Generated_serializer_should_skip_unknown_nested_field_values()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        writer.WriteMapHeader(3);
        writer.Write(99);
        writer.WriteMapHeader(2);
        writer.Write(1);
        writer.Write("ignored");
        writer.Write(2);
        writer.WriteArrayHeader(2);
        writer.Write("also-ignored");
        writer.Write(17);
        writer.Write(1);
        writer.Write("order-1");
        writer.Write(2);
        writer.Write(42);
        writer.Flush();

        var deserialized = _serializer.Deserialize(new ReadOnlySequence<byte>(buffer.WrittenMemory), RequiredMessage.ManifestName);

        deserialized.Should().Be(new RequiredMessage("order-1", 42));
    }

    [Fact(DisplayName = "Should_SkipUnknownField_When_ItNestsAMillionArraysDeep")]
    public void Should_SkipUnknownField_When_ItNestsAMillionArraysDeep()
    {
        // MessagePack's Skip walks nested values iteratively, so an unknown key holding a value nested far
        // past any stack (and past the generated serializer's nesting limit) is skipped, not recursed into.
        var bytes = new List<byte> { 0x83, 0x01, 0xa1, (byte)'x', 0x02, 0x01, 99 };
        for (var i = 0; i < 1_000_000; i++)
            bytes.Add(0x91);
        bytes.Add(0x00);

        var deserialized = _serializer.FromBinary(bytes.ToArray(), RequiredMessage.ManifestName);

        deserialized.Should().Be(new RequiredMessage("x", 1));
    }

    [Fact(DisplayName = "Generated serializer should round-trip nullable value fields")]
    public void Generated_serializer_should_round_trip_nullable_value_fields()
    {
        var withValues = new OptionalMessage(
            "optional-1",
            42,
            Guid.Parse("78055b71-1e7a-4a20-8e52-712db4fda457"),
            new DateTime(2026, 6, 6, 12, 30, 0, DateTimeKind.Utc),
            SampleStatus.Accepted,
            "notes",
            new ShippingAddress("1 Main St", "Seattle"));
        var withoutValues = new OptionalMessage("optional-2", null, null, null, null, null, null);

        RoundTrip(withValues).Should().Be(withValues);
        RoundTrip(withoutValues).Should().Be(withoutValues);
    }

    [Fact(DisplayName = "Generated serializer should write nil for nullable fields")]
    public void Generated_serializer_should_write_nil_for_nullable_fields()
    {
        var message = new OptionalMessage("optional-1", null, null, null, null, null, null);
        var bytes = _serializer.ToBinary(message);
        var reader = new MessagePackReader(new ReadOnlySequence<byte>(bytes));

        reader.ReadMapHeader().Should().Be(7);
        reader.ReadInt32().Should().Be(1);
        reader.ReadString().Should().Be("optional-1");
        for (var fieldId = 2; fieldId <= 7; fieldId++)
        {
            reader.ReadInt32().Should().Be(fieldId);
            reader.TryReadNil().Should().BeTrue();
        }

        reader.Consumed.Should().Be(bytes.Length);
    }

    [Fact(DisplayName = "Generated serializer should allow missing nullable fields")]
    public void Generated_serializer_should_allow_missing_nullable_fields()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        writer.WriteMapHeader(1);
        writer.Write(1);
        writer.Write("optional-1");
        writer.Flush();

        var deserialized = _serializer.Deserialize(new ReadOnlySequence<byte>(buffer.WrittenMemory), OptionalMessage.ManifestName);

        deserialized.Should().Be(new OptionalMessage("optional-1", null, null, null, null, null, null));

        // Inherited nullable members read as null from bytes that predate them, and keep their keys when written.
        var older = (InhOptional)_serializer.FromBinary(Map((3, "own")), "inh-optional-v1");
        older.Id.Should().BeNull();
        older.Version.Should().BeNull();
        older.Extra.Should().Be("own");
        _serializer.ToBinary(new InhOptional("id-1", 7, "x")).Should().Equal(Map((1, "id-1"), (2, 7), (3, "x")));
    }

    [Fact(DisplayName = "Generated serializer should reject missing non-nullable required fields")]
    public void Generated_serializer_should_reject_missing_non_nullable_required_fields()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        writer.WriteMapHeader(1);
        writer.Write(2);
        writer.Write(42);
        writer.Flush();

        Action deserialize = () => _serializer.Deserialize(new ReadOnlySequence<byte>(buffer.WrittenMemory), RequiredMessage.ManifestName);

        deserialize.Should().Throw<SerializationException>()
            .WithMessage("*Missing required field [Name] with index [1]*");

        // Inherited required members: absent with no constructor default throws; absent with one uses the default.
        Action read = () => _serializer.FromBinary(Map((4, "leaf")), "inh-leaf-v1");
        read.Should().Throw<SerializationException>();
        ((InhLeaf)_serializer.FromBinary(Map((1, "id"), (3, "middle"), (4, "leaf")), "inh-leaf-v1")).Version.Should().Be(5);

        // A nil inherited member reads as null (reads are lenient); writing null for a non-nullable one throws.
        var nilId = (InhLeaf)_serializer.FromBinary(Map((1, null), (2, 1), (3, "middle"), (4, "leaf")), "inh-leaf-v1");
        nilId.Id.Should().BeNull();
        Action write = () => _serializer.ToBinary(new InhLeaf(null!, "middle", "leaf"));
        write.Should().Throw<SerializationException>();
    }

    [Fact(DisplayName = "Generated serializer should read missing constructor fields as their C# defaults")]
    public void Generated_serializer_should_read_missing_constructor_fields_as_their_csharp_defaults()
    {
        // Bytes written by an older release that only knew field 1.
        var bytes = WriteMap((ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(1);
            w.Write(1);
            w.Write("order-1");
        });

        var deserialized = _serializer.Deserialize(new ReadOnlySequence<byte>(bytes), DefaultedMessage.ManifestName)
            .Should().BeOfType<DefaultedMessage>().Subject;

        deserialized.Should().Be(new DefaultedMessage("order-1"));
        deserialized.Retries.Should().Be(3);
        deserialized.Region.Should().Be("us \"{east}\"\n\\");
        deserialized.Status.Should().Be(SampleStatus.Rejected);
        deserialized.Ratio.Should().Be(double.NegativeInfinity);
        deserialized.Limit.Should().Be(-9000000000L);
        deserialized.Price.Should().Be(1.50m);
        deserialized.Grade.Should().Be('\'');
        deserialized.Enabled.Should().BeTrue();
        deserialized.Burst.Should().Be(5);
        deserialized.Mask.Should().Be(DefaultedMask.Read | DefaultedMask.Execute);
        deserialized.Big.Should().Be(ulong.MaxValue);
        deserialized.Gain.Should().Be(0.1f);
        deserialized.Floor.Should().Be(double.MinValue);
        deserialized.Id.Should().Be(Guid.Empty);
        deserialized.Label.Should().Be("label");

        // A present key wins over the default, and a present nil is not "missing": it reads as null
        // for a nullable field and for a defaulted reference field alike, never as the default.
        var present = WriteMap((ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(3);
            w.Write(1);
            w.Write("order-2");
            w.Write(2);
            w.Write(9);
            w.Write(10);
            w.WriteNil();
        });
        var overridden = (DefaultedMessage)_serializer.Deserialize(new ReadOnlySequence<byte>(present), DefaultedMessage.ManifestName);
        overridden.Retries.Should().Be(9);
        overridden.Burst.Should().BeNull();

        var nilLabel = WriteMap((ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(2);
            w.Write(1);
            w.Write("order-3");
            w.Write(16);
            w.WriteNil();
        });
        var nilLabelMessage = (DefaultedMessage)_serializer.Deserialize(new ReadOnlySequence<byte>(nilLabel), DefaultedMessage.ManifestName);
        nilLabelMessage.Label.Should().BeNull();

        // A field with no default stays required.
        var noName = WriteMap((ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(1);
            w.Write(2);
            w.Write(5);
        });
        Action missingName = () => _serializer.Deserialize(new ReadOnlySequence<byte>(noName), DefaultedMessage.ManifestName);
        missingName.Should().Throw<SerializationException>().WithMessage("*Missing required field [Name] with index [1]*");
    }

    [Fact(DisplayName = "Generated serializer should report bytes written")]
    public void Generated_serializer_should_report_bytes_written()
    {
        var message = new RequiredMessage("order-1", 42);
        var buffer = new ArrayBufferWriter<byte>();

        var bytesWritten = _serializer.Serialize(message, buffer);

        bytesWritten.Should().Be(buffer.WrittenCount);
        bytesWritten.Should().BeGreaterThan(0);
    }

    [Fact(DisplayName = "Generated serializer should report exact size hints for exact schemas")]
    public void Generated_serializer_should_report_exact_size_hints_for_exact_schemas()
    {
        var required = new RequiredMessage("order-1", 42);
        var primitive = new PrimitiveMessage(
            "order-1",
            42,
            9000000000L,
            true,
            12.5d,
            123.456m,
            Guid.Parse("8f7d35c8-2931-4a48-9b84-2c008ab7f2e4"),
            new DateTime(2026, 6, 3, 4, 45, 0, DateTimeKind.Utc),
            new DateTimeOffset(2026, 6, 3, 4, 45, 0, TimeSpan.FromHours(2)),
            SampleStatus.Accepted,
            ActorRefs.NoSender);
        var optional = new OptionalMessage(
            "optional-1",
            42,
            Guid.Parse("78055b71-1e7a-4a20-8e52-712db4fda457"),
            new DateTime(2026, 6, 6, 12, 30, 0, DateTimeKind.Utc),
            SampleStatus.Accepted,
            "notes",
            new ShippingAddress("1 Main St", "Seattle"));
        var optionalNulls = new OptionalMessage("optional-2", null, null, null, null, null, null);
        var envelope = new OpaqueEnvelope(
            "envelope-1",
            new OpaqueSerializedPayload(
                CustomProtobufPayloadSerializer.IdentifierValue,
                CustomProtobufPayloadSerializer.ManifestName,
                Encoding.UTF8.GetBytes("fake-protobuf|payload-1|17")));

        _serializer.SizeHint(required).Should().Be(_serializer.ToBinary(required).Length);
        _serializer.SizeHint(primitive).Should().Be(_serializer.ToBinary(primitive).Length);
        _serializer.SizeHint(optional).Should().Be(_serializer.ToBinary(optional).Length);
        _serializer.SizeHint(optionalNulls).Should().Be(_serializer.ToBinary(optionalNulls).Length);
        _serializer.SizeHint(envelope).Should().Be(_serializer.ToBinary(envelope).Length);

        // a whole-minute offset that is neither whole hours nor positive-hours-only
        foreach (var offset in new[] { TimeSpan.FromMinutes(345), TimeSpan.FromHours(-5) })
        {
            var offsetPrimitive = primitive with { TimestampOffset = new DateTimeOffset(2026, 6, 3, 4, 45, 0, offset) };
            _serializer.SizeHint(offsetPrimitive).Should().Be(_serializer.ToBinary(offsetPrimitive).Length);
        }

        // 16 fields, the first count that needs a map16 header, with keys that cross the 1-byte boundaries on both sides of zero
        var wide = new WideIndexMessage(true, -7, 1.5d, "s", 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, true, 99);
        _serializer.SizeHint(wide).Should().Be(_serializer.ToBinary(wide).Length);
    }

    [Fact(DisplayName = "Generated serializer should use manifest dispatch")]
    public void Generated_serializer_should_use_manifest_dispatch()
    {
        var message = new RequiredMessage("order-1", 42);
        var bytes = _serializer.ToBinary(message);
        var payload = new ReadOnlySequence<byte>(bytes);

        _serializer.Manifest(message).Should().Be(RequiredMessage.ManifestName);
        _serializer.Deserialize(payload, new ReadOnlySequence<byte>("required-v1"u8.ToArray())).Should().Be(message);
        Action deserialize = () => _serializer.FromBinary(bytes, "unknown-v1");
        deserialize.Should().Throw<SerializationException>()
            .WithMessage("*Unknown generated serializer manifest [unknown-v1]*");
        Action deserializeBorrowed = () => _serializer.Deserialize(payload, new ReadOnlySequence<byte>("unknown-v1"u8.ToArray()));
        deserializeBorrowed.Should().Throw<SerializationException>()
            .WithMessage("*Unknown generated serializer manifest [unknown-v1]*");
    }

    [Fact(DisplayName = "Generated serializer should round-trip through Serialization")]
    public async Task Generated_serializer_should_round_trip_through_Serialization()
    {
        var setup = ActorSystemSetup.Create(SerializationSetup.Create(system => ImmutableHashSet.Create(GeneratedTestSerializer.CreateSerializerDetails(system))));
        var system = ActorSystem.Create("generated-messagepack-serialization-spec", setup);
        try
        {
            var message = new RequiredMessage("order-1", 42);
            var serializer = system.Serialization.FindSerializerFor(message);
            serializer.Should().BeOfType<GeneratedTestSerializer>();

            var bytes = system.Serialization.Serialize(message);
            var manifest = Akka.Serialization.Serialization.ManifestFor(serializer, message);
            var deserialized = system.Serialization.Deserialize(bytes, serializer.Identifier, manifest);

            deserialized.Should().Be(message);
        }
        finally
        {
            await system.Terminate();
        }
    }

    [Fact(DisplayName = "Generated MessagePack wrapper should preserve opaque custom serializer payload")]
    public async Task Generated_MessagePack_wrapper_should_preserve_opaque_custom_serializer_payload()
    {
        var setup = ActorSystemSetup.Create(SerializationSetup.Create(extendedSystem =>
        {
            var generated = GeneratedTestSerializer.CreateSerializerDetails(extendedSystem);
            var custom = SerializerDetails.Create(
                "custom-protobuf",
                new CustomProtobufPayloadSerializer(extendedSystem),
                ImmutableHashSet.Create<Type>(typeof(CustomProtobufPayload)));
            return ImmutableHashSet.Create(generated, custom);
        }));
        var system = ActorSystem.Create("generated-messagepack-opaque-payload-spec", setup);
        try
        {
            var extendedSystem = (ExtendedActorSystem)system;
            var innerPayload = new CustomProtobufPayload("payload-1", 17);
            typeof(CustomProtobufPayload).GetCustomAttributes(typeof(AkkaSerializableAttribute), false).Should().BeEmpty();

            var innerSerializer = system.Serialization.FindSerializerFor(innerPayload);
            innerSerializer.Should().BeOfType<CustomProtobufPayloadSerializer>();
            var expectedInnerBytes = innerSerializer.ToBinary(innerPayload);
            var opaquePayload = CaptureOpaquePayload(extendedSystem, innerPayload);
            opaquePayload.SerializerId.Should().Be(CustomProtobufPayloadSerializer.IdentifierValue);
            opaquePayload.Manifest.Should().Be(CustomProtobufPayloadSerializer.ManifestName);
            opaquePayload.Bytes.Should().Equal(expectedInnerBytes);

            var envelope = new OpaqueEnvelope("envelope-1", opaquePayload);
            var envelopeSerializer = system.Serialization.FindSerializerFor(envelope);
            envelopeSerializer.Should().BeOfType<GeneratedTestSerializer>();
            var envelopeBytes = system.Serialization.Serialize(envelope);

            AssertOpaqueEnvelopeBytes(envelopeBytes, expectedInnerBytes);

            var envelopeManifest = Serialization.ManifestFor(envelopeSerializer, envelope);
            var recoveredEnvelope = system.Serialization.Deserialize(envelopeBytes, envelopeSerializer.Identifier, envelopeManifest)
                .Should().BeOfType<OpaqueEnvelope>().Subject;
            recoveredEnvelope.EnvelopeId.Should().Be("envelope-1");
            recoveredEnvelope.Payload.SerializerId.Should().Be(CustomProtobufPayloadSerializer.IdentifierValue);
            recoveredEnvelope.Payload.Manifest.Should().Be(CustomProtobufPayloadSerializer.ManifestName);
            recoveredEnvelope.Payload.Bytes.Should().Equal(expectedInnerBytes);

            var recoveredInnerPayload = RecoverOpaquePayload(extendedSystem, recoveredEnvelope.Payload);
            recoveredInnerPayload.Should().Be(innerPayload);
        }
        finally
        {
            await system.Terminate();
        }
    }

    [Fact(DisplayName = "Generated serializer should round-trip nested envelope payloads through Akka serialization")]
    public async Task Generated_serializer_should_round_trip_nested_envelope_payloads_through_Akka_serialization()
    {
        var setup = ActorSystemSetup.Create(SerializationSetup.Create(extendedSystem =>
        {
            var generated = GeneratedTestSerializer.CreateSerializerDetails(extendedSystem);
            var custom = SerializerDetails.Create(
                "custom-protobuf",
                new CustomProtobufPayloadSerializer(extendedSystem),
                ImmutableHashSet.Create<Type>(typeof(CustomProtobufPayload)));
            return ImmutableHashSet.Create(generated, custom);
        }));
        var system = ActorSystem.Create("generated-messagepack-nested-envelope-spec", setup);
        try
        {
            var customPayload = new CustomProtobufPayload("payload-1", 17);
            var generatedPayload = new RequiredMessage("order-1", 42);
            var customEnvelope = new AttributeOuterEnvelope("outer-custom", new AttributeInnerEnvelope("inner-custom", customPayload));
            var generatedEnvelope = new AttributeOuterEnvelope("outer-generated", new AttributeInnerEnvelope("inner-generated", generatedPayload));
            var envelopeSerializer = system.Serialization.FindSerializerFor(generatedEnvelope)
                .Should().BeAssignableTo<SerializerV2>().Subject;

            var customRecovered = RoundTripThroughSerialization<AttributeOuterEnvelope>(system, customEnvelope);
            customRecovered.Should().Be(customEnvelope);
            ((AttributeInnerEnvelope)customRecovered.Inner).Payload.Should().BeOfType<CustomProtobufPayload>();
            envelopeSerializer.SizeHint(customEnvelope).Should().Be(SerializerV2.UnknownSize);

            var generatedRecovered = RoundTripThroughSerialization<AttributeOuterEnvelope>(system, generatedEnvelope);
            generatedRecovered.Should().Be(generatedEnvelope);
            ((AttributeInnerEnvelope)generatedRecovered.Inner).Payload.Should().BeOfType<RequiredMessage>();
            envelopeSerializer.SizeHint(generatedEnvelope).Should().Be(system.Serialization.Serialize(generatedEnvelope).Length);
        }
        finally
        {
            await system.Terminate();
        }
    }

    [Fact(DisplayName = "Generated serializer should treat NoSender as null-equivalent")]
    public void Generated_serializer_should_treat_NoSender_as_null_equivalent()
    {
        var message = new ReplyMessage("order-1", ActorRefs.NoSender);

        RoundTrip(message).Should().Be(message);
    }

    [Fact(DisplayName = "SizeOfActorRef should equal the size of the serialized actor path string")]
    public async Task SizeOfActorRef_should_equal_the_size_of_the_serialized_actor_path_string()
    {
        var system = (ExtendedActorSystem)_system;
        var otherSystem = (ExtendedActorSystem)ActorSystem.Create("size-of-actor-ref-other");
        try
        {
            var shortRoot = new RootActorPath(new Address("a", "s", "h", 1));
            var remoteRoot = new RootActorPath(new Address("akka.tcp", "remote-system", "remote-host.example.com", 4053));
            var localRoot = system.Provider.RootPath;
            var refs = new List<IActorRef?>
            {
                ActorRefs.NoSender,
                ActorRefs.Nobody,
                new SizedPathRef(system.Provider, ActorPath.Parse("akka://local/ignore")),
                system.DeadLetters,
                system.ActorOf(Props.Empty, "size-of-actor-ref-local"),
                otherSystem.ActorOf(Props.Empty, "size-of-actor-ref-foreign"),
                new SizedPathRef(system.Provider, system.Provider.TempPath()),
                new SizedPathRef(system.Provider, localRoot / "user" / "parent" / "child" / "grandchild"),
                new SizedPathRef(system.Provider, (localRoot / "user" / "with-uid").WithUid(42)),
                new SizedPathRef(system.Provider, remoteRoot / "user" / "worker"),
                new SizedPathRef(system.Provider, (remoteRoot / "user" / "worker").WithUid(long.MaxValue)),
                new SizedPathRef(system.Provider, remoteRoot),
                new SizedPathRef(system.Provider, (remoteRoot / "user" / "caf\u00e9" / "\u20ac\U0001F600").WithUid(7)),
            };

            // Sweep element lengths so the total crosses 31/32 (fixstr to str8) and 255/256 (str8 to str16),
            // with ASCII, 2-byte and 3-byte characters, with and without a uid.
            foreach (var unit in new[] { "x", "\u00e9", "\u20ac" })
            {
                for (var length = 1; length <= 300; length++)
                {
                    var name = string.Concat(Enumerable.Repeat(unit, length));
                    refs.Add(new SizedPathRef(system.Provider, shortRoot / name));
                    refs.Add(new SizedPathRef(system.Provider, (shortRoot / name).WithUid(1234567)));
                }
            }

            // str16 to str32 at 65535/65536 bytes
            for (var length = 65_526; length <= 65_536; length++)
                refs.Add(new SizedPathRef(system.Provider, shortRoot / new string('y', length)));

            var transport = new Address("akka.tcp", "generated-messagepack-serializer-spec", "transport-host", 9999);
#pragma warning disable CS0618 // the obsolete overload is the public way to pin a transport address
            foreach (var actorRef in refs)
            {
                // no transport information in scope
                MessagePackSizes.SizeOfActorRef(actorRef)
                    .Should().Be(MessagePackSizes.SizeOfString(Serialization.SerializedActorPath(actorRef)));

                // transport information whose address differs from the local one; the assertion runs inside
                // the scope, so capture its failure and rethrow after the thread-static has been restored
                Exception? failure = null;
                try
                {
                    Serialization.WithTransport(system, transport, () =>
                    {
                        try
                        {
                            MessagePackSizes.SizeOfActorRef(actorRef)
                                .Should().Be(MessagePackSizes.SizeOfString(Serialization.SerializedActorPath(actorRef)));
                        }
                        catch (Exception ex)
                        {
                            failure = ex;
                        }

                        return 0;
                    });
                }
                finally
                {
                    failure?.Should().BeNull();
                }
            }
#pragma warning restore CS0618
        }
        finally
        {
            await otherSystem.Terminate();
        }
    }

    private sealed class SizedPathRef(IActorRefProvider provider, ActorPath path) : MinimalActorRef
    {
        public override ActorPath Path => path;

        public override IActorRefProvider Provider => provider;
    }

    [Fact(DisplayName = "Generated serializer should round-trip a live IActorRef through Akka serialization")]
    public async Task Generated_serializer_should_round_trip_a_live_IActorRef_through_Akka_serialization()
    {
        var setup = ActorSystemSetup.Create(SerializationSetup.Create(system => ImmutableHashSet.Create(GeneratedTestSerializer.CreateSerializerDetails(system))));
        var system = ActorSystem.Create("generated-messagepack-live-ref-spec", setup);
        try
        {
            var actorRef = system.ActorOf(Props.Empty, "live-ref-target");
            var message = new ReplyMessage("order-1", actorRef);

            var serializer = system.Serialization.FindSerializerFor(message);
            var bytes = system.Serialization.Serialize(message);
            var manifest = Serialization.ManifestFor(serializer, message);
            var deserialized = system.Serialization.Deserialize(bytes, serializer.Identifier, manifest)
                .Should().BeOfType<ReplyMessage>().Subject;

            deserialized.ReplyTo.Should().NotBeNull();
            deserialized.ReplyTo.Should().NotBe(ActorRefs.NoSender);
            deserialized.ReplyTo!.Path.ToString().Should().Be(actorRef.Path.ToString());
            deserialized.ReplyTo.Should().Be(actorRef);
        }
        finally
        {
            await system.Terminate();
        }
    }

    [Fact(DisplayName = "Generated serializer should round-trip nested value objects without manifests")]
    public void Generated_serializer_should_round_trip_nested_value_objects_without_manifests()
    {
        var address = new ShippingAddress("1 Main St", "Seattle");
        var message = new ShipmentMessage("order-1", address);

        RoundTrip(message).Should().Be(message);

        Action manifest = () => _serializer.Manifest(address);
        manifest.Should().Throw<ArgumentException>()
            .WithMessage("*Unsupported generated serializer type*");
    }

    [Fact(DisplayName = "Generated serializer should write nested value objects inline")]
    public void Generated_serializer_should_write_nested_value_objects_inline()
    {
        var message = new ShipmentMessage("order-1", new ShippingAddress("1 Main St", "Seattle"));
        var bytes = _serializer.ToBinary(message);
        var reader = new MessagePackReader(new ReadOnlySequence<byte>(bytes));

        reader.ReadMapHeader().Should().Be(2);
        reader.ReadInt32().Should().Be(1);
        reader.ReadString().Should().Be("order-1");
        reader.ReadInt32().Should().Be(2);
        reader.ReadMapHeader().Should().Be(2);
        reader.ReadInt32().Should().Be(1);
        reader.ReadString().Should().Be("1 Main St");
        reader.ReadInt32().Should().Be(2);
        reader.ReadString().Should().Be("Seattle");
        reader.Consumed.Should().Be(bytes.Length);
    }

    [Fact(DisplayName = "Generated serializer should round-trip multi-level nested value objects")]
    public void Generated_serializer_should_round_trip_multi_level_nested_value_objects()
    {
        var message = new WarehouseMessage(
            "warehouse-1",
            new WarehouseInfo(
                new WarehouseLocation(
                    "Seattle",
                    new CountryInfo("US"))));

        RoundTrip(message).Should().Be(message);
    }

    [Fact(DisplayName = "Generated serializer should write multi-level nested value objects inline")]
    public void Generated_serializer_should_write_multi_level_nested_value_objects_inline()
    {
        var message = new WarehouseMessage(
            "warehouse-1",
            new WarehouseInfo(
                new WarehouseLocation(
                    "Seattle",
                    new CountryInfo("US"))));
        var bytes = _serializer.ToBinary(message);
        var reader = new MessagePackReader(new ReadOnlySequence<byte>(bytes));

        reader.ReadMapHeader().Should().Be(2);
        reader.ReadInt32().Should().Be(1);
        reader.ReadString().Should().Be("warehouse-1");
        reader.ReadInt32().Should().Be(2);
        reader.ReadMapHeader().Should().Be(1);
        reader.ReadInt32().Should().Be(1);
        reader.ReadMapHeader().Should().Be(2);
        reader.ReadInt32().Should().Be(1);
        reader.ReadString().Should().Be("Seattle");
        reader.ReadInt32().Should().Be(2);
        reader.ReadMapHeader().Should().Be(1);
        reader.ReadInt32().Should().Be(1);
        reader.ReadString().Should().Be("US");
        reader.Consumed.Should().Be(bytes.Length);
    }

    [Fact(DisplayName = "Generated serializer should not swap same-typed fields whose [AkkaField] index order differs from constructor parameter order")]
    public void Generated_serializer_should_not_swap_same_typed_out_of_order_fields()
    {
        var message = new SwapRiskMessage(Second: "second-value", First: "first-value");

        var roundTripped = RoundTrip(message);

        roundTripped.First.Should().Be("first-value");
        roundTripped.Second.Should().Be("second-value");
        roundTripped.Should().Be(message);
    }

    [Fact(DisplayName = "Generated serializer should round-trip differently-typed fields whose [AkkaField] index order differs from constructor parameter order")]
    public void Generated_serializer_should_round_trip_differently_typed_out_of_order_fields()
    {
        var message = new SwapRiskTypedMessage(Label: "widget", Quantity: 7);

        RoundTrip(message).Should().Be(message);
    }

    [Fact(DisplayName = "Generated serializer should round-trip an init-only POCO reconstructed via a parameterless constructor and object initializer")]
    public void Generated_serializer_should_round_trip_init_only_poco_with_parameterless_constructor()
    {
        var message = new InitOnlyPocoMessage { Name = "widget", Age = 7 };

        var roundTripped = RoundTrip(message);

        roundTripped.Name.Should().Be("widget");
        roundTripped.Age.Should().Be(7);
    }

    [Fact(DisplayName = "Generated serializer should round-trip a type reconstructed via a mix of constructor arguments and object-initializer assignments")]
    public void Generated_serializer_should_round_trip_mixed_constructor_and_initializer_shape()
    {
        var message = new MixedShapeMessage("order-9", 3) { Notes = "handle with care" };

        var roundTripped = RoundTrip(message);

        roundTripped.Id.Should().Be("order-9");
        roundTripped.Quantity.Should().Be(3);
        roundTripped.Notes.Should().Be("handle with care");
    }

    [Fact(DisplayName = "Generated serializer should round-trip [AkkaField] fields beside properties, populated and null")]
    public void Generated_serializer_should_round_trip_field_members()
    {
        var populated = new FieldShapeMessage("id", 3, "tag", new FieldShapeNested("n"), new FieldShapePoint(3, 4), "state", "note", 9) { Tail = "tail" };
        var empty = new FieldShapeMessage("id", 0, "tag", new FieldShapeNested("n"), default, null, null, null);

        foreach (var message in new[] { populated, empty })
        {
            var roundTripped = RoundTrip(message);

            roundTripped.Should().BeEquivalentTo(message);
            roundTripped.Tag.Should().Be(message.Tag);
        }
    }

    [Fact(DisplayName = "Generated serializer should round-trip properties whose names collide with generator-owned read-method locals")]
    public void Generated_serializer_should_round_trip_adversarial_property_names()
    {
        var message = new AdversarialNamesMessage(FieldCount: 3, EntryIndex: 9, Foo: "value", HasFoo: true);

        RoundTrip(message).Should().Be(message);
    }

    [Fact(DisplayName = "Generated serializer should round-trip a keyword-named property bound to a lowercase-keyword constructor parameter")]
    public void Generated_serializer_should_round_trip_keyword_named_property_and_constructor_parameter()
    {
        var message = new KeywordNamedMessage("something-happened");

        var roundTripped = RoundTrip(message);

        roundTripped.Event.Should().Be("something-happened");
    }

    public static IEnumerable<object[]> InheritedMessages()
    {
        // Three levels: a get-only property and a readonly field set through base constructors.
        yield return new object[] { new InhLeaf("id", "middle", "leaf", 1), new[] { 1, 2, 3, 4 } };
        // A mutable inherited property no constructor parameter covers.
        yield return new object[] { new InhMutable { Name = "n", Count = 4 }, new[] { 1, 2 } };
        // An override without its own annotation inherits the base annotation.
        yield return new object[] { new InhOverride("overridden", 3), new[] { 1, 2 } };
        // A `new` member hides the annotated base member (index 1): only the derived type's own field is written.
        yield return new object[] { new InhHiding(5), new[] { 2 } };
        // A closed generic base.
        yield return new object[] { new InhClosedGeneric { Value = 8, B = 9 }, new[] { 1, 2 } };
        // A base that is itself [AkkaSerializable] writes its own members only; the derived type adds to them.
        yield return new object[] { new InhPair { Id = "p" }, new[] { 1 } };
        yield return new object[] { new InhDerivedPair { Id = "p", Own = 2 }, new[] { 1, 2 } };
    }

    [Theory(DisplayName = "Generated serializer should write and read [AkkaField] members inherited from base classes")]
    [MemberData(nameof(InheritedMessages))]
    public void Generated_serializer_should_round_trip_inherited_members(IGeneratedTestProtocol message, int[] expectedKeys)
    {
        var bytes = _serializer.ToBinary(message);
        var result = _serializer.FromBinary(bytes, _serializer.Manifest(message));

        result.Should().BeEquivalentTo(message, options => options.RespectingRuntimeTypes());
        MapKeys(bytes).Should().Equal(expectedKeys);
        if (message is InhHiding)
            ((InhHidingBase)result).Name.Should().Be("base-name");
    }

    private static byte[] Map(params (int Key, object? Value)[] entries)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        writer.WriteMapHeader(entries.Length);
        foreach (var (key, value) in entries)
        {
            writer.Write(key);
            switch (value)
            {
                case null:
                    writer.WriteNil();
                    break;
                case string text:
                    writer.Write(text);
                    break;
                default:
                    writer.Write((int)value);
                    break;
            }
        }

        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private static int[] MapKeys(byte[] bytes)
    {
        var reader = new MessagePackReader(bytes);
        var keys = new int[reader.ReadMapHeader()];
        for (var i = 0; i < keys.Length; i++)
        {
            keys[i] = reader.ReadInt32();
            reader.Skip();
        }

        Array.Sort(keys);
        return keys;
    }

    private static DateTime ReadDateTime(ref MessagePackReader reader)
    {
        var arrayLength = reader.ReadArrayHeader();
        arrayLength.Should().Be(2);

        var ticks = reader.ReadInt64();
        var kind = (DateTimeKind)reader.ReadInt32();
        return new DateTime(ticks, kind);
    }

    private static void WriteDateTime(ref MessagePackWriter writer, DateTime value)
    {
        writer.WriteArrayHeader(2);
        writer.Write(value.Ticks);
        writer.Write((int)value.Kind);
    }

    private static DateTimeOffset ReadDateTimeOffset(ref MessagePackReader reader)
    {
        var arrayLength = reader.ReadArrayHeader();
        arrayLength.Should().Be(2);

        var ticks = reader.ReadInt64();
        var offsetMinutes = reader.ReadInt32();
        return new DateTimeOffset(ticks, TimeSpan.FromMinutes(offsetMinutes));
    }

    private static void WriteDateTimeOffset(ref MessagePackWriter writer, DateTimeOffset value)
    {
        writer.WriteArrayHeader(2);
        writer.Write(value.Ticks);
        writer.Write((int)value.Offset.TotalMinutes);
    }

    private static decimal ReadDecimal(ref MessagePackReader reader)
    {
        var arrayLength = reader.ReadArrayHeader();
        arrayLength.Should().Be(4);

        var lo = reader.ReadInt32();
        var mid = reader.ReadInt32();
        var hi = reader.ReadInt32();
        var flags = reader.ReadInt32();
        return new decimal(new[] { lo, mid, hi, flags });
    }

    private static void WriteDecimal(ref MessagePackWriter writer, decimal value)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        writer.WriteArrayHeader(4);
        writer.Write(bits[0]);
        writer.Write(bits[1]);
        writer.Write(bits[2]);
        writer.Write(bits[3]);
    }

    private static Guid ReadGuid(ref MessagePackReader reader)
    {
        var bytes = reader.ReadBytes();
        bytes.Should().NotBeNull();
        bytes!.Value.Length.Should().Be(16);

        Span<byte> span = stackalloc byte[16];
        bytes.Value.CopyTo(span);
        return new Guid(span);
    }

    private static void WriteGuid(ref MessagePackWriter writer, Guid value)
    {
        writer.WriteBinHeader(16);
        value.TryWriteBytes(writer.GetSpan(16));
        writer.Advance(16);
    }

    private delegate void MapWriter(ref MessagePackWriter writer);

    private static byte[] WriteMap(MapWriter write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        write(ref writer);
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private TMessage RoundTrip<TMessage>(TMessage message)
        where TMessage : class, IGeneratedTestProtocol
    {
        var bytes = _serializer.ToBinary(message);
        var manifest = _serializer.Manifest(message);
        return _serializer.FromBinary(bytes, manifest).Should().BeOfType<TMessage>().Subject;
    }

    private static OpaqueSerializedPayload CaptureOpaquePayload(ExtendedActorSystem system, object payload)
    {
        var serializer = system.Serialization.FindSerializerFor(payload);
        var manifest = Serialization.ManifestFor(serializer, payload);
        return new OpaqueSerializedPayload(serializer.Identifier, manifest, serializer.ToBinary(payload));
    }

    private static object RecoverOpaquePayload(ExtendedActorSystem system, OpaqueSerializedPayload payload)
    {
        return system.Serialization.Deserialize(payload.Bytes, payload.SerializerId, payload.Manifest);
    }

    private static TMessage RoundTripThroughSerialization<TMessage>(ActorSystem system, TMessage message)
    {
        var serializer = system.Serialization.FindSerializerFor(message!);
        var bytes = system.Serialization.Serialize(message!);
        var manifest = Serialization.ManifestFor(serializer, message!);
        return system.Serialization.Deserialize(bytes, serializer.Identifier, manifest).Should().BeOfType<TMessage>().Subject;
    }

    private static void AssertOpaqueEnvelopeBytes(byte[] envelopeBytes, byte[] expectedInnerBytes)
    {
        var reader = new MessagePackReader(new ReadOnlySequence<byte>(envelopeBytes));
        reader.ReadMapHeader().Should().Be(2);
        reader.ReadInt32().Should().Be(1);
        reader.ReadString().Should().Be("envelope-1");
        reader.ReadInt32().Should().Be(2);
        reader.ReadMapHeader().Should().Be(3);
        reader.ReadInt32().Should().Be(1);
        reader.ReadInt32().Should().Be(CustomProtobufPayloadSerializer.IdentifierValue);
        reader.ReadInt32().Should().Be(2);
        reader.ReadString().Should().Be(CustomProtobufPayloadSerializer.ManifestName);
        reader.ReadInt32().Should().Be(3);
        var writtenInnerBytes = reader.ReadBytes();
        writtenInnerBytes.Should().NotBeNull();
        writtenInnerBytes!.Value.ToArray().Should().Equal(expectedInnerBytes);
        reader.Consumed.Should().Be(envelopeBytes.Length);
    }
}

[AkkaSerializable(Manifest = "wide-index-v1")]
public sealed record WideIndexMessage(
    [property: AkkaField(-100)] bool A,
    [property: AkkaField(-40)] int B,
    [property: AkkaField(-1)] double C,
    [property: AkkaField(0)] string D,
    [property: AkkaField(1)] int E1,
    [property: AkkaField(2)] int E2,
    [property: AkkaField(3)] int E3,
    [property: AkkaField(4)] int E4,
    [property: AkkaField(5)] int E5,
    [property: AkkaField(6)] int E6,
    [property: AkkaField(7)] int E7,
    [property: AkkaField(8)] int E8,
    [property: AkkaField(9)] int E9,
    [property: AkkaField(10)] int E10,
    [property: AkkaField(128)] bool F,
    [property: AkkaField(300)] long G) : IGeneratedTestProtocol;

public interface IGeneratedTestProtocol
{
}

[AkkaSerializable(Manifest = "fieldless-test-v1", AllowEmpty = true)]
public sealed record FieldlessTestMessage() : IGeneratedTestProtocol
{
    public static FieldlessTestMessage Instance { get; } = new();
}

[AkkaSerializer<IGeneratedTestProtocol>("generated-test", 120101)]
public sealed partial class GeneratedTestSerializer : AkkaSerializer
{
    public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
}

public enum SampleStatus
{
    Pending = 0,
    Accepted = 1,
    Rejected = 2
}

[AkkaSerializable(Manifest = "primitive-v1")]
public sealed record PrimitiveMessage(
    [property: AkkaField(1)] string Text,
    [property: AkkaField(2)] int IntValue,
    [property: AkkaField(3)] long LongValue,
    [property: AkkaField(4)] bool BooleanValue,
    [property: AkkaField(5)] double DoubleValue,
    [property: AkkaField(6)] decimal DecimalValue,
    [property: AkkaField(7)] Guid GuidValue,
    [property: AkkaField(8)] DateTime Timestamp,
    [property: AkkaField(9)] DateTimeOffset TimestampOffset,
    [property: AkkaField(10)] SampleStatus Status,
    [property: AkkaField(11)] IActorRef? ReplyTo) : IGeneratedTestProtocol;

[AkkaSerializable(Manifest = RequiredMessage.ManifestName)]
public sealed record RequiredMessage(
    [property: AkkaField(1)] string Name,
    [property: AkkaField(2)] int Quantity) : IGeneratedTestProtocol
{
    public const string ManifestName = "required-v1";
}

[Flags]
public enum DefaultedMask
{
    None = 0,
    Read = 1,
    Write = 2,
    Execute = 4
}

[AkkaSerializable(Manifest = "defaulted-v2")]
public sealed record DefaultedMessage(
    [property: AkkaField(1)] string Name,
    [property: AkkaField(2)] int Retries = 3,
    [property: AkkaField(3)] string Region = "us \"{east}\"\n\\",
    [property: AkkaField(4)] SampleStatus Status = SampleStatus.Rejected,
    [property: AkkaField(5)] double Ratio = double.NegativeInfinity,
    [property: AkkaField(6)] long Limit = -9000000000L,
    [property: AkkaField(7)] decimal Price = 1.50m,
    [property: AkkaField(8)] char Grade = '\'',
    [property: AkkaField(9)] bool Enabled = true,
    [property: AkkaField(10)] int? Burst = 5,
    [property: AkkaField(11)] DefaultedMask Mask = DefaultedMask.Read | DefaultedMask.Execute,
    [property: AkkaField(12)] ulong Big = ulong.MaxValue,
    [property: AkkaField(13)] float Gain = 0.1f,
    [property: AkkaField(14)] double Floor = double.MinValue,
    [property: AkkaField(15)] Guid Id = default,
    [property: AkkaField(16)] string Label = "label") : IGeneratedTestProtocol
{
    public const string ManifestName = "defaulted-v2";
}

[AkkaSerializable(Manifest = "opaque-envelope-v1")]
public sealed record OpaqueEnvelope(
    [property: AkkaField(1)] string EnvelopeId,
    [property: AkkaField(2)] OpaqueSerializedPayload Payload) : IGeneratedTestProtocol;

[AkkaSerializable]
public sealed record OpaqueSerializedPayload(
    [property: AkkaField(1)] int SerializerId,
    [property: AkkaField(2)] string Manifest,
    [property: AkkaField(3)] byte[] Bytes);

[AkkaSerializable(Manifest = "attribute-outer-envelope-v1")]
public sealed record AttributeOuterEnvelope(
    [property: AkkaField(1)] string EnvelopeId,
    [property: AkkaField(2)] object Inner) : IGeneratedTestProtocol;

[AkkaSerializable(Manifest = "attribute-inner-envelope-v1")]
public sealed record AttributeInnerEnvelope(
    [property: AkkaField(1)] string EnvelopeId,
    [property: AkkaField(2)] object Payload) : IGeneratedTestProtocol;

// ---- object elements inside a collection: each element is its own envelope-payload boundary,
// the same frame a property typed `object` already gets (see ObjectElementSpec) ----

[AkkaSerializable(Manifest = "object-list-v1")]
public sealed record ObjectListMessage(
    [property: AkkaField(1)] List<object> Items) : IGeneratedTestProtocol;

[AkkaSerializable(Manifest = "object-array-v1")]
public sealed record ObjectArrayMessage(
    [property: AkkaField(1)] object[] Items) : IGeneratedTestProtocol;

[AkkaSerializable(Manifest = "object-list-nullable-v1")]
public sealed record ObjectListNullableMessage(
    [property: AkkaField(1)] List<object?> Items) : IGeneratedTestProtocol;

[AkkaSerializable(Manifest = "object-dict-values-v1")]
public sealed record ObjectDictValuesMessage(
    [property: AkkaField(1)] Dictionary<string, object> Values) : IGeneratedTestProtocol;

[AkkaSerializable(Manifest = "object-immutable-list-v1")]
public sealed record ObjectImmutableListMessage(
    [property: AkkaField(1)] ImmutableList<object> Items) : IGeneratedTestProtocol;

public sealed record CustomProtobufPayload(string PayloadId, int Value);

public sealed class CustomProtobufPayloadSerializer : SerializerWithStringManifest
{
    public const int IdentifierValue = 120202;
    public const string ManifestName = "custom-protobuf-v1";

    public CustomProtobufPayloadSerializer(ExtendedActorSystem system) : base(system)
    {
    }

    public override int Identifier => IdentifierValue;

    public override string Manifest(object o)
    {
        return o switch
        {
            CustomProtobufPayload => ManifestName,
            _ => throw new ArgumentException($"Unsupported custom protobuf serializer type: {o.GetType()}", nameof(o))
        };
    }

    public override byte[] ToBinary(object obj)
    {
        if (obj is not CustomProtobufPayload payload)
            throw new ArgumentException($"Unsupported custom protobuf serializer type: {obj.GetType()}", nameof(obj));

        return Encoding.UTF8.GetBytes($"fake-protobuf|{payload.PayloadId}|{payload.Value.ToString(CultureInfo.InvariantCulture)}");
    }

    public override object FromBinary(byte[] bytes, string manifest)
    {
        if (manifest != ManifestName)
            throw new SerializationException($"Unknown custom protobuf manifest [{manifest}].");

        var parts = Encoding.UTF8.GetString(bytes).Split('|');
        if (parts.Length != 3 || parts[0] != "fake-protobuf")
            throw new SerializationException("Invalid custom protobuf payload bytes.");

        return new CustomProtobufPayload(parts[1], int.Parse(parts[2], CultureInfo.InvariantCulture));
    }
}

[AkkaSerializable(Manifest = OptionalMessage.ManifestName)]
public sealed record OptionalMessage(
    [property: AkkaField(1)] string Id,
    [property: AkkaField(2)] int? OptionalInt,
    [property: AkkaField(3)] Guid? OptionalGuid,
    [property: AkkaField(4)] DateTime? OptionalTimestamp,
    [property: AkkaField(5)] SampleStatus? OptionalStatus,
    [property: AkkaField(6)] string? OptionalText,
    [property: AkkaField(7)] ShippingAddress? OptionalAddress) : IGeneratedTestProtocol
{
    public const string ManifestName = "optional-v1";
}

[AkkaSerializable(Manifest = "sparse-v1")]
public sealed record SparseFieldMessage(
    [property: AkkaField(2)] int Quantity,
    [property: AkkaField(10)] string Name) : IGeneratedTestProtocol;

[AkkaSerializable(Manifest = "reply-v1")]
public sealed record ReplyMessage(
    [property: AkkaField(1)] string CorrelationId,
    [property: AkkaField(2)] IActorRef? ReplyTo) : IGeneratedTestProtocol;

[AkkaSerializable(Manifest = "shipment-v1")]
public sealed record ShipmentMessage(
    [property: AkkaField(1)] string OrderId,
    [property: AkkaField(2)] ShippingAddress Address) : IGeneratedTestProtocol;

[AkkaSerializable]
public sealed record ShippingAddress(
    [property: AkkaField(1)] string Street,
    [property: AkkaField(2)] string City);

[AkkaSerializable(Manifest = "warehouse-v1")]
public sealed record WarehouseMessage(
    [property: AkkaField(1)] string WarehouseId,
    [property: AkkaField(2)] WarehouseInfo Warehouse) : IGeneratedTestProtocol;

[AkkaSerializable]
public sealed record WarehouseInfo(
    [property: AkkaField(1)] WarehouseLocation Location);

[AkkaSerializable]
public sealed record WarehouseLocation(
    [property: AkkaField(1)] string City,
    [property: AkkaField(2)] CountryInfo Country);

[AkkaSerializable]
public sealed record CountryInfo(
    [property: AkkaField(1)] string IsoCode);

// -------------------------------------------------------------------------------------------
// Named-argument, hybrid construction coverage (constructor selection replaced positional
// field-index-order emission -- see AkkaSerializerGenerator.SelectConstructor).
// -------------------------------------------------------------------------------------------

/// <summary>
/// [AkkaField] index order (Second=1... no, Second=2, First=1) is the REVERSE of the primary
/// constructor's declared parameter order (Second, First). Both fields are the same type
/// (string), so a positional emission in index order would compile but silently swap the two
/// values on every deserialize.
/// </summary>
[AkkaSerializable(Manifest = "swap-risk-v1")]
public sealed record SwapRiskMessage(
    [property: AkkaField(2)] string Second,
    [property: AkkaField(1)] string First) : IGeneratedTestProtocol;

/// <summary>Same shape as <see cref="SwapRiskMessage"/>, but the two out-of-order fields are
/// differently typed: a positional emission would not even compile (CS1503).</summary>
[AkkaSerializable(Manifest = "swap-risk-typed-v1")]
public sealed record SwapRiskTypedMessage(
    [property: AkkaField(2)] string Label,
    [property: AkkaField(1)] int Quantity) : IGeneratedTestProtocol;

/// <summary>No declared constructor: the implicit parameterless constructor is used, and every
/// [AkkaField] property is assigned through an object initializer via its 'init' accessor.</summary>
[AkkaSerializable(Manifest = "init-only-poco-v1")]
public sealed class InitOnlyPocoMessage : IGeneratedTestProtocol
{
    [AkkaField(1)] public string Name { get; init; } = string.Empty;
    [AkkaField(2)] public int Age { get; init; }
}

/// <summary>Id/Quantity are supplied as NAMED constructor arguments; Notes is not a constructor
/// parameter at all and is assigned afterward through an object-initializer 'set'.</summary>
[AkkaSerializable(Manifest = "mixed-shape-v1")]
public sealed class MixedShapeMessage : IGeneratedTestProtocol
{
    public MixedShapeMessage(string id, int quantity)
    {
        Id = id;
        Quantity = quantity;
    }

    [AkkaField(1)] public string Id { get; }
    [AkkaField(2)] public int Quantity { get; }
    [AkkaField(3)] public string? Notes { get; set; }
}

[AkkaSerializable]
public sealed class FieldShapeNested
{
    public FieldShapeNested(string name) { Name = name; }

    [AkkaField(1)] public readonly string Name;
}

[AkkaSerializable]
public readonly struct FieldShapePoint
{
    public FieldShapePoint(int x, int y) { X = x; Y = y; }

    [AkkaField(1)] public readonly int X;
    [AkkaField(2)] public readonly int Y;
}

/// <summary>Readonly and internal fields supplied through the constructor beside a get-only property,
/// and a mutable field assigned through the object initializer.</summary>
[AkkaSerializable(Manifest = "field-shape-v1")]
public sealed class FieldShapeMessage : IGeneratedTestProtocol
{
    public FieldShapeMessage(string id, int quantity, string tag, FieldShapeNested nested, FieldShapePoint point, object? state, string? note, int? count)
    {
        Id = id;
        Quantity = quantity;
        Tag = tag;
        Nested = nested;
        Point = point;
        State = state;
        Note = note;
        Count = count;
    }

    [AkkaField(1)] public readonly string Id;
    [AkkaField(2)] public int Quantity { get; }
    // An internal field serializes within this assembly; AKKASG058 warns that other assemblies can't read it.
#pragma warning disable AKKASG058
    [AkkaField(3)] internal readonly string Tag;
#pragma warning restore AKKASG058
    [AkkaField(4)] public readonly FieldShapeNested Nested;
    [AkkaField(5)] public readonly FieldShapePoint Point;
    [AkkaField(6)] public readonly object? State;
    [AkkaField(7)] public readonly string? Note;
    [AkkaField(8)] public readonly int? Count;
    [AkkaField(9)] public string Tail = string.Empty;
}

/// <summary>Property names that collide with the generator's OWN read-method locals
/// (__fieldCount/__entryIndex, and the has-guard for a differently-named field) before the C4
/// hygiene fix: FieldCount/EntryIndex camel-case into "fieldCount"/"entryIndex", and Foo's
/// has-guard used to be "hasFoo" -- the same camelCase local a property literally named "HasFoo"
/// produces for itself.</summary>
[AkkaSerializable(Manifest = "adversarial-names-v1")]
public sealed record AdversarialNamesMessage(
    [property: AkkaField(1)] int FieldCount,
    [property: AkkaField(2)] int EntryIndex,
    [property: AkkaField(3)] string Foo,
    [property: AkkaField(4)] bool HasFoo) : IGeneratedTestProtocol;

/// <summary>Regression for the pre-existing local-identifier keyword escaping (property "Event"
/// camel-cases to the reserved keyword "event"), extended to NAMED constructor arguments: the
/// hand-written constructor parameter is literally "event" (lowercase), matched to "Event" by a
/// unique case-insensitive lookup, and must be emitted as "@event:" to compile.</summary>
[AkkaSerializable(Manifest = "keyword-named-v1")]
public sealed class KeywordNamedMessage : IGeneratedTestProtocol
{
    public KeywordNamedMessage(string @event)
    {
        Event = @event;
    }

    [AkkaField(1)] public string Event { get; }
}

// These fixtures exercise inherited and hidden members, so the temporary inherited-members warning (AKKASG056)
// and the hiding warning (AKKASG057) are expected here.
#pragma warning disable AKKASG056, AKKASG057
/// <summary>An unmarked abstract base: its annotations exist to be inherited.</summary>
public abstract class InhBase
{
    protected InhBase(string id, int version)
    {
        Id = id;
        Version = version;
    }

    [AkkaField(1)] public string Id { get; }
    [AkkaField(2)] public readonly int Version;
}

public abstract class InhMiddle : InhBase
{
    protected InhMiddle(string id, int version, string middle) : base(id, version)
    {
        Middle = middle;
    }

    [AkkaField(3)] public string Middle { get; }
}

[AkkaSerializable(Manifest = "inh-leaf-v1")]
public sealed class InhLeaf : InhMiddle, IGeneratedTestProtocol
{
    // The default is used when the inherited member is missing from older data (see the missing-required-field test).
    public InhLeaf(string id, string middle, string leaf, int version = 5) : base(id, version, middle)
    {
        Leaf = leaf;
    }

    [AkkaField(4)] public string Leaf { get; }
}

public abstract class InhMutableBase
{
    [AkkaField(1)] public string Name { get; set; } = string.Empty;
}

[AkkaSerializable(Manifest = "inh-mutable-v1")]
public sealed class InhMutable : InhMutableBase, IGeneratedTestProtocol
{
    [AkkaField(2)] public int Count { get; set; }
}

public abstract class InhOverrideBase
{
    [AkkaField(1)] public abstract string Label { get; }
}

[AkkaSerializable(Manifest = "inh-override-v1")]
public sealed class InhOverride : InhOverrideBase, IGeneratedTestProtocol
{
    public InhOverride(string label, int other)
    {
        Label = label;
        Other = other;
    }

    public override string Label { get; }

    [AkkaField(2)] public int Other { get; }
}

public class InhHidingBase
{
    [AkkaField(1)] public string Name { get; set; } = "base-name";
}

[AkkaSerializable(Manifest = "inh-hiding-v1")]
public sealed class InhHiding : InhHidingBase, IGeneratedTestProtocol
{
    public InhHiding(int other)
    {
        Other = other;
    }

    // Hides the annotated base member without annotating itself (AKKASG057): the base member is not
    // serialized, so after a round trip the base Name keeps its default.
    public new string Name => "hidden";

    [AkkaField(2)] public int Other { get; }
}

public abstract class InhGenericBase<T>
{
    [AkkaField(1)] public T Value { get; set; } = default!;
}

[AkkaSerializable(Manifest = "inh-closed-generic-v1")]
public sealed class InhClosedGeneric : InhGenericBase<int>, IGeneratedTestProtocol
{
    [AkkaField(2)] public int B { get; set; }
}

// The generated dispatch tests types in an order that must put the subclass first: the derived type is named
// and declared ahead of its base for that reason (a marked base with a marked subclass is not reordered).
[AkkaSerializable(Manifest = "inh-pair-derived-v1")]
public sealed class InhDerivedPair : InhPair
{
    [AkkaField(2)] public int Own { get; set; }
}

[AkkaSerializable(Manifest = "inh-pair-v1")]
public class InhPair : IGeneratedTestProtocol
{
    [AkkaField(1)] public string Id { get; set; } = string.Empty;
}

/// <summary>The same members as <see cref="InhBase"/> made nullable, which is what makes a missing one readable.</summary>
public abstract class InhOptionalBase
{
    protected InhOptionalBase(string? id, int? version)
    {
        Id = id;
        Version = version;
    }

    [AkkaField(1)] public string? Id { get; }
    [AkkaField(2)] public int? Version { get; }
}

[AkkaSerializable(Manifest = "inh-optional-v1")]
public sealed class InhOptional : InhOptionalBase, IGeneratedTestProtocol
{
    public InhOptional(string? id, int? version, string extra) : base(id, version)
    {
        Extra = extra;
    }

    [AkkaField(3)] public string Extra { get; }
}
