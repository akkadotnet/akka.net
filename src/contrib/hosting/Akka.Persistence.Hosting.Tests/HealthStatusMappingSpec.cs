// -----------------------------------------------------------------------
//  <copyright file="HealthStatusMappingSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using FluentAssertions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Xunit;

namespace Akka.Persistence.Hosting.Tests;

/// <summary>
/// WithHealthCheck(unHealthyStatus) must change what an unhealthy plugin reports,
/// not only what is reported when the check itself throws.
/// </summary>
public class HealthStatusMappingSpec
{
    [Theory]
    [InlineData(PersistenceHealthStatus.Unhealthy, HealthStatus.Degraded, HealthStatus.Degraded)]
    [InlineData(PersistenceHealthStatus.Unhealthy, HealthStatus.Unhealthy, HealthStatus.Unhealthy)]
    [InlineData(PersistenceHealthStatus.Unhealthy, HealthStatus.Healthy, HealthStatus.Healthy)]
    [InlineData(PersistenceHealthStatus.Degraded, HealthStatus.Degraded, HealthStatus.Degraded)]
    [InlineData(PersistenceHealthStatus.Degraded, HealthStatus.Unhealthy, HealthStatus.Degraded)]
    [InlineData(PersistenceHealthStatus.Degraded, HealthStatus.Healthy, HealthStatus.Healthy)]
    [InlineData(PersistenceHealthStatus.Healthy, HealthStatus.Unhealthy, HealthStatus.Healthy)]
    public void Plugin_status_should_respect_the_configured_unhealthy_status(
        PersistenceHealthStatus pluginStatus, HealthStatus configured, HealthStatus expected)
    {
        var result = new PersistenceHealthCheckResult(pluginStatus, "test").ToHealthCheckResult(configured);

        result.Status.Should().Be(expected);
        result.Description.Should().Be("test");
    }

    [Theory]
    [InlineData(PersistenceHealthStatus.Unhealthy, HealthStatus.Unhealthy)]
    [InlineData(PersistenceHealthStatus.Degraded, HealthStatus.Degraded)]
    [InlineData(PersistenceHealthStatus.Healthy, HealthStatus.Healthy)]
    public void Without_a_registration_the_plugin_status_should_pass_through(
        PersistenceHealthStatus pluginStatus, HealthStatus expected)
    {
        new PersistenceHealthCheckResult(pluginStatus).ToHealthCheckResult(null).Status.Should().Be(expected);
    }
}
