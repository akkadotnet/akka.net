//-----------------------------------------------------------------------
// <copyright file="DefaultCollectorSmoothingSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Metrics.Collectors;
using Akka.Cluster.Metrics.Serialization;
using Akka.Configuration;
using Akka.TestKit;
using FluentAssertions;
using FluentAssertions.Extensions;
using Xunit;
using Address = Akka.Actor.Address;

namespace Akka.Cluster.Metrics.Tests
{
    /// <summary>
    /// A custom collector that reports raw values only, the way collectors written before the
    /// default collector started smoothing do. Created by the builder through its
    /// <see cref="ActorSystem"/> constructor.
    /// </summary>
    public sealed class RawMetricsCollector : IMetricsCollector
    {
        private readonly Address _address;
        private int _count;

        public RawMetricsCollector(ActorSystem system)
        {
            _address = Cluster.Get(system).SelfAddress;
        }

        public NodeMetrics Sample()
        {
            _count++;
            return new NodeMetrics(_address, _count, new[]
            {
                NodeMetrics.Types.Metric.Create(StandardMetrics.MemoryUsed, 100 * _count).Value,
                NodeMetrics.Types.Metric.Create(StandardMetrics.MemoryAvailable, 1000).Value,
            });
        }

        public void Dispose()
        {
        }
    }

    public sealed class DefaultCollectorSmoothingSpec : AkkaSpec
    {
        private static readonly TimeSpan HalfLife = TimeSpan.FromSeconds(6);
        private static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(2);

        private static readonly string[] SmoothedNames =
        {
            StandardMetrics.MemoryUsed,
            StandardMetrics.CpuProcessUsage,
            StandardMetrics.CpuTotalUsage,
        };

        private static readonly string[] RawNames =
        {
            StandardMetrics.MemoryAvailable,
            StandardMetrics.MaxMemoryRecommended,
            StandardMetrics.Processors,
        };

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

        private static double ExpectedAlpha => NodeMetrics.Types.EWMA.GetAlpha(HalfLife, SampleInterval);

        private async Task<NodeMetrics> SampleWithAsync(IMetricsCollector collector)
        {
            NodeMetrics? sample = null;
            await AwaitAssertAsync(async () =>
            {
                sample = collector.Sample();
                SmoothedNames.All(n => sample.Metric(n).HasValue).Should().BeTrue();
                await Task.CompletedTask;
            }, 30.Seconds(), 100.Milliseconds());
            return sample!;
        }

        private static NodeMetrics At(NodeMetrics sample, long timestamp)
            => new NodeMetrics(sample.Address, timestamp, sample.Metrics);

        [Fact(DisplayName = "Should_UseAlphaFromConfiguredHalfLifeAndSampleInterval_When_DefaultCollectorIsBuilt")]
        public async Task Should_UseAlphaFromConfiguredHalfLifeAndSampleInterval_When_DefaultCollectorIsBuilt()
        {
            ExpectedAlpha.Should().BeApproximately(0.2063, 0.0001);

            using var collector = new MetricsCollectorBuilder().Build(Sys);
            collector.Should().BeOfType<DefaultCollector>();

            var sample = await SampleWithAsync(collector);

            foreach (var name in SmoothedNames)
            {
                var metric = sample.Metric(name).Value;
                metric.IsSmooth.Should().BeTrue($"{name} is a trended metric");
                metric.Average.Value.Alpha.Should().Be(ExpectedAlpha);
                metric.Average.Value.Value.Should().Be(metric.Value.DoubleValue, "the first sample seeds the average");
            }
        }

        [Fact(DisplayName = "Should_LeaveConstantMetricsRaw_When_DefaultCollectorSamples")]
        public async Task Should_LeaveConstantMetricsRaw_When_DefaultCollectorSamples()
        {
            using var collector = new MetricsCollectorBuilder().Build(Sys);
            var sample = await SampleWithAsync(collector);

            sample.Metric(StandardMetrics.Processors).HasValue.Should().BeTrue();
            foreach (var name in RawNames.Where(n => sample.Metric(n).HasValue))
                sample.Metric(name).Value.IsSmooth.Should().BeFalse($"{name} does not trend");
        }

        [Fact(DisplayName = "Should_SmoothAgainstPreviousSample_When_TwoSamplesGoThroughNodeMetricsUpdate")]
        public async Task Should_SmoothAgainstPreviousSample_When_TwoSamplesGoThroughNodeMetricsUpdate()
        {
            using var collector = new MetricsCollectorBuilder().Build(Sys);
            var first = await SampleWithAsync(collector);
            var second = At(await SampleWithAsync(collector), first.Timestamp + 1);

            var updated = first.Update(second);

            foreach (var name in SmoothedNames)
            {
                var previous = first.Metric(name).Value.Value.DoubleValue;
                var latest = second.Metric(name).Value.Value.DoubleValue;
                var metric = updated.Metric(name).Value;

                metric.Value.DoubleValue.Should().Be(latest);
                metric.SmoothValue.Should().BeApproximately(ExpectedAlpha * latest + (1 - ExpectedAlpha) * previous, 1e-9);
            }

            updated.Metric(StandardMetrics.Processors).Value.IsSmooth.Should().BeFalse();
        }

