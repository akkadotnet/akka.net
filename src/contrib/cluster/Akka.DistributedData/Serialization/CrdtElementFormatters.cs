// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Cluster;
using Akka.Cluster.Serialization;
using Akka.Serialization;
using Akka.Serialization.V2;
using MessagePack;
using SerializerFoundation;

namespace Akka.DistributedData.Serialization;

internal sealed class CrdtElementFormatter : IAkkaMessagePackFormatter<CrdtElementWire>
{
    private static readonly GCounterFormatter Counters = new();
    private static readonly PNCounterFormatter PnCounters = new();
    private static readonly FlagFormatter Flags = new();
    private static readonly VersionVectorFormatter Vectors = new();
    private static readonly AddressFormatter Addresses = new();
    private static readonly UniqueAddressFormatter UniqueAddresses = new();

    public void Write(ref BufferWriterWriteBuffer writer, CrdtElementWire value)
    {
        switch (value)
        {
            case CrdtElementWire.Encoded encoded:
                writer.WriteRaw(encoded.Bytes);
                break;
            case CrdtElementWire.Buffered buffered:
                writer.WriteRaw(buffered.Bytes);
                break;
            case CrdtElementWire.NestedState nested:
                writer.WriteArrayHeader(2);
                writer.WriteString(nested.Manifest);
                nested.Codec.WriteInlineDocument(ref writer, nested.Value);
                break;
            case CrdtElementWire.Scalar scalar:
                WriteScalar(ref writer, scalar.Value);
                break;
            case CrdtElementWire.DeflatedSet nested:
                nested.Compression.Write(ref writer, nested.Codec, nested.Set);
                break;
        }
    }

    private static void WriteScalar(ref BufferWriterWriteBuffer writer, object? value)
    {
        switch (value)
        {
            case null: writer.WriteNil(); break;
            case int number: writer.WriteInt32(number); break;
            case long number: writer.WriteInt64(number); break;
            case ulong number: writer.WriteUInt64(number); break;
            case string text: writer.WriteString(text); break;
            case IActorRef actor: writer.WriteString(Akka.Serialization.Serialization.SerializedActorPath(actor)); break;
            case GCounter counter: Counters.Write(ref writer, counter); break;
            case PNCounter counter: PnCounters.Write(ref writer, counter); break;
            case Flag flag: Flags.Write(ref writer, flag); break;
            case VersionVector vector: Vectors.Write(ref writer, vector); break;
            case bool boolean: writer.WriteBoolean(boolean); break;
            case byte number: writer.WriteByte(number); break;
            case sbyte number: writer.WriteSByte(number); break;
            case short number: writer.WriteInt16(number); break;
            case ushort number: writer.WriteUInt16(number); break;
            case uint number: writer.WriteUInt32(number); break;
            case float number: writer.WriteSingle(number); break;
            case double number: writer.WriteDouble(number); break;
            case decimal number: ReplicatedDataMessagePackCodec.WriteScalarDecimal(ref writer, number); break;
            case char character: writer.WriteUInt16((ushort)character); break;
            case Guid guid: ReplicatedDataMessagePackCodec.WriteScalarGuid(ref writer, guid); break;
            case DateTime date: ReplicatedDataMessagePackCodec.WriteScalarDateTime(ref writer, date); break;
            case DateTimeOffset date: ReplicatedDataMessagePackCodec.WriteScalarDateTimeOffset(ref writer, date); break;
            case TimeSpan interval: writer.WriteInt64(interval.Ticks); break;
            case byte[] bytes: writer.WriteBinary(bytes); break;
            case Address address: Addresses.Write(ref writer, address); break;
            case UniqueAddress address: UniqueAddresses.Write(ref writer, address); break;
            default: throw new SerializationException("Unsupported CRDT scalar.");
        }
    }

    internal static object? ReadScalar(ref MessagePackReader reader, CrdtTypeKind kind, ExtendedActorSystem system) => kind switch
    {
        CrdtTypeKind.Int32 => reader.ReadInt32(),
        CrdtTypeKind.Int64 => reader.ReadInt64(),
        CrdtTypeKind.UInt64 => reader.ReadUInt64(),
        CrdtTypeKind.String => reader.ReadString(),
        CrdtTypeKind.ActorRef => reader.ReadString() is { } path ? system.Provider.ResolveActorRef(path) : null,
        CrdtTypeKind.GCounter => Counters.Read(ref reader),
        CrdtTypeKind.PNCounter => PnCounters.Read(ref reader),
        CrdtTypeKind.Flag => Flags.Read(ref reader),
        CrdtTypeKind.VersionVector => Vectors.Read(ref reader),
        CrdtTypeKind.Boolean => reader.ReadBoolean(),
        CrdtTypeKind.Byte => reader.ReadByte(),
        CrdtTypeKind.SByte => reader.ReadSByte(),
        CrdtTypeKind.Int16 => reader.ReadInt16(),
        CrdtTypeKind.UInt16 => reader.ReadUInt16(),
        CrdtTypeKind.UInt32 => reader.ReadUInt32(),
        CrdtTypeKind.Single => reader.ReadSingle(),
        CrdtTypeKind.Double => reader.ReadDouble(),
        CrdtTypeKind.Decimal => ReplicatedDataMessagePackCodec.ReadScalarDecimal(ref reader),
        CrdtTypeKind.Char => (char)reader.ReadUInt16(),
        CrdtTypeKind.Guid => ReplicatedDataMessagePackCodec.ReadScalarGuid(ref reader),
        CrdtTypeKind.DateTime => ReplicatedDataMessagePackCodec.ReadScalarDateTime(ref reader),
        CrdtTypeKind.DateTimeOffset => ReplicatedDataMessagePackCodec.ReadScalarDateTimeOffset(ref reader),
        CrdtTypeKind.TimeSpan => TimeSpan.FromTicks(reader.ReadInt64()),
        CrdtTypeKind.Bytes => reader.TryReadNil() ? null : reader.ReadBinary(),
        CrdtTypeKind.Address => Addresses.Read(ref reader),
        CrdtTypeKind.UniqueAddress => UniqueAddresses.Read(ref reader),
        _ => throw new SerializationException($"Unsupported CRDT scalar [{kind}].")
    };

