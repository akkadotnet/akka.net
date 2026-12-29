//-----------------------------------------------------------------------
// <copyright file="DeviceGroup.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using Akka.Actor;
using Akka.Event;

namespace Tutorials.Tutorial4
{
    public sealed record RequestDeviceList(long RequestId);

    public sealed record ReplyDeviceList(long RequestId, IImmutableSet<string> Ids);

    #region query-protocol
    public sealed record RequestAllTemperatures(long RequestId, string GroupId);

    public sealed record RespondAllTemperatures(
        long RequestId,
        IImmutableDictionary<string, ITemperatureReading> Temperatures);

    public interface ITemperatureReading
    {
    }

    public sealed record Temperature(double Value) : ITemperatureReading;

    public sealed class TemperatureNotAvailable : ITemperatureReading
    {
        public static readonly TemperatureNotAvailable Instance = new();

        private TemperatureNotAvailable()
        {
        }
    }

    public sealed class DeviceNotAvailable : ITemperatureReading
    {
        public static readonly DeviceNotAvailable Instance = new();

        private DeviceNotAvailable()
        {
        }
    }

    public sealed class DeviceTimedOut : ITemperatureReading
    {
        public static readonly DeviceTimedOut Instance = new();

        private DeviceTimedOut()
        {
        }
    }
    #endregion

    #region query-added
    public sealed class DeviceGroup : ReceiveActor
    {
        private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(3);

        private sealed record DeviceTerminated(string DeviceId);

        private readonly ILoggingAdapter _log = Context.GetLogger();
        private readonly Dictionary<string, IActorRef> _deviceIdToActor = new();
        private readonly string _groupId;

        public DeviceGroup(string groupId)
        {
            _groupId = groupId;

            Receive<RequestTrackDevice>(msg => msg.GroupId == _groupId, msg =>
            {
                if (!_deviceIdToActor.TryGetValue(msg.DeviceId, out var deviceActor))
                {
                    _log.Info("Creating device actor for {DeviceId}", msg.DeviceId);
                    deviceActor = Context.ActorOf(
                        Props.Create(() => new Device(msg.GroupId, msg.DeviceId)), $"device-{msg.DeviceId}");
                    Context.WatchWith(deviceActor, new DeviceTerminated(msg.DeviceId));
                    _deviceIdToActor.Add(msg.DeviceId, deviceActor);
                }

                deviceActor.Forward(msg);
            });

            Receive<RequestTrackDevice>(msg =>
                _log.Warning("Ignoring TrackDevice request for {RequestedGroupId}. This actor is responsible for {GroupId}.",
                    msg.GroupId, _groupId));

            Receive<RequestDeviceList>(msg =>
                Sender.Tell(new ReplyDeviceList(msg.RequestId, _deviceIdToActor.Keys.ToImmutableHashSet())));

            Receive<RequestAllTemperatures>(msg =>
            {
                if (_deviceIdToActor.Count == 0)
                {
                    // nothing to ask, so there's no need for a query actor
                    Sender.Tell(new RespondAllTemperatures(
                        msg.RequestId, ImmutableDictionary<string, ITemperatureReading>.Empty));
                    return;
                }

                // an immutable snapshot of the current devices - the query keeps it
                // after this actor adds or removes devices
                var actorToDeviceId = _deviceIdToActor.ToImmutableDictionary(kv => kv.Value, kv => kv.Key);

                // Sender is only valid while this message is being processed, so pass it
                // to the query actor now: the query sends the final reply there
                var requester = Sender;

                Context.ActorOf(Props.Create(
                    () => new DeviceGroupQuery(actorToDeviceId, msg.RequestId, requester, QueryTimeout)));
            });

            Receive<DeviceTerminated>(msg =>
            {
                _log.Info("Device actor for {DeviceId} has been terminated", msg.DeviceId);
                _deviceIdToActor.Remove(msg.DeviceId);
            });
        }

        protected override void PreStart() => _log.Info("Device group {GroupId} started", _groupId);

        protected override void PostStop() => _log.Info("Device group {GroupId} stopped", _groupId);
    }
    #endregion
}
