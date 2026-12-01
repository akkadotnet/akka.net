//-----------------------------------------------------------------------
// <copyright file="DefaultCollectorSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System.Linq;
using Akka.Cluster.Metrics.Collectors;
using Akka.Cluster.Metrics.Serialization;
using Akka.TestKit;
using FluentAssertions;
using FluentAssertions.Extensions;
using Xunit;

namespace Akka.Cluster.Metrics.Tests
{
    public class DefaultCollectorSpec : AkkaSpec
    {
        private const string Config = @"
            akka.actor.provider = cluster
            akka.remote.dot-netty.tcp.hostname = 127.0.0.1
            akka.remote.dot-netty.tcp.port = 0
            akka.cluster.metrics.collector {
                sample-interval = 1s
                moving-average-half-life = 4s
            }
        ";

        public DefaultCollectorSpec(ITestOutputHelper output) : base(Config, output)
        {
        }

        [Fact]
        public void DefaultCollector_created_from_the_system_should_smooth_memory_and_cpu_with_the_configured_half_life()
        {
            var expectedAlpha = NodeMetrics.Types.EWMA.GetAlpha(4.Seconds(), 1.Seconds());

            using var collector = new DefaultCollector(Sys);
            var metrics = collector.Sample().Metrics.ToDictionary(m => m.Name);

            foreach (var name in new[]
                     {
                         StandardMetrics.MemoryUsed,
                         StandardMetrics.MemoryAvailable,
                         StandardMetrics.CpuProcessUsage,
                         StandardMetrics.CpuTotalUsage
                     })
            {
                metrics.Should().ContainKey(name);
                metrics[name].IsSmooth.Should().BeTrue($"{name} should carry a moving average");
                metrics[name].Average.Value.Alpha.Should().BeApproximately(expectedAlpha, 1e-9);
            }

            metrics[StandardMetrics.Processors].IsSmooth.Should().BeFalse();
        }
    }
}
