//-----------------------------------------------------------------------
// <copyright file="AkkaSerializer.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Globalization;
using System.Runtime.Serialization;
using Akka.Actor;
using MessagePack;
using SerializerFoundation;

namespace Akka.Serialization.V2;

/// <summary>
/// Base class for source-generated MessagePack serializers scoped to a protocol marker type.
/// </summary>
public abstract class AkkaSerializer : SerializerV2
{
    /// <summary>
    /// Maximum depth of nested envelope payloads (properties whose static type is <c>object</c> or
    /// <c>object?</c>) permitted within a single serialize / deserialize / size operation. Envelopes
    /// legitimately nest a level or two (a
    /// delivery message wraps a user payload that may itself be an enveloped message), but unbounded
    /// nesting is only reachable when a message type declares itself (directly or transitively) as its own
    /// envelope payload — an application bug. Left unchecked that recurses until the thread's stack
    /// overflows, which in .NET is an uncatchable process kill. Past this depth we throw an ordinary,
    /// catchable <see cref="SerializationException"/> instead, matching the recursion limit
    /// <c>Google.Protobuf</c> already enforces. This is a robustness guard against accidental self-nesting,
    /// not a security control: Akka remoting carries one application's own traffic between its own nodes.
    /// </summary>
    private const int MaxEnvelopePayloadDepth = 100;

    [ThreadStatic] private static int _envelopePayloadDepth;

    private static void EnterEnvelopePayload()
    {
        if (_envelopePayloadDepth >= MaxEnvelopePayloadDepth)
            throw new SerializationException(
                $"Envelope payload nesting exceeded the maximum depth of {MaxEnvelopePayloadDepth}. " +
                "This almost always means a message type declares an object-typed envelope field that (directly " +
                "or transitively) holds itself, causing unbounded recursion. Break the self-reference in the message graph.");

        _envelopePayloadDepth++;
    }

    private static void ExitEnvelopePayload() => _envelopePayloadDepth--;

    protected AkkaSerializer(ExtendedActorSystem system) : base(system)
    {
    }

    /// <summary>Visits the exact type owned by this serializer for the given manifest.</summary>
    /// <typeparam name="TResult">The result of the visit.</typeparam>
    /// <param name="manifest">The registered type manifest.</param>
    /// <param name="visitor">The operation to apply to the compiled message type.</param>
    /// <param name="result">The outcome of the visit if the manifest is found, otherwise the default value.</param>
    /// <returns>Whether the serializer recognized the manifest and called the visitor.</returns>
    public virtual bool TryVisitType<TResult>(string manifest, ITypeVisitor<TResult> visitor, out TResult result)
    {
        result = default!;
        return false;
    }

    /// <summary>Finds the first owned type accepted by a compiled type matcher.</summary>
    /// <param name="matcher">A visitor that returns true for the desired type.</param>
    /// <param name="manifest">The type manifest if found, otherwise an empty string.</param>
    /// <returns>Whether the matcher accepted a type.</returns>
    public virtual bool TryMatchTypeManifest(ITypeVisitor<bool> matcher, out string manifest)
    {
        manifest = string.Empty;
        return false;
    }

    /// <summary>
    /// Whether this serializer can write a message as exactly one MessagePack value via
    /// <see cref="SerializeMessagePack"/>. Only source-generated serializers return true. An enclosing
    /// envelope writes such a payload inline (key 4); any other serializer's payload is written as opaque
    /// bytes (key 3).
    /// </summary>
    protected virtual bool WritesInlinePayload => false;

    /// <summary>
    /// Writes <paramref name="obj"/> (the message itself, not an envelope) as exactly one MessagePack value
    /// into <paramref name="writer"/>. Overridden by the source generator, together with
    /// <see cref="WritesInlinePayload"/>; lets an enclosing envelope write a nested payload inline in its own writer.
    /// </summary>
    protected virtual void SerializeMessagePack(object obj, ref BufferWriterWriteBuffer writer)
        => throw new NotSupportedException($"Serializer [{GetType()}] does not write inline payloads.");

    /// <summary>
    /// Reads one inline message and leaves the reader just past it. The backing sequence and UTF-8
    /// manifest are borrowed for this call only. Generated serializers can parse the value in place.
    /// The base implementation captures the raw value and deserializes its bytes.
    /// </summary>
    protected virtual object DeserializeMessagePack(ref MessagePackReader reader, ReadOnlySequence<byte> manifest,
        in ReadOnlySequence<byte> source)
        => Deserialize(new ReadOnlySequence<byte>(reader.ReadRaw()), manifest);