    public CrdtElementWire Read(ref MessagePackReader reader) => new CrdtElementWire.Encoded(new ReadOnlySequence<byte>(reader.ReadRaw()));

    public int SizeOf(CrdtElementWire value) => SerializerV2.UnknownSize;
}

internal sealed class CrdtElementsFormatter : IAkkaMessagePackFormatter<CrdtElementsWire>
{
    private static readonly CrdtTypeFormatter Types = new();
    private static readonly CrdtElementFormatter Elements = new();

    public void Write(ref BufferWriterWriteBuffer writer, CrdtElementsWire value)
    {
        writer.WriteArrayHeader(2);
        Types.Write(ref writer, value.Type);
        WriteElements(ref writer, value);
    }

    internal static void WriteElements(ref BufferWriterWriteBuffer writer, CrdtElementsWire value)
    {
        if (value.PrimitiveValues is not { } primitives)
        {
            writer.WriteArrayHeader(value.Elements.Length);
            foreach (var element in value.Elements)
                Elements.Write(ref writer, element);
            return;
        }

        // The writer already has ordered native values. Emit them without boxing numeric
        // elements or allocating a wire object for each key or string.
        writer.WriteArrayHeader(primitives.Length);
        // The CLR permits a signed primitive array to match the corresponding unsigned
        // array type, so use the descriptor to select the actual integer encoding.
        switch (value.Type.Kind)
        {
            case CrdtTypeKind.Int32:
                foreach (var item in (int[])primitives)
                    writer.WriteInt32(item);
                break;
            case CrdtTypeKind.Int64:
                foreach (var item in (long[])primitives)
                    writer.WriteInt64(item);
                break;
            case CrdtTypeKind.UInt64:
                foreach (var item in (ulong[])primitives)
                    writer.WriteUInt64(item);
                break;
            case CrdtTypeKind.String:
            case CrdtTypeKind.ActorRef:
                foreach (var item in (string?[])primitives)
                    writer.WriteString(item);
                break;
            default:
                throw new SerializationException("Unsupported primitive CRDT collection.");
        }
    }

    public CrdtElementsWire Read(ref MessagePackReader reader)
    {
        if (reader.ReadArrayHeader() != 2)
            throw new SerializationException("A CRDT element list requires a descriptor and elements.");
        return ReadElements(ref reader, Types.Read(ref reader));
    }

    internal static CrdtElementsWire ReadElements(ref MessagePackReader reader, CrdtTypeWire type)
    {
        var count = reader.ReadArrayHeader();
        CrdtORSetFormatter.RequireAvailable(ref reader, count, 1);
        switch (type.Kind)
        {
            case CrdtTypeKind.Int32:
                var ints = new int[count];
                for (var index = 0; index < count; index++)
                    ints[index] = reader.ReadInt32();
                return new CrdtElementsWire(type, [], ints);
            case CrdtTypeKind.Int64:
                var longs = new long[count];
                for (var index = 0; index < count; index++)
                    longs[index] = reader.ReadInt64();
                return new CrdtElementsWire(type, [], longs);
            case CrdtTypeKind.UInt64:
                var ulongs = new ulong[count];
                for (var index = 0; index < count; index++)
                    ulongs[index] = reader.ReadUInt64();
                return new CrdtElementsWire(type, [], ulongs);
            default:
                var elements = new CrdtElementWire[count];
                for (var index = 0; index < count; index++)
                    elements[index] = Elements.Read(ref reader);
                return new CrdtElementsWire(type, elements);
        }
    }

    public int SizeOf(CrdtElementsWire value) => SerializerV2.UnknownSize;
}

/// <summary>
/// Reuses both buffers for every nested observed set in a large dictionary. The enclosing
/// dictionary already has a gzip frame, so the nested values only need raw deflate blocks.
/// </summary>
internal sealed class NestedSetCompression : IDisposable
{
    private readonly PooledPayloadWriter _raw = new();
    private readonly PooledPayloadWriter _compressed = new();

    internal void Write(ref BufferWriterWriteBuffer writer, ReplicatedDataMessagePackCodec codec, CrdtORSetWire set)
    {
        _raw.Reset();
        _compressed.Reset();
        codec.Serialize(set, _raw);
        DDataMessagePackCompression.WriteDeflate(_raw.WrittenMemory, _compressed);
        writer.WriteBinary(_compressed.WrittenSpan);
    }

    public void Dispose()
    {
        _compressed.Dispose();
        _raw.Dispose();
    }
}
