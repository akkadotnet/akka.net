//-----------------------------------------------------------------------
// <copyright file="Hub.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Annotations;
using Akka.Streams.Stage;
using Akka.Util;
using Akka.Util.Internal;
using Debug = System.Diagnostics.Debug;

namespace Akka.Streams.Dsl
{
    /// <summary>
    /// A MergeHub is a special streaming hub that is able to collect streamed elements from a dynamic set of
    /// producers. It consists of two parts, a <see cref="Source{TOut,TMat}"/> and a <see cref="Sink{TIn,TMat}"/>. The <see cref="Source{TOut,TMat}"/> streams the element to a consumer from
    /// its merged inputs. Once the consumer has been materialized, the <see cref="Source{TOut,TMat}"/> returns a materialized value which is
    /// the corresponding <see cref="Sink{TIn,TMat}"/>. This <see cref="Sink{TIn,TMat}"/> can then be materialized arbitrary many times, where each of the new
    /// materializations will feed its consumed elements to the original <see cref="Source{TOut,TMat}"/>.
    /// </summary>
    public static class MergeHub
    {
        /// <summary>
        /// Internal signal used by MergeHub to tell a producer that the hub is closed.
        /// </summary>
        internal const int Cancel = -1;

        /// <summary>
        /// Creates a <see cref="Source{TOut,TMat}"/> that emits elements merged from a dynamic set of producers. After the <see cref="Source{TOut,TMat}"/> returned
        /// by this method is materialized, it returns a <see cref="Sink{TIn,TMat}"/> as a materialized value. This <see cref="Sink{TIn,TMat}"/> can be materialized
        /// arbitrary many times and each of the materializations will feed the elements into the original <see cref="Source{TOut,TMat}"/>.
        ///
        /// Every new materialization of the <see cref="Source{TOut,TMat}"/> results in a new, independent hub, which materializes to its own
        /// <see cref="Sink{TIn,TMat}"/> for feeding that materialization.
        ///
        /// If one of the inputs fails the <see cref="Sink{TIn,TMat}"/>, the <see cref="Source{TOut,TMat}"/> is failed in turn (possibly jumping over already buffered
        /// elements). Completed <see cref="Sink{TIn,TMat}"/>s are simply removed. Once the <see cref="Source{TOut,TMat}"/> is cancelled, the Hub is considered closed
        /// and any new producers using the <see cref="Sink{TIn,TMat}"/> will be cancelled.
        /// </summary>
        /// <typeparam name="T">The type of elements merged by the hub.</typeparam>
        /// <param name="perProducerBufferSize">Buffer space used per producer. Default value is 16.</param>
        /// <returns>A source that emits merged elements and materializes to a sink for adding producers.</returns>
        public static Source<T, Sink<T, NotUsed>> Source<T>(int perProducerBufferSize)
            => Dsl.Source.FromGraph(new MergeHub<T>(perProducerBufferSize));

        ///<summary>
        /// Creates a <see cref="Source{TOut,TMat}"/> that emits elements merged from a dynamic set of producers. After the <see cref="Source{TOut,TMat}"/> returned
        /// by this method is materialized, it returns a <see cref="Sink{TIn,TMat}"/> as a materialized value. This <see cref="Sink{TIn,TMat}"/> can be materialized
        /// arbitrary many times and each of the materializations will feed the elements into the original <see cref="Source{TOut,TMat}"/>.
        ///
        /// Every new materialization of the <see cref="Source{TOut,TMat}"/> results in a new, independent hub, which materializes to its own
        /// <see cref="Sink{TIn,TMat}"/> for feeding that materialization.
        ///
        /// If one of the inputs fails the <see cref="Sink{TIn,TMat}"/>, the <see cref="Source{TOut,TMat}"/> is failed in turn (possibly jumping over already buffered
        /// elements). Completed <see cref="Sink{TIn,TMat}"/>s are simply removed. Once the <see cref="Source{TOut,TMat}"/> is cancelled, the Hub is considered closed
        /// and any new producers using the <see cref="Sink{TIn,TMat}"/> will be cancelled.
        /// </summary>
        /// <typeparam name="T">The type of elements merged by the hub.</typeparam>
        /// <returns>A source that emits merged elements and materializes to a sink for adding producers, using a per-producer buffer size of 16.</returns>
        public static Source<T, Sink<T, NotUsed>> Source<T>() => Source<T>(16);

        /// <summary>
        /// Wraps a failure from one of the MergeHub producer sinks.
        /// </summary>
        public sealed class ProducerFailed : Exception
        {
            /// <summary>
            /// Initializes a new instance of the <see cref="ProducerFailed"/> class.
            /// </summary>
            /// <param name="message">The error message that explains the reason for the exception.</param>
            /// <param name="cause">The exception that is the cause of the current exception.</param>
            public ProducerFailed(string message, Exception cause) : base(message, cause)
            {

            }
        }
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="T">The type of element emitted by the MergeHub</typeparam>
    internal sealed class MergeHub<T> : GraphStageWithMaterializedValue<SourceShape<T>, Sink<T, NotUsed>>
    {
        #region Internal classes

        private interface IEvent
        {
            long Id { get; }
        }

        private sealed class Element : IEvent
        {
            public Element(long id, T value)
            {
                Id = id;
                Value = value;
            }

            public long Id { get; }

            public T Value { get; }
        }

        private sealed class Register : IEvent
        {
            public Register(long id, Action<long> demandCallback)
            {
                Id = id;
                DemandCallback = demandCallback;
            }

            public long Id { get; }

            public Action<long> DemandCallback { get; }
        }

        private sealed class Deregister : IEvent
        {
            public Deregister(long id)
            {
                Id = id;
            }

            public long Id { get; }
        }

        private sealed class InputState
        {
            private readonly long _demandThreshold;
            private readonly Action<long> _signalDemand;
            private long _untilNextDemandSignal;

            public InputState(Action<long> signalDemand, long demandThreshold)
            {
                _demandThreshold = demandThreshold;
                _signalDemand = signalDemand;
                _untilNextDemandSignal = demandThreshold;
            }

            public void OnElement()
            {
                _untilNextDemandSignal--;
                if (_untilNextDemandSignal == 0)
                {
                    _untilNextDemandSignal = _demandThreshold;
                    _signalDemand(_demandThreshold);
                }
            }

            public void Close() => _signalDemand(MergeHub.Cancel);
        }

        #endregion

        #region Logic

        private sealed class HubLogic : OutGraphStageLogic
        {
            /// <summary>
            /// Basically all merged messages are shared in this queue. Individual buffer sizes are enforced by tracking
            /// demand per producer in the 'demands' Map. One twist here is that the same queue contains control messages,
            /// too. Since the queue is read only if the output port has been pulled, downstream backpressure can delay
            /// processing of control messages. This causes no issues though, see the explanation in 'tryProcessNext'.
            /// </summary>
            private readonly ConcurrentQueue<IEvent> _queue = new();

            private readonly MergeHub<T> _stage;
            private readonly AtomicCounterLong _producerCount;
            private readonly Dictionary<long, InputState> _demands = new();
            private Action _wakeupCallback;
            // volatile also publishes _wakeupCallback to producers that see _needWakeup == true
            private volatile bool _needWakeup;
            private volatile bool _shuttingDown;

            public HubLogic(MergeHub<T> stage, AtomicCounterLong producerCount) : base(stage.Shape)
            {
                _stage = stage;
                _producerCount = producerCount;
                SetHandler(stage.Out, this);
            }

            public override void PreStart() => _wakeupCallback = GetAsyncCallback(() =>
            {
                // We are only allowed to dequeue if we are not backpressured. See comment in tryProcessNext() for details.
                if (IsAvailable(_stage.Out))
                    TryProcessNext(true);
            });

            public override void PostStop()
            {
                // First announce that we are shutting down. This will notify late-comers to not even put anything in the queue
                _shuttingDown = true;
                // Full fence: see the comment in TryProcessNext. Producers check the flag after they enqueue.
                Interlocked.MemoryBarrier();

                // Anybody that missed the announcement needs to be notified.
                while (_queue.TryDequeue(out var e))
                {
                    var register = e as Register;
                    register?.DemandCallback(MergeHub.Cancel);
                }

                // Kill everyone else
                _demands.Values.ForEach(v => v.Close());
            }

            private bool OnEvent(IEvent e)
            {
                if (e is Element element)
                {
                    _demands[element.Id].OnElement();
                    Push(_stage.Out, element.Value);
                    return false;
                }

                if (e is Register register)
                {
                    _demands.Add(register.Id, new InputState(register.DemandCallback, _stage.DemandThreshold));
                    return true;
                }

                // only Deregister left, no need for a cast.
                _demands.Remove(e.Id);
                return true;
            }

            public override void OnPull() => TryProcessNext(true);