        [Fact(DisplayName = "Should_UseGivenDecayFactor_When_ConstructedWithAnAddressAndAlpha")]
        public async Task Should_UseGivenDecayFactor_When_ConstructedWithAnAddressAndAlpha()
        {
            using var collector = new DefaultCollector(new Address("akka.tcp", "sys", "a", 2551), 0.5);
            var sample = await SampleWithAsync(collector);

            foreach (var name in SmoothedNames)
                sample.Metric(name).Value.Average.Value.Alpha.Should().Be(0.5);
        }

        [Fact(DisplayName = "Should_ReportRawValues_When_ConstructedWithAnAddressOnly")]
        public async Task Should_ReportRawValues_When_ConstructedWithAnAddressOnly()
        {
            using var collector = new DefaultCollector(new Address("akka.tcp", "sys", "a", 2551));

            NodeMetrics? sample = null;
            await AwaitAssertAsync(() =>
            {
                sample = collector.Sample();
                sample.Metrics.Count.Should().BeGreaterThan(2);
            }, 30.Seconds(), 100.Milliseconds());

            sample!.Metrics.Any(m => m.IsSmooth).Should().BeFalse();
        }

        [Theory(DisplayName = "Should_Throw_When_DecayFactorIsOutOfRange")]
        [InlineData(-0.1)]
        [InlineData(1.1)]
        [InlineData(double.NaN)]
        public void Should_Throw_When_DecayFactorIsOutOfRange(double decayFactor)
        {
            var act = () => new DefaultCollector(new Address("akka.tcp", "sys", "a", 2551), decayFactor);
            act.Should().Throw<ArgumentOutOfRangeException>();
        }

        [Fact(DisplayName = "Should_RoundTripAverages_When_GossipUsesTheLegacySerializer")]
        public async Task Should_RoundTripAverages_When_GossipUsesTheLegacySerializer()
        {
            using var collector = new MetricsCollectorBuilder().Build(Sys);
            var first = await SampleWithAsync(collector);
            var second = At(await SampleWithAsync(collector), first.Timestamp + 1);
            var sampled = MetricsGossip.Empty + first + second;
            var envelope = new MetricsGossipEnvelope(first.Address, sampled, true);

            var serializer = new ClusterMetricsMessageSerializer((ExtendedActorSystem)Sys);
            var copy = (MetricsGossipEnvelope)serializer.FromBinary(serializer.ToBinary(envelope), serializer.Manifest(envelope));

            var before = sampled.NodeMetricsFor(first.Address).Value;
            var after = copy.Gossip.NodeMetricsFor(first.Address).Value;
            foreach (var name in SmoothedNames)
            {
                var expected = before.Metric(name).Value;
                var actual = after.Metric(name).Value;
                actual.IsSmooth.Should().BeTrue();
                actual.Average.Value.Should().Be(expected.Average.Value);
                actual.SmoothValue.Should().Be(expected.SmoothValue);
            }
        }

        [Fact(DisplayName = "Should_ReportRawValues_When_CustomCollectorHasNoAverages")]
        public async Task Should_ReportRawValues_When_CustomCollectorHasNoAverages()
        {
            var sys = ActorSystem.Create("custom", ConfigurationFactory.ParseString(@"
                akka.actor.provider = cluster
                akka.cluster.metrics.collector {
                    provider = ""Akka.Cluster.Metrics.Tests.RawMetricsCollector, Akka.Cluster.Metrics.Tests""
                    fallback = false
                }").WithFallback(ClusterMetrics.DefaultConfig()));

            try
            {
                using var collector = new MetricsCollectorBuilder().Build(sys);
                collector.Should().BeOfType<RawMetricsCollector>();

                var gossip = MetricsGossip.Empty + collector.Sample() + collector.Sample() + collector.Sample();
                var metrics = gossip.Nodes.Single();

                var used = metrics.Metric(StandardMetrics.MemoryUsed).Value;
                used.IsSmooth.Should().BeFalse();
                used.SmoothValue.Should().Be(300);

                MemoryMetricsSelector.Instance.Capacity(gossip.Nodes.ToImmutableHashSet())
                    .Single().Value.Should().BeApproximately((1000.0 - 300) / 1000, 1e-9);
            }
            finally
            {
                await sys.Terminate();
            }

        }
    }
}
