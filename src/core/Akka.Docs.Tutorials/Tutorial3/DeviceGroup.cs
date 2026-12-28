//-----------------------------------------------------------------------
// <copyright file="DeviceGroup.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System.Collections.Generic;
using System.Collections.Immutable;
using Akka.Actor;
using Akka.Event;

namespace Tutorials.Tutorial3
{
    #region device-group-full
    public sealed record RequestDeviceList(long RequestId);

    public sealed record ReplyDeviceList(long RequestId, IImmutableSet<string> Ids);

    public sealed class DeviceGroup : ReceiveActor
    {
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
                // an immutable copy: the reply must not change after it leaves this actor
                Sender.Tell(new ReplyDeviceList(msg.RequestId, _deviceIdToActor.Keys.ToImmutableHashSet())));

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
