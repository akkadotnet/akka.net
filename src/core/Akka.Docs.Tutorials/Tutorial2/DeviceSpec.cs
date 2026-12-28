//-----------------------------------------------------------------------
// <copyright file="DeviceSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System.Threading.Tasks;
using Akka.Actor;
using Xunit;

namespace Tutorials.Tutorial2
{
    #region device-read-test
    public class DeviceSpec : Akka.TestKit.Xunit.TestKit
    {
        public DeviceSpec(ITestOutputHelper output) : base(output: output)
        {
        }

        [Fact]
        public async Task Device_should_reply_with_empty_reading_if_no_temperature_is_known()
        {
            var probe = CreateTestProbe();
            var deviceActor = Sys.ActorOf(Props.Create(() => new Device("group", "device")));

            deviceActor.Tell(new ReadTemperature(RequestId: 42), probe.Ref);

            var response = await probe.ExpectMsgAsync<RespondTemperature>();
            Assert.Equal(42, response.RequestId);
            Assert.Null(response.Value);
        }
        #endregion

        #region device-write-read-test
        [Fact]
        public async Task Device_should_reply_with_latest_temperature_reading()
        {
            var probe = CreateTestProbe();
            var deviceActor = Sys.ActorOf(Props.Create(() => new Device("group", "device")));

            deviceActor.Tell(new RecordTemperature(RequestId: 1, Value: 24.0), probe.Ref);
            Assert.Equal(new TemperatureRecorded(1), await probe.ExpectMsgAsync<TemperatureRecorded>());

            deviceActor.Tell(new ReadTemperature(RequestId: 2), probe.Ref);
            Assert.Equal(new RespondTemperature(2, 24.0), await probe.ExpectMsgAsync<RespondTemperature>());

            deviceActor.Tell(new RecordTemperature(RequestId: 3, Value: 55.0), probe.Ref);
            Assert.Equal(new TemperatureRecorded(3), await probe.ExpectMsgAsync<TemperatureRecorded>());

            deviceActor.Tell(new ReadTemperature(RequestId: 4), probe.Ref);
            Assert.Equal(new RespondTemperature(4, 55.0), await probe.ExpectMsgAsync<RespondTemperature>());
        }
        #endregion
    }
}
