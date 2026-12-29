//-----------------------------------------------------------------------
// <copyright file="ChildPerEntitySamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

// Samples for docs/articles/actors/modeling-hierarchies.md

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Akka;
using Akka.Actor;
using Akka.Hosting;
using Xunit;

namespace DocsExamples.Actors.Patterns.Hierarchies
{
    #region entity-messages
    // every message that belongs to one device carries its ID
    public interface IWithDeviceId
    {
        string DeviceId { get; }
    }

    public sealed record RecordReading(string DeviceId, double Value) : IWithDeviceId;

    public sealed record GetDeviceState(string DeviceId) : IWithDeviceId;

    public sealed record DeviceState(string DeviceId, double? LastValue, int ReadingCount);

    // health checks shouldn't keep an idle device in memory
    public sealed record PingDevice(string DeviceId) : IWithDeviceId, INotInfluenceReceiveTimeout;
    #endregion

    #region entity-actor
    public sealed class DeviceActor : ReceiveActor
    {
        // the device asks its parent to stop it - see DeviceManagerActor
        public sealed record DeviceIdle(string DeviceId);

        private readonly string _deviceId;
        private double? _lastValue;
        private int _readingCount;

        public DeviceActor(string deviceId, TimeSpan idleTimeout)
        {
            _deviceId = deviceId;

            Receive<RecordReading>(reading =>
            {
                _lastValue = reading.Value;
                _readingCount++;
            });

            Receive<GetDeviceState>(_ => Sender.Tell(new DeviceState(_deviceId, _lastValue, _readingCount)));

            Receive<PingDevice>(_ => Sender.Tell(Done.Instance));

            Receive<ReceiveTimeout>(_ =>
            {
                // stop the timer so we only ask once, then let the parent decide when we stop
                Context.SetReceiveTimeout(null);
                Context.Parent.Tell(new DeviceIdle(_deviceId));
            });

            // any message except INotInfluenceReceiveTimeout ones resets this window
            Context.SetReceiveTimeout(idleTimeout);
        }
    }
    #endregion

    #region entity-parent
    public sealed class DeviceManagerActor : ReceiveActor
    {
        private sealed record DeviceStopped(string DeviceId);

        private readonly TimeSpan _idleTimeout;

        // messages for devices that are shutting down, delivered once the old child is gone
        private readonly Dictionary<string, List<(IWithDeviceId Message, IActorRef Sender)>> _buffers = new();

        public DeviceManagerActor(TimeSpan idleTimeout)
        {
            _idleTimeout = idleTimeout;

            // a health check shouldn't bring a passivated device back, so answer it here
            Receive<PingDevice>(ping => !IsRunning(ping.DeviceId), _ => Sender.Tell(Done.Instance));

            Receive<IWithDeviceId>(msg =>
            {
                if (_buffers.TryGetValue(msg.DeviceId, out var buffer))
                {
                    buffer.Add((msg, Sender));
                    return;
                }

                // Forward keeps the original sender, so the device replies straight to the caller
                GetOrCreateDevice(msg.DeviceId).Forward(msg);
            });

            Receive<DeviceActor.DeviceIdle>(idle =>
            {
                // ignore a duplicate request, or one from an incarnation that's already gone
                if (_buffers.ContainsKey(idle.DeviceId) || !Sender.Equals(Context.Child(ChildName(idle.DeviceId))))
                    return;

                _buffers[idle.DeviceId] = new List<(IWithDeviceId, IActorRef)>();

                // PoisonPill queues behind messages already in the device's mailbox, so none are lost
                Sender.Tell(PoisonPill.Instance);
            });

            Receive<DeviceStopped>(stopped =>
            {
                if (!_buffers.TryGetValue(stopped.DeviceId, out var buffer))
                    return;

                _buffers.Remove(stopped.DeviceId);

                // traffic arrived while the device was stopping: start a new incarnation for it
                if (buffer.Count > 0)
                {
                    var device = GetOrCreateDevice(stopped.DeviceId);
                    foreach (var (message, sender) in buffer)
                        device.Tell(message, sender);
                }
            });
        }

        private bool IsRunning(string deviceId) =>
            !_buffers.ContainsKey(deviceId) && !Context.Child(ChildName(deviceId)).IsNobody();

