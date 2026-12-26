//-----------------------------------------------------------------------
// <copyright file="ReplayFilter.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using Akka.Actor;
using Akka.Event;
using Akka.Pattern;

namespace Akka.Persistence.Journal
{
    /// <summary>
    /// Determines how the replay filter handles events that may indicate overlapping journal writers.
    /// </summary>
    public enum ReplayFilterMode
    {
        /// <summary>
        /// Logs and fails recovery when replayed events have invalid ordering or come from an older writer.
        /// </summary>
        Fail,
        /// <summary>
        /// Logs invalid replay ordering or old-writer events and continues replaying them.
        /// </summary>
        Warn,
        /// <summary>
        /// Logs and discards events identified as coming from an older or overlapping writer.
        /// </summary>
        RepairByDiscardOld,
        /// <summary>
        /// Disables replay filtering; this value cannot be used to create a <see cref="ReplayFilter"/> actor.
        /// </summary>
        Disabled
    }

    /// <summary>
    /// Detect corrupt event stream during replay. It uses the <see cref="IPersistentRepresentation.WriterGuid"/> and the
    /// <see cref="IPersistentRepresentation.SequenceNr"/> in the replayed events to find events emitted by overlapping writers.
    /// </summary>
    public class ReplayFilter : ActorBase
    {
        private readonly LinkedList<ReplayedMessage>  _buffer = new();
        private readonly LinkedList<string> _oldWriters = new();
        private string _writerUuid = string.Empty;
        private long _sequenceNr = -1;
        private readonly ILoggingAdapter _log = Context.GetLogger();

        /// <summary>
        /// Initializes a replay filter for a persistent actor.
        /// </summary>
        /// <param name="persistentActor">Persistent actor to which accepted replay messages are forwarded.</param>
        /// <param name="mode">Action to take when replayed events have invalid ordering or writer identity.</param>
        /// <param name="windowSize">Number of replay messages buffered while checking writer order.</param>
        /// <param name="maxOldWriters">Maximum number of previous writer identifiers tracked.</param>
        /// <param name="debugEnabled">Whether replay messages and completion are logged at debug level.</param>
        public ReplayFilter(IActorRef persistentActor, ReplayFilterMode mode, int windowSize, int maxOldWriters, bool debugEnabled)
        {
            PersistentActor = persistentActor;
            Mode = mode;
            WindowSize = windowSize;
            MaxOldWriters = maxOldWriters;
            DebugEnabled = debugEnabled;
        }

        /// <summary>
        /// Creates actor properties for a replay filter.
        /// </summary>
        /// <param name="persistentActor">Persistent actor to which accepted replay messages are forwarded.</param>
        /// <param name="mode">Action to take when replayed events have invalid ordering or writer identity.</param>
        /// <param name="windowSize">Number of replay messages buffered while checking writer order.</param>
        /// <param name="maxOldWriters">Maximum number of previous writer identifiers tracked.</param>
        /// <param name="debugEnabled">Whether replay messages and completion are logged at debug level.</param>
        /// <exception cref="ArgumentNullException">
        /// This exception is thrown for a number of reasons. These include:
        /// <ul>
        /// <li>The specified <paramref name="windowSize"/> is less than or equal to zero.</li>
        /// <li>The specified <paramref name="maxOldWriters"/> is less than or equal to zero.</li>
        /// <li>The specified <paramref name="mode"/> is <see cref="ReplayFilterMode.Disabled"/>.</li>
        /// </ul>
        /// </exception>
        /// <returns>Actor properties for the replay filter.</returns>
        public static Props Props(IActorRef persistentActor, ReplayFilterMode mode, int windowSize, int maxOldWriters, bool debugEnabled)
        {
            if (windowSize <= 0)
                throw new ArgumentNullException(nameof(windowSize), "windowSize must be > 0");
            if (maxOldWriters <= 0)
                throw new ArgumentNullException(nameof(maxOldWriters), "maxOldWriters must be > 0");
            if (mode == ReplayFilterMode.Disabled)
                throw new ArgumentNullException(nameof(mode), "mode must not be Disabled");
            return Actor.Props.Create(() => new ReplayFilter(persistentActor, mode, windowSize, maxOldWriters, debugEnabled))
                .WithDeploy(Deploy.Local);
        }

