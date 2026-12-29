//-----------------------------------------------------------------------
// <copyright file="MetricsCollectorBuilder.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using Akka.Actor;
using Akka.Cluster.Metrics.Collectors;
using Akka.Cluster.Metrics.Configuration;
using Akka.Configuration;
using Akka.Event;
using Akka.Util;

namespace Akka.Cluster.Metrics
{
    /// <summary>
    /// Factory to create configured <see cref="IMetricsCollector"/>
    ///
    /// Metrics collector instantiation priority order:
    /// 1. Provided custom collector
    /// 2. Internal <see cref="DefaultCollector"/>
    /// </summary>
    public class MetricsCollectorBuilder
    {
        public IMetricsCollector Build(ActorSystem system)
        {
            var log = Logging.GetLogger(system, GetType());
            var settings = ClusterMetricsSettings.Create(system.Settings.Config);

            var provider = settings.CollectorProvider;
            var defaultProvider = typeof(DefaultCollector).AssemblyQualifiedName;
            var useDefault = settings.CollectorFallback && string.IsNullOrEmpty(provider);
            var collector = Create(useDefault ? defaultProvider : provider);
            if (settings.CollectorFallback && !useDefault && !collector.IsSuccess)
                collector = Create(defaultProvider);

            return collector.Recover(ex => throw new ConfigurationException($"Could not create metrics collector: {ex}")).Get();

            Try<IMetricsCollector> Create(string? name)
            {
                log.Debug("Trying {0}", name);
                return MetricsProviderLoader.IsBuiltIn(name, typeof(DefaultCollector))
                    ? Try<IMetricsCollector>.From(() => new DefaultCollector(system))
                    : MetricsProviderLoader.Create<IMetricsCollector>(name, system, "akka.cluster.metrics.collector.provider",
                        "the built-in metrics collector");
            }
        }
    }
}
