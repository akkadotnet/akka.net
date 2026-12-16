//-----------------------------------------------------------------------
// <copyright file="AsyncWriteJournal.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Pattern;
using Akka.Configuration;

namespace Akka.Persistence.Journal
{
    /// <summary>
    /// Abstract journal, optimized for asynchronous, non-blocking writes.
    /// </summary>
    public abstract class AsyncWriteJournal : WriteJournalBase, IAsyncRecovery
    {
        protected readonly bool CanPublish;
        private readonly CircuitBreaker _breaker;
        private readonly Akka.Serialization.Serialization _serialization;
        
        private readonly ReplayFilterMode _replayFilterMode;
        private readonly bool _isReplayFilterEnabled;
        private readonly int _replayFilterWindowSize;
        private readonly int _replayFilterMaxOldWriters;
        private readonly bool _replayDebugEnabled;
        private readonly IActorRef _resequencer;

        private readonly IReadOnlyDictionary<string, object> _defaultHealthCheckTags;

        private long _resequencerCounter = 1L;

        /// <summary>
        /// Initializes a new instance of the <see cref="AsyncWriteJournal"/> class.
        /// </summary>
        /// <exception cref="ArgumentException">
        /// This exception is thrown when the Persistence extension related to this journal has not been used in the current <see cref="ActorSystem"/> context.
        /// </exception>
        /// <exception cref="ConfigurationException">
        /// This exception is thrown when an invalid <c>replay-filter.mode</c> is read from the configuration.
        /// Acceptable <c>replay-filter.mode</c> values include: off | repair-by-discard-old | fail | warn
        /// </exception>
        protected AsyncWriteJournal()
        {
            var extension = Persistence.Instance.Apply(Context.System);
            if (extension == null)
            {
                throw new ArgumentException("Couldn't initialize AsyncWriteJournal instance, because associated Persistence extension has not been used in current actor system context.");
            }

            _serialization = Context.System.Serialization;
            CanPublish = extension.Settings.Internal.PublishPluginCommands;
            var config = extension.ConfigFor(Self);
            _breaker = new CircuitBreaker(
                Context.System.Scheduler,
                config.GetInt("circuit-breaker.max-failures", 10),
                config.GetTimeSpan("circuit-breaker.call-timeout", TimeSpan.FromSeconds(10)),
                config.GetTimeSpan("circuit-breaker.reset-timeout", TimeSpan.FromSeconds(30)));

            var replayFilterMode = config.GetString("replay-filter.mode", "").ToLowerInvariant();
            switch (replayFilterMode)
            {
                case "off":
                    _replayFilterMode = ReplayFilterMode.Disabled;
                    break;
                case "repair-by-discard-old":
                    _replayFilterMode = ReplayFilterMode.RepairByDiscardOld;
                    break;
                case "fail":
                    _replayFilterMode = ReplayFilterMode.Fail;
                    break;
                case "warn":
                    _replayFilterMode = ReplayFilterMode.Warn;
                    break;
                default:
                    throw new ConfigurationException($"Invalid replay-filter.mode [{replayFilterMode}], supported values [off, repair-by-discard-old, fail, warn]");
            }
            _isReplayFilterEnabled = _replayFilterMode != ReplayFilterMode.Disabled;
            _replayFilterWindowSize = config.GetInt("replay-filter.window-size", 100);
            _replayFilterMaxOldWriters = config.GetInt("replay-filter.max-old-writers", 10);
            _replayDebugEnabled = config.GetBoolean("replay-filter.debug", false);

            _resequencer = Context.ActorOf(Props.Create(() => new Resequencer()), "resequencer");
            _defaultHealthCheckTags = new Dictionary<string, object>
            {
                { "journal", Self.Path.Name }
            };
        }

        /// <summary>
        /// Health check for the journal.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token for the health check invocation.</param>
        /// <returns>A <see cref="PersistenceHealthCheckResult"/> with a health status and optional error message.</returns>
        public virtual Task<PersistenceHealthCheckResult> CheckHealthAsync(CancellationToken cancellationToken = default)
        {
            if(_breaker.IsHalfOpen)
                return Task.FromResult(new PersistenceHealthCheckResult(PersistenceHealthStatus.Degraded, 
                    $"Circuit breaker is half-open, some operations may be failing intermittently", _breaker.LastCaughtException, _defaultHealthCheckTags));
            if(_breaker.IsOpen)
                return Task.FromResult(new PersistenceHealthCheckResult(PersistenceHealthStatus.Degraded, 
                    $"Circuit breaker is open, some operations may be failing intermittently", _breaker.LastCaughtException, _defaultHealthCheckTags));
            return Task.FromResult(new PersistenceHealthCheckResult(PersistenceHealthStatus.Healthy, Description:"Ok", Data: _defaultHealthCheckTags));
        }