            private void TryProcessNext(bool firstAttempt)
            {
                while (true)
                {
                    // That we dequeue elements from the queue when there is demand means that Register and Deregister messages
                    // might be delayed for arbitrary long. This is not a problem as Register is only interesting if it is followed
                    // by actual elements, which would be delayed anyway by the backpressure.
                    // Unregister is only used to keep the map growing too large, but otherwise it is not critical to process it
                    // timely. In fact, the only way the map could keep growing would mean that we dequeue Registers from the
                    // queue, but then we will eventually reach the Deregister message, too.
                    if (_queue.TryDequeue(out var nextElement))
                    {
                        _needWakeup = false;
                        if (OnEvent(nextElement))
                        {
                            firstAttempt = true;
                            continue;
                        }
                    }
                    else
                    {
                        // additional poll to grab any elements that might missed the needWakeup
                        // and have been enqueued just after it
                        _needWakeup = true;
                        if (firstAttempt)
                        {
                            // Full fence so the store above can't be reordered after the re-poll. C# volatile
                            // doesn't prevent that (JVM @volatile does); the proof in Enqueue relies on it.
                            Interlocked.MemoryBarrier();
                            firstAttempt = false;
                            continue;
                        }
                    }
                    break;
                }
            }

            /// <summary>
            /// External API
            /// </summary>
            public void Enqueue(IEvent ev)
            {
                _queue.Enqueue(ev);

                // Simple volatile var is enough, there is no need for a CAS here. The first important thing to note
                // that we don't care about double-wakeups. Since the "wakeup" is actually handled by an actor message
                // (AsyncCallback) we don't need to handle this case, a double-wakeup will be idempotent (only wasting some cycles).
                //
                // The only case that we care about is a missed wakeup. The characteristics of a missed wakeup are the following:
                //  (1) there is at least one message in the queue
                //  (2) the consumer is not running right now
                //  (3) no wakeupCallbacks are pending
                //  (4) all producers exited this method
                //
                // From the above we can deduce that
                //  (5) needWakeup = true at some point in time. This is implied by (1) and (2) and the
                //      'tryProcessNext' method
                //  (6) There must have been one producer that observed needWakeup = false. This follows from (4) and (3)
                //      and the implementation of this method. In addition, this producer arrived after needWakeup = true,
                //      since before that, every queued elements have been consumed.
                //  (7) There have been at least one producer that observed needWakeup = true and enqueued an element and
                //      a wakeup signal. This follows from (5) and (6), and the fact that either this method sets
                //      needWakeup = false, or the 'tryProcessNext' method, i.e. a wakeup must happened since (5)
                //  (8) If there were multiple producers satisfying (6) take the last one. Due to (6), (3) and (4) we know
                //      there cannot be a wakeup pending, and we just enqueued an element, so (1) holds. Since we are the last
                //      one, (2) must be true or there is no lost wakeup. However, due to (7) we know there was at least one
                //      wakeup (otherwise needWakeup = true). Now, if the consumer is still running (2) is violated,
                //      if not running then needWakeup = false is violated (which comes from (6)). No matter what,
                //      contradiction. QED.
                //
                // The proof assumes sequentially consistent accesses (JVM @volatile). In .NET that takes the full fence
                // in TryProcessNext; on this side the CAS inside _queue.Enqueue already acts as one.

                if (_needWakeup)
                {
                    _needWakeup = false;
                    _wakeupCallback();
                }
            }

            public bool IsShuttingDown => _shuttingDown;
        }

        #endregion

        #region Sink

        private sealed class HubSink : GraphStage<SinkShape<T>>
        {
            #region Logic

            private sealed class SinkLogic : InGraphStageLogic
            {
                private readonly HubSink _stage;
                private readonly HubLogic _logic;
                private readonly long _id;
                private long _demand;

                public SinkLogic(HubSink stage) : base(stage.Shape)
                {
                    _stage = stage;
                    _logic = stage._logic;
                    _id = stage._idCounter.GetAndIncrement();

                    // Start from non-zero demand to avoid initial delays.
                    // The HUB will expect this behavior.
                    _demand = stage._hub._perProducerBufferSize;

                    SetHandler(stage.In, this);
                }

                public override void PreStart()
                {
                    if (!_logic.IsShuttingDown)
                    {
                        _logic.Enqueue(new Register(_id, GetAsyncCallback<long>(OnDemand)));

                        // At this point, we could be in the unfortunate situation that:
                        // - we missed the shutdown announcement and entered this arm of the if statement
                        // - *before* we enqueued our Register event, the Hub already finished looking at the queue
                        //   and is now dead, so we are never notified again.
                        // To safeguard against this, we MUST check the announcement again. This is enough:
                        // if the Hub is no longer looking at the queue, then it must be that isShuttingDown must be already true.
                        if (!_logic.IsShuttingDown)
                            PullWithDemand();
                        else
                            CompleteStage();
                    }
                    else
                        CompleteStage();
                }

                public override void PostStop()
                {
                    // Unlike in the case of preStart, we don't care about the Hub no longer looking at the queue.
                    if (!_logic.IsShuttingDown)
                        _logic.Enqueue(new Deregister(_id));
                }

                public override void OnPush()
                {
                    _logic.Enqueue(new Element(_id, Grab(_stage.In)));
                    if (_demand > 0)
                        PullWithDemand();
                }

                private void PullWithDemand()
                {
                    _demand--;
                    Pull(_stage.In);
                }

                // Make some noise
                public override void OnUpstreamFailure(Exception e)
                {
                    if(e is Implementation.NormalShutdownException)
                        CompleteStage();
                    else
                        throw new MergeHub.ProducerFailed(
                            "Upstream producer failed with exception, removing from MergeHub now", e);
                }

                private void OnDemand(long moreDemand)
                {
                    if (moreDemand == MergeHub.Cancel)
                        CompleteStage();
                    else
                    {
                        _demand += moreDemand;
                        if (!HasBeenPulled(_stage.In))
                            PullWithDemand();
                    }
                }
            }

            #endregion

            private readonly MergeHub<T> _hub;
            private readonly AtomicCounterLong _idCounter;
            private readonly HubLogic _logic;

            public HubSink(MergeHub<T> hub, AtomicCounterLong idCounter, HubLogic logic)
            {
                _hub = hub;
                _idCounter = idCounter;
                _logic = logic;
                Shape = new SinkShape<T>(In);
            }

            private Inlet<T> In { get; } = new("MergeHub.in");

            public override SinkShape<T> Shape { get; }

            protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new SinkLogic(this);
        }

        #endregion

        private readonly int _perProducerBufferSize;

        /// <summary>
        /// Creates a merge hub with a bounded buffer for each producer.
        /// </summary>
        /// <param name="perProducerBufferSize">The initial demand and buffer capacity allocated to each producer. The hub replenishes demand in increments of half this value, rounded up.</param>
        /// <exception cref="ArgumentOutOfRangeException">
        /// This exception is thrown when the specified <paramref name="perProducerBufferSize"/>is less than or equal to zero.
        /// </exception>
        public MergeHub(int perProducerBufferSize)
        {
            if (perProducerBufferSize <= 0)
                throw new ArgumentOutOfRangeException(nameof(perProducerBufferSize), perProducerBufferSize, "Buffer size must be positive");
            
            _perProducerBufferSize = perProducerBufferSize;
            DemandThreshold = perProducerBufferSize / 2 + perProducerBufferSize % 2;
            Shape = new SourceShape<T>(Out);
        }

        /// <summary>
        /// Half of buffer size, rounded up
        /// </summary>
        private int DemandThreshold { get; }

        /// <summary>
        /// The output port that emits elements from registered producers.
        /// </summary>
        public Outlet<T> Out { get; } = new("MergeHub.out");

        /// <summary>
        /// The source port of this merge hub.
        /// </summary>
        public override SourceShape<T> Shape { get; }

        /// <summary>
        /// Creates the hub logic and its materialized producer sink.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited from the enclosing graph.</param>
        /// <returns>The hub logic and a sink that registers producers with this hub.</returns>
        public override ILogicAndMaterializedValue<Sink<T, NotUsed>> CreateLogicAndMaterializedValue(Attributes inheritedAttributes)
        {
            var idCounter = new AtomicCounterLong();
            var logic = new HubLogic(this, idCounter);
            var sink = new HubSink(this, idCounter, logic);
            return new LogicAndMaterializedValue<Sink<T, NotUsed>>(logic, Sink.FromGraph(sink));
        }
    }

