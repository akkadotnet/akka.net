//-----------------------------------------------------------------------
// <copyright file="DeviceManagerSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Hosting;
using Xunit;

namespace Tutorials.Tutorial3
{
    #region device-manager-hosted-test
    public class DeviceManagerSpec : Akka.Hosting.TestKit.TestKit
    {
        public DeviceManagerSpec(ITestOutputHelper output) : base(nameof(DeviceManagerSpec), output)
        {
        }

        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            // the same extension method the application uses
            builder.AddIotActors();
        }

        [Fact]
        public async Task DeviceManager_should_create_groups_and_devices_on_demand()
        {
            var deviceManager = await ActorRegistry.GetAsync<DeviceManager>();
            var probe = CreateTestProbe();

            deviceManager.Tell(new RequestTrackDevice("home", "thermostat"), probe.Ref);
            await probe.ExpectMsgAsync<DeviceRegistered>();
            var homeThermostat = probe.LastSender;

            deviceManager.Tell(new RequestTrackDevice("office", "thermostat"), probe.Ref);
            await probe.ExpectMsgAsync<DeviceRegistered>();
            var officeThermostat = probe.LastSender;

            // same device ID in two groups: two different device actors
            Assert.NotEqual(homeThermostat, officeThermostat);
            Assert.Equal(
                "akka://DeviceManagerSpec/user/device-manager/group-home/device-thermostat",
                homeThermostat.Path.ToString());
        }
    }
    #endregion
}
