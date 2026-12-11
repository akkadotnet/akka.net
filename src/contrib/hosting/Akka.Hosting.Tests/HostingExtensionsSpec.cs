// -----------------------------------------------------------------------
//  <copyright file="HostingExtensionsSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//      Copyright (C) 2013-2022 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Linq;
using Akka.Actor;
using Akka.Configuration;
using Akka.Event;
using FluentAssertions;
using FluentAssertions.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Akka.Hosting.Tests;

public class HostingExtensionsSpec
{
    [Fact(DisplayName = "WithActorAskTimeout should inject proper HOCON")]
    public void WithActorAskTimeoutTest()
    {
        var builder = new AkkaConfigurationBuilder(new ServiceCollection(), "fake")
            .WithActorAskTimeout(10.Seconds());
        builder.Configuration.HasValue.Should().BeTrue();
        builder.Configuration.Value.GetTimeSpan("akka.actor.ask-timeout").Should().Be(10.Seconds());
    }
    
    [Fact(DisplayName = "WithActorAskTimeout should be able to infer infinite timespan")]
    public void WithActorAskTimeoutInfiniteTest()
    {
        var builder = new AkkaConfigurationBuilder(new ServiceCollection(), "fake")
            .WithActorAskTimeout(TimeSpan.Zero);
        builder.Configuration.HasValue.Should().BeTrue();
        builder.Configuration.Value.GetString("akka.actor.ask-timeout").Should().Be("infinite");
    }
    
    [Fact(DisplayName = "ConfigureLogger WithLogFilter should inject LogFilterSetup")]
    public void ConfigureLoggerWithLogFilterSetupTest()
    {
        var builder = new AkkaConfigurationBuilder(new ServiceCollection(), "fake")
            .ConfigureLoggers(logger =>
            {
                logger.WithLogFilter(filterBuilder =>
                {
                    filterBuilder.ExcludeMessageContaining("Test");
                });
            });
        var filterSetup = builder.Setups.OfType<LogFilterSetup>().First();
        filterSetup.Filters.Length.Should().Be(1);
        filterSetup.Filters.Any(f => f is RegexLogMessageFilter).Should().BeTrue();
    }

    [Fact(DisplayName = "Should_keep_ActorRefProvider_When_BootstrapSetup_without_provider_added")]
    public void Should_keep_ActorRefProvider_When_BootstrapSetup_without_provider_added()
    {
        var builder = new AkkaConfigurationBuilder(new ServiceCollection(), "fake");
        builder.WithActorRefProvider(ProviderSelection.Cluster.Instance);
        builder.AddSetup(BootstrapSetup.Create().WithConfig(ConfigurationFactory.ParseString("my.key = 1")));

        builder.ActorRefProvider.HasValue.Should().BeTrue();
        builder.ActorRefProvider.Value.Should().BeOfType<ProviderSelection.Cluster>();
        builder.Configuration.Value.GetInt("my.key").Should().Be(1);
    }

    [Fact(DisplayName = "Should_use_BootstrapSetup_provider_When_BootstrapSetup_sets_one")]
    public void Should_use_BootstrapSetup_provider_When_BootstrapSetup_sets_one()
    {
        var builder = new AkkaConfigurationBuilder(new ServiceCollection(), "fake");
        builder.WithActorRefProvider(ProviderSelection.Cluster.Instance);
        builder.AddSetup(BootstrapSetup.Create().WithActorRefProvider(ProviderSelection.Remote.Instance));

        builder.ActorRefProvider.Value.Should().BeOfType<ProviderSelection.Remote>();
    }
}
