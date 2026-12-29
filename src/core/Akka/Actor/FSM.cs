//-----------------------------------------------------------------------
// <copyright file="FSM.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Akka.Actor.Internal;
using Akka.Event;
using Akka.Pattern;
using Akka.Routing;
using Akka.Util.Internal;

namespace Akka.Actor
{
    /// <summary>
    /// Defines message types and shared state values used by finite state machine actors.
    /// </summary>
    public abstract class FSMBase : ActorBase
    {
        #region States

        /// <summary>
        /// Message type which is sent directly to the subscriber Actor in <see cref="SubscribeTransitionCallBack"/>
        /// before sending any <see cref="Transition{TS}"/> messages.
        /// </summary>
        /// <typeparam name="TS">The type of the state being used in this finite state machine.</typeparam>
        public sealed class CurrentState<TS>
        {
            /// <summary>
            /// Initializes a new instance of the CurrentState
            /// </summary>
            /// <param name="fsmRef">The actor reference of the state machine.</param>
            /// <param name="state">The state that was current when the subscription was established.</param>
            public CurrentState(IActorRef fsmRef, TS state)
            {
                State = state;
                FsmRef = fsmRef;
            }

            /// <summary>
            /// The state machine that sent this notification.
            /// </summary>
            public IActorRef FsmRef { get; }

            /// <summary>
            /// The state reported to a transition subscriber.
            /// </summary>
            public TS State { get; }

            #region Equality
            private bool Equals(CurrentState<TS> other)
            {
                return Equals(FsmRef, other.FsmRef) && EqualityComparer<TS>.Default.Equals(State, other.State);
            }

           
            public override bool Equals(object obj)
            {
                if (ReferenceEquals(null, obj)) return false;
                if (ReferenceEquals(this, obj)) return true;
                return obj is CurrentState<TS> state && Equals(state);
            }

            
            public override int GetHashCode()
            {
                unchecked
                {
                    return ((FsmRef != null ? FsmRef.GetHashCode() : 0) * 397) ^ EqualityComparer<TS>.Default.GetHashCode(State);
                }
            }

            
            public override string ToString()
            {
                return $"CurrentState <{State}>";
            }
            #endregion
        }

        /// <summary>
        /// Message type which is used to communicate transitions between states to all subscribed listeners
        /// (use <see cref="SubscribeTransitionCallBack"/>)
        /// </summary>
        /// <typeparam name="TS">The type of state used</typeparam>
        public sealed class Transition<TS>
        {
            /// <summary>
            /// Initializes a new instance of the Transition
            /// </summary>
            /// <param name="fsmRef">The actor reference of the state machine.</param>
            /// <param name="from">The state the machine is leaving.</param>
            /// <param name="to">The state the machine is entering.</param>
            public Transition(IActorRef fsmRef, TS from, TS to)
            {
                To = to;
                From = from;
                FsmRef = fsmRef;
            }

            /// <summary>
            /// The state machine that sent this transition notification.
            /// </summary>
            public IActorRef FsmRef { get; }

            /// <summary>
            /// The state the machine is leaving.
            /// </summary>
            public TS From { get; }

            /// <summary>
            /// The state the machine is entering.
            /// </summary>
            public TS To { get; }

            #region Equality
            private bool Equals(Transition<TS> other)
            {
                return Equals(FsmRef, other.FsmRef) && EqualityComparer<TS>.Default.Equals(From, other.From) && EqualityComparer<TS>.Default.Equals(To, other.To);
            }

            
            public override bool Equals(object obj)
            {
                if (ReferenceEquals(null, obj)) return false;
                if (ReferenceEquals(this, obj)) return true;
                return obj is Transition<TS> transition && Equals(transition);
            }

            
            public override int GetHashCode()
            {
                unchecked
                {
                    var hashCode = (FsmRef != null ? FsmRef.GetHashCode() : 0);
                    hashCode = (hashCode * 397) ^ EqualityComparer<TS>.Default.GetHashCode(From);
                    hashCode = (hashCode * 397) ^ EqualityComparer<TS>.Default.GetHashCode(To);
                    return hashCode;
                }
            }

            
            public override string ToString()
            {
                return $"Transition({From}, {To})";
            }

            #endregion
        }

        /// <summary>
        /// Send this to an <see cref="FSMBase"/> to request first the <see cref="CurrentState{TS}"/>
        /// followed by a series of <see cref="Transition{TS}"/> updates. Cancel the subscription using
        /// <see cref="UnsubscribeTransitionCallBack"/>.
        /// </summary>
        public sealed class SubscribeTransitionCallBack
        {
            /// <summary>
            /// Initializes a new instance of the SubscribeTransitionCallBack
            /// </summary>
            /// <param name="actorRef">The actor to subscribe for state transition notifications.</param>
            public SubscribeTransitionCallBack(IActorRef actorRef)
            {
                ActorRef = actorRef;
            }

            /// <summary>
            /// The actor that will receive <see cref="CurrentState{TS}"/> and <see cref="Transition{TS}"/> messages.
            /// </summary>
            public IActorRef ActorRef { get; }
        }

        /// <summary>
        /// Unsubscribe from <see cref="Transition{TS}"/> notifications which were
        /// initialized by sending the corresponding <see cref="SubscribeTransitionCallBack"/>.
        /// </summary>
        public sealed class UnsubscribeTransitionCallBack
        {
            /// <summary>
            /// Initializes a new instance of the UnsubscribeTransitionCallBack
            /// </summary>
            /// <param name="actorRef">The actor to unsubscribe from state transition notifications.</param>
            public UnsubscribeTransitionCallBack(IActorRef actorRef)
            {
                ActorRef = actorRef;
            }

