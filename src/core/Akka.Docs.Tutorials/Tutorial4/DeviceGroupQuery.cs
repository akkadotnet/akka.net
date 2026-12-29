//-----------------------------------------------------------------------
// <copyright file="DeviceGroupQuery.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Immutable;
using Akka.Actor;

namespace Tutorials.Tutorial4
{
    #region query-full
    public sealed class DeviceGroupQuery : ReceiveActor, IWithTimers
    {
        private sealed class CollectionTimeout
        {
            public static readonly CollectionTimeout Instance = new();

            private CollectionTimeout()
            {
            }
        }

        private readonly IImmutableDictionary<IActorRef, string> _actorToDeviceId;
        private readonly long _requestId;
        private readonly IActorRef _requester;

        public DeviceGroupQuery(
            IImmutableDictionary<IActorRef, string> actorToDeviceId,
            long requestId,
            IActorRef requester,
            TimeSpan timeout)
        {
            _actorToDeviceId = actorToDeviceId;
            _requestId = requestId;
            _requester = requester;

            // the deadline for the whole query - canceled automatically when this actor stops
            Timers.StartSingleTimer("collection-timeout", CollectionTimeout.Instance, timeout);

            WaitingForReplies(
                ImmutableDictionary<string, ITemperatureReading>.Empty,
                actorToDeviceId.Keys.ToImmutableHashSet());
        }

        // set by Akka.NET before the constructor body runs
        public ITimerScheduler Timers { get; set; } = null!;

        protected override void PreStart()
        {
            foreach (var deviceActor in _actorToDeviceId.Keys)
            {
                Context.Watch(deviceActor);
                deviceActor.Tell(new ReadTemperature(_requestId));
            }
        }

        #region query-state
        private void WaitingForReplies(
            IImmutableDictionary<string, ITemperatureReading> repliesSoFar,
            IImmutableSet<IActorRef> stillWaiting)
        {
            Receive<RespondTemperature>(response => response.RequestId == _requestId, response =>
            {
                ITemperatureReading reading = response.Value.HasValue
                    ? new Temperature(response.Value.Value)
                    : TemperatureNotAvailable.Instance;

                ReceivedResponse(Sender, reading, stillWaiting, repliesSoFar);
            });

            Receive<Terminated>(t =>
                ReceivedResponse(t.ActorRef, DeviceNotAvailable.Instance, stillWaiting, repliesSoFar));

            Receive<CollectionTimeout>(_ =>
            {
                var replies = repliesSoFar;
                foreach (var deviceActor in stillWaiting)
                {
                    replies = replies.SetItem(_actorToDeviceId[deviceActor], DeviceTimedOut.Instance);
                }

                _requester.Tell(new RespondAllTemperatures(_requestId, replies));
                Context.Stop(Self);
            });
        }
        #endregion

        #region query-collect-reply
        private void ReceivedResponse(
            IActorRef deviceActor,
            ITemperatureReading reading,
            IImmutableSet<IActorRef> stillWaiting,
            IImmutableDictionary<string, ITemperatureReading> repliesSoFar)
        {
            // a device that answered and then stopped must not be counted twice
            Context.Unwatch(deviceActor);

            var deviceId = _actorToDeviceId[deviceActor];
            var newStillWaiting = stillWaiting.Remove(deviceActor);
            var newRepliesSoFar = repliesSoFar.SetItem(deviceId, reading);

            if (newStillWaiting.Count == 0)
            {
                _requester.Tell(new RespondAllTemperatures(_requestId, newRepliesSoFar));
                Context.Stop(Self);
            }
            else
            {
                Become(() => WaitingForReplies(newRepliesSoFar, newStillWaiting));
            }
        }
        #endregion
    }
    #endregion
}
