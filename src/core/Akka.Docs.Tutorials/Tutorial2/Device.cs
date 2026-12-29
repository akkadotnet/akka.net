//-----------------------------------------------------------------------
// <copyright file="Device.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using Akka.Actor;
using Akka.Event;

namespace Tutorials.Tutorial2
{
    #region device-protocol
    // command: record a new reading
    public sealed record RecordTemperature(long RequestId, double Value);

    // event: the reading was recorded
    public sealed record TemperatureRecorded(long RequestId);

    // query: what is the latest reading?
    public sealed record ReadTemperature(long RequestId);

    // reply to the query - Value is null until the first reading arrives
    public sealed record RespondTemperature(long RequestId, double? Value);
    #endregion

    #region full-device
    public sealed class Device : ReceiveActor
    {
        private readonly ILoggingAdapter _log = Context.GetLogger();
        private readonly string _groupId;
        private readonly string _deviceId;
        private double? _lastTemperatureReading;

        public Device(string groupId, string deviceId)
        {
            _groupId = groupId;
            _deviceId = deviceId;

            Receive<RecordTemperature>(rec =>
            {
                _log.Info("Recorded temperature reading {Value} with {RequestId}", rec.Value, rec.RequestId);
                _lastTemperatureReading = rec.Value;
                Sender.Tell(new TemperatureRecorded(rec.RequestId));
            });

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
