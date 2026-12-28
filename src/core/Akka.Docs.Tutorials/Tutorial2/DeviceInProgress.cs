//-----------------------------------------------------------------------
// <copyright file="DeviceInProgress.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using Akka.Actor;
using Akka.Event;

namespace Tutorials.Tutorial2
{
    public static class DeviceInProgress1
    {
        #region read-protocol-1
        public sealed class ReadTemperature
        {
            public static readonly ReadTemperature Instance = new();

            private ReadTemperature()
            {
            }
        }

        public sealed record RespondTemperature(double? Value);
        #endregion
    }

    public static class DeviceInProgress2
    {
        #region read-protocol-2
        public sealed record ReadTemperature(long RequestId);

        public sealed record RespondTemperature(long RequestId, double? Value);
        #endregion

        #region device-with-read
        public sealed class Device : ReceiveActor
        {
            private readonly ILoggingAdapter _log = Context.GetLogger();
            private readonly string _groupId;
            private readonly string _deviceId;
            private double? _lastTemperatureReading = null; // no reading yet

            public Device(string groupId, string deviceId)
            {
                _groupId = groupId;
                _deviceId = deviceId;

                Receive<ReadTemperature>(read =>
                    Sender.Tell(new RespondTemperature(read.RequestId, _lastTemperatureReading)));
            }

            protected override void PreStart() =>
                _log.Info("Device actor {GroupId}-{DeviceId} started", _groupId, _deviceId);

            protected override void PostStop() =>
                _log.Info("Device actor {GroupId}-{DeviceId} stopped", _groupId, _deviceId);
        }
        #endregion
    }

    public static class DeviceInProgress3
    {
        #region write-protocol-1
        public sealed record RecordTemperature(double Value);
        #endregion
    }
}
