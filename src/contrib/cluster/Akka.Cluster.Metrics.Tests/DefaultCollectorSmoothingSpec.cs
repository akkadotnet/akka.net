//-----------------------------------------------------------------------
// <copyright file="DefaultCollectorSmoothingSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using Akka.Cluster.Metrics.Collectors;
using Akka.Cluster.Metrics.Serialization;
using Akka.Configuration;
using Akka.TestKit;
using FluentAssertions;
using FluentAssertions.Extensions;
using Xunit;

namespace Akka.Cluster.Metrics.Tests
{
    public sealed class DefaultCollectorSmoothingSpec : AkkaSpec
    {
        private static readonly Config SmoothingConfig = ConfigurationFactory.ParseString(@"
            akka.actor.provider = cluster
            akka.cluster.metrics.collector {
                enabled = off
                sample-interval = 2s
                moving-average-half-life = 6s
            }")
            .WithFallback(ClusterMetrics.DefaultConfig());

        public DefaultCollectorSmoothingSpec(ITestOutputHelper output)
            : base(SmoothingConfig, output)
        {
        }

        [Fact(DisplayName = "Should_SmoothTrendingMetricsOnly_When_DefaultCollectorIsBuiltFromConfig")]
        public async Task Should_SmoothTrendingMetricsOnly_When_DefaultCollectorIsBuiltFromConfig()
        {
            var expectedAlpha = NodeMetrics.Types.EWMA.GetAlpha(TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(2));
            string[] smoothed = { StandardMetrics.MemoryUsed, StandardMetrics.CpuProcessUsage, StandardMetrics.CpuTotalUsage };
            string[] raw = { StandardMetrics.MemoryAvailable, StandardMetrics.MaxMemoryRecommended, StandardMetrics.Processors };

            using var collector = new MetricsCollectorBuilder().Build(Sys);
            collector.Should().BeOfType<DefaultCollector>();

            NodeMetrics? sample = null;
            await AwaitAssertAsync(() =>
            {
                sample = collector.Sample();
                smoothed.All(n => sample.Metric(n).HasValue).Should().BeTrue();
            }, 30.Seconds(), 100.Milliseconds());

            foreach (var name in smoothed)
            {
                var metric = sample!.Metric(name).Value;
                metric.IsSmooth.Should().BeTrue($"{name} is a trended metric");
                metric.Average.Value.Alpha.Should().Be(expectedAlpha);
                metric.Average.Value.Value.Should().Be(metric.Value.DoubleValue, "the first sample seeds the average");
            }

            sample!.Metric(StandardMetrics.Processors).HasValue.Should().BeTrue();
            foreach (var name in raw.Where(n => sample.Metric(n).HasValue))
                sample.Metric(name).Value.IsSmooth.Should().BeFalse($"{name} does not trend");
        }
    }
}
