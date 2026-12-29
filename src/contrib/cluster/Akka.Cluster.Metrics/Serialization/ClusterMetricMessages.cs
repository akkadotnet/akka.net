//-----------------------------------------------------------------------
// <copyright file="ClusterMetricMessages.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using Akka.Annotations;
using Akka.Event;

namespace Akka.Cluster.Metrics.Serialization
{
    /// <summary>
    /// INTERNAL API.
    ///
    /// Remote cluster metrics extension messages.
    /// Published to cluster members with metrics extension.
    /// </summary>
    [InternalApi]
    public interface IClusterMetricMessage { }

    /// <summary>
    /// INTERNAL API.
    ///
    /// Envelope adding a sender address to the cluster metrics gossip.
    /// </summary>
    [InternalApi]
    [global::Akka.Serialization.V2.AkkaSerializable(Manifest = "a")]
    public sealed class MetricsGossipEnvelope : IClusterMetricMessage, IDeadLetterSuppression
    {
        /// <summary>
        /// Akka's actor address
        /// </summary>
        [global::Akka.Serialization.V2.AkkaField(1)]
        public Actor.Address FromAddress { get; }

        [global::Akka.Serialization.V2.AkkaField(2)]
        public MetricsGossip Gossip { get; }
        
        [global::Akka.Serialization.V2.AkkaField(3)]
        public bool Reply { get; }
        
        /// <summary>
        /// Creates new instance of <see cref="MetricsGossipEnvelope"/>
        /// </summary>
        public MetricsGossipEnvelope(Actor.Address fromAddress, MetricsGossip gossip, bool reply)
        {
            FromAddress = fromAddress;
            Gossip = gossip;
            Reply = reply;
        }
    }
}
