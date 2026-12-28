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

namespace Tutorials.Tutorial4
{
    #region hosted-query-test
    public class DeviceManagerSpec : Akka.Hosting.TestKit.TestKit
    {
        public DeviceManagerSpec(ITestOutputHelper output) : base(nameof(DeviceManagerSpec), output)
        {
        }

        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            builder.AddIotActors();
        }

        [Fact]
        public async Task DeviceManager_should_answer_temperature_queries_for_a_group()
        {
            var deviceManager = await ActorRegistry.GetAsync<DeviceManager>();
            var probe = CreateTestProbe();

            deviceManager.Tell(new RequestTrackDevice("home", "thermostat"), probe.Ref);
            await probe.ExpectMsgAsync<DeviceRegistered>();
            var thermostat = probe.LastSender;

            deviceManager.Tell(new RequestTrackDevice("home", "window-sensor"), probe.Ref);
            await probe.ExpectMsgAsync<DeviceRegistered>();

            thermostat.Tell(new RecordTemperature(RequestId: 1, Value: 21.5), probe.Ref);
            await probe.ExpectMsgAsync<TemperatureRecorded>();

            // the same call TemperatureReportService makes
            var report = await deviceManager.Ask<RespondAllTemperatures>(
                new RequestAllTemperatures(RequestId: 2, GroupId: "home"), TimeSpan.FromSeconds(5));

            Assert.Equal(2, report.RequestId);
            Assert.Equal(new Temperature(21.5), report.Temperatures["thermostat"]);
            Assert.IsType<TemperatureNotAvailable>(report.Temperatures["window-sensor"]);
        }
    }
    #endregion
}