    /// <summary>
    /// A BroadcastHub is a special streaming hub that is able to broadcast streamed elements to a dynamic set of consumers.
    /// It consists of two parts, a <see cref="Sink{TIn,TMat}"/> and a <see cref="Source{TOut,TMat}"/>. The <see cref="Sink{TIn,TMat}"/> broadcasts elements from a producer to the
    /// actually live consumers it has. Once the producer has been materialized, the <see cref="Sink{TIn,TMat}"/> it feeds into returns a
    /// materialized value which is the corresponding <see cref="Source{TOut,TMat}"/>. This <see cref="Source{TOut,TMat}"/> can be materialized arbitrary many times,
    /// where each of the new materializations will receive their elements from the original <see cref="Sink{TIn,TMat}"/>.
    /// </summary>
    public class BroadcastHub
    {
        /// <summary>
        /// Creates a <see cref="Sink{TIn,TMat}"/> that receives elements from its upstream producer and broadcasts them to a dynamic set
        /// of consumers. After the <see cref="Sink{TIn,TMat}"/> returned by this method is materialized, it returns a <see cref="Source{TOut,TMat}"/> as materialized
        /// value. This <see cref="Source{TOut,TMat}"/> can be materialized arbitrary many times and each materialization will receive the
        /// broadcast elements from the original <see cref="Sink{TIn,TMat}"/>.
        ///
        /// Every new materialization of the <see cref="Sink{TIn,TMat}"/> results in a new, independent hub, which materializes to its own
        /// <see cref="Source{TOut,TMat}"/> for consuming the <see cref="Sink{TIn,TMat}"/> of that materialization.
        ///
        /// BroadcastHub fans every element out to every consumer; for keyed routing where each element goes to a single consumer, use <see cref="PartitionHub"/>.
        ///
        /// If the original <see cref="Sink{TIn,TMat}"/> is failed, then the failure is immediately propagated to all of its materialized
        /// <see cref="Source{TOut,TMat}"/>s (possibly jumping over already buffered elements). If the original <see cref="Sink{TIn,TMat}"/> is completed, then
        /// all corresponding <see cref="Source{TOut,TMat}"/>s are completed. Both failure and normal completion is "remembered" and later
        /// materializations of the <see cref="Source{TOut,TMat}"/> will see the same (failure or completion) state. <see cref="Source{TOut,TMat}"/>s that are
        /// cancelled are simply removed from the dynamic set of consumers.
        /// </summary>
        /// <typeparam name="T">The type of elements broadcast to consumers.</typeparam>
        /// <param name="bufferSize">
        /// Buffer size used by the producer. Gives an upper bound on how "far" from each other two
        /// concurrent consumers can be in terms of element. If this buffer is full, the producer
        /// is backpressured. Must be a power of two and less than 4096.
        /// </param>
        /// <returns>A sink that broadcasts incoming elements and materializes to a source for adding consumers.</returns>
        public static Sink<T, Source<T, NotUsed>> Sink<T>(int bufferSize)
            => Dsl.Sink.FromGraph(new BroadcastHub<T>(bufferSize));

        /// <summary>
        /// Creates a <see cref="Sink{TIn,TMat}"/> that receives elements from its upstream producer and broadcasts them to a dynamic set
        /// of consumers. After the <see cref="Sink{TIn,TMat}"/> returned by this method is materialized, it returns a <see cref="Source{TOut,TMat}"/> as materialized
        /// value. This <see cref="Source{TOut,TMat}"/> can be materialized arbitrary many times and each materialization will receive the
        /// broadcast elements from the original <see cref="Sink{TIn,TMat}"/>.
        ///
        /// Every new materialization of the <see cref="Sink{TIn,TMat}"/> results in a new, independent hub, which materializes to its own
        /// <see cref="Source{TOut,TMat}"/> for consuming the <see cref="Sink{TIn,TMat}"/> of that materialization.
        ///
        /// BroadcastHub fans every element out to every consumer; for keyed routing where each element goes to a single consumer, use <see cref="PartitionHub"/>.
        ///
        /// If the original <see cref="Sink{TIn,TMat}"/> is failed, then the failure is immediately propagated to all of its materialized
        /// <see cref="Source{TOut,TMat}"/>s (possibly jumping over already buffered elements). If the original <see cref="Sink{TIn,TMat}"/> is completed, then
        /// all corresponding <see cref="Source{TOut,TMat}"/>s are completed. Both failure and normal completion is "remembered" and later
        /// materializations of the <see cref="Source{TOut,TMat}"/> will see the same (failure or completion) state. <see cref="Source{TOut,TMat}"/>s that are
        /// cancelled are simply removed from the dynamic set of consumers.
        /// </summary>
        /// <typeparam name="T">The type of elements that flow through the hub</typeparam>
        /// <param name="startAfterNrOfConsumers">
        /// Elements are buffered until this number of consumers have been connected.
        /// This is only used initially when the operator is starting up, i.e. it is not honored when consumers have
        /// been removed (canceled).
        /// </param>
        /// <param name="bufferSize">
        /// Buffer size used by the producer. Gives an upper bound on how "far" from each other two
        /// concurrent consumers can be in terms of element. If this buffer is full, the producer
        /// is backpressured. Must be a power of two and less than 4096.
        /// </param>
        /// <returns>A sink that can be used to broadcast elements to multiple consumers</returns>
        public static Sink<T, Source<T, NotUsed>> Sink<T>(int startAfterNrOfConsumers, int bufferSize)
            => Dsl.Sink.FromGraph(new BroadcastHub<T>(startAfterNrOfConsumers, bufferSize));