        /// <inheritdoc/>
        public abstract Task ReplayMessagesAsync(IActorContext context, string persistenceId, long fromSequenceNr, long toSequenceNr, long max, Action<IPersistentRepresentation> recoveryCallback);

        /// <inheritdoc/>
        public abstract Task<long> ReadHighestSequenceNrAsync(string persistenceId, long fromSequenceNr, CancellationToken cancellationToken);

        /// <summary>
        /// Plugin API: asynchronously writes a batch of persistent messages to the
        /// journal.
        /// 
        /// The batch is only for performance reasons, i.e. all messages don't have to be written
        /// atomically. Higher throughput can typically be achieved by using batch inserts of many
        /// records compared to inserting records one-by-one, but this aspect depends on the
        /// underlying data store and a journal implementation can implement it as efficient as
        /// possible. Journals should aim to persist events in-order for a given `persistenceId`
        /// as otherwise in case of a failure, the persistent state may be end up being inconsistent.
        /// 
        /// Each <see cref="AtomicWrite"/> message contains the single <see cref="Persistent"/>
        /// that corresponds to the event that was passed to the 
        /// <see cref="Eventsourced.Persist{TEvent}(TEvent,Action{TEvent})"/> method of the
        /// <see cref="PersistentActor" />, or it contains several <see cref="Persistent"/>
        /// that correspond to the events that were passed to the
        /// <see cref="Eventsourced.PersistAll{TEvent}(IEnumerable{TEvent},Action{TEvent})"/>
        /// method of the <see cref="PersistentActor"/>. All <see cref="Persistent"/> of the
        /// <see cref="AtomicWrite"/> must be written to the data store atomically, i.e. all or none must
        /// be stored. If the journal (data store) cannot support atomic writes of multiple
        /// events it should reject such writes with a <see cref="NotSupportedException"/>
        /// describing the issue. This limitation should also be documented by the journal plugin.
        /// 
        /// The returned <see cref="Task"/> has separate outcomes for batch-level failures and
        /// individual <see cref="AtomicWrite"/> rejections. When the task completes successfully,
        /// every input <see cref="AtomicWrite"/> must have a known outcome. Return <see langword="null"/>
        /// when all writes were stored, or a result list with exactly one entry per input item in
        /// <paramref name="messages"/> and in the same order. A <see langword="null"/> entry means that
        /// the corresponding <see cref="AtomicWrite"/> was stored and will be visible in a later
        /// replay. An exception entry rejects that entire <see cref="AtomicWrite"/>; none of its
        /// persistent messages may appear in a later replay. A rejection is a known per-write
        /// outcome and does not by itself require the task to fail. Other atomic writes in the same
        /// batch may still be stored, because the batch as a whole is not atomic.
        ///
        /// Fault the task for a batch-level storage failure or when the outcome of a write is
        /// uncertain. Data store connection problems must be signaled this way, not as per-write
        /// rejections.
        /// 
        /// Calls to this method are serialized by the enclosing journal actor. If you spawn
        /// work in asynchronous tasks it is alright that they complete the futures in any order,
        /// but the actual writes for a specific persistenceId should be serialized to avoid
        /// issues such as events of a later write are visible to consumers (query side, or replay)
        /// before the events of an earlier write are visible.
        /// A <see cref="PersistentActor"/> will not send a new <see cref="WriteMessages"/> request before
        /// the previous one has been completed.
        /// 
        /// Please not that the <see cref="IPersistentRepresentation.Sender"/> of the contained
        /// <see cref="Persistent"/> objects has been nulled out (i.e. set to <see cref="ActorRefs.NoSender"/>
        /// in order to not use space in the journal for a sender reference that will likely be obsolete
        /// during replay.
        /// 
        /// Please also note that requests for the highest sequence number may be made concurrently
        /// to this call executing for the same `persistenceId`, in particular it is possible that
        /// a restarting actor tries to recover before its outstanding writes have completed.
        /// In the latter case it is highly desirable to defer reading the highest sequence number
        /// until all outstanding writes have completed, otherwise the <see cref="PersistentActor"/>
        /// may reuse sequence numbers.
        /// 
        /// This call is protected with a circuit-breaker.
        /// </summary>
        /// <param name="messages">The set of messages to write.</param>
        /// <param name="cancellationToken"><see cref="CancellationToken"/> used to signal cancelled snapshot operation</param> 
        protected abstract Task<IImmutableList<Exception>> WriteMessagesAsync(IEnumerable<AtomicWrite> messages, CancellationToken cancellationToken);

#nullable enable
        /// <summary>
        /// Writes a payload selected by the journal to a plugin-owned buffer using its configured
        /// serializer. Native V2 serializers write directly. Legacy serializers use the V1 adapter.
        /// </summary>
        /// <param name="payload">The object to store, after event adaptation and any plugin-specific tag handling.</param>
        /// <param name="writer">The destination. The plugin owns its lifetime through storage completion.</param>
        /// <returns>The serializer ID, serializer manifest and number of bytes appended. Store the
        /// event adapter manifest separately.</returns>
        /// <remarks>
        /// This method uses the V2 writer contract even if a V2 serializer overrides its byte-array
        /// methods. Verify byte and manifest compatibility before migrating existing storage.
        /// If serialization fails, discard or roll back partial output before reusing the writer.
        /// </remarks>
        protected (int SerializerId, string Manifest, int BytesWritten) SerializePayload(object payload, IBufferWriter<byte> writer)
        {
            var metadata = _serialization.Serialize(payload, writer);
            return (metadata.SerializerId, metadata.Manifest, metadata.BytesWritten);
        }
#nullable restore

