// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System.IO;
using System.Runtime.Serialization;
using Akka.Serialization;
using Akka.Serialization.V2;
using MessagePack;

namespace Akka.DistributedData.Serialization;

internal sealed class CrdtTypeFormatter : IAkkaMessagePackFormatter<CrdtTypeWire>
{
    // The manifest identifies the root. A nested dictionary descriptor can contain
    // a set or register descriptor and its element, at depth three.
    private const int MaxDepth = 3;

    public void Write(ref MessagePackWriter writer, CrdtTypeWire value)
    {
        if (value.Kind != CrdtTypeKind.Generated && value.Element is null)
        {
            writer.Write((int)value.Kind);
            return;
        }

        writer.WriteArrayHeader(value.Kind == CrdtTypeKind.Generated || value.Key is not null ? 3 : 2);
        writer.Write((int)value.Kind);
        if (value.Kind == CrdtTypeKind.Generated)
        {
            writer.Write(value.SerializerId);
            writer.Write(value.Manifest);
        }
        else if (value.Element is { } element)
        {
            if (value.Key is { } key)
                Write(ref writer, key);
            Write(ref writer, element);
        }
    }

    public CrdtTypeWire Read(ref MessagePackReader reader)
    {
        try
        {
            return Read(ref reader, 1);
        }
        catch (MessagePackSerializationException cause)
        {
            throw new SerializationException("Invalid MessagePack CRDT type descriptor.", cause);
        }
        catch (EndOfStreamException cause)
        {
            throw new SerializationException("Truncated MessagePack CRDT type descriptor.", cause);
        }
    }

    private static CrdtTypeWire Read(ref MessagePackReader reader, int depth)
    {
        if (depth > MaxDepth)
            throw new SerializationException($"CRDT type descriptor exceeds maximum depth {MaxDepth}.");

        if (reader.NextMessagePackType == MessagePackType.Integer)
        {
            var scalar = (CrdtTypeKind)reader.ReadInt32();
            if (scalar is >= CrdtTypeKind.Int32 and <= CrdtTypeKind.VersionVector and not CrdtTypeKind.Generated
                or >= CrdtTypeKind.Boolean and <= CrdtTypeKind.UniqueAddress)
                return new CrdtTypeWire(scalar);
            throw new SerializationException($"Invalid CRDT type descriptor for kind [{scalar}].");
        }

        var count = reader.ReadArrayHeader();
        if (count is < 2 or > 3)
            throw new SerializationException("Invalid CRDT type descriptor length.");

        var kind = (CrdtTypeKind)reader.ReadInt32();
        return (kind, count) switch
        {
            (CrdtTypeKind.Generated, 3) => new CrdtTypeWire(kind, reader.ReadInt32(),
                reader.ReadString() is { Length: > 0 } manifest
                    ? manifest
                    : throw new SerializationException("A generated CRDT type descriptor requires a manifest.")),
            (CrdtTypeKind.ORSet or CrdtTypeKind.LWWRegister or CrdtTypeKind.GSet, 2) =>
                new CrdtTypeWire(kind, Element: Read(ref reader, depth + 1)),
            (>= CrdtTypeKind.ORDictionary and <= CrdtTypeKind.ORMultiValueDictionary, 3) when depth == 1 =>
                ReadDictionary(ref reader, kind, depth),
            _ => throw new SerializationException($"Invalid CRDT type descriptor for kind [{kind}].")
        };
    }

    private static CrdtTypeWire ReadDictionary(ref MessagePackReader reader, CrdtTypeKind kind, int depth)
    {
        var key = Read(ref reader, depth + 1);
        var value = Read(ref reader, depth + 1);
        return new CrdtTypeWire(kind, Element: value, Key: key);
    }

    public int SizeOf(CrdtTypeWire value) => SerializerV2.UnknownSize;
}