        /// <summary>
        /// Creates a <see cref="Sink{TIn,TMat}"/> that receives elements from its upstream producer and broadcasts them to a dynamic set
        /// of consumers. After the <see cref="Sink{TIn,TMat}"/> returned by this method is materialized, it returns a <see cref="Source{TOut,TMat}"/> as materialized
        /// value. This <see cref="Source{TOut,TMat}"/> can be materialized arbitrary many times and each materialization will receive the
        /// broadcast elements from the original <see cref="Sink{TIn,TMat}"/>.
        ///
        /// Every new materialization of the <see cref="Sink{TIn,TMat}"/> results in a new, independent hub, which materializes to its own
        /// <see cref="Source{TOut,TMat}"/> for consuming the <see cref="Sink{TIn,TMat}"/> of that materialization.
        ///
        /// If the original <see cref="Sink{TIn,TMat}"/> is failed, then the failure is immediately propagated to all of its materialized
        /// <see cref="Source{TOut,TMat}"/>s (possibly jumping over already buffered elements). If the original <see cref="Sink{TIn,TMat}"/> is completed, then
        /// all corresponding <see cref="Source{TOut,TMat}"/>s are completed. Both failure and normal completion is "remembered" and later
        /// materializations of the <see cref="Source{TOut,TMat}"/> will see the same (failure or completion) state. <see cref="Source{TOut,TMat}"/>s that are
        /// cancelled are simply removed from the dynamic set of consumers.
        /// </summary>
        /// <typeparam name="T">The type of elements broadcast to consumers.</typeparam>
        /// <returns>A sink that broadcasts incoming elements and materializes to a source for adding consumers, using a buffer size of 256.</returns>
        public static Sink<T, Source<T, NotUsed>> Sink<T>() => Sink<T>(256);
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    internal sealed class BroadcastHub<T> : GraphStageWithMaterializedValue<SinkShape<T>, Source<T, NotUsed>>
    {
        #region internal classes

        private interface IHubEvent { }

        private sealed class RegistrationPending : IHubEvent
        {
            public static RegistrationPending Instance { get; } = new();

            private RegistrationPending()
            {
            }
        }

        private sealed record UnRegister(long Id, int PreviousOffset, int FinalOffset) : IHubEvent;

        private sealed record Advanced(long Id, int PreviousOffset) : IHubEvent;

        private sealed record NeedWakeup(long Id, int PreviousOffset, int CurrentOffset) : IHubEvent;

        private sealed record Consumer(long Id, IAsyncCallback<IConsumerEvent> Callback);


        private sealed class Completed
        {
            public static Completed Instance { get; } = new();

            private Completed()
            {
            }
        }


        private interface IHubState { }

        private sealed record Open(Task<Action<IHubEvent>> CallbackTask, ImmutableList<Consumer> Registrations) : IHubState;

        private sealed record Closed(Exception? Failure = null) : IHubState;


        private interface IConsumerEvent { }

        private sealed class Wakeup : IConsumerEvent
        {
            public static Wakeup Instance { get; } = new();

            private Wakeup()
            {
            }
        }

        private sealed record HubCompleted(Exception? Failure = null) : IConsumerEvent;

        private sealed record Initialize(int Offset) : IConsumerEvent;

        #endregion

        #region Logic 

        private sealed class HubLogic : InGraphStageLogic
        {
            private readonly BroadcastHub<T> _stage;

            private readonly TaskCompletionSource<Action<IHubEvent>> _callbackCompletion = new();

            private readonly Open _noRegistrationState;
            internal readonly AtomicReference<IHubState> State;

            // Start from values that will almost immediately overflow.This has no effect on performance, any starting
            // number will do, however, this protects from regressions as these values *almost surely* overflow and fail
            // tests if someone makes a mistake.
            // _tail is read by consumer stages running on other threads (see Poll): it is only ever written by the
            // hub with release semantics (after the queue slot) and read by consumers with acquire semantics, so a
            // consumer that observes a new tail is guaranteed to also observe the element stored in that slot.
            private int _tail = int.MaxValue;
            private int _head = int.MaxValue;

            // An Array with a published tail ("latest message") and a privately maintained head ("earliest buffered message").
            // Elements are published by simply putting them into the array and bumping the tail. If necessary, certain
            // consumers are sent a wakeup message through an AsyncCallback.
            private readonly object[] _queue;

            // This is basically a classic Bucket Queue: https://en.wikipedia.org/wiki/Bucket_queue
            // (in fact, this is the variant described in the Optimizations section, where the given set
            // of priorities always fall to a range
            //
            // This wheel tracks the position of Consumers relative to the slowest ones. Every slot
            // contains Consumers known at that location, keyed by consumer ID.
            // Consumers from time to time send Advance messages to indicate that they have progressed
            // by reading from the broadcast queue. Consumers that are blocked (due to reaching tail) request
            // a wakeup and update their position at the same time.
            private readonly Dictionary<long, Consumer>[] _consumerWheel;

            private int _activeConsumer;
            private bool _initialized;
            private Exception _failure;
            private bool _completedNormally;

            public HubLogic(BroadcastHub<T> stage) : base(stage.Shape)
            {
                _stage = stage;
                _noRegistrationState = new Open(_callbackCompletion.Task, ImmutableList<Consumer>.Empty);
                State = new AtomicReference<IHubState>(_noRegistrationState);
                _queue = new object[stage._bufferSize];
                _consumerWheel = new Dictionary<long, Consumer>[stage._bufferSize * 2];

                SetHandler(stage.In, this);
            }

            public override void PreStart()
            {
                SetKeepGoing(true);
                _callbackCompletion.SetResult(GetAsyncCallback<IHubEvent>(OnEvent));

                // Only start pulling immediately if we don't need to wait for consumers
                if (_stage._startAfterNrOfConsumers == 0)
                {
                    _initialized = true;
                    Pull(_stage.In);
                }
            }

            private void TryPull()
            {
                if (_initialized && !IsClosed(_stage.In) && !HasBeenPulled(_stage.In) && !IsFull)
                    Pull(_stage.In);
            }

            public override void OnUpstreamFinish()
            {
                // Cannot complete immediately if there is no space in the queue to put the completion marker
                if (!IsFull)
                    Complete();
            }

            public override void OnPush()
            {
                Publish(Grab(_stage.In));
                TryPull();
            }

            private void OnEvent(IHubEvent hubEvent)
            {
                switch (hubEvent)
                {
                    case RegistrationPending:
                    {
                        var open = (Open)State.GetAndSet(_noRegistrationState);
                        foreach (var consumer in open.Registrations)
                        {
                            var startFrom = _head;
                            _activeConsumer++;
                            AddConsumer(consumer, startFrom);

                            _ = ProcessConsumerRegistration();
                            continue;

                            async Task ProcessConsumerRegistration()
                            {
                                // in case the consumer is already stopped we need to undo registration
                                try
                                {
                                    await consumer.Callback.InvokeWithFeedback(new Initialize(startFrom));
                                }
                                catch (StreamDetachedException) // stopped
                                {
                                    try
                                    {
                                        // Make sure that the task completed successfully
                                        var result = await _callbackCompletion.Task;
                                        result(new UnRegister(consumer.Id, startFrom, startFrom));
                                    }
                                    catch
                                    {
                                        // no-op
                                    }
                                }
                            }
                        }

                        // Check if we've reached the consumer threshold to start pulling
                        if (_activeConsumer >= _stage._startAfterNrOfConsumers)
                            _initialized = true;

                        TryPull();
                        return;
                    }
                    case UnRegister unregister:
                    {
                        if(FindAndRemoveConsumer(unregister.Id, unregister.PreviousOffset) is not null)
                            _activeConsumer--;
                        
                        if (_activeConsumer == 0)
                        {
                            if (IsClosed(_stage.In))
                                CompleteHub();
                            else if (_head != unregister.FinalOffset)
                            {
                                // If our final consumer goes away, we roll forward the buffer so a subsequent consumer does not
                                // see the already consumed elements. This feature is quite handy.

                                while (_head != unregister.FinalOffset)
                                {
                                    _queue[_head & _stage._mask] = null;
                                    _head++;
                                }

                                _head = unregister.FinalOffset;
                                TryPull();
                            }
                        }
                        else
                            CheckUnblock(unregister.PreviousOffset);
                        return;
                    }
                    case Advanced advance:
                    {
                        var newOffset = advance.PreviousOffset + _stage._demandThreshold;
                        // Move the consumer from its last known offset to its new one. Check if we are unblocked.
                        var consumer = FindAndRemoveConsumer(advance.Id, advance.PreviousOffset);
                        if (consumer is null)
                        {
                            Debug.Assert(
                                false,
                                "BroadcastHub consumer was not found at its previous offset during an Advanced event.");
                            return;
                        }

                        AddConsumer(consumer, newOffset);
                        CheckUnblock(advance.PreviousOffset);
                        return;
                    }
                    case NeedWakeup wakeup:
                    {
                        // Move the consumer from its last known offset to its new one. Check if we are unblocked.
                        var consumer = FindAndRemoveConsumer(wakeup.Id, wakeup.PreviousOffset);
                        if (consumer is null)
                        {
                            Debug.Assert(
                                false,
                                "BroadcastHub consumer was not found at its previous offset during a NeedWakeup event.");
                            return;
                        }

                        AddConsumer(consumer, wakeup.CurrentOffset);

                        // Also check if the consumer is now unblocked since we published an element since it went asleep.
                        if (wakeup.CurrentOffset != _tail)
                            consumer.Callback.Invoke(Wakeup.Instance);
                        CheckUnblock(wakeup.PreviousOffset);
                        return;
                    }
                }
            }

            // Producer API
            // We are full if the distance between the slowest (known) consumer and the fastest (known) consumer is
            // the buffer size. We must wait until the slowest either advances, or cancels.
            private bool IsFull => _tail - _head == _stage._bufferSize;

            public override void OnUpstreamFailure(Exception e)
            {
                // consumers are notified (and the tombstone is set) in PostStop
                _failure = e;
                FailStage(e);
            }

            /// <summary>
            /// This method removes a consumer with a given ID from the known offset and returns it.
            /// NB: You cannot remove a consumer without knowing its last offset! Consumers on the Source side always must
            /// track this so this can be a fast operation.
            /// </summary>
            private Consumer FindAndRemoveConsumer(long id, int offset)
            {
                // TODO: Try to eliminate modulo division somehow...
                var wheelSlot = offset & _stage._wheelMask;
                var consumerInSlot = _consumerWheel[wheelSlot];
                if (consumerInSlot is null)
                    return null;

                if (!consumerInSlot.Remove(id, out var removedConsumer))
                    return null;

                if (consumerInSlot.Count == 0)
                    _consumerWheel[wheelSlot] = null;

                return removedConsumer;
            }

            /// <summary>
            /// After removing a Consumer from a wheel slot (because it cancelled, or we moved it because it advanced)
            /// we need to check if it was blocking us from advancing (being the slowest)
            /// </summary>
            private void CheckUnblock(int offsetOfConsumerRemoved)
            {
                if (UnblockIfPossible(offsetOfConsumerRemoved))
                {
                    if (IsClosed(_stage.In))
                        Complete();
                    else
                        TryPull();
                }
            }

            private bool UnblockIfPossible(int offsetOfConsumerRemoved)
            {
                var unblocked = false;

                if (offsetOfConsumerRemoved == _head)
                {
                    // Try to advance along the wheel. We can skip any wheel slots which have no waiting Consumers, until
                    // we either find a nonempty one, or we reached the end of the buffer.
                    while (IsConsumerWheelSlotEmpty(_head & _stage._wheelMask) && _head != _tail)
                    {
                        _queue[_head & _stage._mask] = null;
                        _head++;
                        unblocked = true;
                    }
                }

                return unblocked;
            }

            private void AddConsumer(Consumer consumer, int offset)
            {
                var slot = offset & _stage._wheelMask;
                var consumers = _consumerWheel[slot];
                if (consumers is null)
                    _consumerWheel[slot] = consumers = new Dictionary<long, Consumer>();

                Debug.Assert(
                    !consumers.ContainsKey(consumer.Id),
                    "BroadcastHub consumer is already registered in this wheel slot.");
                consumers[consumer.Id] = consumer;
            }

            private bool IsConsumerWheelSlotEmpty(int slot)
            {
                var consumers = _consumerWheel[slot];
                return consumers is null || consumers.Count == 0;
            }

            /// <summary>
            /// Send a wakeup signal to all the Consumers at a certain wheel index. Note, this needs the actual index,
            /// which is offset modulo (bufferSize + 1).
            /// </summary>
            /// <param name="index">The consumer-wheel slot whose waiting consumers should be notified.</param>
            private void WakeupIndex(int index)
            {
                var consumers = _consumerWheel[index];
                if (consumers is null)
                    return;

                // Slot order is not semantically significant: every waiting consumer receives one wakeup.
                // Callback invocation enqueues work onto the consumer stages and does not mutate this wheel
                // synchronously while the dictionary is enumerated.
                foreach (var consumer in consumers.Values)
                    consumer.Callback.Invoke(Wakeup.Instance);
            }

            private void Complete()
            {
                var index = _tail & _stage._mask;
                var wheelSlot = _tail & _stage._wheelMask;
                _queue[index] = Completed.Instance;
                Volatile.Write(ref _tail, _tail + 1);
                WakeupIndex(wheelSlot);
                if (_activeConsumer == 0)
                {
                    // Existing consumers have already consumed all elements and will see completion status in the queue
                    CompleteHub();
                }
            }

            private void CompleteHub()
            {
                _completedNormally = true;
                CompleteStage();
            }

            public override void PostStop()
            {
                var cause = _failure ?? (_completedNormally ? null : new AbruptStageTerminationException(this));
                var terminal = new HubCompleted(cause);
                while (true)
                {
                    // Notify pending consumers and set tombstone
                    if (State.Value is Open open)
                    {
                        if (State.CompareAndSet(open, new Closed(cause)))
                        {
                            foreach (var consumer in open.Registrations)
                                consumer.Callback.Invoke(terminal);
                        }
                        else
                            continue;
                    }
                    // Already closed, ignore
                    break;
                }

                // The hub only completes normally once no consumer is registered anymore, so any consumer still in
                // the wheel here would wait forever: fail it with the upstream failure, or with an abrupt
                // termination if the hub was torn down for another reason.
                // Slot order is not semantically significant: every registered consumer receives the same terminal
                // signal. Callback invocation enqueues work onto the consumer stages and does not mutate this wheel
                // synchronously while the dictionary is enumerated.
                foreach (var slot in _consumerWheel)
                {
                    if (slot is null)
                        continue;

                    foreach (var consumer in slot.Values)
                        consumer.Callback.Invoke(terminal);
                }
            }

            private void Publish(T element)
            {
                var index = _tail & _stage._mask;
                var wheelSlot = _tail & _stage._wheelMask;
                _queue[index] = element;
                // Publish the new tail (release, so the slot write above is visible first) before calling the wakeup
                Volatile.Write(ref _tail, _tail + 1);
                WakeupIndex(wheelSlot);
            }

            /// <summary>
            /// Consumer API
            /// </summary>
            public object Poll(int offset) => offset == Volatile.Read(ref _tail) ? null : _queue[offset & _stage._mask];
        }

        private sealed class HubSourceLogic : GraphStage<SourceShape<T>>
        {
            private readonly BroadcastHub<T> _hub;
            private readonly HubLogic _hubLogic;
            private readonly AtomicCounterLong _counter;

            private sealed class Logic : OutGraphStageLogic
            {
                private readonly HubSourceLogic _stage;
                private readonly long _id;
                private int _untilNextAdvanceSignal;
                private bool _offsetInitialized;
                private Action<IHubEvent> _hubCallback;

                // We need to track our last offset that we published to the Hub. The reason is, that for efficiency reasons,
                // the Hub can only look up and move/remove Consumers with known wheel slots. This means that no extra hash-map
                // is needed, but it also means that we need to keep track of both our current offset, and the last one that
                // we published.
                private int _previousPublishedOffset;
                private int _offset;

                public Logic(HubSourceLogic stage, long id) : base(stage.Shape)
                {
                    _stage = stage;
                    _id = id;
                    _untilNextAdvanceSignal = stage._hub._demandThreshold;

                    SetHandler(stage.Out, this);
                }

                public override void PreStart()
                {
                    var callback = GetTypedAsyncCallback<IConsumerEvent>(OnCommand);

                    /*
                     * Note that there is a potential race here. First we add ourselves to the pending registrations, then
                     * we send RegistrationPending. However, another downstream might have triggered our registration by its
                     * own RegistrationPending message, since we are in the list already.
                     * This means we might receive an onCommand(Initialize(offset)) *before* onHubReady fires so it is important
                     * to only serve elements after both offsetInitialized = true and hubCallback is not null.
                     */
                    while (true)
                    {
                        var state = _stage._hubLogic.State.Value;
                        if (state is Closed closed)
                        {
                            if (closed.Failure != null)
                                FailStage(closed.Failure);
                            else
                                CompleteStage();

                            break;
                        }

                        if (state is Open open)
                        {
                            var newRegistrations = open.Registrations.Insert(0, new Consumer(_id, callback));
                            if (_stage._hubLogic.State.CompareAndSet(state, new Open(open.CallbackTask, newRegistrations)))
                            {
                                var readyCallback = GetAsyncCallback((Action<Result<Action<IHubEvent>>>)OnHubReady);
                                open.CallbackTask.ContinueWith(t => readyCallback(Result.FromTask(t)));
                                break;
                            }

                            continue;
                        }

                        break;
                    }

                    return;

                    void OnHubReady(Result<Action<IHubEvent>> result)
                    {
                        if (result.IsSuccess)
                        {
                            _hubCallback = result.Value;
                            if (IsAvailable(_stage.Out) && _offsetInitialized)
                                OnPull();
                            _hubCallback!(RegistrationPending.Instance);
                        }
                        else
                            FailStage(result.Exception);
                    }
                }

                public override void OnPull()
                {
                    if (_offsetInitialized && _hubCallback != null)
                    {
                        var element = _stage._hubLogic.Poll(_offset);

                        if (element == null)
                        {
                            _hubCallback(new NeedWakeup(_id, _previousPublishedOffset, _offset));
                            _previousPublishedOffset = _offset;
                            _untilNextAdvanceSignal = _stage._hub._demandThreshold;
                        }
                        else if (element == Completed.Instance)
                            CompleteStage();
                        else
                        {
                            Push(_stage.Out, (T)element);
                            _offset++;
                            _untilNextAdvanceSignal--;
                            if (_untilNextAdvanceSignal == 0)
                            {
                                _untilNextAdvanceSignal = _stage._hub._demandThreshold;
                                var previousOffset = _previousPublishedOffset;
                                _previousPublishedOffset += _stage._hub._demandThreshold;
                                _hubCallback(new Advanced(_id, previousOffset));
                            }
                        }
                    }
                }

                public override void PostStop()
                {
                    // If `PostStop` is called before the consumer has processed the `RegistrationPending`'s `Initialize` event,
                    // then the `Initialize` message will fail with a `StreamDetachedException`,
                    // upon which the `RegistrationPending` logic itself unregisters this consumer.
                    // In particular, this client must not send the `UnRegister` event itself because the values in
                    // `_previousPublishedOffset` and `_offset` are wrong.
                    if (_hubCallback != null && _offsetInitialized)
                        _hubCallback.Invoke(new UnRegister(_id, _previousPublishedOffset, _offset));
                }

                private void OnCommand(IConsumerEvent e)
                {
                    if (e is HubCompleted completed)
                    {
                        if (completed.Failure != null)
                            FailStage(completed.Failure);
                        else
                            CompleteStage();
                    }
                    else if (e is Wakeup)
                    {
                        if (IsAvailable(_stage.Out))
                            OnPull();
                    }
                    else
                    {
                        var intialize = (Initialize)e;
                        _offsetInitialized = true;
                        _previousPublishedOffset = intialize.Offset;
                        _offset = intialize.Offset;
                        if (IsAvailable(_stage.Out) && _hubCallback != null)
                            OnPull();
                    }
                }
            }

            public HubSourceLogic(BroadcastHub<T> hub, HubLogic hubLogic, AtomicCounterLong counter)
            {
                _hub = hub;
                _hubLogic = hubLogic;
                _counter = counter;
                Shape = new SourceShape<T>(Out);
            }

            private Outlet<T> Out { get; } = new("HubSourceLogic.out");

            public override SourceShape<T> Shape { get; }

            protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes)
                => new Logic(this, _counter.IncrementAndGet());
        }

