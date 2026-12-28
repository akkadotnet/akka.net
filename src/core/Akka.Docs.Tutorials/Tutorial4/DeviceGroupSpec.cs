//-----------------------------------------------------------------------
// <copyright file="DeviceGroupSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System.Threading.Tasks;
using Akka.Actor;
using Xunit;

namespace Tutorials.Tutorial4
{
    public class DeviceGroupSpec : Akka.TestKit.Xunit.TestKit
    {
        public DeviceGroupSpec(ITestOutputHelper output) : base(output: output)
        {
        }

        #region group-query-integration-test
        [Fact]
        public async Task DeviceGroup_should_collect_temperatures_from_all_active_devices()
        {
            var probe = CreateTestProbe();
            var groupActor = Sys.ActorOf(Props.Create(() => new DeviceGroup("group")));

            groupActor.Tell(new RequestTrackDevice("group", "device1"), probe.Ref);
            await probe.ExpectMsgAsync<DeviceRegistered>();
            var deviceActor1 = probe.LastSender;

            groupActor.Tell(new RequestTrackDevice("group", "device2"), probe.Ref);
            await probe.ExpectMsgAsync<DeviceRegistered>();
            var deviceActor2 = probe.LastSender;

            groupActor.Tell(new RequestTrackDevice("group", "device3"), probe.Ref);
            await probe.ExpectMsgAsync<DeviceRegistered>();

            // record readings for two of the three devices
            deviceActor1.Tell(new RecordTemperature(RequestId: 0, Value: 1.0), probe.Ref);
            await probe.ExpectMsgAsync<TemperatureRecorded>();
            deviceActor2.Tell(new RecordTemperature(RequestId: 1, Value: 2.0), probe.Ref);
            await probe.ExpectMsgAsync<TemperatureRecorded>();

            groupActor.Tell(new RequestAllTemperatures(RequestId: 0, GroupId: "group"), probe.Ref);

            var response = await probe.ExpectMsgAsync<RespondAllTemperatures>();
            Assert.Equal(0, response.RequestId);
            Assert.Equal(new Temperature(1.0), response.Temperatures["device1"]);
            Assert.Equal(new Temperature(2.0), response.Temperatures["device2"]);
            Assert.IsType<TemperatureNotAvailable>(response.Temperatures["device3"]);
        }
        #endregion
    }
}
