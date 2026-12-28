//-----------------------------------------------------------------------
// <copyright file="DeviceGroupSpec.cs" company="Akka.NET Project">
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
    public class DeviceGroupSpec : Akka.TestKit.Xunit.TestKit
    {
        public DeviceGroupSpec(ITestOutputHelper output) : base(output: output)
        {
        }

        #region device-group-test-registration
        [Fact]
        public async Task DeviceGroup_should_register_a_device_actor()
        {
            var probe = CreateTestProbe();
            var groupActor = Sys.ActorOf(Props.Create(() => new DeviceGroup("group")));

            groupActor.Tell(new RequestTrackDevice("group", "device1"), probe.Ref);
            await probe.ExpectMsgAsync<DeviceRegistered>();
            var deviceActor1 = probe.LastSender;

            groupActor.Tell(new RequestTrackDevice("group", "device2"), probe.Ref);
            await probe.ExpectMsgAsync<DeviceRegistered>();
            var deviceActor2 = probe.LastSender;
            Assert.NotEqual(deviceActor1, deviceActor2);

            // check that the device actors are working
            deviceActor1.Tell(new RecordTemperature(RequestId: 0, Value: 1.0), probe.Ref);
            Assert.Equal(new TemperatureRecorded(0), await probe.ExpectMsgAsync<TemperatureRecorded>());
            deviceActor2.Tell(new RecordTemperature(RequestId: 1, Value: 2.0), probe.Ref);
            Assert.Equal(new TemperatureRecorded(1), await probe.ExpectMsgAsync<TemperatureRecorded>());
        }

        [Fact]
        public async Task DeviceGroup_should_ignore_requests_for_wrong_groupId()
        {
            var probe = CreateTestProbe();
            var groupActor = Sys.ActorOf(Props.Create(() => new DeviceGroup("group")));

            groupActor.Tell(new RequestTrackDevice("wrongGroup", "device1"), probe.Ref);
            await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(500));
        }
        #endregion

        #region device-group-test3
        [Fact]
        public async Task DeviceGroup_should_return_same_actor_for_same_deviceId()
        {
            var probe = CreateTestProbe();
            var groupActor = Sys.ActorOf(Props.Create(() => new DeviceGroup("group")));

            groupActor.Tell(new RequestTrackDevice("group", "device1"), probe.Ref);
            await probe.ExpectMsgAsync<DeviceRegistered>();
            var deviceActor1 = probe.LastSender;

            groupActor.Tell(new RequestTrackDevice("group", "device1"), probe.Ref);
            await probe.ExpectMsgAsync<DeviceRegistered>();
            var deviceActor2 = probe.LastSender;

            Assert.Equal(deviceActor1, deviceActor2);
        }
        #endregion

        #region device-group-list-terminate-test
        [Fact]
        public async Task DeviceGroup_should_list_active_devices()
        {
            var probe = CreateTestProbe();
            var groupActor = Sys.ActorOf(Props.Create(() => new DeviceGroup("group")));

            groupActor.Tell(new RequestTrackDevice("group", "device1"), probe.Ref);
            await probe.ExpectMsgAsync<DeviceRegistered>();

            groupActor.Tell(new RequestTrackDevice("group", "device2"), probe.Ref);
            await probe.ExpectMsgAsync<DeviceRegistered>();

            groupActor.Tell(new RequestDeviceList(RequestId: 0), probe.Ref);
            var reply = await probe.ExpectMsgAsync<ReplyDeviceList>();
            Assert.Equal(0, reply.RequestId);
            Assert.True(reply.Ids.SetEquals(new[] { "device1", "device2" }));
        }

        [Fact]
        public async Task DeviceGroup_should_list_active_devices_after_one_shuts_down()
        {
            var probe = CreateTestProbe();
            var groupActor = Sys.ActorOf(Props.Create(() => new DeviceGroup("group")));

            groupActor.Tell(new RequestTrackDevice("group", "device1"), probe.Ref);
            await probe.ExpectMsgAsync<DeviceRegistered>();
            var toShutDown = probe.LastSender;

            groupActor.Tell(new RequestTrackDevice("group", "device2"), probe.Ref);
            await probe.ExpectMsgAsync<DeviceRegistered>();

            groupActor.Tell(new RequestDeviceList(RequestId: 0), probe.Ref);
            var before = await probe.ExpectMsgAsync<ReplyDeviceList>();
            Assert.True(before.Ids.SetEquals(new[] { "device1", "device2" }));

            probe.Watch(toShutDown);
            toShutDown.Tell(PoisonPill.Instance);
            await probe.ExpectTerminatedAsync(toShutDown);

            // the group learns about the stop through its own message, so it may not have
            // processed it yet - retry the query until it has
            await probe.AwaitAssertAsync(async () =>
            {
                groupActor.Tell(new RequestDeviceList(RequestId: 1), probe.Ref);
                var after = await probe.ExpectMsgAsync<ReplyDeviceList>();
                Assert.Equal(1, after.RequestId);
                Assert.True(after.Ids.SetEquals(new[] { "device2" }));
            });
        }
        #endregion
    }
}
