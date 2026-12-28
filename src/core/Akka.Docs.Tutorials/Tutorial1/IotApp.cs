//-----------------------------------------------------------------------
// <copyright file="IotApp.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Tutorials.Tutorial1
{
    #region iot-actors
    public static class IotActorsConfiguration
    {
        public static AkkaConfigurationBuilder AddIotActors(this AkkaConfigurationBuilder builder)
        {
            return builder.WithActors((system, registry) =>
            {
                // a top-level actor: its parent is the /user guardian
                var deviceManager = system.ActorOf(Props.Create(() => new DeviceManager()), "device-manager");

                // make it available to the rest of the application through the ActorRegistry
                registry.Register<DeviceManager>(deviceManager);
            });
        }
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
                    // send Akka.NET logs to the host's ILoggerFactory
                    .ConfigureLoggers(logging => logging.AddLoggerFactory())
                    .AddIotActors();
            });

            return builder.Build();
        }
        #endregion
    }

    public class IotAppSpec
    {
        [Fact]
        public async Task Host_should_start_DeviceManager()
        {
            using var host = IotApp.BuildHost(Array.Empty<string>());
            await host.StartAsync(TestContext.Current.CancellationToken);

            var deviceManager = await host.Services.GetRequiredService<IRequiredActor<DeviceManager>>()
                .GetAsync(TestContext.Current.CancellationToken);
            Assert.Equal("akka://iot-system/user/device-manager", deviceManager.Path.ToString());

            await host.StopAsync(TestContext.Current.CancellationToken);
        }
    }
}