            /// <summary>
            /// The actor that will no longer receive <see cref="Transition{TS}"/> messages.
            /// </summary>
            public IActorRef ActorRef { get; }
        }

        /// <summary>
        /// Reason why this <see cref="FSM{T,S}"/> is shutting down
        /// </summary>
        public abstract class Reason { }

        /// <summary>
        /// Default <see cref="Reason"/> if calling Stop().
        /// </summary>
        public sealed class Normal : Reason
        {
            private Normal() { }

            /// <summary>
            /// Singleton instance of Normal
            /// </summary>
            public static Normal Instance { get; } = new();
        }

        /// <summary>
        /// Reason given when someone as calling <see cref="FSM{TState,TData}.Stop()"/> from outside;
        /// also applies to <see cref="ActorSystem"/> supervision directive.
        /// </summary>
        public sealed class Shutdown : Reason
        {
            private Shutdown() { }

            /// <summary>
            /// Singleton instance of Shutdown
            /// </summary>
            public static Shutdown Instance { get; } = new();
        }

        /// <summary>
        /// Signifies that the <see cref="FSM{T,S}"/> is shutting itself down because of an error,
        /// e.g. if the state to transition into does not exist. You can use this to communicate a more
        /// precise cause to the <see cref="FSM{T,S}.OnTermination"/> block.
        /// </summary>
        public sealed class Failure : Reason
        {
            /// <summary>
            /// Initializes a new instance of the Failure
            /// </summary>
            /// <param name="cause">The value describing why the state machine failed.</param>
            public Failure(object cause)
            {
                Cause = cause;
            }

            /// <summary>
            /// The cause carried by this failure reason.
            /// </summary>
            public object Cause { get; }

            
            public override string ToString() => $"Failure({Cause})";
        }

        /// <summary>
        /// Used in the event of a timeout between transitions
        /// </summary>
        public sealed class StateTimeout
        {
            private StateTimeout() { }

            /// <summary>
            /// Singleton instance of StateTimeout
            /// </summary>
            public static StateTimeout Instance { get; } = new();
        }

        /// <summary>
        /// INTERNAL API
        /// </summary>
        internal sealed class TimeoutMarker
        {
            /// <summary>
            /// Identifies a scheduled state timeout so stale timeout messages can be ignored.
            /// </summary>
            /// <param name="generation">The timeout generation associated with the scheduled message.</param>
            public TimeoutMarker(long generation)
            {
                Generation = generation;
            }

            /// <summary>
            /// The generation used to distinguish this timeout from newer timeout requests.
            /// </summary>
            public long Generation { get; }
        }

        /// <summary>
        /// INTERNAL API
        /// </summary>
        [DebuggerDisplay("Timer {Name,nq}, message: {Message}")]
        internal class Timer : INoSerializationVerificationNeeded
        {
            private ICancelable _ref;
            private readonly IScheduler _scheduler;

            /// <summary>
            /// Represents a named timer owned by an FSM actor.
            /// </summary>
            /// <param name="name">The timer name used to replace or cancel the timer.</param>
            /// <param name="message">The message delivered when the timer fires.</param>
            /// <param name="repeat">Whether the timer reschedules after each delivery.</param>
            /// <param name="generation">The generation assigned to this timer instance.</param>
            /// <param name="owner">The FSM actor that owns the timer.</param>
            /// <param name="context">The actor context used to schedule timer messages.</param>
            public Timer(string name, object message, bool repeat, int generation, ActorBase owner, IActorContext context)
            {
                Context = context;
                Generation = generation;
                Repeat = repeat;
                Message = message;
                Name = name;
                Owner = owner;

                _scheduler = context.System.Scheduler;
            }

            /// <summary>
            /// The name used to identify this timer.
            /// </summary>
            public string Name { get; }

            /// <summary>
            /// The message delivered when this timer fires.
            /// </summary>
            public object Message { get; }

            /// <summary>
            /// Whether this timer sends its message repeatedly.
            /// </summary>
            public bool Repeat { get; }

            /// <summary>
            /// The generation assigned to this timer instance.
            /// </summary>
            public int Generation { get; }

            /// <summary>
            /// The FSM actor that owns this timer.
            /// </summary>
            public ActorBase Owner { get; }

            /// <summary>
            /// The actor context used to schedule this timer.
            /// </summary>
            public IActorContext Context { get; }

            /// <summary>
            /// Schedules this timer to send its message to an actor after the delay.
            /// </summary>
            /// <param name="actor">The actor that will receive the timer message.</param>
            /// <param name="timeout">The delay before the first delivery and, for repeating timers, between deliveries.</param>
            public void Schedule(IActorRef actor, TimeSpan timeout)
            {
                var timerMsg = Message is IAutoReceivedMessage ? Message : this;

                _ref = Repeat
                    ? _scheduler.ScheduleTellRepeatedlyCancelable(timeout, timeout, actor, timerMsg, Context.Self)
                    : _scheduler.ScheduleTellOnceCancelable(timeout, actor, timerMsg, Context.Self);
            }

            /// <summary>
            /// Cancels this timer and prevents future scheduled deliveries.
            /// </summary>
            public void Cancel()
            {
                if (_ref != null)
                {
                    _ref.Cancel(false);
                    _ref = null;
                }
            }
        }

