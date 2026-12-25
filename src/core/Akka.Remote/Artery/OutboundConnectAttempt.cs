//-----------------------------------------------------------------------
// <copyright file="OutboundConnectAttempt.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System.Threading;

namespace Akka.Remote.Artery
{
    /// <summary>
    /// INTERNAL API.
    ///
    /// One TCP connect of an outbound run, raced against its connection-timeout deadline. Exactly one
    /// side wins: a connect that completes after the deadline is closed and never counts as the run's
    /// connection, and a deadline that fires after the connect does nothing.
    /// </summary>
    internal sealed class OutboundConnectAttempt
    {
        private const int Pending = 0;
        private const int Connected = 1;
        private const int Expired = 2;

        private int _state = Pending;

        /// <summary>The connect completed. False if the deadline came first.</summary>
        public bool TryConnect() => Interlocked.CompareExchange(ref _state, Connected, Pending) == Pending;

        /// <summary>The deadline fired. False if the connect came first.</summary>
        public bool TryExpire() => Interlocked.CompareExchange(ref _state, Expired, Pending) == Pending;
    }
}
