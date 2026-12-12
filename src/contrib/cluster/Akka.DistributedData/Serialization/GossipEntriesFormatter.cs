// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Cluster;
using Akka.DistributedData.Internal;
using Akka.Serialization;
using Akka.Serialization.V2;
using MessagePack;
using SerializerFoundation;

namespace Akka.DistributedData.Serialization;

internal sealed class GossipEntries(IImmutableDictionary<string, DataEnvelope> entries) : OrdinalEntries<DataEnvelope>(entries)
{
}

/// <summary>
/// Gossip compresses the entire frame. Inline serializer 51's uncompressed documents so
/// gzip can find recurring node tables, manifests and key prefixes across neighboring entries.
/// </summary>
internal sealed class GossipEntriesFormatter(ExtendedActorSystem system) : IAkkaMessagePackFormatter<GossipEntries>
{
    private static readonly CrdtTypeFormatter Types = new();
    private static readonly PruningEntriesFormatter Pruning = new();
    private static readonly VersionVectorFormatter Versions = new();
    private static readonly ImmutableDictionary<UniqueAddress, IPruningState> NoPruning =
        ImmutableDictionary<UniqueAddress, IPruningState>.Empty;

    public void Write(ref BufferWriterWriteBuffer writer, GossipEntries value)
    {
        using var lease = ReplicatedDataMessagePackSerializer.ElementBuffer.Rent();
        var elements = lease.Buffer;
        var entries = value.Select(entry =>
        {
            var serializer = system.Serialization.FindSerializerFor(entry.Value.Data);
            var set = serializer is ReplicatedDataMessagePackSerializer crdt && entry.Value.Data is IORSet observed
                ? crdt.ToORSet(observed, elements)
                : null;
            return (entry.Key, Envelope: entry.Value, Serializer: serializer, Set: set);
        }).ToArray();

        writer.WriteArrayHeader(3);
        writer.WriteArrayHeader(entries.Length);
        foreach (var entry in entries)
            writer.WriteString(entry.Key);
        var nodes = CrdtORSetFormatter.WriteNodeTable(ref writer, entries.Select(entry => entry.Set).OfType<CrdtORSetWire>());

        writer.WriteArrayHeader(entries.Length);
        foreach (var entry in entries)
        {
            var envelope = entry.Envelope;
            var fields = !envelope.DeltaVersions.IsEmpty ? 3 : envelope.Pruning.Count != 0 ? 2 : 1;
            writer.WriteArrayHeader(fields);
            if (entry.Set is { } set)
            {
                writer.WriteArrayHeader(6);
                writer.WriteInt32(ReplicatedDataMessagePackSerializer.SerializerIdentifier);
                writer.WriteString("C");
                Types.Write(ref writer, set.Elements.Type);
                CrdtORSetFormatter.WriteState(ref writer, set, nodes);
            }
            else if (entry.Serializer is ReplicatedDataMessagePackSerializer crdt)
            {
                writer.WriteArrayHeader(3);
                writer.WriteInt32(crdt.Identifier);
                writer.WriteString(crdt.Manifest(envelope.Data));
                crdt.WriteInlineState(ref writer, envelope.Data, elements);
            }
            else
                GetCrdtSerializer().Codec.WriteGossipPayload(ref writer, envelope.Data);

            if (fields >= 2)
                Pruning.Write(ref writer, envelope.WirePruning);
            if (fields == 3)
                Versions.Write(ref writer, envelope.DeltaVersions);
        }
    }

    public GossipEntries Read(ref MessagePackReader reader)
    {
        if (reader.ReadArrayHeader() != 3)
            throw new SerializationException("Gossip entries require keys, a node table and envelopes.");

        var count = reader.ReadArrayHeader();
        CrdtORSetFormatter.RequireAvailable(ref reader, count, 1);
        var keys = new string[count];
        for (var index = 0; index < keys.Length; index++)
            keys[index] = reader.ReadString() ?? throw new SerializationException("Missing gossip key.");
        var nodes = CrdtORSetFormatter.ReadNodeTable(ref reader);

        if (reader.ReadArrayHeader() != count)
            throw new SerializationException("Gossip keys and envelopes must have equal counts.");
        var entries = ImmutableDictionary.CreateBuilder<string, DataEnvelope>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            var fields = reader.ReadArrayHeader();
            if (fields is < 1 or > 3)
                throw new SerializationException("Invalid gossip envelope fields.");

            var data = ReadData(ref reader, nodes);
            var pruning = fields >= 2 ? Pruning.Read(ref reader).Entries : NoPruning;
            var version = fields == 3 ? Versions.Read(ref reader) : VersionVector.Empty;
            entries.Add(key, new DataEnvelope(data, pruning, version));
        }

        return new GossipEntries(entries.ToImmutable());
    }

    private IReplicatedData ReadData(ref MessagePackReader reader, UniqueAddress[] nodes)
    {
        object? value;
        if (reader.NextMessagePackType == MessagePackType.Array)
        {
            var fields = reader.ReadArrayHeader();
            if (fields is not (3 or 6) || reader.ReadInt32() != ReplicatedDataMessagePackSerializer.SerializerIdentifier
                || reader.ReadString() is not { } manifest)
                throw new SerializationException("Invalid inline gossip CRDT.");

            var crdt = GetCrdtSerializer();
            if (fields == 6)
            {
                if (manifest != "C")
                    throw new SerializationException("Only ORSet state can use the shared gossip node table.");
                var type = Types.Read(ref reader);
                value = crdt.ReadInlineSet(CrdtORSetFormatter.ReadState(ref reader, type, nodes));
            }
            else
                value = crdt.ReadInlineState(new ReadOnlySequence<byte>(reader.ReadRaw()), manifest);
        }
        else
            value = GetCrdtSerializer().Codec.ReadGossipPayload(ref reader);

        return value as IReplicatedData ?? throw new SerializationException("A gossip envelope requires replicated data.");
    }

    private ReplicatedDataMessagePackSerializer GetCrdtSerializer()
        => system.Serialization.TryGetSerializerById(ReplicatedDataMessagePackSerializer.SerializerIdentifier)
            as ReplicatedDataMessagePackSerializer ?? throw new SerializationException("Missing V2 serializer for gossip CRDTs.");

    public int SizeOf(GossipEntries value) => SerializerV2.UnknownSize;
}
