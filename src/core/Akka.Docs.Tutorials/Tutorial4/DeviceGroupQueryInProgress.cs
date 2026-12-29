//-----------------------------------------------------------------------
// <copyright file="DeviceGroupQueryInProgress.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Immutable;
using Akka.Actor;

namespace Tutorials.Tutorial4
{
    public static class DeviceGroupQueryInProgress
    {
        #region query-outline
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
        }
        #endregion
    }
}