    /// <summary>
    /// Reads an inline value through the sequence deserializer when generated manifest dispatch cannot match it.
    /// </summary>
    protected object DeserializeMessagePackValue(ref MessagePackReader reader, ReadOnlySequence<byte> manifest,
        in ReadOnlySequence<byte> source)
        => Deserialize(ReadMessagePackValue(ref reader, in source), manifest);

    // MessagePackReader has no cursor clone or borrowing API. Skip validates and advances through one
    // value; the offsets are relative to the original sequence, including when reading inline.
    private static ReadOnlySequence<byte> ReadMessagePackValue(ref MessagePackReader reader,
        in ReadOnlySequence<byte> source)
    {
        if (source.IsEmpty)
            return new ReadOnlySequence<byte>(reader.ReadRaw());

        var start = reader.BytesConsumed;
        reader.Skip();
        return source.Slice(start, reader.BytesConsumed - start);
    }

    private static ReadOnlySequence<byte> ReadEnvelopeBytes(ref MessagePackReader reader,
        in ReadOnlySequence<byte> source, bool binary)
    {
        if (source.IsEmpty)
            return new ReadOnlySequence<byte>(binary ? reader.ReadBinary() : reader.ReadRaw(reader.ReadStringHeader()));

        var type = reader.NextMessagePackType;
        if (type != MessagePackType.String && (!binary || type != MessagePackType.Binary))
            throw new MessagePackSerializationException($"Expected an envelope {(binary ? "binary" : "string")} value, got {type}.");

        // ReadBinHeader also accepts the old-spec string encoding. Skip consumes the entire token
        // without materializing its bytes; the primitives recover the exact header width.
        var token = ReadMessagePackValue(ref reader, in source);
        var header = token.FirstSpan;
        var status = ReadEnvelopeHeader(header, type, out var headerSize);
        if (status == DecodeResult.InsufficientBuffer && !token.IsSingleSegment)
        {
            Span<byte> scratch = stackalloc byte[5]; // Largest str/bin header.
            var prefix = scratch[..(int)Math.Min(scratch.Length, token.Length)];
            token.Slice(0, prefix.Length).CopyTo(prefix);
            status = ReadEnvelopeHeader(prefix, type, out headerSize);
        }

        if (status != DecodeResult.Success)
            throw new MessagePackSerializationException("Invalid envelope payload header.");

        return token.Slice(headerSize);
    }

    private static DecodeResult ReadEnvelopeHeader(ReadOnlySpan<byte> header, MessagePackType type, out int headerSize)
        => type == MessagePackType.Binary
            ? MessagePackPrimitives.TryReadBinHeader(header, out _, out headerSize)
            : MessagePackPrimitives.TryReadStringHeader(header, out _, out headerSize);

    /// <summary>
    /// Invokes a formatter with the sequence backing its reader, borrowed for the duration of the call.
    /// </summary>
    protected static T ReadFormatted<T>(ref MessagePackReader reader, in ReadOnlySequence<byte> source,
        IAkkaMessagePackFormatter<T> formatter)
        => formatter.Read(ref reader, in source);

    protected IActorRef? ReadActorRef(ref MessagePackReader reader)
    {
        var path = reader.ReadString();
        return string.IsNullOrEmpty(path) ? ActorRefs.NoSender : system.Provider.ResolveActorRef(path);
    }

    protected static void WriteActorRef(ref BufferWriterWriteBuffer writer, IActorRef? actorRef)
    {
        writer.WriteString(Serialization.SerializedActorPath(actorRef));
    }

