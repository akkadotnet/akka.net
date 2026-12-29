//-----------------------------------------------------------------------
// <copyright file="DeviceManager.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using Akka.Actor;
using Akka.Event;

namespace Tutorials.Tutorial1
{
    #region device-manager-stub
    public sealed class DeviceManager : ReceiveActor
    {
        private readonly ILoggingAdapter _log = Context.GetLogger();

        // no message handlers yet - part 3 fills this actor in

        protected override void PreStart() => _log.Info("DeviceManager started");

        protected override void PostStop() => _log.Info("DeviceManager stopped");
    }
    #endregion
}
