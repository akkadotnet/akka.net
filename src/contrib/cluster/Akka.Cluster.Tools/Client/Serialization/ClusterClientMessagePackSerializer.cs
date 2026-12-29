//-----------------------------------------------------------------------
// <copyright file="ClusterClientMessagePackSerializer.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using Akka.Actor;
using Akka.Serialization;
using Akka.Serialization.V2;

namespace Akka.Cluster.Tools.Client.Serialization;

/// <summary>
/// Source-generated MessagePack version of the Cluster Client protocol. Both id 15 and id 55 readers stay
/// registered. The global V2 switch redirects the module's default bindings; ClusterClientSettings still
/// honors use-legacy-serialization by moving the public client-protocol binding to the object serializer.
/// The messages carry <c>[AkkaSerializable]</c> directly. User payloads keep their independently registered
/// serializers through the generated object envelope.
/// </summary>
[AkkaSerializer<IClusterClientProtocolMessage>("akka-cluster-client-v2", SerializerId)]
[AkkaSerializerIncludes<ClusterReceptionist.Contacts>]
[AkkaSerializerIncludes<ClusterReceptionist.GetContacts>]
[AkkaSerializerIncludes<ClusterReceptionist.Heartbeat>]
[AkkaSerializerIncludes<ClusterReceptionist.HeartbeatRsp>]
[AkkaSerializerIncludes<ClusterReceptionist.ReceptionistShutdown>]
internal sealed partial class ClusterClientMessagePackSerializer : AkkaSerializer
{
    internal const int SerializerId = 55;

    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}