    protected void WriteEnvelopePayload(ref BufferWriterWriteBuffer writer, object? payload)
    {
        if (payload is null)
        {
            writer.WriteNil();
            return;
        }

        var serializer = system.Serialization.FindSerializerFor(payload);
        var manifest = Serialization.ManifestFor(serializer, payload);

        if (serializer is AkkaSerializer { WritesInlinePayload: true } akkaSerializer)
        {
            // Inline form: the payload is itself one self-delimiting MessagePack value, so it is written
            // straight into this writer under key 4, with no staging buffer, copy or length header.
            WriteEnvelopeHeader(ref writer, serializer.Identifier, manifest);
            writer.WriteInt32(4);
            EnterEnvelopePayload();
            try
            {
                akkaSerializer.SerializeMessagePack(payload, ref writer);
            }
            finally
            {
                ExitEnvelopePayload();
            }
        }
        else if (serializer is SerializerV2 serializerV2)
        {
            using var buffer = new AkkaPooledBufferWriter();
            int bytesWritten;
            EnterEnvelopePayload();
            try
            {
                bytesWritten = serializerV2.Serialize(payload, buffer);
            }
            finally
            {
                ExitEnvelopePayload();
            }

            if (bytesWritten != buffer.WrittenCount)
                throw new SerializationException(
                    $"Serializer [{serializer.GetType()}] reported [{bytesWritten}] bytes but wrote [{buffer.WrittenCount}] bytes.");

            WriteEnvelopeHeader(ref writer, serializer.Identifier, manifest);
            writer.WriteInt32(3);
            writer.WriteBinary(buffer.WrittenSpan);
        }
        else
        {
            var bytes = serializer.ToBinary(payload);
            WriteEnvelopeHeader(ref writer, serializer.Identifier, manifest);
            writer.WriteInt32(3);
            writer.WriteBinary(bytes);
        }
    }

    private static void WriteEnvelopeHeader(ref BufferWriterWriteBuffer writer, int serializerId, string manifest)
    {
        var hasManifest = !string.IsNullOrEmpty(manifest);
        writer.WriteMapHeader(hasManifest ? 3 : 2);
        writer.WriteInt32(1);
        writer.WriteInt32(serializerId);
        if (hasManifest)
        {
            writer.WriteInt32(2);
            writer.WriteString(manifest);
        }
    }

    /// <summary>
    /// Reads an envelope using the sequence backing the reader. Its manifest and payload slices
    /// are consumed synchronously and must not outlive this call.
    /// </summary>
    protected object? ReadEnvelopePayload(ref MessagePackReader reader, in ReadOnlySequence<byte> source)
    {
        if (reader.TryReadNil())
            return null;

        var fieldCount = reader.ReadMapHeader();
        int? serializerId = null;
        // An absent key 2 means an empty manifest.
        var manifest = default(ReadOnlySequence<byte>);
        ReadOnlySequence<byte>? bytes = null;
        object? inlineValue = null;
        var hasInlineValue = false;

