//-----------------------------------------------------------------------
// <copyright file="DeviceManager.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System.Collections.Generic;
using System.Collections.Immutable;
using Akka.Actor;
using Akka.Event;

namespace Tutorials.Tutorial4
{
    public sealed record RequestTrackDevice(string GroupId, string DeviceId);

    public sealed class DeviceRegistered
    {
        public static readonly DeviceRegistered Instance = new();

        private DeviceRegistered()
        {
        }
    }

    #region device-manager-query
    public sealed class DeviceManager : ReceiveActor
    {
        private sealed record DeviceGroupTerminated(string GroupId);

        private readonly ILoggingAdapter _log = Context.GetLogger();
        private readonly Dictionary<string, IActorRef> _groupIdToActor = new();

        public DeviceManager()
        {
            Receive<RequestTrackDevice>(msg =>
            {
                if (!_groupIdToActor.TryGetValue(msg.GroupId, out var groupActor))
                {
                    _log.Info("Creating device group actor for {GroupId}", msg.GroupId);
                    groupActor = Context.ActorOf(Props.Create(() => new DeviceGroup(msg.GroupId)), $"group-{msg.GroupId}");
                    Context.WatchWith(groupActor, new DeviceGroupTerminated(msg.GroupId));
                    _groupIdToActor.Add(msg.GroupId, groupActor);
                }

                groupActor.Forward(msg);
            });

            Receive<RequestAllTemperatures>(msg =>
            {
                if (_groupIdToActor.TryGetValue(msg.GroupId, out var groupActor))
                {
                    // the group's query actor replies straight to the original sender
                    groupActor.Forward(msg);
                }
                else
                {
                    // no group means no devices
                    Sender.Tell(new RespondAllTemperatures(
                        msg.RequestId, ImmutableDictionary<string, ITemperatureReading>.Empty));
                }
            });

            Receive<DeviceGroupTerminated>(msg =>
            {
                _log.Info("Device group actor for {GroupId} has been terminated", msg.GroupId);
                _groupIdToActor.Remove(msg.GroupId);
            });
        }

        protected override void PreStart() => _log.Info("DeviceManager started");

        protected override void PostStop() => _log.Info("DeviceManager stopped");
    }
    #endregion
}
