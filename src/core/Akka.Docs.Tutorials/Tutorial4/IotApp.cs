//-----------------------------------------------------------------------
// <copyright file="IotApp.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Tutorials.Tutorial4
{
    public static class IotActorsConfiguration
    {
        public static AkkaConfigurationBuilder AddIotActors(this AkkaConfigurationBuilder builder)
        {
            return builder.WithActors((system, registry) =>
            {
                var deviceManager = system.ActorOf(Props.Create(() => new DeviceManager()), "device-manager");
                registry.Register<DeviceManager>(deviceManager);
            });
        }
    }

    #region temperature-report-service
    public sealed class TemperatureReportService : BackgroundService
    {
        private const string GroupId = "home";

        private readonly IRequiredActor<DeviceManager> _deviceManager;
        private readonly ILogger<TemperatureReportService> _logger;
        private long _nextRequestId;

        public TemperatureReportService(
            IRequiredActor<DeviceManager> deviceManager,
            ILogger<TemperatureReportService> logger)
        {
            _deviceManager = deviceManager;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // waits until WithActors has registered the DeviceManager
            var deviceManager = await _deviceManager.GetAsync(stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    // the group's query gives up after 3 seconds, so give Ask a little longer
                    var report = await deviceManager.Ask<RespondAllTemperatures>(
                        new RequestAllTemperatures(++_nextRequestId, GroupId),
                        TimeSpan.FromSeconds(5),
                        stoppingToken);

                    var readings = report.Temperatures.Select(kv => $"{kv.Key}: {Describe(kv.Value)}");
                    _logger.LogInformation("Temperatures for group {GroupId}: [{Readings}]",
                        GroupId, string.Join(", ", readings));
                }
                catch (AskTimeoutException)
                {
                    _logger.LogWarning("No temperature report for group {GroupId} within 5 seconds", GroupId);
                }

                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            }
        }

        private static string Describe(ITemperatureReading reading) => reading switch
        {
            Temperature t => $"{t.Value:F1}",
            TemperatureNotAvailable => "no reading yet",
            DeviceNotAvailable => "device stopped",
            DeviceTimedOut => "timed out",
            _ => "unknown"
        };
    }
    #endregion

    public static class IotApp
    {
        #region iot-app
        public static IHost BuildHost(string[] args)
        {
            var builder = Host.CreateApplicationBuilder(args);

            builder.Services.AddAkka("iot-system", (akka, serviceProvider) =>
            {
                akka
                    .ConfigureLoggers(logging => logging.AddLoggerFactory())
                    .AddIotActors();
            });

            // ordinary .NET code that talks to the actors
            builder.Services.AddHostedService<TemperatureReportService>();

            return builder.Build();
        }
        #endregion
    }

    public class IotAppSpec
    {
        [Fact]
        public async Task Host_should_start_and_stop_with_the_report_service()
        {
            using var host = IotApp.BuildHost(Array.Empty<string>());
            await host.StartAsync(TestContext.Current.CancellationToken);

            var deviceManager = await host.Services.GetRequiredService<IRequiredActor<DeviceManager>>()
                .GetAsync(TestContext.Current.CancellationToken);

            // no devices have registered, so the report for any group is empty
            var report = await deviceManager.Ask<RespondAllTemperatures>(
                new RequestAllTemperatures(1, "home"), TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.Empty(report.Temperatures);

            await host.StopAsync(TestContext.Current.CancellationToken);
        }
    }
}