        for (var entryIndex = 0; entryIndex < fieldCount; entryIndex++)
        {
            var fieldId = reader.ReadInt32();
            switch (fieldId)
            {
                case 1:
                    serializerId = reader.ReadInt32();
                    break;
                case 2:
                    manifest = reader.TryReadNil()
                        ? default
                        : ReadEnvelopeBytes(ref reader, in source, binary: false);
                    break;
                case 3:
                    bytes = reader.TryReadNil() ? null : ReadEnvelopeBytes(ref reader, in source, binary: true);
                    break;
                case 4:
                    // Inline payload: one MessagePack value. The writer emits keys 1 and 2 first, so the
                    // serializer is normally known here and parses the value in place.
                    if (serializerId is { } inlineId && !manifest.IsEmpty &&
                        system.Serialization.TryGetSerializerById(inlineId) is AkkaSerializer inlineSerializer)
                    {
                        EnterEnvelopePayload();
                        var oldInfo = Serialization.CurrentTransportInformation;
                        try
                        {
                            if (oldInfo == null)
                                Serialization.CurrentTransportInformation = system.Provider.SerializationInformation;
                            inlineValue = inlineSerializer.DeserializeMessagePack(ref reader, manifest, in source);
                            hasInlineValue = true;
                            break;
                        }
                        finally
                        {
                            Serialization.CurrentTransportInformation = oldInfo;
                            ExitEnvelopePayload();
                        }
                    }

                    // Capture the value verbatim when the serializer cannot read it in place.
                    bytes = ReadMessagePackValue(ref reader, in source);
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        if (serializerId is null)
            throw new SerializationException("Missing envelope payload serializer id.");
        if (hasInlineValue)
            return inlineValue;
        if (bytes is null)
            throw new SerializationException("Missing envelope payload bytes.");

        EnterEnvelopePayload();
        try
        {
            return system.Serialization.Deserialize(bytes.Value, serializerId.Value, manifest);
        }
        finally
        {
            ExitEnvelopePayload();
        }
    }

    protected int SizeOfEnvelopePayload(object? payload)
    {
        if (payload is null)
            return SizeOfNil();

        var serializer = system.Serialization.FindSerializerFor(payload);
        if (serializer is not SerializerV2 serializerV2)
            return SerializerV2.UnknownSize;

        int payloadSize;
        EnterEnvelopePayload();
        try
        {
            payloadSize = serializerV2.SizeHint(payload);
        }
        finally
        {
            ExitEnvelopePayload();
        }

        if (payloadSize < 0)
            return SerializerV2.UnknownSize;

        var manifest = Serialization.ManifestFor(serializer, payload);
        // The map header and required keys (1 and 3 or 4) each take one byte.
        var header = 3 + SizeOfInt32(serializer.Identifier);
        if (!string.IsNullOrEmpty(manifest))
            header = checked(header + 1 + SizeOfString(manifest));
        // A generated payload is written inline (key 4), with no bin header.
        return serializer is AkkaSerializer { WritesInlinePayload: true }
            ? checked(header + payloadSize)
            : checked(header + SizeOfBinHeader(payloadSize) + payloadSize);
    }

    protected static int SizeOfNil() => MessagePackSizes.SizeOfNil();

    protected static int SizeOfBoolean(bool value) => MessagePackSizes.SizeOfBoolean(value);

    protected static int SizeOfDouble(double value) => MessagePackSizes.SizeOfDouble(value);

    protected static int SizeOfInt32(int value) => MessagePackSizes.SizeOfInt32(value);

    protected static int SizeOfInt64(long value) => MessagePackSizes.SizeOfInt64(value);

    protected static int SizeOfUInt64(ulong value) => MessagePackSizes.SizeOfUInt64(value);

    protected static int SizeOfSingle(float value) => MessagePackSizes.SizeOfSingle(value);

    protected static int SizeOfEnum(int value) => MessagePackSizes.SizeOfEnum(value);

    protected static int SizeOfMapHeader(int count) => MessagePackSizes.SizeOfMapHeader(count);

    protected static int SizeOfArrayHeader(int count) => MessagePackSizes.SizeOfArrayHeader(count);

    protected static int SizeOfString(string? value) => MessagePackSizes.SizeOfString(value);

    protected static int SizeOfBytes(byte[]? value) => MessagePackSizes.SizeOfBytes(value);

    protected static int SizeOfGuid(Guid value) => MessagePackSizes.SizeOfGuid(value);

    protected static int SizeOfDateTime(DateTime value) => MessagePackSizes.SizeOfDateTime(value);

    protected static int SizeOfDateTimeOffset(DateTimeOffset value) => MessagePackSizes.SizeOfDateTimeOffset(value);

    protected static int SizeOfDecimal(decimal value) => MessagePackSizes.SizeOfDecimal(value);

    protected static int SizeOfActorRef(IActorRef? actorRef) => MessagePackSizes.SizeOfActorRef(actorRef);

    protected static int SizeOfBinHeader(int byteCount) => MessagePackSizes.SizeOfBinHeader(byteCount);

    private sealed class AkkaPooledBufferWriter : IBufferWriter<byte>, IDisposable
    {
        private byte[] _buffer;
        private int _written;

        public AkkaPooledBufferWriter()
        {
            _buffer = ArrayPool<byte>.Shared.Rent(256);
        }

        public int WrittenCount => _written;

        public ReadOnlySpan<byte> WrittenSpan => new(_buffer, 0, _written);

        public void Advance(int count)
        {
            if (count < 0 || _written > _buffer.Length - count)
                throw new ArgumentOutOfRangeException(nameof(count));

            _written += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer.AsMemory(_written);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer.AsSpan(_written);
        }

        public void Dispose()
        {
            var buffer = _buffer;
            _buffer = Array.Empty<byte>();
            _written = 0;
            if (buffer.Length > 0)
                ArrayPool<byte>.Shared.Return(buffer);
        }

        private void EnsureCapacity(int sizeHint)
        {
            if (sizeHint < 0)
                throw new ArgumentOutOfRangeException(nameof(sizeHint));

            if (sizeHint == 0)
                sizeHint = 1;

            if (sizeHint <= _buffer.Length - _written)
                return;

            var newSize = Math.Max(_buffer.Length * 2, _written + sizeHint);
            var newBuffer = ArrayPool<byte>.Shared.Rent(newSize);
            _buffer.AsSpan(0, _written).CopyTo(newBuffer);
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = newBuffer;
        }
    }

    /// <summary>
    /// Reads an envelope payload of the requested type using the reader's borrowed source sequence.
    /// </summary>
    protected TPayload ReadEnvelopePayload<TPayload>(ref MessagePackReader reader, in ReadOnlySequence<byte> source)
    {
        var payload = ReadEnvelopePayload(ref reader, in source);
        if (payload is TPayload typed)
            return typed;

        throw new SerializationException(
            $"Envelope payload [{payload?.GetType().FullName ?? "<null>"}] is not assignable to [{typeof(TPayload).FullName}].");
    }

    protected static DateTime ReadDateTime(ref MessagePackReader reader)
    {
        var arrayLength = reader.ReadArrayHeader();
        if (arrayLength != 2)
            throw new MessagePackSerializationException($"Expected DateTime array with 2 elements, got {arrayLength}.");

        var ticks = reader.ReadInt64();
        var kind = (DateTimeKind)reader.ReadInt32();
        return new DateTime(ticks, kind);
    }

    protected static void WriteDateTime(ref BufferWriterWriteBuffer writer, DateTime value)
    {
        writer.WriteArrayHeader(2);
        writer.WriteInt64(value.Ticks);
        writer.WriteInt32((int)value.Kind);
    }

    protected static DateTimeOffset ReadDateTimeOffset(ref MessagePackReader reader)
    {
        var arrayLength = reader.ReadArrayHeader();
        if (arrayLength != 2)
            throw new MessagePackSerializationException($"Expected DateTimeOffset array with 2 elements, got {arrayLength}.");

        var ticks = reader.ReadInt64();
        var offsetMinutes = reader.ReadInt32();
        return new DateTimeOffset(ticks, TimeSpan.FromMinutes(offsetMinutes));
    }

    protected static void WriteDateTimeOffset(ref BufferWriterWriteBuffer writer, DateTimeOffset value)
    {
        writer.WriteArrayHeader(2);
        writer.WriteInt64(value.Ticks);
        writer.WriteInt32((int)value.Offset.TotalMinutes);
    }

    protected static decimal ReadDecimal(ref MessagePackReader reader)
    {
        var arrayLength = reader.ReadArrayHeader();
        if (arrayLength != 4)
            throw new MessagePackSerializationException($"Expected decimal array with 4 elements, got {arrayLength}.");

        var lo = reader.ReadInt32();
        var mid = reader.ReadInt32();
        var hi = reader.ReadInt32();
        var flags = reader.ReadInt32();
        return new decimal(new[] { lo, mid, hi, flags });
    }

    protected static void WriteDecimal(ref BufferWriterWriteBuffer writer, decimal value)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        writer.WriteArrayHeader(4);
        writer.WriteInt32(bits[0]);
        writer.WriteInt32(bits[1]);
        writer.WriteInt32(bits[2]);
        writer.WriteInt32(bits[3]);
    }

