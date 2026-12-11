//-----------------------------------------------------------------------
// <copyright file="DistributedPubSubMessagePackSerializer.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using Akka.Actor;
using Akka.Cluster.Serialization;
using Akka.Cluster.Tools.PublishSubscribe.Internal;
using Akka.Serialization;
using Akka.Serialization.V2;

namespace Akka.Cluster.Tools.PublishSubscribe.Serialization
{
    /// <summary>
    /// INTERNAL API. The messages the legacy <see cref="DistributedPubSubMessageSerializer"/> writes. <see cref="PublishWithAck"/>
    /// implements <see cref="IDistributedPubSubMessage"/> but is local only and has no wire format, so the V2 protocol is this
    /// narrower interface.
    /// </summary>
    internal interface IDistributedPubSubWireMessage
    {
    }

    /// <summary>
    /// INTERNAL API. DistributedPubSub id 49, the generated V2 companion to id 9, with the same manifests. Every message carries
    /// its own attributes; a user payload is an envelope payload written by the payload's own serializer.
    /// </summary>
    [AkkaSerializer<IDistributedPubSubWireMessage>("akka-pubsub-v2", SerializerId)]
    [AkkaSerializerFormatter<Address, ClusterAddressFormatter>]
    internal sealed partial class DistributedPubSubMessagePackSerializer : AkkaSerializer
    {
        internal const int SerializerId = 49;

        public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
    }
}