        /// <summary>
        /// Log entry of the <see cref="ILoggingFSM"/> - can be obtained by calling 
        /// </summary>
        /// <typeparam name="TS">The name of the state</typeparam>
        /// <typeparam name="TD">The data of the state</typeparam>
        public sealed class LogEntry<TS, TD>
        {
            /// <summary>
            /// Initializes a new instance of the LogEntry
            /// </summary>
            /// <param name="stateName">The name of the FSM state when this event was processed.</param>
            /// <param name="stateData">The data associated with that state.</param>
            /// <param name="fsmEvent">The event processed by the FSM.</param>
            public LogEntry(TS stateName, TD stateData, object fsmEvent)
            {
                FsmEvent = fsmEvent;
                StateData = stateData;
                StateName = stateName;
            }

            /// <summary>
            /// The name of the FSM state when this event was processed.
            /// </summary>
            public TS StateName { get; }

            /// <summary>
            /// The data associated with the FSM state.
            /// </summary>
            public TD StateData { get; }

            /// <summary>
            /// The event processed by the FSM.
            /// </summary>
            public object FsmEvent { get; }

            
            public override string ToString()
            {
                return $"StateName: <{StateName}>, StateData: <{StateData}>, FsmEvent: <{FsmEvent}>";
            }
        }

        /// <summary>
        /// This captures all of the managed state of the <see cref="FSM{T,S}"/>: the state name,
        /// the state data, possibly custom timeout, stop reason, and replies accumulated while
        /// processing the last message.
        /// </summary>
        /// <typeparam name="TS">The name of the state</typeparam>
        /// <typeparam name="TD">The data of the state</typeparam>
        public sealed class State<TS, TD> : IEquatable<State<TS, TD>>
        {
            /// <summary>
            /// Initializes a new instance of the State
            /// </summary>
            /// <param name="stateName">The state name.</param>
            /// <param name="stateData">The data associated with the state.</param>
            /// <param name="timeout">An optional timeout for the state transition.</param>
            /// <param name="stopReason">The reason to stop the FSM after this transition, or <c>null</c> to continue.</param>
            /// <param name="replies">Messages to send to the current message's sender after the transition.</param>
            /// <param name="notifies">Whether to notify transition subscribers about this state change.</param>
            public State(TS stateName, TD stateData, TimeSpan? timeout = null, Reason stopReason = null, IReadOnlyList<object> replies = null, bool notifies = true)
            {
                Replies = replies ?? Array.Empty<object>();
                StopReason = stopReason;
                Timeout = timeout;
                StateData = stateData;
                StateName = stateName;
                Notifies = notifies;
            }

            /// <summary>
            /// The name of this state
            /// </summary>
            public TS StateName { get; }

            /// <summary>
            /// The data belonging to this sate
            /// </summary>
            public TD StateData { get; }

            /// <summary>
            /// Optional. The state timeout.
            /// </summary>
            public TimeSpan? Timeout { get; }

            /// <summary>
            /// Optional - the reason why we're stopping.
            /// </summary>
            public Reason StopReason { get; }

            /// <summary>
            /// Optional - the set of replies to send to subscribers.
            /// </summary>
            public IReadOnlyList<object> Replies { get; }

            /// <summary>
            /// INTERNAL API. Indicates whether or not we're sending transition notifications
            /// for this state change.
            /// </summary>
            internal bool Notifies { get; }

            /// <summary>
            /// Copies this state descriptor with the supplied timeout and optional stop reason or replies.
            /// </summary>
            /// <param name="timeout">The timeout for the next state, or <c>null</c> to use its default.</param>
            /// <param name="stopReason">The stop reason, or <c>null</c> to retain the existing reason.</param>
            /// <param name="replies">The replies to send after the transition, or <c>null</c> to retain existing replies.</param>
            /// <returns>A state descriptor with the selected values.</returns>
            internal State<TS, TD> Copy(TimeSpan? timeout, Reason stopReason = null, IReadOnlyList<object> replies = null)
            {
                // otherwise, return a new copy.
                return new State<TS, TD>(StateName, StateData, timeout, stopReason ?? StopReason, replies ?? Replies, Notifies);
            }

            /// <summary>
            /// Remove all of the unwanted bits we don't need during a Stay() operation.
            /// </summary>
            /// <remarks>
            /// This is a performance optimization designed to 
            /// </remarks>
            /// <returns>Returns a "clean" copy of a state object the first time it's called. Idempotent after.</returns>
            internal State<TS, TD> SpecialCopyForStay()
            {
                if(Replies.Count > 0 || StopReason != null || Timeout != null || Notifies)
                    return new State<TS, TD>(StateName, StateData, notifies:false);
                return this;
            }

            /// <summary>
            /// Modify the state transition descriptor to include a state timeout for the
            /// next state. This timeout overrides any default timeout set for the next state.
            /// <remarks>Use <see cref="TimeSpan.MaxValue"/> to cancel a timeout.</remarks>
            /// </summary>
            /// <param name="timeout">The timeout to use after entering the next state.</param>
            /// <returns>A state descriptor with the specified timeout.</returns>
            public State<TS, TD> ForMax(TimeSpan timeout)
            {
                if (timeout <= TimeSpan.MaxValue)
                    return Copy(timeout);
                return Copy(timeout: null);
            }

            /// <summary>
            /// Send reply to sender of the current message, if available.
            /// </summary>
            /// <param name="replyValue">The message to send to the sender of the current FSM event.</param>
            /// <returns>A state descriptor that sends the reply after the transition.</returns>
            public State<TS, TD> Replying(object replyValue)
            {
                var newReplies = new List<object>(Replies.Count + 1);
                newReplies.Add(replyValue);
                newReplies.AddRange(Replies);

                return Copy(Timeout, replies: newReplies);
            }