    protected static Guid ReadGuid(ref MessagePackReader reader)
    {
        var length = reader.TryReadNil() ? 0 : reader.ReadBinHeader();
        if (length != 16)
            throw new MessagePackSerializationException($"Expected 16 bytes for Guid, got {length}.");

        Span<byte> span = stackalloc byte[16];
        reader.ReadRaw(span);
        return new Guid(span);
    }

    protected static void WriteGuid(ref BufferWriterWriteBuffer writer, Guid value)
    {
        Span<byte> span = stackalloc byte[16];
        value.TryWriteBytes(span);
        writer.WriteBinary(span);
    }

    // ---------------------------------------------------------------------------------------------
    // Small-scalar readers (short, sbyte, byte, ushort, uint, ulong, float, char).
    //
    // Writers need no helper: the generator calls the typed MessagePack write buffer extensions, which pick
    // the smallest MessagePack integer encoding for the value, exactly as it does for int and long.
    // Readers DO need one: the wire carries "an integer" with no width, so a value written by a wider
    // peer (or a corrupt/hostile frame) can exceed the target type. Every reader below range-checks
    // and throws a MessagePackSerializationException naming the target type, never truncating.
    // ---------------------------------------------------------------------------------------------

    private static long ReadSignedInteger(ref MessagePackReader reader, string targetType)
    {
        try
        {
            return reader.ReadInt64();
        }
        catch (OverflowException ex)
        {
            throw new MessagePackSerializationException(
                $"The integer on the wire does not fit in a signed 64-bit integer, so it cannot be read as [{targetType}].", ex);
        }
        catch (MessagePackSerializationException ex)
        {
            throw new MessagePackSerializationException($"The value on the wire cannot be read as [{targetType}]: {ex.Message}", ex);
        }
    }

