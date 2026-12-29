// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using Akka.Actor;
using Akka.Cluster.Routing;
using Akka.Serialization;
using Akka.Serialization.V2;
using Akka.Util;

namespace Akka.Cluster.Serialization;

/// <summary>
/// Cluster protocol id 45, the generated V2 companion to id 5. Every message carries its own
/// attributes; the formatters below cover the types that need their own encoding.
/// </summary>
[AkkaSerializer<IClusterMessage>("akka-cluster-v2", SerializerId)]
[AkkaSerializerIncludes<ClusterRouterPool>(Manifest = ClusterMessageSerializer.ClusterRouterPoolManifest)]
[AkkaSerializerFormatter<ClusterRouterPool, ClusterRouterPoolFormatter>]
[AkkaSerializerFormatter<Address, ClusterAddressFormatter>]
[AkkaSerializerFormatter<UniqueAddress, UniqueAddressFormatter>]
[AkkaSerializerFormatter<SortedRoles, SortedRolesFormatter>]
[AkkaSerializerFormatter<AppVersion, AppVersionFormatter>]
[AkkaSerializerFormatter<Gossip, GossipFormatter>]
[AkkaSerializerFormatter<VectorClock, VectorClockFormatter>]
internal sealed partial class ClusterMessagePackSerializer : AkkaSerializer
{
    internal const int SerializerId = 45;

    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}