            /// <summary>
            /// Modify state transition descriptor with new state data. The data will be set
            /// when transitioning to the new state.
            /// </summary>
            /// <param name="nextStateData">The data to associate with the next state.</param>
            /// <returns>A state descriptor containing the supplied state data.</returns>
            public State<TS, TD> Using(TD nextStateData)
            {
                return new State<TS, TD>(StateName, nextStateData, Timeout, StopReason, Replies, Notifies);
            }

            /// <summary>
            /// INTERNAL API
            /// </summary>
            /// <param name="reason">The reason the FSM should stop after this transition.</param>
            /// <returns>A state descriptor that stops the FSM with the supplied reason.</returns>
            internal State<TS, TD> WithStopReason(Reason reason)
            {
                return Copy(Timeout, reason);
            }

            /// <summary>
            /// INTERNAL API
            /// </summary>
            internal State<TS, TD> WithNotification(bool notifies)
            {
                // don't bother allocating even a stack type if the notifies value is identical.
                if (Notifies == notifies)
                    return this;
                return new State<TS, TD>(StateName, StateData, Timeout, StopReason, Replies, notifies);
            }

            public override string ToString()
            {
                return $"{StateName}, {StateData}";
            }
            
            public bool Equals(State<TS, TD> other)
            {
                if (ReferenceEquals(null, other)) return false;
                if (ReferenceEquals(this, other)) return true;
                return EqualityComparer<TS>.Default.Equals(StateName, other.StateName) && EqualityComparer<TD>.Default.Equals(StateData, other.StateData) && Timeout.Equals(other.Timeout) && Equals(StopReason, other.StopReason) && Equals(Replies, other.Replies);
            }

            
            public override bool Equals(object obj)
            {
                if (ReferenceEquals(null, obj)) return false;
                if (ReferenceEquals(this, obj)) return true;
                if (obj.GetType() != GetType()) return false;
                return Equals((State<TS, TD>)obj);
            }

            
            public override int GetHashCode()
            {
                unchecked
                {
                    var hashCode = EqualityComparer<TS>.Default.GetHashCode(StateName);
                    hashCode = (hashCode * 397) ^ EqualityComparer<TD>.Default.GetHashCode(StateData);
                    hashCode = (hashCode * 397) ^ Timeout.GetHashCode();
                    hashCode = (hashCode * 397) ^ (StopReason != null ? StopReason.GetHashCode() : 0);
                    hashCode = (hashCode * 397) ^ (Replies != null ? Replies.GetHashCode() : 0);
                    return hashCode;
                }
            }
        }

        /// <summary>
        /// All messages sent to the <see cref="FSM{TS,TD}"/> will be wrapped inside an <see cref="Event{TD}"/>,
        /// which allows pattern matching to extract both state and data.
        /// </summary>
        /// <typeparam name="TD">The state data for this event</typeparam>
        public readonly struct Event<TD> : INoSerializationVerificationNeeded
        {
            /// <summary>
            /// Initializes a new instance of the Event
            /// </summary>
            /// <param name="fsmEvent">The message received by the FSM.</param>
            /// <param name="stateData">The current state data of the FSM.</param>
            public Event(object fsmEvent, TD stateData)
            {
                StateData = stateData;
                FsmEvent = fsmEvent;
            }

            /// <summary>
            /// The message received by the FSM.
            /// </summary>
            public object FsmEvent { get; }

            /// <summary>
            /// The current state data of the FSM.
            /// </summary>
            public TD StateData { get; }

            
            public override string ToString()
            {
                return $"Event: <{FsmEvent}>, StateData: <{StateData}>";
            }
        }

        /// <summary>
        /// Class representing the state of the <see cref="FSM{TS,TD}"/> within the OnTermination block.
        /// </summary>
        /// <typeparam name="TS">The type used to identify FSM states.</typeparam>
        /// <typeparam name="TD">The type of data carried by each FSM state.</typeparam>
        public sealed class StopEvent<TS, TD> : INoSerializationVerificationNeeded
        {
            /// <summary>
            /// Initializes a new instance of the StopEvent
            /// </summary>
            /// <param name="reason">The reason the FSM terminated.</param>
            /// <param name="terminatedState">The state the FSM occupied when it terminated.</param>
            /// <param name="stateData">The data associated with the terminated state.</param>
            public StopEvent(Reason reason, TS terminatedState, TD stateData)
            {
                StateData = stateData;
                TerminatedState = terminatedState;
                Reason = reason;
            }

            /// <summary>
            /// The reason the FSM terminated.
            /// </summary>
            public Reason Reason { get; }

            /// <summary>
            /// The state the FSM occupied when it terminated.
            /// </summary>
            public TS TerminatedState { get; }

            /// <summary>
            /// The data associated with the terminated state.
            /// </summary>
            public TD StateData { get; }

            
            public override string ToString()
            {
                return $"Reason: <{Reason}>, TerminatedState: <{TerminatedState}>, StateData: <{StateData}>";
            }
        }

        #endregion
    }

    /// <summary>
    /// Finite state machine (FSM) actor.
    /// </summary>
    /// <typeparam name="TState">The state name type</typeparam>
    /// <typeparam name="TData">The state data type</typeparam>
    public abstract class FSM<TState, TData> : FSMBase, IListeners, IInternalSupportsTestFSMRef<TState,TData>
    {
        private readonly ILoggingAdapter _log = Context.GetLoggerStartup();