        /// <summary>
        /// Asynchronously deletes all persistent messages up to inclusive <paramref name="toSequenceNr"/>
        /// bound.
        /// </summary>
        /// <param name="persistenceId">The id of the entity.</param>
        /// <param name="toSequenceNr">The inclusive upper-bound of sequence numbers to delete.</param>
        /// <param name="cancellationToken"><see cref="CancellationToken"/> used to signal cancelled snapshot operation</param> 
        protected abstract Task DeleteMessagesToAsync(string persistenceId, long toSequenceNr, CancellationToken cancellationToken);

        /// <summary>
        /// Plugin API: Allows plugin implementers to use f.PipeTo(Self)
        /// and handle additional messages for implementing advanced features
        /// </summary>
        /// <param name="message">The message to receive</param>
        /// <returns><c>true</c> if the message was handled, <c>false</c> otherwise.</returns>
        protected virtual bool ReceivePluginInternal(object message)
        {
            return false;
        }

        /// <inheritdoc/>
        protected sealed override bool Receive(object message)
        {
            return ReceiveWriteJournal(message) || ReceivePluginInternal(message);
        }
        
        protected bool ReceiveWriteJournal(object message)
        {
            switch (message)
            {
                case WriteMessages writeMessages:
                    HandleWriteMessages(writeMessages);
                    return true;
                case ReplayMessages replayMessages:
                    HandleReplayMessages(replayMessages);
                    return true;
                case DeleteMessagesTo deleteMessagesTo:
                    HandleDeleteMessagesTo(deleteMessagesTo);
                    return true;
                case CheckJournalHealth checkHealth:
                    var sender = Sender;
                    CheckHealthAsync(checkHealth.CancellationToken)
                        // PipeTo implementation no longer requires a closure, but better safe than sorry
                        .PipeTo(sender, 
                            success: result => new JournalHealthCheckResponse(result),
                            failure: ex => new JournalHealthCheckResponse(
                                new PersistenceHealthCheckResult(PersistenceHealthStatus.Unhealthy,
                                        "Encountered an exception while performing health check",
                                        ex,
                                        _defaultHealthCheckTags)));
                    return true;
                default:
                    return false;
            }
        }

        private void HandleDeleteMessagesTo(DeleteMessagesTo message)
        {
            var eventStream = Context.System.EventStream;
            var self = Context.Self;

            async Task ProcessDelete()
            {
                try
                {
                    await _breaker.WithCircuitBreaker((message, awj: this), (state, ct) =>
                        state.awj.DeleteMessagesToAsync(state.message.PersistenceId, state.message.ToSequenceNr, ct));

                    message.PersistentActor.Tell(new DeleteMessagesSuccess(message.ToSequenceNr), self);

                    if (CanPublish)
                    {
                        eventStream.Publish(message);
                    }
                }
                catch (Exception ex)
                {
                    message.PersistentActor.Tell(
                        new DeleteMessagesFailure(TryUnwrapException(ex), message.ToSequenceNr), self);
                }
            }

            // instead of ContinueWith
#pragma warning disable CS4014
            ProcessDelete();
#pragma warning restore CS4014
        }

