// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>

#nullable enable
using Akka.Actor;
using Akka.Cluster.Serialization;
using Akka.Serialization;
using Akka.Serialization.V2;

namespace Akka.Cluster.Sharding.Serialization;

/// <summary>
/// Messages with an id 13 wire format. The coordinator's historical initialization marker
/// also implements <see cref="IClusterShardingSerializable"/>, but id 13 never handled it.
/// </summary>
internal interface IShardingWireMessage
{
}

/// <summary>
/// Generated MessagePack serializer for the sharding protocol and its persisted state.
/// Id 53 reuses the legacy manifests. Both ids are readable regardless of the write binding.
/// </summary>
[AkkaSerializer<IShardingWireMessage>("akka-sharding-v2", SerializerId)]
[AkkaSerializerFormatter<Address, ClusterAddressFormatter>]
[AkkaSerializerFormatter<IActorRef, ShardingActorRefFormatter>]
internal sealed partial class ClusterShardingMessagePackSerializer : AkkaSerializer
{
    internal const int SerializerId = 53;

    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);

    // These tokens were read-only on id 13. On id 53 they resolve to the same
    // MessagePack schema as the corresponding batch. Writers continue to use CE and CF.
    private static string ResolveReadManifestAlias(string manifest) =>
        manifest switch
        {
            ClusterShardingMessageSerializer.EntityStartedManifest => ClusterShardingMessageSerializer.EntitiesStartedManifest,
            ClusterShardingMessageSerializer.EntityStoppedManifest => ClusterShardingMessageSerializer.EntitiesStoppedManifest,
            _ => manifest
        };
}
