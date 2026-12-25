//-----------------------------------------------------------------------
// <copyright file="OutboundRun.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Threading;
using Akka.Event;
using Akka.Streams;
using Akka.Util;

namespace Akka.Remote.Artery
{
    /// <summary>
    /// INTERNAL API.
    ///
    /// One run of an association's outbound stream, from the send that started it to its stop
    /// (design.md group 9). Holds the switch that stops the run and the budget for retrying its TCP
    /// connection inside the run.
    /// </summary>
    internal sealed class OutboundRun
    {
        /// <summary>Connection restarts a run may make once the peer's uid is known (Pekko: 3).</summary>
        public const int MaxRestartsAfterHandshake = 3;

        private readonly TimeSpan _budgetReset;
        private readonly TimeSpan _unlimitedFor;
        private int _connections;
        private int _restarts;
        private long _establishedTicks = long.MinValue;
        private long _upTicks;
        private long _outageStartTicks = MonotonicClock.Elapsed.Ticks;

        /// <param name="streamId">The stream this run belongs to.</param>
        /// <param name="killSwitch">Woven into every part of the run; aborting it stops the run.</param>
        /// <param name="budgetReset">
        /// How long a connection must have been established before its loss starts a fresh budget.
        /// </param>
        /// <param name="unlimitedFor">
        /// How long an outage with no connection established may retry without limit. Past it the
        /// normal budget applies, so a system message that never reaches the delivery stage cannot keep
        /// the run retrying for ever (give-up-system-message-after).
        /// </param>
        public OutboundRun(ArteryStreamId streamId, SharedKillSwitch killSwitch, TimeSpan budgetReset, TimeSpan unlimitedFor)
        {
            StreamId = streamId;
            KillSwitch = killSwitch;
            _budgetReset = budgetReset;
            _unlimitedFor = unlimitedFor;
        }

        public ArteryStreamId StreamId { get; }

        public SharedKillSwitch KillSwitch { get; }

        /// <summary>Stops the run with <paramref name="reason"/>. Its stop handler drains what it queued and held.</summary>
        public void Stop(Exception reason)
        {
            Volatile.Write(ref _stopping, 1);
            KillSwitch.Abort(reason);
        }

        private int _stopping;

        /// <summary>Whether <see cref="Stop"/> was called: what is queued now may outlive the run.</summary>
        public bool IsStopping => Volatile.Read(ref _stopping) == 1;

        private long _handshakeUid;

        /// <summary>
        /// The peer uid this message run's handshake completed against, or 0 while it waits for one. A
        /// new incarnation stops every run that holds an older uid (design.md group 9 rule 6).
        /// </summary>
        public long HandshakeUid => Interlocked.Read(ref _handshakeUid);

        /// <summary>Records the uid this run's handshake completed against. Any thread, once per run.</summary>
        public void HandshakeCompleted(long uid) => Interlocked.Exchange(ref _handshakeUid, uid);

        /// <summary>Records that the run's current connection is established. Any thread.</summary>
        public void ConnectionEstablished() => Interlocked.Exchange(ref _establishedTicks, MonotonicClock.Elapsed.Ticks);

        /// <summary>Records that the run's current connection ended, and how long it was up. Any thread.</summary>
        public void ConnectionLost()
        {
            var established = Interlocked.Read(ref _establishedTicks);
            if (established != long.MinValue)
                Interlocked.Exchange(ref _upTicks, MonotonicClock.Elapsed.Ticks - established);
        }

        /// <summary>
        /// Called by the connection factory each time it is asked for a connection: the first time when
        /// the run starts, then after every loss of a connection. Returns <see langword="false"/> when the
        /// run must stop instead (design.md group 9 rule 1). Called only on the run's own stream thread.
        /// </summary>
        /// <param name="unlimited">
        /// The run may retry without limit right now: the peer's uid is unknown (handshake-timeout ends
        /// the run), or, on control, a system message is owed. Honoured for at most the
        /// <c>unlimitedFor</c> given at construction since the last established connection.
        /// </param>
        public bool TryStartConnection(bool unlimited)
        {
            if (_connections++ == 0)
                return true;

            var now = MonotonicClock.Elapsed.Ticks;
            var established = Interlocked.Exchange(ref _establishedTicks, long.MinValue);
            var up = Interlocked.Exchange(ref _upTicks, 0);
            if (established != long.MinValue)
            {
                _outageStartTicks = now;
                if (up >= _budgetReset.Ticks)
                    _restarts = 0;
            }

            if (unlimited && now - _outageStartTicks < _unlimitedFor.Ticks)
                return true;

            return ++_restarts <= MaxRestartsAfterHandshake;
        }

        /// <summary>
        /// Control only: whether the last element that passed the control stream's final check was a
        /// system message. Written and read on the run's own stream thread.
        /// </summary>
        public bool LastSentWasSystemMessage { get; set; }

        /// <summary>Connection attempts this run has made, the first included.</summary>
        public int Connections => _connections;
    }

    /// <summary>
    /// INTERNAL API.
    ///
    /// Why an outbound stream run was stopped on purpose: quarantine, cluster removal, a new
    /// incarnation, the control stream stopping, or the connection retry budget running out.
    /// </summary>
    internal sealed class OutboundStreamStoppedException : Exception
    {
        public OutboundStreamStoppedException(string message, LogLevel logLevel = LogLevel.DebugLevel) : base(message)
        {
            LogLevel = logLevel;
        }

        /// <summary>The level the stop is logged at.</summary>
        public LogLevel LogLevel { get; }
    }
}
