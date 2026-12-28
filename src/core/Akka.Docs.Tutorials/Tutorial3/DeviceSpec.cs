//-----------------------------------------------------------------------
// <copyright file="DeviceSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Akka.Actor;
using Xunit;

namespace Tutorials.Tutorial3
{
    public class DeviceSpec : Akka.TestKit.Xunit.TestKit
    {
        public DeviceSpec(ITestOutputHelper output) : base(output: output)
        {
        }

        #region device-registration-tests
        [Fact]
        public async Task Device_should_reply_to_registration_requests()
        {
            var probe = CreateTestProbe();
            var deviceActor = Sys.ActorOf(Props.Create(() => new Device("group", "device")));

            deviceActor.Tell(new RequestTrackDevice("group", "device"), probe.Ref);
            await probe.ExpectMsgAsync<DeviceRegistered>();

            // the device itself sent the acknowledgment
            Assert.Equal(deviceActor, probe.LastSender);
        }

        [Fact]
        public async Task Device_should_ignore_wrong_registration_requests()
        {
            var probe = CreateTestProbe();
            var deviceActor = Sys.ActorOf(Props.Create(() => new Device("group", "device")));

            deviceActor.Tell(new RequestTrackDevice("wrongGroup", "device"), probe.Ref);
            await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(500));

            deviceActor.Tell(new RequestTrackDevice("group", "Wrongdevice"), probe.Ref);
            await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(500));
        }
        #endregion

        [Fact]
        public async Task Device_should_reply_with_empty_reading_if_no_temperature_is_known()
        {
            var probe = CreateTestProbe();
            var deviceActor = Sys.ActorOf(Props.Create(() => new Device("group", "device")));

            deviceActor.Tell(new ReadTemperature(RequestId: 42), probe.Ref);

            Assert.Equal(new RespondTemperature(42, null), await probe.ExpectMsgAsync<RespondTemperature>());
        }

        [Fact]
        public async Task Device_should_reply_with_latest_temperature_reading()
        {
            var probe = CreateTestProbe();
            var deviceActor = Sys.ActorOf(Props.Create(() => new Device("group", "device")));

            deviceActor.Tell(new RecordTemperature(RequestId: 1, Value: 24.0), probe.Ref);
            Assert.Equal(new TemperatureRecorded(1), await probe.ExpectMsgAsync<TemperatureRecorded>());

            deviceActor.Tell(new ReadTemperature(RequestId: 2), probe.Ref);
            Assert.Equal(new RespondTemperature(2, 24.0), await probe.ExpectMsgAsync<RespondTemperature>());
        }
    }
}
