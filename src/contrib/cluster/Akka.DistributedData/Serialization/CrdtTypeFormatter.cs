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
    // The enclosing manifest identifies the root CRDT. Only a map value can add
    // another CRDT node above a leaf. Bound the parse itself, before visiting a type.
    private const int MaxDepth = 2;

    public void Write(ref MessagePackWriter writer, CrdtTypeWire value)
    {
        writer.WriteArrayHeader(value.Kind == CrdtTypeKind.Generated ? 3 : value.Element is null ? 1 : 2);
        writer.Write((int)value.Kind);
        if (value.Kind == CrdtTypeKind.Generated)
        {
            writer.Write(value.SerializerId);
            writer.Write(value.Manifest);
        }
        else if (value.Element is { } element)
        {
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

        var count = reader.ReadArrayHeader();
        if (count is < 1 or > 3)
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
            (>= CrdtTypeKind.Int32 and <= CrdtTypeKind.VersionVector and not CrdtTypeKind.Generated, 1) => new CrdtTypeWire(kind),
            _ => throw new SerializationException($"Invalid CRDT type descriptor for kind [{kind}].")
        };
    }

    public int SizeOf(CrdtTypeWire value) => SerializerV2.UnknownSize;
}
