//-----------------------------------------------------------------------
// <copyright file="ClusterOverviewSample.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using Akka.Cluster.Hosting;
using Akka.Cluster.Hosting.SBR;
using Akka.Hosting;
using Akka.Remote.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace DocsExamples.Clustering
{
    /// <summary>
    /// Samples for the "Akka.Cluster Overview" article (docs/articles/clustering/cluster-overview.md).
    /// These only need to compile: running them would bind a real TCP port.
    /// </summary>
    public static class ClusterOverviewSample
    {
        #region cluster-seed-nodes
        public static IServiceCollection AddClusterNode(this IServiceCollection services)
        {
            return services.AddAkka("MyCluster", builder =>
            {
                builder
                    // Akka.Cluster runs on top of Akka.Remote, so every node needs a reachable address
                    .WithRemoting(hostname: "0.0.0.0", port: 4053, publicHostname: "node1.internal")
                    .WithClustering(new ClusterOptions
                    {
                        // same list, in the same order, on every node - including the seed nodes themselves
                        SeedNodes =
                        [
                            "akka.tcp://MyCluster@node1.internal:4053",
                            "akka.tcp://MyCluster@node2.internal:4053"
                        ],
                        Roles = ["backend"],
                        // keep-majority is already the default; shown here so you know where to change it
                        SplitBrainResolver = SplitBrainResolverOption.Default
                    });
            });
        }
        #endregion
    }
}
