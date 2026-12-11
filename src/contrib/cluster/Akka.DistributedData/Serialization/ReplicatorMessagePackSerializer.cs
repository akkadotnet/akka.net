// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Buffers;
using System.Collections.Immutable;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Cluster;
using Akka.Cluster.Serialization;
using Akka.DistributedData.Internal;
using Akka.Serialization;
using Akka.Serialization.V2;
using Google.Protobuf;
using MessagePack;
using Gossip = Akka.DistributedData.Internal.Gossip;

namespace Akka.DistributedData.Serialization;

/// <summary>
/// Replicator protocol id 52, with the same manifest tokens as id 12. Gossip retains the
/// compression boundary around the generated MessagePack document.
/// </summary>
internal sealed class ReplicatorMessagePackSerializer(ExtendedActorSystem system) : SerializerV2(system)
{
    internal const int SerializerId = 52;
    private const string GossipManifest = "N";
    private const string ReadManifest = "K";
    private const string WriteAckManifest = "J";
    private const string WriteNackManifest = "O";
    private const string DeltaNackManifest = "R";
    private readonly ReplicatorMessagePackCodec _codec = new(system);
    private readonly ReplicatorReadFormatter _reads = new();

    public override int Identifier => SerializerId;

    public override string Manifest(object obj) => _codec.Manifest(obj);

    public override int SizeHint(object obj) => obj switch
    {
        Gossip gossip when IsEmpty(gossip) => gossip.SendBack ? 1 : 0,
        Gossip => UnknownSize,
        WriteAck or WriteNack or DeltaNack => 0,
        Read read => _reads.SizeOf(read),
        _ => _codec.SizeHint(obj)
    };

    public override byte[] ToBinary(object obj) => obj switch
    {
        WriteAck or WriteNack or DeltaNack => Array.Empty<byte>(),
        Gossip or Read => base.ToBinary(obj),
        _ => _codec.ToBinary(obj)
    };

    public override int Serialize(object obj, IBufferWriter<byte> writer)
    {
        if (obj is WriteAck or WriteNack or DeltaNack)
            return 0;

        if (obj is Read read)
        {
            var messagePack = new MessagePackWriter();
            try
            {
                _reads.Write(ref messagePack, read);
                var written = checked((int)messagePack.BytesWritten);
                messagePack.WriteTo(writer);
                return written;
            }
            finally
            {
                messagePack.Dispose();
            }
        }

        if (obj is not Gossip gossip)
            return _codec.Serialize(obj, writer);

        if (!IsEmpty(gossip))
            return DDataMessagePackCompression.Serialize(_codec, gossip, writer);

        if (!gossip.SendBack)
            return 0;

        writer.GetSpan(1)[0] = MessagePackCode.True;
        writer.Advance(1);
        return 1;
    }

    private static bool IsEmpty(Gossip gossip)
        => gossip.UpdatedData.Count == 0 && gossip.ToSystemUid is null && gossip.FromSystemUid is null;

    public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest)
    {
        using var scope = DDataMessagePackCompression.BeginRead();
        try
        {
            return manifest switch
            {
                GossipManifest => DeserializeGossip(bytes),
                ReadManifest => DeserializeRead(bytes),
                WriteAckManifest when bytes.IsEmpty => WriteAck.Instance,
                WriteNackManifest when bytes.IsEmpty => WriteNack.Instance,
                DeltaNackManifest when bytes.IsEmpty => DeltaNack.Instance,
                _ => _codec.Deserialize(bytes, manifest)
            };
        }
        catch (Exception error) when (DDataMessagePackReadErrors.ShouldWrap(error))
        {
            throw new SerializationException($"Invalid Replicator payload for manifest [{manifest}].", error);
        }
    }

    public override object Deserialize(ReadOnlySequence<byte> bytes, ReadOnlySequence<byte> manifest)
    {
        using var scope = DDataMessagePackCompression.BeginRead();
        try
        {
            if (manifest.Length == 1)
            {
                var reader = new SequenceReader<byte>(manifest);
                reader.TryRead(out var token);
                switch (token)
                {
                    case (byte)'N': return DeserializeGossip(bytes);
                    case (byte)'K': return DeserializeRead(bytes);
                    case (byte)'J' when bytes.IsEmpty: return WriteAck.Instance;
                    case (byte)'O' when bytes.IsEmpty: return WriteNack.Instance;
                    case (byte)'R' when bytes.IsEmpty: return DeltaNack.Instance;
                }
            }

            return _codec.Deserialize(bytes, manifest);
        }
        catch (Exception error) when (DDataMessagePackReadErrors.ShouldWrap(error))
        {
            throw new SerializationException("Invalid Replicator payload.", error);
        }
    }

    private Read DeserializeRead(ReadOnlySequence<byte> bytes)
    {
        var reader = new MessagePackReader(bytes);
        try
        {
            var read = _reads.Read(ref reader);
            if (!reader.End)
                throw new SerializationException("Unexpected data after a Replicator read.");
            return read;
        }
        finally
        {
            reader.Dispose();
        }
    }

    private object DeserializeGossip(ReadOnlySequence<byte> bytes)
    {
        if (bytes.Length > 1)
            return DDataMessagePackCompression.Deserialize(_codec, bytes, GossipManifest);

        var reader = new SequenceReader<byte>(bytes);
        var sendBack = reader.TryRead(out var token);
        if (sendBack && token != MessagePackCode.True)
            throw new SerializationException("Invalid empty DistributedData gossip payload.");

        return new Gossip(ImmutableDictionary<string, DataEnvelope>.Empty, sendBack);
    }
}

[AkkaSerializer<IReplicatorMessage>("akka-data-replication-v2", ReplicatorMessagePackSerializer.SerializerId)]
[AkkaSerializerFormatter<UniqueAddress, UniqueAddressFormatter>]
[AkkaSerializerFormatter<VersionVector, VersionVectorFormatter>]
[AkkaSerializerFormatter<PruningEntries, PruningEntriesFormatter>]
[AkkaSerializerFormatter<IReadConsistency, ReadConsistencyFormatter>]
[AkkaSerializerFormatter<ByteString, DigestFormatter>]
[AkkaSerializerFormatter<GossipEntries, GossipEntriesFormatter>]
internal sealed partial class ReplicatorMessagePackCodec : AkkaSerializer;

internal sealed class ReplicatorReadFormatter : IAkkaMessagePackFormatter<Read>
{
    private static readonly UniqueAddressFormatter Nodes = new();

    public void Write(ref MessagePackWriter writer, Read value)
    {
        writer.WriteArrayHeader(2);
        writer.WriteString(value.Key);
        if (value.FromNode is { } from)
            Nodes.Write(ref writer, from);
        else
            writer.WriteNil();
    }

    public Read Read(ref MessagePackReader reader)
    {
        if (reader.ReadArrayHeader() != 2 || reader.ReadString() is not { } key)
            throw new SerializationException("A Replicator read requires a key and an optional origin.");

        return new Read(key, reader.TryReadNil() ? null : Nodes.Read(ref reader));
    }

    public int SizeOf(Read value) => checked(1 + MessagePackSizes.SizeOfString(value.Key)
        + (value.FromNode is { } from ? Nodes.SizeOf(from) : MessagePackSizes.SizeOfNil()));
}
