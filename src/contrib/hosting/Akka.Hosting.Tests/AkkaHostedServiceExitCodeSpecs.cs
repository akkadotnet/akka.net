using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;
using static Akka.Actor.CoordinatedShutdown;

namespace Akka.Hosting.Tests;

/// <summary>
/// Verifies that <see cref="AkkaHostedService"/> sets the same exit code for the host as
/// <see cref="CoordinatedShutdown"/> uses when exiting the CLR: the shutdown reason's own exit code.
/// </summary>
public class AkkaHostedServiceExitCodeSpecs
{
    private readonly ITestOutputHelper _output;

    public AkkaHostedServiceExitCodeSpecs(ITestOutputHelper output)
    {
        _output = output;
    }

    private sealed class CustomReason : Reason
    {
        public static readonly Reason Instance = new CustomReason();
        public override int ExitCode => 42;
    }

    public static TheoryData<string, int> ExitCodeReasons => new()
    {
        { nameof(UnknownReason), 1 },
        { nameof(ActorSystemTerminateReason), 0 },
        { nameof(ClrExitReason), 0 },
        { nameof(ClusterDowningReason), 3 },
        { nameof(ClusterLeavingReason), 0 },
        { nameof(ClusterJoinUnsuccessfulReason), 4 },
        { nameof(CustomReason), 42 },
    };

    private static Reason ReasonByName(string name) => name switch
    {
        nameof(UnknownReason) => UnknownReason.Instance,
        nameof(ActorSystemTerminateReason) => ActorSystemTerminateReason.Instance,
        nameof(ClrExitReason) => ClrExitReason.Instance,
        nameof(ClusterDowningReason) => ClusterDowningReason.Instance,
        nameof(ClusterLeavingReason) => ClusterLeavingReason.Instance,
        nameof(ClusterJoinUnsuccessfulReason) => ClusterJoinUnsuccessfulReason.Instance,
        nameof(CustomReason) => CustomReason.Instance,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null)
    };

    [Theory]
    [MemberData(nameof(ExitCodeReasons))]
    public void GetExitCode_should_match_CoordinatedShutdown_reason_exit_code(string reasonName, int expectedExitCode)
    {
        var reason = ReasonByName(reasonName);
        reason.ExitCode.Should().Be(expectedExitCode);

        var exitCode = AkkaHostedService.GetExitCode(reason);

        if (expectedExitCode == 0)
            exitCode.Should().BeNull("a clean shutdown must not overwrite the application's exit code");
        else
            exitCode.Should().Be(expectedExitCode);
    }

    [Fact]
    public void GetExitCode_should_not_set_exit_code_when_there_is_no_shutdown_reason()
    {
        AkkaHostedService.GetExitCode(null).Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(ExitCodeReasons))]
    public async Task Host_exit_code_should_match_CoordinatedShutdown_reason_exit_code(string reasonName, int expectedExitCode)
    {
        var reason = ReasonByName(reasonName);

        using var host = new HostBuilder()
            .ConfigureLogging(builder =>
            {
                builder.ClearProviders();
                builder.AddProvider(new XUnitLoggerProvider(_output, LogLevel.Information));
            })
            .ConfigureServices(services =>
            {
                services.AddAkka("ExitCodeSys", (_, _) => { });
            })
            .Build();

        await host.StartAsync();

        var hostedService = host.Services.GetServices<IHostedService>().OfType<AkkaHostedService>().Single();
        var setExitCodes = new System.Collections.Concurrent.ConcurrentQueue<int>();
        // never touch the test process' real Environment.ExitCode
        hostedService.SetExitCode = code => setExitCodes.Enqueue(code);

        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        var stopping = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = lifetime.ApplicationStopping.Register(() => stopping.TrySetResult(true));

        var system = host.Services.GetRequiredService<ActorSystem>();

        // a shutdown that doesn't come from the host itself, e.g. Akka.Cluster downing this node
        await CoordinatedShutdown.Get(system).Run(reason);
        await system.WhenTerminated.WaitAsync(TimeSpan.FromSeconds(10));

        // AkkaHostedService sets the exit code before it asks the host to stop
        await stopping.Task.WaitAsync(TimeSpan.FromSeconds(10));

        if (expectedExitCode == 0)
            setExitCodes.Should().BeEmpty();
        else
            setExitCodes.Should().Equal(expectedExitCode);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await host.StopAsync(cts.Token);
    }
}