        private void HandleReplayMessages(ReplayMessages message)
        {
            var replyTo = _isReplayFilterEnabled
                ? Context.ActorOf(ReplayFilter.Props(message.PersistentActor, _replayFilterMode, _replayFilterWindowSize,
                    _replayFilterMaxOldWriters, _replayDebugEnabled))
                : message.PersistentActor;

            var context = Context;
            var eventStream = Context.System.EventStream;

            var readHighestSequenceNrFrom = Math.Max(0L, message.FromSequenceNr - 1);

            async Task ExecuteHighestSequenceNr()
            {
                try
                {
                    var highSequenceNr = await _breaker.WithCircuitBreaker((message, readHighestSequenceNrFrom, awj: this), (state, ct) =>
                            state.awj.ReadHighestSequenceNrAsync(state.message.PersistenceId, state.readHighestSequenceNrFrom, ct));
                    var toSequenceNr = Math.Min(message.ToSequenceNr, highSequenceNr);
                    if (toSequenceNr <= 0L || message.FromSequenceNr > toSequenceNr)
                    {
                        CompleteHighSeqNo(highSequenceNr);
                    }
                    else
                    {
                        // Send replayed messages and replay result to persistentActor directly. No need
                        // to resequence replayed messages relative to written and looped messages.
                        // not possible to use circuit breaker here
                        await ReplayMessagesAsync(context, message.PersistenceId, message.FromSequenceNr, toSequenceNr,
                            message.Max, p =>
                            {
                                if (!p.IsDeleted) // old records from pre 1.0.7 may still have the IsDeleted flag
                                {
                                    foreach (var adaptedRepresentation in AdaptFromJournal(p))
                                    {
                                        replyTo.Tell(new ReplayedMessage(adaptedRepresentation), ActorRefs.NoSender);
                                    }
                                }
                            });
                    
                        CompleteHighSeqNo(highSequenceNr);
                    }
                }
                catch (OperationCanceledException cx)
                {
                    // operation failed because a CancellationToken was invoked
                    // wrap the original exception and throw it, with some additional callsite context
                    var newEx = new OperationCanceledException("ReplayMessagesAsync canceled, possibly due to timing out.", cx);
                    replyTo.Tell(new ReplayMessagesFailure(newEx));
                }
                catch (Exception ex)
                {
                    replyTo.Tell(new ReplayMessagesFailure(TryUnwrapException(ex)));
                }

                return;

                void CompleteHighSeqNo(long highSeqNo)
                {
                    replyTo.Tell(new RecoverySuccess(highSeqNo));

                    if (CanPublish)
                    {
                        eventStream.Publish(message);
                    }
                }
            }
            
            // instead of ContinueWith
#pragma warning disable CS4014
            ExecuteHighestSequenceNr();
#pragma warning restore CS4014
        }

        /// <summary>
        /// INTERNAL API.
        ///
        /// used to flatten aggregate exceptions.
        /// </summary>
        /// <param name="e">The input exception.</param>
        /// <returns>A possibly flattened exception.</returns>
        protected static Exception TryUnwrapException(Exception e)
        {
            if (e is not AggregateException aggregateException) return e;
            aggregateException = aggregateException.Flatten();
            return aggregateException.InnerExceptions.Count == 1 ? aggregateException.InnerExceptions[0] : e;
        }

        private void HandleWriteMessages(WriteMessages message)
        {
            var counter = _resequencerCounter;

            /*
             * Self MUST BE CLOSED OVER here, or the code below will be subject to race conditions which may result
             * in failure, as the `IActorContext` needed for resolving Context.Self will be done outside the current
             * execution context.
             */
            var self = Self;
            _resequencerCounter += message.Messages.Aggregate(1, (acc, m) => acc + m.Size);
            var atomicWriteCount = message.Messages.Count(x => x is AtomicWrite);
            
            // Using an async local function instead of ContinueWith
#pragma warning disable CS4014
            ExecuteBatch(message, atomicWriteCount, self, counter);
#pragma warning restore CS4014
        }

        private async Task ExecuteBatch(WriteMessages message, int atomicWriteCount, IActorRef self, long resequencerCounter)
        {
            try
            {
                var prepared = PreparePersistentBatch(message.Messages);
                // try in case AsyncWriteMessages throws
                try
                {
                    var writeResult =
                        await _breaker.WithCircuitBreaker((prepared, awj: this), (state, ct) => state.awj.WriteMessagesAsync(state.prepared, ct)).ConfigureAwait(false);

                    ProcessResults(writeResult, atomicWriteCount, message, _resequencer, resequencerCounter, self);
                }
                catch (Exception e) // this is the old writeMessagesAsyncException
                {
                    _resequencer.Tell(new Desequenced(new WriteMessagesFailed(e, atomicWriteCount), resequencerCounter, message.PersistentActor, self), self);
                    Resequence((x, _) => new WriteMessageFailure(x, e, message.ActorInstanceId), null, resequencerCounter, message, _resequencer, self);
                }
            }
            catch (Exception ex)
            {
                // exception from PreparePersistentBatch => rejected
                ProcessResults(Enumerable.Repeat(ex, atomicWriteCount).ToImmutableList(), atomicWriteCount, message, _resequencer, resequencerCounter, self);
            }
        }

