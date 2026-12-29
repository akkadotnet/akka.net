//-----------------------------------------------------------------------
// <copyright file="IotHost.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using Akka.Actor;
using Akka.Hosting;

namespace Tutorials.Tutorial3
{
    #region register-device-manager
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
    #endregion
}
