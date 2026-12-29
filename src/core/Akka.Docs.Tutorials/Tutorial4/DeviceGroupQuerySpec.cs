//-----------------------------------------------------------------------
// <copyright file="DeviceGroupQuerySpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Immutable;
using System.Threading.Tasks;
using Akka.Actor;
using Xunit;

namespace Tutorials.Tutorial4
{
    public class DeviceGroupQuerySpec : Akka.TestKit.Xunit.TestKit
    {
        public DeviceGroupQuerySpec(ITestOutputHelper output) : base(output: output)
        {
        }

        #region query-test-normal
        [Fact]
        public async Task DeviceGroupQuery_should_return_temperature_value_for_working_devices()
        {
            var requester = CreateTestProbe();
            var device1 = CreateTestProbe();
            var device2 = CreateTestProbe();

            // test probes stand in for the device actors
            var actorToDeviceId = ImmutableDictionary<IActorRef, string>.Empty
                .Add(device1.Ref, "device1")
                .Add(device2.Ref, "device2");

            var queryActor = Sys.ActorOf(Props.Create(() =>
                new DeviceGroupQuery(actorToDeviceId, 1, requester.Ref, TimeSpan.FromSeconds(3))));

            // the query reuses its own request ID when it asks the devices
            Assert.Equal(new ReadTemperature(1), await device1.ExpectMsgAsync<ReadTemperature>());
            Assert.Equal(new ReadTemperature(1), await device2.ExpectMsgAsync<ReadTemperature>());

            queryActor.Tell(new RespondTemperature(1, 1.0), device1.Ref);
            queryActor.Tell(new RespondTemperature(1, 2.0), device2.Ref);

            var response = await requester.ExpectMsgAsync<RespondAllTemperatures>();
            Assert.Equal(1, response.RequestId);
            Assert.Equal(new Temperature(1.0), response.Temperatures["device1"]);
            Assert.Equal(new Temperature(2.0), response.Temperatures["device2"]);
        }
        #endregion

        #region query-test-no-reading
        [Fact]
        public async Task DeviceGroupQuery_should_return_TemperatureNotAvailable_for_devices_with_no_readings()
        {
            var requester = CreateTestProbe();
            var device1 = CreateTestProbe();
            var device2 = CreateTestProbe();

            var actorToDeviceId = ImmutableDictionary<IActorRef, string>.Empty
                .Add(device1.Ref, "device1")
                .Add(device2.Ref, "device2");

            var queryActor = Sys.ActorOf(Props.Create(() =>
                new DeviceGroupQuery(actorToDeviceId, 1, requester.Ref, TimeSpan.FromSeconds(3))));

            await device1.ExpectMsgAsync<ReadTemperature>();
            await device2.ExpectMsgAsync<ReadTemperature>();

            queryActor.Tell(new RespondTemperature(1, null), device1.Ref);
            queryActor.Tell(new RespondTemperature(1, 2.0), device2.Ref);

            var response = await requester.ExpectMsgAsync<RespondAllTemperatures>();
            Assert.IsType<TemperatureNotAvailable>(response.Temperatures["device1"]);
            Assert.Equal(new Temperature(2.0), response.Temperatures["device2"]);
        }
        #endregion

        #region query-test-stopped
        [Fact]
        public async Task DeviceGroupQuery_should_return_DeviceNotAvailable_if_device_stops_before_answering()
        {
            var requester = CreateTestProbe();
            var device1 = CreateTestProbe();
            var device2 = CreateTestProbe();

            var actorToDeviceId = ImmutableDictionary<IActorRef, string>.Empty
                .Add(device1.Ref, "device1")
                .Add(device2.Ref, "device2");

            var queryActor = Sys.ActorOf(Props.Create(() =>
                new DeviceGroupQuery(actorToDeviceId, 1, requester.Ref, TimeSpan.FromSeconds(3))));

            await device1.ExpectMsgAsync<ReadTemperature>();
            await device2.ExpectMsgAsync<ReadTemperature>();

            queryActor.Tell(new RespondTemperature(1, 1.0), device1.Ref);
            device2.Tell(PoisonPill.Instance);

            var response = await requester.ExpectMsgAsync<RespondAllTemperatures>();
            Assert.Equal(new Temperature(1.0), response.Temperatures["device1"]);
            Assert.IsType<DeviceNotAvailable>(response.Temperatures["device2"]);
        }
        #endregion

        #region query-test-stopped-later
        [Fact]
        public async Task DeviceGroupQuery_should_return_temperature_reading_even_if_device_stops_after_answering()
        {
            var requester = CreateTestProbe();
            var device1 = CreateTestProbe();
            var device2 = CreateTestProbe();

            var actorToDeviceId = ImmutableDictionary<IActorRef, string>.Empty
                .Add(device1.Ref, "device1")
                .Add(device2.Ref, "device2");

            var queryActor = Sys.ActorOf(Props.Create(() =>
                new DeviceGroupQuery(actorToDeviceId, 1, requester.Ref, TimeSpan.FromSeconds(3))));

            await device1.ExpectMsgAsync<ReadTemperature>();
            await device2.ExpectMsgAsync<ReadTemperature>();

            // device1 answers, then stops while the query is still waiting on device2
            queryActor.Tell(new RespondTemperature(1, 1.0), device1.Ref);
            Watch(device1.Ref);
            device1.Tell(PoisonPill.Instance);
            await ExpectTerminatedAsync(device1.Ref);

            queryActor.Tell(new RespondTemperature(1, 2.0), device2.Ref);

            var response = await requester.ExpectMsgAsync<RespondAllTemperatures>();
            Assert.Equal(new Temperature(1.0), response.Temperatures["device1"]);
            Assert.Equal(new Temperature(2.0), response.Temperatures["device2"]);
        }
        #endregion

        #region query-test-timeout
        [Fact]
        public async Task DeviceGroupQuery_should_return_DeviceTimedOut_if_device_does_not_answer_in_time()
        {
            var requester = CreateTestProbe();
            var device1 = CreateTestProbe();
            var device2 = CreateTestProbe();

            var actorToDeviceId = ImmutableDictionary<IActorRef, string>.Empty
                .Add(device1.Ref, "device1")
                .Add(device2.Ref, "device2");

            // a short timeout keeps the test fast
            var queryActor = Sys.ActorOf(Props.Create(() =>
                new DeviceGroupQuery(actorToDeviceId, 1, requester.Ref, TimeSpan.FromSeconds(1))));

            await device1.ExpectMsgAsync<ReadTemperature>();
            await device2.ExpectMsgAsync<ReadTemperature>();

            // device2 never answers
            queryActor.Tell(new RespondTemperature(1, 1.0), device1.Ref);

            var response = await requester.ExpectMsgAsync<RespondAllTemperatures>();
            Assert.Equal(new Temperature(1.0), response.Temperatures["device1"]);
            Assert.IsType<DeviceTimedOut>(response.Temperatures["device2"]);
        }
        #endregion
    }
}
