//-----------------------------------------------------------------------
// <copyright file="ClusterMetricsGossipSerializer.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using Akka.Actor;
using Akka.Serialization.V2;

namespace Akka.Cluster.Metrics.Serialization
{
    /// <summary>
    /// INTERNAL API. Generated V2 serializer for <see cref="MetricsGossipEnvelope"/> only. The hot payload,
    /// <see cref="MetricsGossip"/>, is written by <see cref="MetricsGossipFormatter"/>. It is not registered
    /// with the actor system: <see cref="ClusterMetricsMessagePackSerializer"/> wraps it.
    /// </summary>
    /// <remarks>
    /// The protocol is the existing <see cref="IClusterMetricMessage"/> marker: <see cref="MetricsGossipEnvelope"/>
    /// is its only implementor in this assembly, so no new interface and no includes attribute is needed.
    /// </remarks>
    [AkkaSerializer<IClusterMetricMessage>("akka-cluster-metrics-gossip", ClusterMetricsMessagePackSerializer.SerializerId)]
    [AkkaSerializerFormatter<Address, AddressFormatter>]
    [AkkaSerializerFormatter<MetricsGossip, MetricsGossipFormatter>]
    internal sealed partial class ClusterMetricsGossipSerializer : AkkaSerializer
    {
        /// <summary>Generated registration helper; not used, because the wrapper registers instead.</summary>
        public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
    }
}