        #endregion

        private readonly int _startAfterNrOfConsumers;
        private readonly int _bufferSize;
        private readonly int _mask;
        private readonly int _wheelMask;
        private readonly int _demandThreshold;

        /// <summary>
        /// Creates a new BroadcastHub with the specified buffer size and no consumer threshold.
        /// </summary>
        /// <param name="bufferSize">Buffer size used by the producer. Must be a power of two and less than 4096.</param>
        /// <exception cref="ArgumentException">
        /// This exception is thrown when either the specified <paramref name="bufferSize"/>
        /// is less than or equal to zero, is greater than 4095, or is not a power of two.
        /// </exception>
        public BroadcastHub(int bufferSize) : this(0, bufferSize)
        {
        }

        /// <summary>
        /// Creates a new BroadcastHub with the specified consumer threshold and buffer size.
        /// </summary>
        /// <param name="startAfterNrOfConsumers">
        /// Elements are buffered until this number of consumers have been connected.
        /// This is only used initially when the operator is starting up, i.e. it is not honored when consumers have
        /// been removed (canceled).
        /// </param>
        /// <param name="bufferSize">Buffer size used by the producer. Must be a power of two and less than 4096.</param>
        /// <exception cref="ArgumentException">
        /// This exception is thrown when the specified parameters are invalid.
        /// </exception>
        public BroadcastHub(int startAfterNrOfConsumers, int bufferSize)
        {
            if (startAfterNrOfConsumers < 0)
                throw new ArgumentException("startAfterNrOfConsumers must be >= 0", nameof(startAfterNrOfConsumers));
            if (bufferSize <= 0)
                throw new ArgumentException("Buffer must be positive", nameof(bufferSize));
            if (bufferSize > 4095)
                throw new ArgumentException("Buffer size larger then 4095 is not allowed", nameof(bufferSize));
            if ((bufferSize & bufferSize - 1) != 0)
                throw new ArgumentException("Buffer size must be a power of two", nameof(bufferSize));

            _startAfterNrOfConsumers = startAfterNrOfConsumers;
            _bufferSize = bufferSize;
            _mask = _bufferSize - 1;
            _wheelMask = bufferSize * 2 - 1;

            // Half of buffer size, rounded up
            _demandThreshold = bufferSize / 2 + bufferSize % 2;

            Shape = new SinkShape<T>(In);
        }

