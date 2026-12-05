// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Cluster;
using Akka.Serialization.V2;
using MessagePack;

namespace Akka.DistributedData.Serialization;

internal sealed class DDataAddressFormatter : IAkkaMessagePackFormatter<Address>
{
    public void Write(ref MessagePackWriter writer, Address value)
    {
        writer.WriteArrayHeader(4);
        WriteFields(ref writer, value);
    }

    public Address Read(ref MessagePackReader reader)
    {
        var count = reader.ReadArrayHeader();
        if (count < 4)
            throw new SerializationException("A DData address is missing fields.");

        var address = ReadFields(ref reader);
        for (var index = 4; index < count; index++)
            reader.Skip();
        return address;
    }

    public int SizeOf(Address value) => checked(1 + FieldsSize(value));

    internal static void WriteFields(ref MessagePackWriter writer, Address value)
    {
        WriteProtocol(ref writer, value.Protocol);
        writer.Write(value.System);
        WriteEndpoint(ref writer, value);
    }

    internal static Address ReadFields(ref MessagePackReader reader)
        => ReadEndpoint(ref reader, ReadProtocol(ref reader), ReadRequiredString(ref reader, "actor system"));

    internal static int FieldsSize(Address value)
        => checked(ProtocolSize(value.Protocol) + MessagePackSizes.SizeOfString(value.System) + EndpointSize(value));

    internal static void WriteEndpoint(ref MessagePackWriter writer, Address value)
    {
        writer.Write(value.Host);
        if (value.Port is { } port)
            writer.Write(port);
        else
            writer.WriteNil();
    }

    internal static Address ReadEndpoint(ref MessagePackReader reader, string protocol, string system)
        => new(protocol, system, reader.ReadString(), reader.TryReadNil() ? null : reader.ReadInt32());

    internal static int EndpointSize(Address value) => checked(MessagePackSizes.SizeOfString(value.Host)
        + (value.Port is { } port ? MessagePackSizes.SizeOfInt32(port) : MessagePackSizes.SizeOfNil()));

    internal static void WriteProtocol(ref MessagePackWriter writer, string protocol)
    {
        switch (protocol)
        {
            case "akka":
                writer.Write(0);
                break;
            case "akka.tcp":
                writer.Write(1);
                break;
            case "akka.ssl.tcp":
                writer.Write(2);
                break;
            default:
                writer.Write(protocol);
                break;
        }
    }

    internal static string ReadProtocol(ref MessagePackReader reader)
    {
        if (reader.NextMessagePackType == MessagePackType.String)
            return ReadRequiredString(ref reader, "protocol");

        return reader.ReadInt32() switch
        {
            0 => "akka",
            1 => "akka.tcp",
            2 => "akka.ssl.tcp",
            var token => throw new SerializationException($"Unrecognized DData address protocol token [{token}].")
        };
    }

    internal static int ProtocolSize(string value) => value is "akka" or "akka.tcp" or "akka.ssl.tcp"
        ? 1
        : MessagePackSizes.SizeOfString(value);

    internal static string ReadRequiredString(ref MessagePackReader reader, string field)
        => reader.ReadString() ?? throw new SerializationException($"Missing DData address {field}.");
}

internal sealed class DDataUniqueAddressFormatter : IAkkaMessagePackFormatter<UniqueAddress>
{
    public void Write(ref MessagePackWriter writer, UniqueAddress value)
    {
        writer.WriteArrayHeader(5);
        DDataAddressFormatter.WriteFields(ref writer, value.Address);
        writer.Write(value.Uid);
    }

    public UniqueAddress Read(ref MessagePackReader reader)
    {
        var count = reader.ReadArrayHeader();
        if (count < 5)
            throw new SerializationException("A DData unique address is missing fields.");

        var node = new UniqueAddress(DDataAddressFormatter.ReadFields(ref reader), reader.ReadInt64());
        for (var index = 5; index < count; index++)
            reader.Skip();
        return node;
    }

    public int SizeOf(UniqueAddress value)
        => checked(1 + DDataAddressFormatter.FieldsSize(value.Address) + MessagePackSizes.SizeOfInt64(value.Uid));

    internal static int Compare(UniqueAddress left, UniqueAddress right)
    {
        var compare = left.CompareTo(right);
        if (compare != 0)
            return compare;
        // Address.Comparer considers absent host/port equal to empty host/zero port.
        compare = string.CompareOrdinal(left.Address.Host, right.Address.Host);
        return compare != 0 ? compare : Nullable.Compare(left.Address.Port, right.Address.Port);
    }
}