        /// <summary>
        /// Initializes a new instance of the FSM class.
        /// </summary>
        protected FSM()
        {
            if (this is ILoggingFSM)
                DebugEvent = Context.System.Settings.FsmDebugEvent;
        }

        /// <summary>
        /// Delegate describing this state's response to input
        /// </summary>
        /// <param name="fsmEvent">The incoming event paired with the FSM's current state and data.</param>
        /// <returns>A descriptor for the state to enter or for stopping the FSM.</returns>
        public delegate State<TState, TData> StateFunction(Event<TData> fsmEvent);

        /// <summary>
        /// Handler which is called upon each state transition
        /// </summary>
        /// <param name="initialState">State designator for the initial state</param>
        /// <param name="nextState">State designator for the next state</param>
        public delegate void TransitionHandler(TState initialState, TState nextState);

        #region Finite State Machine Domain Specific Language (FSM DSL if you like acronyms)

        /// <summary>
        /// Insert a new <see cref="StateFunction"/> at the end of the processing chain for the
        /// given state. If the stateTimeout parameter is set, entering this state without a
        /// differing explicit timeout setting will trigger a <see cref="FSMBase.StateTimeout"/>.
        /// </summary>
        /// <param name="stateName">designator for the state</param>
        /// <param name="func">delegate describing this state's response to input</param>
        /// <param name="timeout">default timeout for this state</param>
        public void When(TState stateName, StateFunction func, TimeSpan? timeout = null)
        {
            Register(stateName, func, timeout);
        }

        /// <summary>
        /// Sets the initial state for this FSM. Call this method from the constructor before the <see cref="Initialize"/> method.
        /// If different state is needed after a restart this method, followed by <see cref="Initialize"/>, can be used in the actor
        /// life cycle hooks <see cref="ActorBase.PreStart()"/> and <see cref="ActorBase.PostRestart"/>.
        /// </summary>
        /// <param name="stateName">Initial state designator.</param>
        /// <param name="stateData">Initial state data.</param>
        /// <param name="timeout">State timeout for the initial state, overriding the default timeout for that state.</param>
        public void StartWith(TState stateName, TData stateData, TimeSpan? timeout = null)
        {
            _currentState = new State<TState, TData>(stateName, stateData, timeout);
        }

        /// <summary>
        /// Produce transition to other state. Return this from a state function
        /// in order to effect the transition.
        /// </summary>
        /// <param name="nextStateName">State designator for the next state</param>
        /// <returns>State transition descriptor</returns>
        public State<TState, TData> GoTo(TState nextStateName)
        {
            return new State<TState, TData>(nextStateName, _currentState.StateData);
        }

        /// <summary>
        /// Obsolete. Use <c>GoTo(nextStateName).Using(stateData) instead.</c>
        /// </summary>
        /// <param name="nextStateName">N/A</param>
        /// <param name="stateData">N/A</param>
        /// <returns>N/A</returns>
        [Obsolete("This method is obsoleted. Use GoTo(nextStateName).Using(newStateData) [1.2.0]")]
        public State<TState, TData> GoTo(TState nextStateName, TData stateData)
        {
            return new State<TState, TData>(nextStateName, stateData);
        }

        /// <summary>
        /// Produce "empty" transition descriptor. Return this from a state function
        /// when no state change is to be effected.
        /// </summary>
        /// <returns>Descriptor for staying in the current state.</returns>
        public State<TState, TData> Stay()
        {
            // don't want to allocate a new state if we don't have to
            return _currentState.SpecialCopyForStay();
        }

        /// <summary>
        /// Produce change descriptor to stop this FSM actor with <see cref="FSMBase.Reason"/> <see cref="FSMBase.Normal"/>
        /// </summary>
        /// <returns>Descriptor for stopping in the current state.</returns>
        public State<TState, TData> Stop()
        {
            return Stop(Normal.Instance);
        }

        /// <summary>
        /// Produce change descriptor to stop this FSM actor with the specified <see cref="FSMBase.Reason"/>.
        /// </summary>
        /// <param name="reason">Reason why this <see cref="FSM{TState,TData}"/> is shutting down.</param>
        /// <returns>Descriptor for stopping in the current state.</returns>
        public State<TState, TData> Stop(Reason reason)
        {
            return Stop(reason, _currentState.StateData);
        }

        /// <summary>
        /// Produce change descriptor to stop this FSM actor with the specified <see cref="FSMBase.Reason"/>.
        /// </summary>
        /// <param name="reason">Reason why this <see cref="FSM{TState,TData}"/> is shutting down.</param>
        /// <param name="stateData">State data.</param>
        /// <returns>Descriptor for stopping in the current state.</returns>
        public State<TState, TData> Stop(Reason reason, TData stateData)
        {
            return Stay().Using(stateData).WithStopReason(reason);
        }

        /// <summary>
        /// Composes a state function with a transformation applied to its returned state descriptor.
        /// </summary>
        public sealed class TransformHelper
        {
            /// <summary>
            /// Creates a helper for composing a state function with a state descriptor transformation.
            /// </summary>
            /// <param name="func">The state function to transform.</param>
            public TransformHelper(StateFunction func)
            {
                Func = func;
            }

            /// <summary>
            /// The state function wrapped by this helper.
            /// </summary>
            public StateFunction Func { get; }