        private Inlet<T> In { get; } = new("BroadcastHub.in");

        /// <summary>
        /// The sink shape that accepts elements to broadcast to consumers.
        /// </summary>
        public override SinkShape<T> Shape { get; }

        /// <summary>
        /// Creates the broadcast hub logic and its materialized consumer source.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited from the enclosing graph.</param>
        /// <returns>The hub logic and a source that attaches consumers to this hub.</returns>
        public override ILogicAndMaterializedValue<Source<T, NotUsed>> CreateLogicAndMaterializedValue(Attributes inheritedAttributes)
        {
            var idCounter = new AtomicCounterLong();
            var logic = new HubLogic(this);
            var source = new HubSourceLogic(this, logic, idCounter);

            return new LogicAndMaterializedValue<Source<T, NotUsed>>(logic, Source.FromGraph(source));
        }
    }

    /// <summary>
    /// A <see cref="PartitionHub"/> is a special streaming hub that is able to route streamed elements to a dynamic set of consumers.
    /// It consists of two parts, a <see cref="Sink{TIn,TMat}"/> and a <see cref="Source{TOut,TMat}"/>. The <see cref="Sink{TIn,TMat}"/> e elements from a producer to the
    /// actually live consumers it has.The selection of consumer is done with a function. Each element can be routed to
    /// only one consumer.Once the producer has been materialized, the <see cref="Sink{TIn,TMat}"/> it feeds into returns a
    /// materialized value which is the corresponding <see cref="Source{TOut,TMat}"/>. This <see cref="Source{TOut,TMat}"/> can be materialized an arbitrary number
    /// of times, where each of the new materializations will receive their elements from the original <see cref="Sink{TIn,TMat}"/>.
    /// </summary>
    public static class PartitionHub
    {
        private const int DefaultBufferSize = 256;

        /// <summary>
        /// Creates a <see cref="Sink{TIn,TMat}"/> that receives elements from its upstream producer and routes them to a dynamic set
        /// of consumers.After the <see cref="Sink{TIn,TMat}"/> returned by this method is materialized, it returns a 
        /// <see cref="Source{TOut,TMat}"/> as materialized  value.
        /// This <see cref="Source{TOut,TMat}"/> can be materialized an arbitrary number of times and each materialization will receive the
        /// elements from the original <see cref="Sink{TIn,TMat}"/>.
        /// <para/>
        /// Every new materialization of the <see cref="Sink{TIn,TMat}"/> results in a new, independent hub, which materializes to its own
        /// <see cref="Source{TOut,TMat}"/> for consuming the <see cref="Sink{TIn,TMat}"/> of that materialization.
        /// <para/>
        /// If the original <see cref="Sink{TIn,TMat}"/> is failed, then the failure is immediately propagated to all of its materialized
        /// <see cref="Source{TOut,TMat}"/>s (possibly jumping over already buffered elements). If the original <see cref="Sink{TIn,TMat}"/> is completed, then
        /// all corresponding <see cref="Source{TOut,TMat}"/>s are completed.Both failure and normal completion is "remembered" and later
        /// materializations of the <see cref="Source{TOut,TMat}"/> will see the same (failure or completion) state. <see cref="Source{TOut,TMat}"/>s that are
        /// cancelled are simply removed from the dynamic set of consumers.
        /// <para/>
        /// This <see cref="StatefulSink{T}"/> should be used when there is a need to keep mutable state in the partition function,
        /// e.g. for implemening round-robin or sticky session kind of routing. If state is not needed the <see cref="Sink{T}"/> can
        /// be more convenient to use.
        /// </summary>
        /// <param name="partitioner">
        /// Function that decides where to route an element.It is a factory of a function to
        /// to be able to hold stateful variables that are unique for each materialization.The function
        /// takes two parameters; the first is information about active consumers, including an array of consumer
        /// identifiers and the second is the stream element.The function should return the selected consumer
        /// identifier for the given element.The function will never be called when there are no active consumers,
        /// i.e.there is always at least one element in the array of identifiers.
        /// </param>
        /// <param name="startAfterNrOfConsumers">
        /// Elements are buffered until this number of consumers have been connected.
        /// This is only used initially when the stage is starting up, i.e.it is not honored when consumers have been removed (canceled).
        /// </param>
        /// <param name="bufferSize">Total number of elements that can be buffered. If this buffer is full, the producer is backpressured.</param>
        [ApiMayChange]
        public static Sink<T, Source<T, NotUsed>> StatefulSink<T>(Func<Func<IConsumerInfo, T, long>> partitioner,
            int startAfterNrOfConsumers, int bufferSize = DefaultBufferSize)
        {
            return Dsl.Sink.FromGraph(new PartitionHub<T>(partitioner, startAfterNrOfConsumers, bufferSize));
        }

        /// <summary>
        /// Creates a <see cref="Sink{TIn,TMat}"/> that receives elements from its upstream producer and routes them to a dynamic set
        /// of consumers.After the <see cref="Sink{TIn,TMat}"/> returned by this method is materialized, it returns a 
        /// <see cref="Source{TOut,TMat}"/> as materialized  value.
        /// This <see cref="Source{TOut,TMat}"/> can be materialized an arbitrary number of times and each materialization will receive the
        /// elements from the original <see cref="Sink{TIn,TMat}"/>.
        /// <para/>
        /// Every new materialization of the <see cref="Sink{TIn,TMat}"/> results in a new, independent hub, which materializes to its own
        /// <see cref="Source{TOut,TMat}"/> for consuming the <see cref="Sink{TIn,TMat}"/> of that materialization.
        /// <para/>
        /// If the original <see cref="Sink{TIn,TMat}"/> is failed, then the failure is immediately propagated to all of its materialized
        /// <see cref="Source{TOut,TMat}"/>s (possibly jumping over already buffered elements). If the original <see cref="Sink{TIn,TMat}"/> is completed, then
        /// all corresponding <see cref="Source{TOut,TMat}"/>s are completed.Both failure and normal completion is "remembered" and later
        /// materializations of the <see cref="Source{TOut,TMat}"/> will see the same (failure or completion) state. <see cref="Source{TOut,TMat}"/>s that are
        /// cancelled are simply removed from the dynamic set of consumers.
        /// <para/>
        /// This <see cref="Sink{T}"/> should be used when the routing function is stateless, e.g. based on a hashed value of the
        /// elements. Otherwise the <see cref="StatefulSink{T}"/> can be used to implement more advanced routing logic.
        /// </summary>
        /// <param name="partitioner">
        /// Function that decides where to route an element. The function takes two parameters;
        /// the first is the number of active consumers and the second is the stream element. The function should
        /// return the index of the selected consumer for the given element, i.e. int greater than or equal to 0
        /// and less than number of consumers. E.g. `(size, elem) => math.abs(elem.hashCode) % size`.
        /// </param>
        /// <param name="startAfterNrOfConsumers">
        /// Elements are buffered until this number of consumers have been connected.
        /// This is only used initially when the stage is starting up, i.e.it is not honored when consumers have been removed (canceled).
        /// </param>
        /// <param name="bufferSize">Total number of elements that can be buffered. If this buffer is full, the producer is backpressured.</param>
        [ApiMayChange]
        public static Sink<T, Source<T, NotUsed>> Sink<T>(Func<int, T, int> partitioner,
            int startAfterNrOfConsumers, int bufferSize = DefaultBufferSize)
        {
            return StatefulSink<T>(() => ((info, element) => info.ConsumerByIndex(partitioner(info.Size, element))),
                startAfterNrOfConsumers, bufferSize);
        }

