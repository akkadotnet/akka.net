//-----------------------------------------------------------------------
// <copyright file="MetricsProviderActivationSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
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
using Akka.Cluster.Metrics.Tests.Helpers;
using Akka.Configuration;
using Akka.Event;
using Akka.TestKit;
using Xunit;

namespace Akka.Cluster.Metrics.Tests;

[Collection(DynamicTypeLoadingCollection.Name)]
public sealed class MetricsProviderActivationSpec(ITestOutputHelper output) : AkkaSpec(output)
{
    private const string DynamicTypeLoading = "Akka.DynamicTypeLoading";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static readonly Config ClusterConfig = ConfigurationFactory.ParseString("""
        akka.actor.provider = cluster
        akka.remote.dot-netty.tcp.hostname = "127.0.0.1"
        akka.remote.dot-netty.tcp.port = 0
        akka.cluster.metrics.collector.enabled = off
        """).WithFallback(ClusterMetrics.DefaultConfig());

    [Fact(DisplayName = "Should_ActivateDefaultProviders_When_DynamicTypeLoadingIsDisabled")]
    public Task Should_ActivateDefaultProviders_When_DynamicTypeLoadingIsDisabled() =>
        WithMetricsSystemAsync(false, Config.Empty, AssertBuiltInProvidersAsync);

    [Theory(DisplayName = "Should_RecognizeBuiltInProviderNames_When_DynamicTypeLoadingIsDisabled")]
    [InlineData("")]
    [InlineData(", Akka.Cluster.Metrics")]
    [InlineData(", akka.cluster.metrics, Version=99.0.0.0, Culture=neutral, PublicKeyToken=null")]
    public Task Should_RecognizeBuiltInProviderNames_When_DynamicTypeLoadingIsDisabled(string assemblyIdentity)
    {
        var collector = typeof(DefaultCollector).FullName + assemblyIdentity;
        var strategy = typeof(ClusterMetricsStrategy).FullName + assemblyIdentity;
        return WithMetricsSystemAsync(false, ProviderConfig(collector, strategy, fallback: false), AssertBuiltInProvidersAsync);
    }

    [Fact(DisplayName = "Should_ActivateConfiguredProvidersAndPassTheirArguments_When_DynamicTypeLoadingIsEnabled")]
    public Task Should_ActivateConfiguredProvidersAndPassTheirArguments_When_DynamicTypeLoadingIsEnabled() =>
        WithMetricsSystemAsync(true, CustomProviderConfig(fallback: false), system =>
        {
            using var collector = new MetricsCollectorBuilder().Build(system);
            Assert.Equal(system.Name, Assert.IsType<MetricsCollectorMock>(collector).Sample().Address.System);

            var strategy = Assert.IsType<CustomMetricsStrategy>(ClusterMetrics.Get(system).Strategy);
            Assert.Equal(7, strategy.MaxNumberOfRetries);

            var selector = MetricsSelectorBuilder.BuildFromConfig(CustomSelectorConfig());
            var address = new Address("akka", system.Name);
            var metrics = ImmutableHashSet.Create(new NodeMetrics(address, 0, []));
            Assert.Equal(17, Assert.IsType<CustomMetricsSelector>(selector).Weights(metrics)[address]);
            return Task.CompletedTask;
        });

    [Fact(DisplayName = "Should_RejectAnIncompatibleProvider_When_ItsConstructorMatches")]
    public Task Should_RejectAnIncompatibleProvider_When_ItsConstructorMatches() =>
        WithMetricsSystemAsync(true, ProviderConfig(typeof(InvalidCollectorProvider).AssemblyQualifiedName!,
            typeof(ClusterMetricsStrategy).AssemblyQualifiedName!, fallback: false), system =>
        {
            var error = Assert.Throws<ConfigurationException>(() => new MetricsCollectorBuilder().Build(system));
            Assert.Contains(typeof(IMetricsCollector).FullName!, error.Message);
            Assert.DoesNotContain(InvalidCollectorProvider.ConstructorFailure, error.Message);
            return Task.CompletedTask;
        });

    [Theory(DisplayName = "Should_ApplyProviderFallbackPolicy_When_DynamicTypeLoadingIsDisabled")]
    [InlineData(true)]
    [InlineData(false)]
    public Task Should_ApplyProviderFallbackPolicy_When_DynamicTypeLoadingIsDisabled(bool collectorFallback) =>
        WithMetricsSystemAsync(false, CustomProviderConfig(collectorFallback), async system =>
        {
            if (collectorFallback)
            {
                using var collector = new MetricsCollectorBuilder().Build(system);
                Assert.IsType<DefaultCollector>(collector);
            }
            else
            {
                var error = Assert.Throws<ConfigurationException>(() => new MetricsCollectorBuilder().Build(system));
                Assert.Contains("akka.cluster.metrics.collector.provider", error.ToString());
                Assert.Contains(DynamicTypeLoading, error.ToString());
            }

            var metrics = ClusterMetrics.Get(system);
            var logs = CreateTestProbe(system);
            system.EventStream.Subscribe(logs.Ref, typeof(Error));
            var strategy = Assert.IsType<ClusterMetricsStrategy>(metrics.Strategy);
            Assert.Equal(7, strategy.MaxNumberOfRetries);
            var fallback = await logs.ExpectMsgAsync<Error>(Timeout);
            Assert.Contains("failed to load", fallback.Message.ToString());

            var selectorError = Assert.Throws<ArgumentException>(() => MetricsSelectorBuilder.BuildFromConfig(CustomSelectorConfig()));
            Assert.Contains("metrics-selector", selectorError.ToString());
            Assert.Contains(DynamicTypeLoading, selectorError.ToString());
        });