            /// <summary>
            /// Applies a transformation to each descriptor returned by the wrapped state function.
            /// </summary>
            /// <param name="andThen">The transformation to apply to each returned state descriptor.</param>
            /// <returns>A state function that applies the transformation to its result.</returns>
            public StateFunction Using(Func<State<TState, TData>, State<TState, TData>> andThen)
            {
                State<TState, TData> ContinuedDelegate(Event<TData> @event) => andThen.Invoke(Func.Invoke(@event));
                return ContinuedDelegate;
            }
        }

        /// <summary>
        /// Creates a helper that can transform the state descriptor returned by a state function.
        /// </summary>
        /// <param name="func">The state function to wrap.</param>
        /// <returns>A helper for composing transformations onto the function's result.</returns>
        public TransformHelper Transform(StateFunction func) => new(func);

        /// <summary>
        /// Schedule named timer to deliver message after given delay, possibly repeating.
        /// Any existing timer with the same name will automatically be canceled before adding
        /// the new timer.
        /// </summary>
        /// <param name="name">identifier to be used with <see cref="CancelTimer"/>.</param>
        /// <param name="msg">message to be delivered</param>
        /// <param name="timeout">delay of first message delivery and between subsequent messages.</param>
        /// <param name="repeat">send once if false, scheduleAtFixedRate if true</param>
        public void SetTimer(string name, object msg, TimeSpan timeout, bool repeat = false)
        {
            if (DebugEvent)
                _log.Debug($"setting {(repeat ? "repeating" : "")} timer {name}/{timeout}: {msg}");

            if (_timers.TryGetValue(name, out var timer))
                timer.Cancel();

            timer = new Timer(name, msg, repeat, _timerGen.Next(), this, Context);
            timer.Schedule(Self, timeout);
            _timers[name] = timer;
        }

        /// <summary>
        /// Cancel a named <see cref="FSMBase.Timer"/>, ensuring that the message is not subsequently delivered (no race.)
        /// </summary>
        /// <param name="name">The name of the timer to cancel.</param>
        public void CancelTimer(string name)
        {
            if (DebugEvent)
                _log.Debug($"Cancelling timer {name}");

            if (_timers.TryGetValue(name, out var timer))
            {
                timer.Cancel();
                _timers.Remove(name);
            }
        }

        /// <summary>
        /// Determines whether the named timer is still active. Returns true
        /// unless the timer does not exist, has previously been cancelled, or
        /// if it was a single-shot timer whose message was already received.
        /// </summary>
        /// <param name="name">The timer name to check.</param>
        /// <returns><c>true</c> if a timer with that name is registered; otherwise, <c>false</c>.</returns>
        public bool IsTimerActive(string name)
        {
            return _timers.ContainsKey(name);
        }

        /// <summary>
        /// Set the state timeout explicitly. This method can be safely used from
        /// within a state handler.
        /// </summary>
        /// <param name="state">The state whose default timeout to set.</param>
        /// <param name="timeout">The timeout to apply on entry, or <c>null</c> to disable that state's default timeout.</param>
        public void SetStateTimeout(TState state, TimeSpan? timeout)
        {
            _stateTimeouts[state] = timeout;
        }

        // Internal API
        bool IInternalSupportsTestFSMRef<TState, TData>.IsStateTimerActive => _timeoutFuture != null;

        /// <summary>
        /// Set handler which is called upon each state transition
        /// </summary>
        /// <param name="transitionHandler">The handler to invoke for each transition.</param>
        public void OnTransition(TransitionHandler transitionHandler)
        {
            _transitionEvent.Add(transitionHandler);
        }

        /// <summary>
        /// Set the handler which is called upon termination of this FSM actor. Calling this
        /// method again will overwrite the previous contents.
        /// </summary>
        /// <param name="terminationHandler">The handler to invoke when the FSM stops.</param>
        public void OnTermination(Action<StopEvent<TState, TData>> terminationHandler)
        {
            _terminateEvent = terminationHandler;
        }

        /// <summary>
        /// Set handler which is called upon reception of unhandled FSM messages. Calling
        /// this method again will overwrite the previous contents.
        /// </summary>
        /// <param name="stateFunction">The function to try for messages not handled by the current state function.</param>
        public void WhenUnhandled(StateFunction stateFunction)
        {
            HandleEvent = OrElse(stateFunction, HandleEventDefault);
        }

        /// <summary>
        /// Verify the existence of initial state and setup timers. This should be the
        /// last call within the constructor or <see cref="ActorBase.PreStart"/> and
        /// <see cref="ActorBase.PostRestart"/>.
        /// </summary>
        /// <exception cref="IllegalStateException">
        /// This exception is thrown when this method is called before <see cref="StartWith"/> is called.
        /// </exception>
        public void Initialize()
        {
            if (_currentState != null)
                MakeTransition(_currentState);
            else
                throw new IllegalStateException("You must call StartWith before calling Initialize.");
        }

        /// <summary>
        /// Current state name
        /// </summary>
        /// <exception cref="IllegalStateException">
        /// This exception is thrown if this property is accessed before <see cref="StartWith"/> was called.
        /// </exception>
        public TState StateName
        {
            get
            {
                if (_currentState != null) 
                    return _currentState.StateName;
                throw new IllegalStateException("You must call StartWith before calling StateName.");
            }
        }

        /// <summary>
        /// Current state data
        /// </summary>
        /// <exception cref="IllegalStateException">
        /// This exception is thrown if this property is accessed before <see cref="StartWith"/> was called.
        /// </exception>
        public TData StateData
        {
            get
            {
                if (_currentState != null)
                    return _currentState.StateData;
                throw new IllegalStateException("You must call StartWith before calling StateData.");
            }
        }