    private static ulong ReadUnsignedInteger(ref MessagePackReader reader, string targetType)
    {
        try
        {
            return reader.ReadUInt64();
        }
        catch (OverflowException ex)
        {
            throw new MessagePackSerializationException(
                $"The integer on the wire is negative or too large for an unsigned 64-bit integer, so it cannot be read as [{targetType}].", ex);
        }
        catch (MessagePackSerializationException ex)
        {
            throw new MessagePackSerializationException($"The value on the wire cannot be read as [{targetType}]: {ex.Message}", ex);
        }
    }

    private static MessagePackSerializationException OutOfRange(string targetType, string value, string range)
        => new($"The integer [{value}] on the wire is outside the range of [{targetType}] ({range}).");

    /// <summary>
    /// Reads a <see cref="TimeSpan"/> written as the signed integer of its <see cref="TimeSpan.Ticks"/>.
    /// Every int64 is a valid tick count, so only a value beyond int64 (or a non-integer) is rejected.
    /// </summary>
    protected static TimeSpan ReadTimeSpan(ref MessagePackReader reader)
        => new(ReadSignedInteger(ref reader, "System.TimeSpan"));

    protected static short ReadInt16(ref MessagePackReader reader)
    {
        var value = ReadSignedInteger(ref reader, "System.Int16");
        if (value < short.MinValue || value > short.MaxValue)
            throw OutOfRange("System.Int16", value.ToString(CultureInfo.InvariantCulture), $"{short.MinValue} to {short.MaxValue}");

        return (short)value;
    }

    protected static sbyte ReadSByte(ref MessagePackReader reader)
    {
        var value = ReadSignedInteger(ref reader, "System.SByte");
        if (value < sbyte.MinValue || value > sbyte.MaxValue)
            throw OutOfRange("System.SByte", value.ToString(CultureInfo.InvariantCulture), $"{sbyte.MinValue} to {sbyte.MaxValue}");

        return (sbyte)value;
    }

    protected static byte ReadByte(ref MessagePackReader reader)
    {
        var value = ReadUnsignedInteger(ref reader, "System.Byte");
        if (value > byte.MaxValue)
            throw OutOfRange("System.Byte", value.ToString(CultureInfo.InvariantCulture), $"0 to {byte.MaxValue}");

        return (byte)value;
    }

    protected static ushort ReadUInt16(ref MessagePackReader reader)
    {
        var value = ReadUnsignedInteger(ref reader, "System.UInt16");
        if (value > ushort.MaxValue)
            throw OutOfRange("System.UInt16", value.ToString(CultureInfo.InvariantCulture), $"0 to {ushort.MaxValue}");

        return (ushort)value;
    }

    protected static uint ReadUInt32(ref MessagePackReader reader)
    {
        var value = ReadUnsignedInteger(ref reader, "System.UInt32");
        if (value > uint.MaxValue)
            throw OutOfRange("System.UInt32", value.ToString(CultureInfo.InvariantCulture), $"0 to {uint.MaxValue}");

        return (uint)value;
    }

    protected static ulong ReadUInt64(ref MessagePackReader reader)
        => ReadUnsignedInteger(ref reader, "System.UInt64");

    /// <summary>
    /// Reads a <see cref="char"/> written as the unsigned integer of its UTF-16 code unit.
    /// </summary>
    protected static char ReadChar(ref MessagePackReader reader)
    {
        var value = ReadUnsignedInteger(ref reader, "System.Char");
        if (value > char.MaxValue)
            throw OutOfRange("System.Char", value.ToString(CultureInfo.InvariantCulture), $"0 to {(int)char.MaxValue}");

        return (char)value;
    }

    /// <summary>
    /// Reads a <see cref="float"/>. MessagePack float32 (what the generator writes) is read exactly;
    /// a float64 on the wire is accepted only when it fits in a float32, so a too-large double is
    /// rejected instead of silently becoming infinity.
    /// </summary>
    protected static float ReadSingle(ref MessagePackReader reader)
    {
        double wide;
        try
        {
            wide = reader.ReadDouble();
        }
        catch (MessagePackSerializationException ex)
        {
            throw new MessagePackSerializationException($"The value on the wire cannot be read as [System.Single]: {ex.Message}", ex);
        }

        var narrow = (float)wide;
        if (float.IsInfinity(narrow) && !double.IsInfinity(wide))
            throw new MessagePackSerializationException(
                $"The floating-point value [{wide.ToString("R", CultureInfo.InvariantCulture)}] on the wire is outside the range of [System.Single].");

        return narrow;
    }
}
