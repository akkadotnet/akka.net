// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Buffers;
using Akka.Actor;
using Akka.Cluster;
using Akka.Cluster.Serialization;
using Akka.DistributedData.Internal;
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
    private const string DeltaManifest = "Q";
    private readonly ReplicatorMessagePackCodec _codec = new(system);

    public override int Identifier => SerializerId;

    public override string Manifest(object obj) => obj is DeltaPropagation ? DeltaManifest : _codec.Manifest(obj);

    public override int SizeHint(object obj) => obj is Gossip or DeltaPropagation ? UnknownSize : _codec.SizeHint(obj);

    public override byte[] ToBinary(object obj)
        => obj is Gossip or DeltaPropagation ? base.ToBinary(obj) : _codec.ToBinary(obj);

    public override int Serialize(object obj, IBufferWriter<byte> writer) => obj switch
    {
        Gossip => DDataMessagePackCompression.Serialize(_codec, obj, writer),
        DeltaPropagation delta => _codec.SerializeDelta(delta, writer),
        _ => _codec.Serialize(obj, writer)
    };

    public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest) => manifest switch
    {
        GossipManifest => DeserializeGossip(bytes),
        DeltaManifest => _codec.DeserializeDelta(bytes),
        _ => _codec.Deserialize(bytes, manifest)
    };

    public override object Deserialize(ReadOnlySequence<byte> bytes, ReadOnlySequence<byte> manifest)
    {
        if (manifest.Length == 1)
        {
            var reader = new SequenceReader<byte>(manifest);
            if (reader.TryRead(out var token))
            {
                if (token == (byte)'N')
                    return DeserializeGossip(bytes);
                if (token == (byte)'Q')
                    return _codec.DeserializeDelta(bytes);
            }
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