        /// <summary>
        /// Return next state data (available in <see cref="OnTransition"/> handlers)
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// This exception is thrown if this property is accessed outside of an <see cref="OnTransition"/> handler.
        /// </exception>
        public TData NextStateData
        {
            get
            {
                if (_nextState != null)
                    return _nextState.StateData;
                throw new InvalidOperationException("NextStateData is only available during OnTransition");
            }
        }

        #endregion

        #region Internal implementation details

        /// <summary>
        /// Retrieves the support needed to interact with an actor's listeners.
        /// </summary>
        public ListenerSupport Listeners { get; } = new();

        /// <summary>
        /// Can be set to enable debugging on certain actions taken by the FSM
        /// </summary>
        protected bool DebugEvent;

        /// <summary>
        /// FSM state data and current timeout handling
        /// </summary>
        private State<TState, TData> _currentState;

        private ICancelable _timeoutFuture;
        private State<TState, TData> _nextState;
        private long _generation = 0L;

        /// <summary>
        /// Timer handling
        /// </summary>
        private readonly IDictionary<string, Timer> _timers = new Dictionary<string, Timer>();
        private readonly AtomicCounter _timerGen = new(0);

        /// <summary>
        /// State definitions
        /// </summary>
        private readonly Dictionary<TState, StateFunction> _stateFunctions = new();
        private readonly Dictionary<TState, TimeSpan?> _stateTimeouts = new();

        private void Register(TState name, StateFunction function, TimeSpan? timeout)
        {
            if (_stateFunctions.TryGetValue(name, out var stateFunction))
            {
                _stateFunctions[name] = OrElse(stateFunction, function);
                _stateTimeouts[name] = _stateTimeouts[name] ?? timeout;
            }
            else
            {
                _stateFunctions.Add(name, function);
                _stateTimeouts.Add(name, timeout);
            }
        }

        /// <summary>
        /// Unhandled event handler
        /// </summary>
        private StateFunction HandleEventDefault
        {
            get
            {
                return delegate(Event<TData> @event)
                {
                    _log.Warning("unhandled event {0} in state {1}", @event.FsmEvent, StateName);
                    return Stay();
                };
            }
        }

        private StateFunction _handleEvent;

        private StateFunction HandleEvent
        {
            get { return _handleEvent ??= HandleEventDefault; }
            set { _handleEvent = value; }
        }


        /// <summary>
        /// Termination handling
        /// </summary>
        private Action<StopEvent<TState, TData>> _terminateEvent = _ =>{};

        /// <summary>
        /// Transition handling
        /// </summary>
        private readonly IList<TransitionHandler> _transitionEvent = new List<TransitionHandler>();

        private void HandleTransition(TState previous, TState next)
        {
            foreach (var tran in _transitionEvent)
            {
                tran.Invoke(previous, next);
            }
        }

        /// <summary>
        /// C# port of Scala's orElse method for partial function chaining.
        ///
        /// See http://scalachina.com/api/scala/PartialFunction.html
        /// </summary>
        /// <param name="original">The original <see cref="StateFunction"/> to be called</param>
        /// <param name="fallback">The <see cref="StateFunction"/> to be called if <paramref name="original"/> returns null</param>
        /// <returns>A <see cref="StateFunction"/> which combines both the results of <paramref name="original"/> and <paramref name="fallback"/></returns>
        private static StateFunction OrElse(StateFunction original, StateFunction fallback)
        {
            State<TState, TData> Chained(Event<TData> @event)
            {
                var originalResult = original.Invoke(@event);
                if (originalResult == null) return fallback.Invoke(@event);
                return originalResult;
            }

            return Chained;
        }

        #endregion

        #region Actor methods

        /// <inheritdoc/>
        protected override bool Receive(object message)
        {
            switch (message)
            {
                case TimeoutMarker timeoutMarker:
                {
                    if (_generation == timeoutMarker.Generation)
                    {
                        ProcessMsg(StateTimeout.Instance, "state timeout");
                    }
                    return true;
                }
                case Timer timer:
                {
                    // if we don't own the timer, don't have a reference to it, or
                    // if it's an older reference - ignore it.
                    if (!ReferenceEquals(timer.Owner, this)  
                        || !_timers.TryGetValue(timer.Name, out var oldTimer) 
                        || oldTimer.Generation != timer.Generation) 
                        return true;
                    if (_timeoutFuture != null)
                    {
                        _timeoutFuture.Cancel(false);
                        _timeoutFuture = null;
                    }
                    _generation++;
                    if (!timer.Repeat)
                    {
                        _timers.Remove(timer.Name);
                    }
                    ProcessMsg(timer.Message, timer);
                    return true;
                }
                case SubscribeTransitionCallBack subscribeTransitionCallBack:
                    Context.Watch(subscribeTransitionCallBack.ActorRef);
                    Listeners.Add(subscribeTransitionCallBack.ActorRef);
                    //send the current state back as a reference point
                    subscribeTransitionCallBack.ActorRef.Tell(new CurrentState<TState>(Self, _currentState.StateName));
                    return true;
                case Listen listen:
                    Context.Watch(listen.Listener);
                    Listeners.Add(listen.Listener);
                    listen.Listener.Tell(new CurrentState<TState>(Self, _currentState.StateName));
                    return true;
                case UnsubscribeTransitionCallBack unsubscribeTransitionCallBack:
                    Context.Unwatch(unsubscribeTransitionCallBack.ActorRef);
                    Listeners.Remove(unsubscribeTransitionCallBack.ActorRef);
                    return true;
                case Deafen deafen:
                    Context.Unwatch(deafen.Listener);
                    Listeners.Remove(deafen.Listener);
                    return true;
            }

            if (_timeoutFuture != null)
            {
                _timeoutFuture.Cancel(false);
                _timeoutFuture = null;
            }
            _generation++;
            ProcessMsg(message, Sender);
            return true;
        }