    [Theory(DisplayName = "Should_ResolveBuiltInSelectorAliases_When_DynamicTypeLoadingIsDisabled")]
    [InlineData("mix", typeof(MixMetricsSelector))]
    [InlineData("memory", typeof(MemoryMetricsSelector))]
    [InlineData("cpu", typeof(CpuMetricsSelector))]
    public Task Should_ResolveBuiltInSelectorAliases_When_DynamicTypeLoadingIsDisabled(string alias, Type expectedType) =>
        WithDynamicTypeLoadingAsync(false, () =>
        {
            var selector = MetricsSelectorBuilder.BuildFromConfig(ConfigurationFactory.ParseString($"metrics-selector = \"{alias}\""));
            Assert.IsType(expectedType, selector);
            return Task.CompletedTask;
        });

    private async Task AssertBuiltInProvidersAsync(ActorSystem system)
    {
        using var collector = new MetricsCollectorBuilder().Build(system);
        Assert.IsType<DefaultCollector>(collector);

        var metrics = ClusterMetrics.Get(system);
        var logs = CreateTestProbe(system);
        system.EventStream.Subscribe(logs.Ref, typeof(Error));
        var strategy = Assert.IsType<ClusterMetricsStrategy>(metrics.Strategy);
        Assert.Equal(Directive.Restart, strategy.Decider.Decide(new InvalidOperationException()));
        await logs.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(200));
    }

    private Task WithMetricsSystemAsync(bool dynamicTypeLoading, Config overrides, Func<ActorSystem, Task> test) =>
        WithDynamicTypeLoadingAsync(dynamicTypeLoading, async () =>
        {
            var system = ActorSystem.Create("metrics-provider-test", overrides.WithFallback(ClusterConfig));
            try
            {
                InitializeLogger(system);
                await test(system);
            }
            finally
            {
                await system.Terminate().WaitAsync(Timeout);
            }
        });

    private static async Task WithDynamicTypeLoadingAsync(bool enabled, Func<Task> test)
    {
        var hadSwitch = AppContext.TryGetSwitch(DynamicTypeLoading, out var previous);
        AppContext.SetSwitch(DynamicTypeLoading, enabled);
        try
        {
            await test();
        }
        finally
        {
            AppContext.SetSwitch(DynamicTypeLoading, !hadSwitch || previous);
        }
    }

    private static Config ProviderConfig(string collector, string strategy, bool fallback) =>
        ConfigurationFactory.ParseString($$"""
            akka.cluster.metrics {
                collector.provider = "{{collector}}"
                collector.fallback = {{(fallback ? "true" : "false")}}
                supervisor.strategy.provider = "{{strategy}}"
                supervisor.strategy.configuration.maxNrOfRetries = 7
            }
            """);

    private static Config CustomProviderConfig(bool fallback) =>
        ProviderConfig(typeof(MetricsCollectorMock).AssemblyQualifiedName!, typeof(CustomMetricsStrategy).AssemblyQualifiedName!, fallback);

    private static Config CustomSelectorConfig() =>
        ConfigurationFactory.ParseString($$"""
            metrics-selector = "{{typeof(CustomMetricsSelector).AssemblyQualifiedName}}"
            weight = 17
            """);

    /// <summary>Test provider with the expected constructor and an incompatible type.</summary>
    public sealed class InvalidCollectorProvider
    {
        internal const string ConstructorFailure = "The incompatible provider constructor ran.";

        /// <summary>Fails when invoked so the test can detect construction before assignability is checked.</summary>
        public InvalidCollectorProvider(ActorSystem system) => throw new InvalidOperationException(ConstructorFailure);
    }

    /// <summary>Test strategy activated through its public configuration constructor.</summary>
    public sealed class CustomMetricsStrategy(Config config) : ClusterMetricsStrategy(config);

    /// <summary>Test selector activated through its public configuration constructor.</summary>
    public sealed class CustomMetricsSelector(Config config) : IMetricsSelector
    {
        private readonly int _weight = config.GetInt("weight");

        /// <inheritdoc />
        public IImmutableDictionary<Address, int> Weights(IImmutableSet<NodeMetrics> nodeMetrics) =>
            nodeMetrics.ToImmutableDictionary(metrics => metrics.Address, _ => _weight);
    }
}