        /// <summary>
        /// Persistent actor to which accepted replay messages are forwarded.
        /// </summary>
        public IActorRef PersistentActor { get; }

        /// <summary>
        /// Action taken when replayed events have invalid ordering or writer identity.
        /// </summary>
        public ReplayFilterMode Mode { get; }

        /// <summary>
        /// Number of replay messages buffered while checking writer order.
        /// </summary>
        public int WindowSize { get; }

        /// <summary>
        /// Maximum number of previous writer identifiers tracked.
        /// </summary>
        public int MaxOldWriters { get; }

        /// <summary>
        /// Whether replay messages and completion are logged at debug level.
        /// </summary>
        public bool DebugEnabled { get; }

        /// <summary>
        /// Validates replayed messages and forwards them to the persistent actor.
        /// </summary>
        /// <param name="message">Message received by the replay filter.</param>
        /// <exception cref="ArgumentException">
        /// This exception is thrown when the <see cref="Mode"/> is set to <see cref="ReplayFilterMode.Disabled"/>.
        /// </exception>
        /// <exception cref="IllegalStateException">
        /// This exception is thrown when either the replayed event is in the wrong order or from an old writer.
        /// </exception>
        /// <returns>true if the message was a replay or recovery completion message and was handled; otherwise, false.</returns>
        protected override bool Receive(object message)
        {
            if (message is ReplayedMessage value)
            {
                if (DebugEnabled && _log.IsDebugEnabled)
                    _log.Debug($"Replay: {value.Persistent}");

                try
                {
                    if (_buffer.Count == WindowSize)
                    {
                        var msg = _buffer.First;
                        _buffer.RemoveFirst();
                        PersistentActor.Tell(msg.Value, ActorRefs.NoSender);
                    }

                    if (value.Persistent.WriterGuid.Equals(_writerUuid))
                    {
                        // from same writer
                        if (value.Persistent.SequenceNr < _sequenceNr)
                        {
                            var errMsg = $@"Invalid replayed event [sequenceNr={value.Persistent.SequenceNr}, writerUUID={value.Persistent.WriterGuid}] as
                                            the sequenceNr should be equal to or greater than already-processed event [sequenceNr={_sequenceNr}, writerUUID={_writerUuid}] from the same writer, for the same persistenceId [{value.Persistent.PersistenceId}].
                                            Perhaps, events were journaled out of sequence, or duplicate PersistentId for different entities?";
                            LogIssue(errMsg);
                            switch (Mode)
                            {
                                case ReplayFilterMode.RepairByDiscardOld:
                                    //discard
                                    break;
                                case ReplayFilterMode.Fail:
                                    throw new IllegalStateException(errMsg);
                                case ReplayFilterMode.Warn:
                                    _buffer.AddLast(value);
                                    break;
                                case ReplayFilterMode.Disabled:
                                    throw new ArgumentException("Mode must not be Disabled");
                            }
                        }
                        else
                        {
                            // note that it is alright with == _sequenceNr, since such may be emitted by EventSeq
                            _buffer.AddLast(value);
                            _sequenceNr = value.Persistent.SequenceNr;
                        }
                    }
                    else if (_oldWriters.Contains(value.Persistent.WriterGuid))
                    {
                        // from old writer
                        var errMsg = $@"Invalid replayed event [sequenceNr={value.Persistent.SequenceNr}, writerUUID={value.Persistent.WriterGuid}].
                                        There was already a newer writer whose last replayed event was [sequenceNr={_sequenceNr}, writerUUID={_writerUuid}] for the same persistenceId [{value.Persistent.PersistenceId}].
                                        Perhaps, the old writer kept journaling messages after the new writer created, or duplicate PersistentId for different entities?";
                        LogIssue(errMsg);
                        switch (Mode)
                        {
                            case ReplayFilterMode.RepairByDiscardOld:
                                //discard
                                break;
                            case ReplayFilterMode.Fail:
                                throw new IllegalStateException(errMsg);
                            case ReplayFilterMode.Warn:
                                _buffer.AddLast(value);
                                break;
                            case ReplayFilterMode.Disabled:
                                throw new ArgumentException("Mode must not be Disabled");
                        }
                    }
                    else
                    {
                        // from new writer
                        if (!string.IsNullOrEmpty(_writerUuid))
                            _oldWriters.AddLast(_writerUuid);
                        if (_oldWriters.Count > MaxOldWriters)
                            _oldWriters.RemoveFirst();
                        _writerUuid = value.Persistent.WriterGuid;
                        _sequenceNr = value.Persistent.SequenceNr;

                        // clear the buffer from messages from other writers with higher SequenceNr
                        var node = _buffer.First;
                        while (node != null)
                        {
                            var next = node.Next;
                            var msg = node.Value;
                            if (msg.Persistent.SequenceNr >= _sequenceNr)
                            {
                                var errMsg = $@"Invalid replayed event [sequenceNr=${value.Persistent.SequenceNr}, writerUUID=${value.Persistent.WriterGuid}] from a new writer.
                                                An older writer already sent an event [sequenceNr=${msg.Persistent.SequenceNr}, writerUUID=${msg.Persistent.WriterGuid}] whose sequence number was equal or greater for the same persistenceId [${value.Persistent.PersistenceId}].
                                                Perhaps, the new writer journaled the event out of sequence, or duplicate PersistentId for different entities?";
                                LogIssue(errMsg);
                                switch (Mode)
                                {
                                    case ReplayFilterMode.RepairByDiscardOld:
                                        _buffer.Remove(node);
                                        //discard
                                        break;
                                    case ReplayFilterMode.Fail:
                                        throw new IllegalStateException(errMsg);
                                    case ReplayFilterMode.Warn:
                                        // keep
                                        break;
                                    case ReplayFilterMode.Disabled:
                                        throw new ArgumentException("Mode must not be Disabled");
                                }
                            }

                            node = next;
                        }

                        _buffer.AddLast(value);
                    }

                }
                catch (IllegalStateException ex)
                    when (Mode == ReplayFilterMode.Fail)
                {
                    Fail(ex);
                }
            }
            else if (message is RecoverySuccess or ReplayMessagesFailure)
            {
                if (DebugEnabled)
                    _log.Debug($"Replay completed: {message}");

                SendBuffered();
                PersistentActor.Tell(message, ActorRefs.NoSender);
                Context.Stop(Self);
            }
            else return false;
            return true;
        }

        private void SendBuffered()
        {
            foreach (var message in _buffer)
            {
                PersistentActor.Tell(message, ActorRefs.NoSender);
            }
            _buffer.Clear();
        }

        private void LogIssue(string errMsg)
        {
            switch (Mode)
            {
                case ReplayFilterMode.Warn:
                case ReplayFilterMode.RepairByDiscardOld:
                    _log.Warning(errMsg);
                    break;
                case ReplayFilterMode.Fail:
                    _log.Error(errMsg);
                    break;
                case ReplayFilterMode.Disabled:
                    throw new ArgumentException("mode must not be Disabled");
            }
        }

        private void Fail(IllegalStateException cause)
        {
            _buffer.Clear();
            PersistentActor.Tell(new ReplayMessagesFailure(cause), ActorRefs.NoSender);
            Context.Become(message =>
            {
                if (message is ReplayedMessage)
                {
                    // discard
                }
                else if (message is RecoverySuccess or ReplayMessagesFailure)
                {
                    Context.Stop(Self);
                }
                else
                {
                    return false;
                }

                return true;
            });
        }
    }
}