        /// <summary>
        /// DO NOT INHERIT
        /// </summary>
        [ApiMayChange]
        public interface IConsumerInfo
        {
            /// <summary>
            /// Sequence of all identifiers of current consumers.
            /// 
            /// Use this method only if you need to enumerate consumer existing ids.
            /// When selecting a specific consumerId by its index, prefer using the dedicated <see cref="ConsumerByIndex"/> method instead,
            /// which is optimised for this use case.
            /// </summary>
            ImmutableArray<long> ConsumerIds { get; }

            /// <summary>
            /// Obtain consumer identifier by index 
            /// </summary>
            long ConsumerByIndex(int index);

            /// <summary>
            /// Approximate number of buffered elements for a consumer.
            /// Larger value than other consumers could be an indication of that the consumer is slow.
            /// <para/>
            /// Note that this is a moving target since the elements are consumed concurrently.
            /// </summary>
            int QueueSize(long consumerId);

            /// <summary>
            /// Number of attached consumers.
            /// </summary>
            int Size { get; }
        }
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    internal sealed class PartitionHub<T> : GraphStageWithMaterializedValue<SinkShape<T>, Source<T, NotUsed>>
    {
        #region queue implementation

        private interface IPartitionQueue
        {
            void Init(long id);
            int TotalSize { get; }
            int Size(long id);
            bool IsEmpty(long id);
            bool NonEmpty(long id);
            void Offer(long id, object element);
            object Poll(long id);
            void Remove(long id);
        }

        private sealed class ConsumerQueue
        {
            public static ConsumerQueue Empty { get; } = new(ImmutableQueue<object>.Empty, 0);

            private readonly ImmutableQueue<object> _queue;

            public ConsumerQueue(ImmutableQueue<object> queue, int size)
            {
                _queue = queue;
                Size = size;
            }

            public ConsumerQueue Enqueue(object element) => new(_queue.Enqueue(element), Size + 1);

            public bool IsEmpty => Size == 0;

            public object Head => _queue.First();

            public ConsumerQueue Tail => new(_queue.Dequeue(), Size - 1);

            public int Size { get; }
        }

        private sealed class PartitionQueue : IPartitionQueue
        {
            private readonly AtomicCounter _totalSize = new();
            private readonly ConcurrentDictionary<long, ConsumerQueue> _queues = new();

            public void Init(long id) => _queues.TryAdd(id, ConsumerQueue.Empty);

            public int TotalSize => _totalSize.Current;

            public int Size(long id)
            {
                if (_queues.TryGetValue(id, out var queue))
                    return queue.Size;

                throw new ArgumentException($"Invalid stream identifier: {id}", nameof(id));
            }

            public bool IsEmpty(long id)
            {
                if (_queues.TryGetValue(id, out var queue))
                    return queue.IsEmpty;

                throw new ArgumentException($"Invalid stream identifier: {id}", nameof(id));
            }

            public bool NonEmpty(long id) => !IsEmpty(id);

            public void Offer(long id, object element)
            {
                if (_queues.TryGetValue(id, out var queue))
                {
                    if (_queues.TryUpdate(id, queue.Enqueue(element), queue))
                        _totalSize.IncrementAndGet();
                    else
                        Offer(id, element);
                }
                else
                    throw new ArgumentException($"Invalid stream identifier: {id}", nameof(id));
            }

            public object Poll(long id)
            {
                var success = _queues.TryGetValue(id, out var queue);
                if (!success || queue.IsEmpty)
                    return null;

                if (_queues.TryUpdate(id, queue.Tail, queue))
                {
                    _totalSize.Decrement();
                    return queue.Head;
                }

                return Poll(id);
            }

            public void Remove(long id)
            {
                if (_queues.TryRemove(id, out var queue))
                    _totalSize.AddAndGet(-queue.Size);
            }
        }

        #endregion

        #region internal classes

        private interface IConsumerEvent { }

        private sealed class Wakeup : IConsumerEvent
        {
            public static Wakeup Instance { get; } = new();

            private Wakeup() { }
        }

        private sealed class Initialize : IConsumerEvent
        {
            public static Initialize Instance { get; } = new();

            private Initialize() { }
        }

        private sealed class HubCompleted : IConsumerEvent
        {
            public Exception Failure { get; }

            public HubCompleted(Exception failure)
            {
                Failure = failure;
            }
        }


        private interface IHubEvent { }

        private sealed class RegistrationPending : IHubEvent
        {
            public static RegistrationPending Instance { get; } = new();

            private RegistrationPending() { }
        }

        private sealed class UnRegister : IHubEvent
        {
            public long Id { get; }

            public UnRegister(long id)
            {
                Id = id;
            }
        }

        private sealed class NeedWakeup : IHubEvent
        {
            public Consumer Consumer { get; }

            public NeedWakeup(Consumer consumer)
            {
                Consumer = consumer;
            }

        }

        private sealed class Consumer : IHubEvent
        {
            public long Id { get; }
            public Action<IConsumerEvent> Callback { get; }

            public Consumer(long id, Action<IConsumerEvent> callback)
            {
                Id = id;
                Callback = callback;
            }
        }

        private sealed class TryPull : IHubEvent
        {
            public static TryPull Instance { get; } = new();

            private TryPull() { }
        }

        private sealed class Completed
        {
            public static Completed Instance { get; } = new();

            private Completed() { }
        }


        private interface IHubState { }

        private sealed class Open : IHubState
        {
            public Task<Action<IHubEvent>> CallbackTask { get; }
            public ImmutableList<Consumer> Registrations { get; }

            public Open(Task<Action<IHubEvent>> callbackTask, ImmutableList<Consumer> registrations)
            {
                CallbackTask = callbackTask;
                Registrations = registrations;
            }
        }

        private sealed class Closed : IHubState
        {
            public Exception Failure { get; }

            public Closed(Exception failure)
            {
                Failure = failure;
            }
        }

        #endregion  

        private sealed class PartitionSinkLogic : InGraphStageLogic
        {
            private sealed class ConsumerInfo : PartitionHub.IConsumerInfo
            {
                private readonly PartitionSinkLogic _partitionSinkLogic;

                public ConsumerInfo(PartitionSinkLogic partitionSinkLogic, ImmutableList<Consumer> consumers)
                {
                    _partitionSinkLogic = partitionSinkLogic;
                    Consumers = consumers;
                    ConsumerIds = Consumers.Select(c => c.Id).ToImmutableArray();
                    Size = consumers.Count;
                }

                public ImmutableArray<long> ConsumerIds { get; }

                public long ConsumerByIndex(int index) => Consumers[index].Id;

                public int QueueSize(long consumerId) => _partitionSinkLogic._queue.Size(consumerId);

                public int Size { get; }

                public ImmutableList<Consumer> Consumers { get; }
            }

            private readonly PartitionHub<T> _hub;
            private readonly int _demandThreshold;
            private readonly Func<PartitionHub.IConsumerInfo, T, long> _materializedPartitioner;
            private readonly TaskCompletionSource<Action<IHubEvent>> _callbackCompletion = new();
            private readonly IHubState _noRegistrationsState;
            private bool _initialized;
            private readonly IPartitionQueue _queue = new PartitionQueue();
            private readonly List<T> _pending = new();
            private ConsumerInfo _consumerInfo;
            private readonly Dictionary<long, Consumer> _needWakeup = new();
            private long _callbackCount;
            private Exception _failure;
            private bool _completedNormally;

            public PartitionSinkLogic(PartitionHub<T> hub) : base(hub.Shape)
            {
                _hub = hub;
                // Half of buffer size, rounded up
                _demandThreshold = hub._bufferSize / 2 + hub._bufferSize % 2;
                _materializedPartitioner = hub._partitioner();
                _noRegistrationsState = new Open(_callbackCompletion.Task, ImmutableList<Consumer>.Empty);
                _consumerInfo = new ConsumerInfo(this, ImmutableList<Consumer>.Empty);

                State = new AtomicReference<IHubState>(_noRegistrationsState);

                SetHandler(hub.In, this);
            }

            public override void PreStart()
            {
                SetKeepGoing(true);
                _callbackCompletion.SetResult(GetAsyncCallback<IHubEvent>(OnEvent));

                if (_hub._startAfterNrOfConsumers == 0)
                    Pull(_hub.In);
            }

            public override void OnPush()
            {
                Publish(Grab(_hub.In));
                if (!IsFull) Pull(_hub.In);
            }

            private bool IsFull => _queue.TotalSize + _pending.Count >= _hub._bufferSize;

            public AtomicReference<IHubState> State { get; }

            private void Publish(T element)
            {
                if (!_initialized || _consumerInfo.Consumers.Count == 0)
                {
                    // will be published when first consumers are registered
                    _pending.Add(element);
                }
                else
                {
                    long id;
                    try
                    {
                        id = _materializedPartitioner(_consumerInfo, element);
                        _queue.Offer(id, element);
                    }
                    catch (Exception ex)
                    {
                        // remembered so PostStop can fail the registered consumers with the actual cause
                        _failure = ex;
                        throw;
                    }

                    Wakeup(id);
                }
            }

            private void Wakeup(long id)
            {
                if (_needWakeup.TryGetValue(id, out var consumer))
                {
                    _needWakeup.Remove(consumer.Id);
                    consumer.Callback(PartitionHub<T>.Wakeup.Instance);
                }
            }

            public override void OnUpstreamFinish()
            {
                // Unassigned elements still belong to the next set of consumers.
                if (_pending.Count != 0)
                    return;

                if (_consumerInfo.Consumers.Count == 0)
                    CompleteHub();
                else
                {
                    foreach (var consumer in _consumerInfo.Consumers)
                        Complete(consumer.Id);
                }
            }

            private void Complete(long id)
            {
                _queue.Offer(id, Completed.Instance);
                Wakeup(id);
            }

            private void TryPull()
            {
                if (_initialized && !IsClosed(_hub.In) && !HasBeenPulled(_hub.In) && !IsFull)
                    Pull(_hub.In);
            }

            private void OnEvent(IHubEvent e)
            {
                _callbackCount++;

                if (e is NeedWakeup n)
                {
                    // Also check if the consumer is now unblocked since we published an element since it went asleep.
                    if (_queue.NonEmpty(n.Consumer.Id))
                        n.Consumer.Callback(PartitionHub<T>.Wakeup.Instance);
                    else
                    {
                        _needWakeup[n.Consumer.Id] = n.Consumer;
                        TryPull();
                    }
                }
                else if (e is TryPull)
                    TryPull();
                else if (e is RegistrationPending)
                {
                    var o = (Open)State.GetAndSet(_noRegistrationsState);
                    foreach (var consumer in o.Registrations)
                    {
                        var newConsumers = _consumerInfo.Consumers.Add(consumer).Sort((c1, c2) => c1.Id.CompareTo(c2.Id));
                        _consumerInfo = new ConsumerInfo(this, newConsumers);
                        _queue.Init(consumer.Id);
                        if (newConsumers.Count >= _hub._startAfterNrOfConsumers)
                            _initialized = true;

                        consumer.Callback(Initialize.Instance);

                        if (_initialized && _pending.Count != 0)
                        {
                            foreach (var p in _pending)
                                Publish(p);

                            _pending.Clear();
                            if (IsClosed(_hub.In))
                            {
                                foreach (var registered in newConsumers)
                                    Complete(registered.Id);
                            }
                        }
                        // Upstream already finished while the hub is kept alive by other consumers: this consumer
                        // would otherwise never see the completion marker that OnUpstreamFinish handed out.
                        else if (_pending.Count == 0 && IsClosed(_hub.In))
                            Complete(consumer.Id);

                        TryPull();
                    }
                }
                else if (e is UnRegister u)
                {
                    var newConsumers = _consumerInfo.Consumers.RemoveAll(c => c.Id == u.Id);
                    _consumerInfo = new ConsumerInfo(this, newConsumers);
                    _queue.Remove(u.Id);
                    _needWakeup.Remove(u.Id);
                    if (newConsumers.IsEmpty)
                    {
                        if (_pending.Count == 0 && IsClosed(_hub.In))
                            CompleteHub();
                    }
                    else
                        TryPull();
                }
            }

            public override void OnUpstreamFailure(Exception e)
            {
                // consumers are notified (and the tombstone is set) in PostStop
                _failure = e;
                FailStage(e);
            }

            private void CompleteHub()
            {
                _completedNormally = true;
                CompleteStage();
            }

            public override void PostStop()
            {
                var cause = _failure ?? (_completedNormally ? null : new AbruptStageTerminationException(this));
                var terminal = new HubCompleted(cause);
                // Notify pending consumers and set tombstone
                while (true)
                {
                    if (State.Value is Open o)
                    {
                        if (!State.CompareAndSet(o, new Closed(cause)))
                            continue;

                        foreach (var consumer in o.Registrations)
                            consumer.Callback(terminal);
                    }

                    // Already closed, ignore
                    break;
                }

                // The hub only completes normally once every consumer has unregistered, so any consumer still
                // registered here would wait forever for elements: fail it with the cause (upstream failure,
                // partitioner exception, ...) or with an abrupt termination if the hub was torn down.
                foreach (var consumer in _consumerInfo.Consumers)
                    consumer.Callback(terminal);
            }

            // Consumer API
            public object Poll(long id, Action<IHubEvent> hubCallback)
            {
                // try pull via async callback when half full
                // this is racy with other threads doing poll but doesn't matter
                if (_queue.TotalSize == _demandThreshold)
                    hubCallback(PartitionHub<T>.TryPull.Instance);

                return _queue.Poll(id);
            }
        }

        private sealed class PartitionSource : GraphStage<SourceShape<T>>
        {
            private sealed class Logic : OutGraphStageLogic
            {
                private readonly PartitionSource _source;
                private readonly long _id;
                private readonly Consumer _consumer;
                private long _callbackCount;
                private Action<IHubEvent> _hubCallback;

                public Logic(PartitionSource source) : base(source.Shape)
                {
                    _source = source;
                    _id = source._counter.IncrementAndGet();
                    var callback = GetAsyncCallback<IConsumerEvent>(OnCommand);
                    _consumer = new Consumer(_id, callback);

                    SetHandler(source._out, this);
                }

                public override void PreStart()
                {
                    void OnHubReady(Result<Action<IHubEvent>> result)
                    {
                        if (result.IsSuccess)
                        {
                            _hubCallback = result.Value;
                            _hubCallback(RegistrationPending.Instance);
                            if (IsAvailable(_source._out))
                                OnPull();
                        }
                        else
                            FailStage(result.Exception);
                    }

                    void Register()
                    {
                        var s = _source._logic.State.Value;
                        if (s is Closed c)
                        {
                            if (c.Failure != null)
                                FailStage(c.Failure);
                            else
                                CompleteStage();
                            return;
                        }

                        var o = (Open)s;
                        var newRegistrations = o.Registrations.Add(_consumer);
                        if (_source._logic.State.CompareAndSet(o, new Open(o.CallbackTask, newRegistrations)))
                        {
                            var callback = GetAsyncCallback<Result<Action<IHubEvent>>>(OnHubReady);
                            o.CallbackTask.ContinueWith(t => callback(Result.FromTask(t)));
                        }
                        else Register();
                    }

                    Register();
                }

                public override void OnPull()
                {
                    if (_hubCallback == null) return;

                    var element = _source._logic.Poll(_id, _hubCallback);
                    if (element == null)
                        _hubCallback(new NeedWakeup(_consumer));
                    else if (element is Completed)
                        CompleteStage();
                    else
                        Push(_source._out, (T)element);
                }

                public override void PostStop() => _hubCallback?.Invoke(new UnRegister(_id));

                private void OnCommand(IConsumerEvent command)
                {
                    _callbackCount++;
                    switch (command)
                    {
                        case HubCompleted c when c.Failure != null:
                            FailStage(c.Failure);
                            break;
                        case HubCompleted _:
                            CompleteStage();
                            break;
                        case Wakeup _:
                            if (IsAvailable(_source._out))
                                OnPull();
                            break;
                        case Initialize _:
                            if (IsAvailable(_source._out) && _hubCallback != null)
                                OnPull();
                            break;
                    }
                }
            }

            private readonly AtomicCounterLong _counter;
            private readonly PartitionSinkLogic _logic;
            private readonly Outlet<T> _out = new("PartitionHub.out");

            public PartitionSource(AtomicCounterLong counter, PartitionSinkLogic logic)
            {
                _counter = counter;
                _logic = logic;
                Shape = new SourceShape<T>(_out);
            }

            public override SourceShape<T> Shape { get; }

            protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this);
        }

        private readonly Func<Func<PartitionHub.IConsumerInfo, T, long>> _partitioner;
        private readonly int _startAfterNrOfConsumers;
        private readonly int _bufferSize;

        public PartitionHub(Func<Func<PartitionHub.IConsumerInfo, T, long>> partitioner, int startAfterNrOfConsumers, int bufferSize)
        {
            _partitioner = partitioner;
            _startAfterNrOfConsumers = startAfterNrOfConsumers;
            _bufferSize = bufferSize;
            Shape = new SinkShape<T>(In);
        }

        public Inlet<T> In { get; } = new("PartitionHub.in");

        public override SinkShape<T> Shape { get; }

        public override ILogicAndMaterializedValue<Source<T, NotUsed>> CreateLogicAndMaterializedValue(Attributes inheritedAttributes)
        {
            var idCounter = new AtomicCounterLong();
            var logic = new PartitionSinkLogic(this);
            var source = new PartitionSource(idCounter, logic);

            return new LogicAndMaterializedValue<Source<T, NotUsed>>(logic, Source.FromGraph(source));
        }
    }
}