        private IActorRef GetOrCreateDevice(string deviceId)
        {
            var name = ChildName(deviceId);
            var child = Context.Child(name);
            if (!child.IsNobody())
                return child;

            child = Context.ActorOf(Props.Create(() => new DeviceActor(deviceId, _idleTimeout)), name);

            // WatchWith delivers our own message, with the ID we need, in place of Terminated
            Context.WatchWith(child, new DeviceStopped(deviceId));
            return child;
        }

        // actor names allow a limited set of characters - escape IDs that come from outside
        private static string ChildName(string deviceId) => "device-" + Uri.EscapeDataString(deviceId);
    }
    #endregion

    #region entity-hosting
    public static class DeviceConfiguration
    {
        public static AkkaConfigurationBuilder AddDevices(this AkkaConfigurationBuilder builder, TimeSpan idleTimeout)
        {
            return builder.WithActors((system, registry) =>
            {
                // the parent is a top-level actor; every device is created beneath it
                var devices = system.ActorOf(Props.Create(() => new DeviceManagerActor(idleTimeout)), "devices");
                registry.Register<DeviceManagerActor>(devices);
            });
        }
    }
    #endregion

    public class ChildPerEntitySpecs : Akka.Hosting.TestKit.TestKit
    {
        public ChildPerEntitySpecs(ITestOutputHelper output) : base(nameof(ChildPerEntitySpecs), output)
        {
        }

        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            // long enough that no device passivates in the middle of a test that isn't about passivation
            builder.AddDevices(TimeSpan.FromMinutes(1));
        }

        [Fact]
        public async Task Parent_should_create_one_child_per_entity_and_reuse_it()
        {
            var devices = await ActorRegistry.GetAsync<DeviceManagerActor>();
            var probe = CreateTestProbe();

            devices.Tell(new RecordReading("sensor/1", 20.5), probe);
            devices.Tell(new RecordReading("sensor/1", 21.0), probe);
            devices.Tell(new GetDeviceState("sensor/1"), probe);

            // both readings reached the same actor instance
            var state = await probe.ExpectMsgAsync<DeviceState>();
            Assert.Equal(2, state.ReadingCount);
            Assert.Equal(21.0, state.LastValue);
            var firstReply = probe.LastSender;

            devices.Tell(new GetDeviceState("sensor/1"), probe);
            await probe.ExpectMsgAsync<DeviceState>();

            Assert.Equal(firstReply, probe.LastSender);
            Assert.Equal("device-sensor%2F1", firstReply.Path.Name);
            Assert.Equal(devices.Path, firstReply.Path.Parent);

            // a different ID gets its own child
            devices.Tell(new GetDeviceState("sensor/2"), probe);
            var other = await probe.ExpectMsgAsync<DeviceState>();
            Assert.Equal(0, other.ReadingCount);
            Assert.NotEqual(firstReply, probe.LastSender);
        }

        [Fact]
        public async Task Idle_child_should_passivate_and_be_recreated_on_demand()
        {
            // a parent of our own, with a short idle timeout
            var devices = Sys.ActorOf(
                Props.Create(() => new DeviceManagerActor(TimeSpan.FromMilliseconds(500))), "devices-passivation");
            var probe = CreateTestProbe();

            devices.Tell(new RecordReading("sensor/3", 1.0), probe);
            devices.Tell(new GetDeviceState("sensor/3"), probe);
            await probe.ExpectMsgAsync<DeviceState>();
            var device = probe.LastSender;

            // no more traffic: the receive timeout fires and the parent stops the device
            probe.Watch(device);
            await probe.ExpectTerminatedAsync(device, TimeSpan.FromSeconds(5));

            // a health check for the stopped device is answered by the parent and doesn't recreate it
            devices.Tell(new PingDevice("sensor/3"), probe);
            await probe.ExpectMsgAsync<Done>();
            Assert.Equal(devices, probe.LastSender);

            // the next message starts a fresh incarnation with empty state
            devices.Tell(new GetDeviceState("sensor/3"), probe);
            var state = await probe.ExpectMsgAsync<DeviceState>();
            Assert.Equal(0, state.ReadingCount);
            Assert.NotEqual(device, probe.LastSender);
        }
    }
}