        private void ProcessMsg(object any, object source)
        {
            var fsmEvent = new Event<TData>(any, _currentState.StateData);
            ProcessEvent(fsmEvent, source);
        }

        private void ProcessEvent(Event<TData> fsmEvent, object source)
        {
            if (DebugEvent)
            {
                var srcStr = GetSourceString(source);
                _log.Debug("processing {0} from {1} in state {2}", fsmEvent, srcStr, StateName);
            }

            var stateFunc = _stateFunctions[_currentState.StateName];
            var oldState = _currentState;

            State<TState, TData> nextState = default;

            if (stateFunc != null)
            {
                nextState = stateFunc(fsmEvent);
            }

            if (nextState == null)
            {
                nextState = HandleEvent(fsmEvent);
            }

            ApplyState(nextState);

            if (DebugEvent && !Equals(oldState, nextState))
            {
                _log.Debug("transition {0} -> {1}", oldState, nextState);
            }
        }

        private static string GetSourceString(object source)
        {
            if (source is string s)
                return s;

            if (source is Timer timer)
                return "timer '" + timer.Name + "'";

            if (source is IActorRef actorRef)
                return actorRef.ToString();

            return "unknown";
        }

        //Internal API
        void IInternalSupportsTestFSMRef<TState, TData>.ApplyState(State<TState, TData> upcomingState)
        {
            ApplyState(upcomingState);
        }

        private void ApplyState(State<TState, TData> nextState)
        {
            if (nextState.StopReason == null)
            {
                MakeTransition(nextState);
            }
            else
            {
                for (int i = nextState.Replies.Count - 1; i >= 0; i--)
                {
                    Sender.Tell(nextState.Replies[i]);
                }
                Terminate(nextState);
                Context.Stop(Self);
            }
        }

        private void MakeTransition(State<TState, TData> nextState)
        {
            if (!_stateFunctions.ContainsKey(nextState.StateName))
            {
                Terminate(Stay().WithStopReason(new Failure($"Next state {nextState.StateName} does not exist")));
            }
            else
            {
                for (int i = nextState.Replies.Count - 1; i >= 0; i--)
                {
                    Sender.Tell(nextState.Replies[i]);
                }
                
                // avoid boxing
                if (!EqualityComparer<TState>.Default.Equals(_currentState.StateName, nextState.StateName) || nextState.Notifies)
                {
                    _nextState = nextState;
                    HandleTransition(_currentState.StateName, nextState.StateName);
                    Listeners.Gossip(new Transition<TState>(Self, _currentState.StateName, nextState.StateName));
                    _nextState = default;
                }
                _currentState = nextState;

                var timeout = _currentState.Timeout ?? _stateTimeouts[_currentState.StateName];
                if (timeout.HasValue)
                {
                    var t = timeout.Value;
                    if (t < TimeSpan.MaxValue)
                    {
                        _timeoutFuture = Context.System.Scheduler.ScheduleTellOnceCancelable(t, Context.Self, new TimeoutMarker(_generation), Context.Self);
                    }
                }
            }
        }

        private void Terminate(State<TState, TData> upcomingState)
        {
            if (_currentState.StopReason == null)
            {
                var reason = upcomingState.StopReason;
                LogTermination(reason);
                foreach (var t in _timers)
                {
                    t.Value.Cancel();
                }
                _timers.Clear();
                _timeoutFuture?.Cancel();
                _currentState = upcomingState;

                var stopEvent = new StopEvent<TState, TData>(reason, _currentState.StateName, _currentState.StateData);
                _terminateEvent(stopEvent);
            }
        }

        /// <summary>
        /// Call the <see cref="OnTermination"/> hook if you want to retain this behavior.
        /// When overriding make sure to call base.PostStop();
        ///
        /// Please note that this method is called by default from <see cref="ActorBase.PreRestart"/> so
        /// override that one if <see cref="OnTermination"/> shall not be called during restart.
        /// </summary>
        protected override void PostStop()
        {
            /*
             * Setting this instance's state to Terminated does no harm during restart, since
             * the new instance will initialize fresh using StartWith.
             */
            Terminate(Stay().WithStopReason(Shutdown.Instance));
            base.PostStop();
        }

        #endregion

        /// <summary>
        /// By default, <see cref="FSMBase.Failure"/> is logged at error level and other
        /// reason types are not logged. It is possible to override this behavior.
        /// </summary>
        /// <param name="reason">The reason this FSM is terminating.</param>
        protected virtual void LogTermination(Reason reason)
        {
            if (reason is Failure failure)
            {
                if (failure.Cause is Exception exception)
                {
                    _log.Error(exception, "terminating due to Failure");
                }
                else
                {
                    _log.Error(failure.Cause is null? "null": failure.Cause.ToString());
                }
            }
        }
    }

    /// <summary>
    /// Marker interface to let the setting "akka.actor.debug.fsm" control if logging should occur in <see cref="FSM{TS,TD}"/>
    /// </summary>
    // ReSharper disable once InconsistentNaming
    public interface ILoggingFSM { }
}