        private static void ProcessResults(IImmutableList<Exception> results, int atomicWriteCount, WriteMessages writeMessage, IActorRef resequencer,
            long resequencerCounter, IActorRef writeJournal)
        {
            // there should be no circumstances under which `writeResult` can be `null`
            if (results != null && results.Count != atomicWriteCount)
                throw new IllegalStateException($"AsyncWriteMessages return invalid number or results. " +
                                                $"Expected [{atomicWriteCount}], but got [{results.Count}].");

            resequencer.Tell(new Desequenced(WriteMessagesSuccessful.Instance, resequencerCounter, writeMessage.PersistentActor, writeJournal), writeJournal);
            Resequence((x, exception) => exception == null
                ? new WriteMessageSuccess(x, writeMessage.ActorInstanceId)
                : new WriteMessageRejected(x, exception, writeMessage.ActorInstanceId), results, resequencerCounter, writeMessage, resequencer, writeJournal);
        }
        
        private static void Resequence(Func<IPersistentRepresentation, Exception, object> mapper,
            IImmutableList<Exception> results, long resequencerCounter, WriteMessages msg, IActorRef resequencer, IActorRef writeJournal)
        {
            var i = 0;
            using var enumerator = results?.GetEnumerator();
            foreach (var resequencable in msg.Messages)
            {
                if (resequencable is AtomicWrite aw)
                {
                    Exception exception = null;
                    if (enumerator != null)
                    {
                        enumerator.MoveNext();
                        exception = enumerator.Current;
                    }

                    foreach (var p in (IEnumerable<IPersistentRepresentation>)aw.Payload)
                    {
                        resequencer.Tell(new Desequenced(mapper(p, exception), resequencerCounter + i + 1, msg.PersistentActor, p.Sender), writeJournal);
                        i++;
                    }
                }
                else
                {
                    var loopMsg = new LoopMessageSuccess(resequencable.Payload, msg.ActorInstanceId);
                    resequencer.Tell(new Desequenced(loopMsg, resequencerCounter + i + 1, msg.PersistentActor, resequencable.Sender), writeJournal);
                    i++;
                }
            }
        }

        /// <summary>
        /// INTERNAL API.
        ///
        /// Wraps a journal write reply together with the sequence number used to restore the
        /// original write order before it is delivered to the persistent actor.
        ///
        /// This message only ever travels from a journal to its own <see cref="Resequencer"/> child
        /// actor on the same node, so it never needs to be serialized. Implementing
        /// <see cref="INoSerializationVerificationNeeded"/> keeps <c>akka.actor.serialize-messages = on</c>
        /// from round-tripping the wrapped reply - and the event payload it carries - through the
        /// <c>System.Object</c> fallback serializer, which would hand the persist callback a
        /// deserialized copy of the event instead of the original instance.
        /// </summary>
        internal sealed class Desequenced : INoSerializationVerificationNeeded
        {
            public Desequenced(object message, long sequenceNr, IActorRef target, IActorRef sender)
            {
                Message = message;
                SequenceNr = sequenceNr;
                Target = target;
                Sender = sender;
            }

            public object Message { get; }

            public long SequenceNr { get; }

            public IActorRef Target { get; }

            public IActorRef Sender { get; }
        }

        internal class Resequencer : ActorBase
        {
            private readonly IDictionary<long, Desequenced> _delayed = new Dictionary<long, Desequenced>();
            private long _delivered = 0L;

            protected override bool Receive(object message)
            {
                Desequenced d;
                if ((d = message as Desequenced) != null)
                {
                    do
                    {
                        d = Resequence(d);
                    } while (d != null);
                    return true;
                }
                return false;
            }

            private Desequenced Resequence(Desequenced desequenced)
            {
                if (desequenced.SequenceNr == _delivered + 1)
                {
                    _delivered = desequenced.SequenceNr;
                    desequenced.Target.Tell(desequenced.Message, desequenced.Sender);
                }
                else
                {
                    _delayed.Add(desequenced.SequenceNr, desequenced);
                }

                var delivered = _delivered + 1;
                if (_delayed.TryGetValue(delivered, out var d))
                {
                    _delayed.Remove(delivered);
                    return d;
                }

                return null;
            }
        }
    }
}
