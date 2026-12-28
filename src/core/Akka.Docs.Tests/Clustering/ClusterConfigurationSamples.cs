//-----------------------------------------------------------------------
// <copyright file="ClusterConfigurationSamples.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using Akka.Cluster;
using Akka.Cluster.Hosting;
using Akka.Configuration;
using Akka.Hosting;
using Akka.Remote.Hosting;
using Xunit;

// Samples for docs/articles/clustering/cluster-configuration.md.
// The builder method only configures Akka.Hosting and never starts a host, so nothing here opens a socket.
// The test parses the same HOCON into ClusterSettings without creating an ActorSystem.

namespace DocsExamples.Clustering.ClusterConfig
{
    public static class ClusterConfigurationSamples
    {
        #region cluster-config-hosting
        public static AkkaConfigurationBuilder WithCrawlerCluster(this AkkaConfigurationBuilder builder)
        {
            return builder
                .WithRemoting(hostname: "0.0.0.0", port: 4053, publicHostname: "crawler-1.internal")
                .WithClustering(new ClusterOptions
                {
                    SeedNodes =
                    [
                        "akka.tcp://CrawlerSystem@crawler-1.internal:4053",
                        "akka.tcp://CrawlerSystem@crawler-2.internal:4053",
                    ],
                    Roles = ["crawler", "logger"],
                    // no member moves to Up until 3 crawler nodes have joined
                    MinimumNumberOfMembersPerRole = new Dictionary<string, int> { ["crawler"] = 3 },
                })
                // settings ClusterOptions doesn't expose go in HOCON next to WithClustering
                .AddHocon(ExtraClusterHocon, HoconAddMode.Prepend);
        }

        public const string ExtraClusterHocon = """
            akka.cluster {
              # give up and run CoordinatedShutdown if no seed node answers within 2 minutes
              shutdown-after-unsuccessful-join-seed-nodes = 120s

              # partitions in this deployment can last longer than a day
              prune-gossip-tombstones-after = 72h
            }
            """;
        #endregion
    }

    public class ClusterConfigurationSpec
    {
        // Akka.Cluster's reference configuration, the same defaults a cluster ActorSystem starts with
        private static readonly Config ClusterDefaults =
            ConfigurationFactory.FromResource<Cluster>("Akka.Cluster.Configuration.Cluster.conf");

        [Fact]
        public void Extra_cluster_hocon_should_override_the_defaults()
        {
            var config = ConfigurationFactory.ParseString(ClusterConfigurationSamples.ExtraClusterHocon)
                .WithFallback(ClusterDefaults);

            var settings = new ClusterSettings(config, "CrawlerSystem");

            Assert.Equal(TimeSpan.FromHours(72), settings.PruneGossipTombstonesAfter);
            Assert.Equal(TimeSpan.FromMinutes(2), settings.ShutdownAfterUnsuccessfulJoinSeedNodes);
        }

        [Fact]
        public void Tombstones_should_be_kept_for_24_hours_by_default()
        {
            var settings = new ClusterSettings(ClusterDefaults, "CrawlerSystem");

            Assert.Equal(TimeSpan.FromHours(24), settings.PruneGossipTombstonesAfter);
        }
    }
}
