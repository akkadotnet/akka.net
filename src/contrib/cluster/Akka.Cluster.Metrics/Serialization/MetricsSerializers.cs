//-----------------------------------------------------------------------
// <copyright file="MetricsSerializers.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2025 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System.Collections.Immutable;
using Akka.Actor;
using Akka.Serialization;

namespace Akka.Cluster.Metrics.Serialization
{
    /// <summary>
    /// INTERNAL API. Akka.Cluster.Metrics' serializers, bindings and ids. They register as defaults when the module is deployed; its reference.conf carries no rows for them.
    /// </summary>
    internal sealed class MetricsSerializers : ModuleSerializers
    {
        public override ImmutableDictionary<string, string> Supersedes { get; } =
            ImmutableDictionary<string, string>.Empty.Add("akka-cluster-metrics-v2", "akka-cluster-metrics");

        public override ImmutableHashSet<SerializerDetails> Create(ExtendedActorSystem system)
        {
            var legacy = new ClusterMetricsMessageSerializer(system);
            return ImmutableHashSet.Create(
                SerializerDetails.Create("akka-cluster-metrics", legacy,
                    ImmutableHashSet.Create(
                        typeof(MetricsGossipEnvelope),
                        typeof(AdaptiveLoadBalancingPool),
                        typeof(MixMetricsSelector),
                        typeof(CpuMetricsSelector),
                        typeof(MemoryMetricsSelector))),
                SerializerDetails.Create("akka-cluster-metrics-v2", new ClusterMetricsMessagePackSerializer(system, legacy),
                    ImmutableHashSet<System.Type>.Empty));
        }
    }
}
