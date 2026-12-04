// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Buffers;
using Akka.Actor;
using Akka.Cluster;
using Akka.Cluster.Serialization;
using Akka.Serialization;
using Akka.Serialization.V2;
using Google.Protobuf;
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
    private readonly ReplicatorMessagePackCodec _codec = new(system);

    public override int Identifier => SerializerId;

    public override string Manifest(object obj) => _codec.Manifest(obj);

    public override int SizeHint(object obj) => obj is Gossip ? UnknownSize : _codec.SizeHint(obj);

    public override byte[] ToBinary(object obj) => obj is Gossip ? base.ToBinary(obj) : _codec.ToBinary(obj);

    public override int Serialize(object obj, IBufferWriter<byte> writer)
        => obj is Gossip
            ? DDataMessagePackCompression.Serialize(_codec, obj, writer)
            : _codec.Serialize(obj, writer);

    public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest)
        => manifest == GossipManifest ? DeserializeGossip(bytes) : _codec.Deserialize(bytes, manifest);

    public override object Deserialize(ReadOnlySequence<byte> bytes, ReadOnlySequence<byte> manifest)
    {
        if (manifest.Length == 1)
        {
            var reader = new SequenceReader<byte>(manifest);
            if (reader.TryRead(out var token) && token == (byte)'N')
                return DeserializeGossip(bytes);
        }

        return _codec.Deserialize(bytes, manifest);
    }

    private object DeserializeGossip(ReadOnlySequence<byte> bytes)
        => DDataMessagePackCompression.Deserialize(_codec, bytes, GossipManifest);
}

[AkkaSerializer<IReplicatorMessage>("akka-data-replication-v2", ReplicatorMessagePackSerializer.SerializerId)]
[AkkaSerializerFormatter<UniqueAddress, UniqueAddressFormatter>]
[AkkaSerializerFormatter<VersionVector, VersionVectorFormatter>]
[AkkaSerializerFormatter<PruningEntries, PruningEntriesFormatter>]
[AkkaSerializerFormatter<IReadConsistency, ReadConsistencyFormatter>]
[AkkaSerializerFormatter<ByteString, DigestFormatter>]
internal sealed partial class ReplicatorMessagePackCodec : AkkaSerializer
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}
