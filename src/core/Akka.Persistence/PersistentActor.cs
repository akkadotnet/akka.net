//-----------------------------------------------------------------------
// <copyright file="PersistentActor.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Actor.Internal;
using Akka.Configuration;
using System.Threading.Tasks;

namespace Akka.Persistence
{
    #nullable enable 
    /// <summary>
    /// Sent to a <see cref="PersistentActor"/> when the journal replay has been finished.
    /// </summary>
    [Serializable]
    public sealed class RecoveryCompleted : INoSerializationVerificationNeeded
    {
        /// <summary>
        /// The singleton instance of <see cref="RecoveryCompleted"/>.
        /// </summary>
        public static readonly RecoveryCompleted Instance = new();
        private RecoveryCompleted(){}

        public override bool Equals(object? obj) => obj is RecoveryCompleted;
        public override int GetHashCode() => nameof(RecoveryCompleted).GetHashCode();
    }

    /// <summary>
    /// Recovery mode configuration object to be return in <see cref="Eventsourced.Recovery"/>
    /// 
    /// By default recovers from latest snapshot replays through to the last available event (last sequenceNr).
    /// 
    /// Recovery will start from a snapshot if the persistent actor has previously saved one or more snapshots
    /// and at least one of these snapshots matches the specified <see cref="FromSnapshot"/> criteria.
    /// Otherwise, recovery will start from scratch by replaying all stored events.
    /// 
    /// If recovery starts from a snapshot, the <see cref="PersistentActor"/> is offered that snapshot with a
    /// <see cref="SnapshotOffer"/> message, followed by replayed messages, if any, that are younger than the snapshot, up to the
    /// specified upper sequence number bound (<see cref="ToSequenceNr"/>).
    /// </summary>
    [Serializable]
    public sealed class Recovery : INoSerializationVerificationNeeded
    {
        /// <summary>
        /// Recovers from the latest available snapshot and replays events through the latest sequence number.
        /// </summary>
        public static Recovery Default { get; } = new(SnapshotSelectionCriteria.Latest);

        /// <summary>
        /// Convenience method for skipping recovery in <see cref="PersistentActor"/>.
        /// 
        /// It will still retrieve previously highest sequence number so that new events are persisted with
        /// higher sequence numbers rather than starting from 1 and assuming that there are no
        /// previous event with that sequence number.
        /// </summary>
        public static Recovery None { get; } = new(SnapshotSelectionCriteria.None, 0);

        /// <summary>
        /// Initializes a new instance of the <see cref="Recovery"/> class.
        /// </summary>
        public Recovery() : this(SnapshotSelectionCriteria.Latest)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="Recovery"/> class.
        /// </summary>
        /// <param name="fromSnapshot">Criteria for selecting a saved snapshot from which recovery should start. Default is latest(= youngest) snapshot.</param>
        public Recovery(SnapshotSelectionCriteria fromSnapshot) : this(fromSnapshot, long.MaxValue)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="Recovery"/> class.
        /// </summary>
        /// <param name="fromSnapshot">Criteria for selecting a saved snapshot from which recovery should start. Default is latest(= youngest) snapshot.</param>
        /// <param name="toSequenceNr">Upper, inclusive sequence number bound for recovery. Default is no upper bound.</param>
        public Recovery(SnapshotSelectionCriteria fromSnapshot, long toSequenceNr) : this(fromSnapshot, toSequenceNr, long.MaxValue)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="Recovery"/> class.
        /// </summary>
        /// <param name="fromSnapshot">Criteria for selecting a saved snapshot from which recovery should start. Default is latest(= youngest) snapshot.</param>
        /// <param name="toSequenceNr">Upper, inclusive sequence number bound for recovery. Default is no upper bound.</param>
        /// <param name="replayMax">Maximum number of messages to replay. Default is no limit.</param>
        public Recovery(SnapshotSelectionCriteria? fromSnapshot = null, long toSequenceNr = long.MaxValue, long replayMax = long.MaxValue)
        {
            FromSnapshot = fromSnapshot ?? SnapshotSelectionCriteria.Latest;
            ToSequenceNr = toSequenceNr;
            ReplayMax = replayMax;
        }

        /// <summary>
        /// Criteria for selecting a saved snapshot from which recovery should start. Default is latest (= youngest) snapshot.
        /// </summary>
        public SnapshotSelectionCriteria FromSnapshot { get; }

        /// <summary>
        /// Upper, inclusive sequence number bound for recovery. Default is no upper bound.
        /// </summary>
        public long ToSequenceNr { get; }

        /// <summary>
        /// Maximum number of messages to replay. Default is no limit.
        /// </summary>
        public long ReplayMax { get; }
    }

    /// <summary>
    /// Exception thrown when persistent actor recovery exceeds its configured timeout.
    /// </summary>
    public sealed class RecoveryTimedOutException : AkkaException
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="RecoveryTimedOutException"/> class.
        /// </summary>
        public RecoveryTimedOutException()
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="RecoveryTimedOutException"/> class.
        /// </summary>
        /// <param name="message">The message that describes the error.</param>
        /// <param name="cause">The exception that is the cause of the current exception.</param>
        public RecoveryTimedOutException(string message, Exception? cause = null) : base(message, cause)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="RecoveryTimedOutException"/> class.
        /// </summary>
        /// <param name="info">The <see cref="SerializationInfo" /> that holds the serialized object data about the exception being thrown.</param>
        /// <param name="context">The <see cref="StreamingContext" /> that contains contextual information about the source or destination.</param>
        public RecoveryTimedOutException(SerializationInfo info, StreamingContext context) : base(info, context)
        {
        }
    }

    /// <summary>
    /// This defines how to handle the current received message which failed to stash, when the size
    /// of the Stash exceeding the capacity of the Stash.
    /// </summary>
    public interface IStashOverflowStrategy { }

    /// <summary>
    /// Discard the message to <see cref="DeadLetterActorRef"/>
    /// </summary>
    public class DiscardToDeadLetterStrategy : IStashOverflowStrategy
    {
        /// <summary>
        /// The singleton instance of <see cref="DiscardToDeadLetterStrategy"/>.
        /// </summary>
        public static DiscardToDeadLetterStrategy Instance { get; } = new();

        private DiscardToDeadLetterStrategy() { }
    }

    /// <summary>
    /// Throw <see cref="StashOverflowException"/>, hence the persistent actor will start recovery
    /// if guarded by default supervisor strategy.
    /// Be careful if used together with <see cref="Eventsourced.Persist{TEvent}(TEvent,Action{TEvent})"/>
    /// or <see cref="Eventsourced.PersistAll{TEvent}(IEnumerable{TEvent},Action{TEvent})"/>
    /// or has many messages needed to replay.
    /// </summary>
    public class ThrowOverflowExceptionStrategy : IStashOverflowStrategy
    {
        /// <summary>
        /// The singleton instance of <see cref="ThrowOverflowExceptionStrategy"/>.
        /// </summary>
        public static ThrowOverflowExceptionStrategy Instance { get; } = new();

        private ThrowOverflowExceptionStrategy() { }
    }

    /// <summary>
    /// Reply to sender with predefined response, and discard the received message silently.
    /// </summary>
    public sealed class ReplyToStrategy : IStashOverflowStrategy
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="ReplyToStrategy"/> class.
        /// </summary>
        /// <param name="response">Message sent to the sender when a message cannot be stashed.</param>
        public ReplyToStrategy(object response)
        {
            Response = response;
        }

        /// <summary>
        /// The message replying to sender with
        /// </summary>
        public object Response { get; }
    }

    /// <summary>
    /// Implement this interface in order to configure the <see cref="IStashOverflowStrategy"/>
    /// for the internal stash of the persistent actor.
    /// An instance of this class must be instantiable using a no-args constructor.
    /// </summary>
    public interface IStashOverflowStrategyConfigurator
    {
        IStashOverflowStrategy Create(Config config);
    }

    /// <summary>
    /// Configures the internal stash to throw when it cannot stash a message.
    /// </summary>
    public sealed class ThrowExceptionConfigurator : IStashOverflowStrategyConfigurator
    {
        /// <summary>
        /// Creates the throw-on-overflow stash strategy.
        /// </summary>
        /// <param name="config">Actor system configuration used by the persistence extension.</param>
        /// <returns>The singleton <see cref="ThrowOverflowExceptionStrategy"/> strategy.</returns>
        public IStashOverflowStrategy Create(Config config)
        {
            return ThrowOverflowExceptionStrategy.Instance;
        }
    }

    /// <summary>
    /// Configures the internal stash to discard messages that do not fit.
    /// </summary>
    public sealed class DiscardConfigurator : IStashOverflowStrategyConfigurator
    {
        /// <summary>
        /// Creates the discard-on-overflow stash strategy.
        /// </summary>
        /// <param name="config">Actor system configuration used by the persistence extension.</param>
        /// <returns>The singleton <see cref="DiscardToDeadLetterStrategy"/> strategy.</returns>
        public IStashOverflowStrategy Create(Config config)
        {
            return DiscardToDeadLetterStrategy.Instance;
        }
    }

    /// <summary>
    /// Persistent actor - can be used to implement command or eventsourcing.
    /// </summary>
    public abstract class PersistentActor : Eventsourced
    {
        /// <inheritdoc/>
        protected override bool Receive(object message)
        {
            return ReceiveCommand(message);
        }
    }

    /// <summary>
    /// Persistent actor - can be used to implement command or eventsourcing.
    /// </summary>
    public abstract class UntypedPersistentActor : Eventsourced
    {
        /// <inheritdoc/>
        protected override bool Receive(object message)
        {
            return ReceiveCommand(message);
        }

        /// <inheritdoc/>
        protected sealed override bool ReceiveCommand(object message)
        {
            OnCommand(message);
            return true;
        }

        /// <inheritdoc/>
        protected sealed override bool ReceiveRecover(object message)
        {
            OnRecover(message);
            return true;
        }

        /// <summary>
        /// Handles an incoming command.
        /// </summary>
        /// <param name="message">Command received by the actor.</param>
        protected abstract void OnCommand(object message);

        /// <summary>
        /// Handles a message delivered during recovery.
        /// </summary>
        /// <param name="message">Snapshot, persistent event, or recovery completion message.</param>
        protected abstract void OnRecover(object message);

        /// <summary>
        /// Changes the actor's behavior and replaces the current receive handler with the specified handler.
        /// </summary>
        /// <param name="receive">The new message handler.</param>
        protected void Become(UntypedReceive receive)
        {
            Context.Become(receive);
        }

        /// <summary>
        /// Changes the actor's behavior and replaces the current receive handler with the specified handler.
        /// The current handler is stored on a stack, and you can revert to it by calling <see cref="IActorContext.UnbecomeStacked"/>
        /// <remarks>Please note, that in order to not leak memory, make sure every call to <see cref="BecomeStacked"/>
        /// is matched with a call to <see cref="IActorContext.UnbecomeStacked"/>.</remarks>
        /// </summary>
        /// <param name="receive">The new message handler.</param>
        protected void BecomeStacked(UntypedReceive receive)
        {
            Context.BecomeStacked(receive);
        }

        /// <summary>
        /// Gets the untyped actor context for this persistent actor.
        /// </summary>
        protected new static IUntypedActorContext Context => (IUntypedActorContext)ActorBase.Context;
    }

    /// <summary>
    /// Persistent actor that configures recovery and command handling with registered message handlers.
    /// </summary>
    public abstract class ReceivePersistentActor : UntypedPersistentActor, IInitializableActor
    {
        private bool _shouldUnhandle = true;
        private readonly Stack<ReceiveActorHandlers> _matchCommandBuilders = new();
        private readonly Stack<ReceiveActorHandlers> _matchRecoverBuilders = new();
        private ReceiveActorHandlers _partialReceiveCommand = null!;
        private ReceiveActorHandlers _partialReceiveRecover = null!;
        private bool _hasBeenInitialized;

        /// <summary>
        /// Initializes a new instance of the <see cref="ReceivePersistentActor"/> class.
        /// </summary>
        protected ReceivePersistentActor()
        {
            PrepareConfigureMessageHandlers();
        }

        void IInitializableActor.Init()
        {
            //This might be called directly after the constructor, or when the same actor instance has been returned
            //during recreate. Make sure what happens here is idempotent
            if (!_hasBeenInitialized)	//Do not perform this when "recreating" the same instance
            {
                _partialReceiveCommand = _matchCommandBuilders.Pop();
                _partialReceiveRecover = _matchRecoverBuilders.Pop();
                _hasBeenInitialized = true;
            }
        }
        
        /// <summary>
        /// Creates and pushes a new MatchBuilder
        /// </summary>
        private void PrepareConfigureMessageHandlers()
        {
            _matchCommandBuilders.Push(new ReceiveActorHandlers());
            _matchRecoverBuilders.Push(new ReceiveActorHandlers());
        }

        /// <summary>
        /// Changes the actor's command behavior and replaces the current receive command handler with the specified handler.
        /// </summary>
        /// <param name="configure">Configures the new handler by calling the different Receive overloads.</param>
        protected void Become(Action configure)
        {
            var newHandler = CreateNewHandler(configure);
            base.Become(m => ExecutePartialMessageHandler(m, newHandler));
        }

        /// <summary>
        /// Changes the actor's command behavior and replaces the current receive command handler with the specified handler.
        /// The current handler is stored on a stack, and you can revert to it by calling <see cref="ActorBase.UnbecomeStacked"/>
        /// <remarks>Please note, that in order to not leak memory, make sure every call to <see cref="BecomeStacked"/>
        /// is matched with a call to <see cref="ActorBase.UnbecomeStacked"/>.</remarks>
        /// </summary>
        /// <param name="configure">Configures the new handler by calling the different Command overloads.</param>
        protected void BecomeStacked(Action configure)
        {
            var newHandler = CreateNewHandler(configure);
            base.BecomeStacked(m => ExecutePartialMessageHandler(m, newHandler));
        }

        /// <inheritdoc/>
        protected sealed override void OnCommand(object message)
        {
            ExecutePartialMessageHandler(message, _partialReceiveCommand);
        }

        /// <inheritdoc/>
        protected sealed override void OnRecover(object message)
        {
            ExecutePartialMessageHandler(message, _partialReceiveRecover);
        }

        private void ExecutePartialMessageHandler(object message, ReceiveActorHandlers partialAction)
        {
            var wasHandled = partialAction.TryHandle(message);
            if (!wasHandled && _shouldUnhandle)
                Unhandled(message);
        }

        private Action<T> WrapAsyncHandler<T>(Func<T, Task> asyncHandler)
        {
            return m =>
            {
                RunTask(Wrap);
                return;
                Task Wrap() => asyncHandler(m);
            };
        }

        #region Recover helper methods

        private void EnsureMayConfigureRecoverHandlers()
        {
            if (_matchRecoverBuilders.Count <= 0)
                throw new InvalidOperationException("You may only call Recover-methods when constructing the actor and inside Become().");
        }

        /// <summary>
        /// Registers an action handler for recovered messages of type <typeparamref name="T"/>.
        /// </summary>
        /// <typeparam name="T">Type of recovered message to handle.</typeparam>
        /// <param name="handler">Action invoked for each matching recovered message.</param>
        /// <param name="shouldHandle">Optional predicate that must return true for the handler to run.</param>
        protected void Recover<T>(Action<T> handler, Predicate<T>? shouldHandle = null)
        {
            // A predicate-less, always-handling registration for object must be the last handler added -
            // exactly what RecoverAny already requires - so route it there instead of a typed registration.
            if (typeof(T) == typeof(object) && shouldHandle == null)
            {
                RecoverAny(message => handler((T)message));
                return;
            }

            AddGenericReceiveHandler(shouldHandle, msg =>
            {
                handler(msg);
                return true;
            }, isRecover: true);
        }

        private void AddGenericReceiveHandler<T>(Predicate<T>? shouldHandle, Func<T, bool> handler, bool isRecover)
        {
            if(isRecover)
                EnsureMayConfigureRecoverHandlers();
            else
                EnsureMayConfigureCommandHandlers();

            var handlerSet = isRecover ? _matchRecoverBuilders.Peek() : _matchCommandBuilders.Peek();

            handlerSet.AddGenericReceiveHandler<T>(shouldHandle, handler);
        }

        private void AddTypedReceiveHandler(Type messageType, Predicate<object>? shouldHandle, Func<object, bool> handler, bool isRecover)
        {
            // isRecover branches here (this used to always call EnsureMayConfigureRecoverHandlers(), which
            // broke Command(Type, ...) inside Become - Become only pushes a frame onto _matchCommandBuilders).
            if (isRecover)
                EnsureMayConfigureRecoverHandlers();
            else
                EnsureMayConfigureCommandHandlers();

            var handlerSet = isRecover ? _matchRecoverBuilders.Peek() : _matchCommandBuilders.Peek();

            handlerSet.AddTypedReceiveHandler(messageType, shouldHandle, handler);
        }

        /// <summary>
        /// Registers a handler for recovered messages of type <typeparamref name="T"/> when the predicate accepts them.
        /// </summary>
        /// <typeparam name="T">Type of recovered message to handle.</typeparam>
        /// <param name="shouldHandle">Predicate that determines whether the handler accepts the message.</param>
        /// <param name="handler">Action invoked for an accepted recovered message.</param>
        protected void Recover<T>(Predicate<T> shouldHandle, Action<T> handler)
        {
            Recover(handler, shouldHandle);
        }

        /// <summary>
        /// Registers an action handler for recovered messages of the specified type.
        /// </summary>
        /// <param name="messageType">Type of recovered message to handle.</param>
        /// <param name="handler">Action invoked for each matching recovered message.</param>
        /// <param name="shouldHandle">Optional predicate that must return true for the handler to run.</param>
        protected void Recover(Type messageType, Action<object> handler, Predicate<object>? shouldHandle = null)
        {
            // Same rationale as the generic Recover<T>(Action<T>, ...) overload above.
            if (messageType == typeof(object) && shouldHandle == null)
            {
                RecoverAny(handler);
                return;
            }

            AddTypedReceiveHandler(messageType, shouldHandle, msg =>
            {
                handler(msg);
                return true;
            }, isRecover: true);
        }

        /// <summary>
        /// Registers a handler for recovered messages of the specified type when the predicate accepts them.
        /// </summary>
        /// <param name="messageType">Type of recovered message to handle.</param>
        /// <param name="shouldHandle">Predicate that determines whether the handler accepts the message.</param>
        /// <param name="handler">Action invoked for an accepted recovered message.</param>
        protected void Recover(Type messageType, Predicate<object> shouldHandle, Action<object> handler)
        {
            Recover(messageType, handler, shouldHandle);
        }

        /// <summary>
        /// Registers a handler that returns whether it handled recovered messages of type <typeparamref name="T"/>.
        /// </summary>
        /// <typeparam name="T">Type of recovered message to handle.</typeparam>
        /// <param name="handler">Handler invoked for recovered messages; return true when the message is handled.</param>
        protected void Recover<T>(Func<T, bool> handler)
        {
            AddGenericReceiveHandler(null, handler, isRecover: true);
        }

        /// <summary>
        /// Registers a handler that returns whether it handled recovered messages of the specified type.
        /// </summary>
        /// <param name="messageType">Type of recovered message to handle.</param>
        /// <param name="handler">Handler invoked for matching recovered messages; return true when a message is handled.</param>
        protected void Recover(Type messageType, Func<object, bool> handler)
        {
            AddTypedReceiveHandler(messageType, null, handler, isRecover: true);
        }

        /// <summary>
        /// Registers a handler for any recovered message.
        /// </summary>
        /// <param name="handler">Action invoked for recovered messages not handled by earlier registered handlers.</param>
        protected void RecoverAny(Action<object> handler)
        {
            EnsureMayConfigureRecoverHandlers();
            var handlerSet = _matchRecoverBuilders.Peek();
            handlerSet.AddReceiveAnyHandler(handler);
        }

        #endregion

        #region Command helper methods
        
        private void EnsureMayConfigureCommandHandlers()
        {
            if (_matchCommandBuilders.Count <= 0)
                throw new InvalidOperationException("You may only call Command-methods when constructing the actor and inside Become().");
        }

        /// <summary>
        /// Registers an asynchronous handler for incoming command of the specified type <typeparamref name="T"/>.
        /// If <paramref name="shouldHandle"/>!=<c>null</c> then it must return true before a message is passed to <paramref name="handler"/>.
        /// <remarks>The actor will be suspended until the task returned by <paramref name="handler"/> completes, including the <see cref="Eventsourced.Persist{TEvent}(TEvent, Action{TEvent})" /> and
        /// <see cref="Eventsourced.PersistAll{TEvent}(IEnumerable{TEvent}, Action{TEvent})" /> calls.</remarks>
        /// <remarks>This method may only be called when constructing the actor or from <see cref="Become(System.Action)"/> or <see cref="BecomeStacked"/>.</remarks>
        /// <remarks>Note that handlers registered prior to this may have handled the message already.
        /// In that case, this handler will not be invoked.</remarks>
        /// </summary>
        /// <typeparam name="T">The type of the message</typeparam>
        /// <param name="handler">The message handler that is invoked for incoming messages of the specified type <typeparamref name="T"/></param>
        /// <param name="shouldHandle">When not <c>null</c> it is used to determine if the message matches.</param>
        protected void CommandAsync<T>(Func<T, Task> handler, Predicate<T>? shouldHandle = null)
        {
            Command(WrapAsyncHandler(handler), shouldHandle);
        }

        /// <summary>
        /// Registers an asynchronous handler for incoming command of the specified type <typeparamref name="T"/>.
        /// If <paramref name="shouldHandle"/>!=<c>null</c> then it must return true before a message is passed to <paramref name="handler"/>.
        /// <remarks>The actor will be suspended until the task returned by <paramref name="handler"/> completes, including the <see cref="Eventsourced.Persist{TEvent}(TEvent, Action{TEvent})" /> and
        /// <see cref="Eventsourced.PersistAll{TEvent}(IEnumerable{TEvent}, Action{TEvent})" /> calls.</remarks>
        /// <remarks>This method may only be called when constructing the actor or from <see cref="Become(System.Action)"/> or <see cref="BecomeStacked"/>.</remarks>
        /// <remarks>Note that handlers registered prior to this may have handled the message already.
        /// In that case, this handler will not be invoked.</remarks>
        /// </summary>
        /// <typeparam name="T">The type of the message</typeparam>
        /// <param name="shouldHandle">When not <c>null</c> it is used to determine if the message matches.</param>
        /// <param name="handler">The message handler that is invoked for incoming messages of the specified type <typeparamref name="T"/></param>
        protected void CommandAsync<T>(Predicate<T> shouldHandle, Func<T, Task> handler)
        {
            Command(shouldHandle, WrapAsyncHandler(handler));
        }

        /// <summary>
        /// Registers an asynchronous handler for incoming command of the specified type <paramref name="messageType"/>.
        /// If <paramref name="shouldHandle"/>!=<c>null</c> then it must return true before a message is passed to <paramref name="handler"/>.
        /// <remarks>The actor will be suspended until the task returned by <paramref name="handler"/> completes, including the <see cref="Eventsourced.Persist{TEvent}(TEvent, Action{TEvent})" /> and
        /// <see cref="Eventsourced.PersistAll{TEvent}(IEnumerable{TEvent}, Action{TEvent})" /> calls.</remarks>
        /// <remarks>This method may only be called when constructing the actor or from <see cref="Become(System.Action)"/> or <see cref="BecomeStacked"/>.</remarks>
        /// <remarks>Note that handlers registered prior to this may have handled the message already.
        /// In that case, this handler will not be invoked.</remarks>
        /// </summary>
        /// <param name="messageType">The type of the message</param>
        /// <param name="handler">The message handler that is invoked for incoming messages of the specified type <paramref name="messageType"/></param>
        /// <param name="shouldHandle">When not <c>null</c> it is used to determine if the message matches.</param>
        protected void CommandAsync(Type messageType, Func<object, Task> handler, Predicate<object>? shouldHandle = null)
        {
            Command(messageType, WrapAsyncHandler(handler), shouldHandle);
        }

        /// <summary>
        /// Registers an asynchronous handler for incoming command of the specified type <paramref name="messageType"/>.
        /// If <paramref name="shouldHandle"/>!=<c>null</c> then it must return true before a message is passed to <paramref name="handler"/>.
        /// <remarks>The actor will be suspended until the task returned by <paramref name="handler"/> completes, including the <see cref="Eventsourced.Persist{TEvent}(TEvent, Action{TEvent})" /> and
        /// <see cref="Eventsourced.PersistAll{TEvent}(IEnumerable{TEvent}, Action{TEvent})" /> calls.</remarks>
        /// <remarks>This method may only be called when constructing the actor or from <see cref="Become(System.Action)"/> or <see cref="BecomeStacked"/>.</remarks>
        /// <remarks>Note that handlers registered prior to this may have handled the message already.
        /// In that case, this handler will not be invoked.</remarks>
        /// </summary>
        /// <param name="messageType">The type of the message</param>
        /// <param name="shouldHandle">When not <c>null</c> it is used to determine if the message matches.</param>
        /// <param name="handler">The message handler that is invoked for incoming messages of the specified type <paramref name="messageType"/></param>
        protected void CommandAsync(Type messageType, Predicate<object> shouldHandle, Func<object, Task> handler)
        {
            Command(messageType, shouldHandle, WrapAsyncHandler(handler));
        }

        /// <summary>
        /// Registers an asynchronous handler for incoming command of any type.
        /// <remarks>The actor will be suspended until the task returned by <paramref name="handler"/> completes, including the <see cref="Eventsourced.Persist{TEvent}(TEvent, Action{TEvent})" /> and
        /// <see cref="Eventsourced.PersistAll{TEvent}(IEnumerable{TEvent}, Action{TEvent})" /> calls.</remarks>
        /// <remarks>This method may only be called when constructing the actor or from <see cref="Become(System.Action)"/> or <see cref="BecomeStacked"/>.</remarks>
        /// <remarks>Note that handlers registered prior to this may have handled the message already.
        /// In that case, this handler will not be invoked.</remarks>
        /// </summary>
        /// <param name="handler">The message handler that is invoked for incoming messages of any type</param>
        protected void CommandAnyAsync(Func<object, Task> handler)
        {
            CommandAny(WrapAsyncHandler(handler));
        }

        /// <summary>
        /// Registers a handler for incoming commands of type <typeparamref name="T"/>.
        /// </summary>
        /// <typeparam name="T">Type of command to handle.</typeparam>
        /// <param name="handler">Action invoked for each matching command.</param>
        /// <param name="shouldHandle">Optional predicate that must return true for the handler to run.</param>
        protected void Command<T>(Action<T> handler, Predicate<T>? shouldHandle = null)
        {
            EnsureMayConfigureCommandHandlers();

            // A predicate-less, always-handling registration for object must be the last handler added -
            // exactly what CommandAny already requires - so route it there instead of a typed registration.
            if (typeof(T) == typeof(object) && shouldHandle == null)
            {
                CommandAny(message => handler((T)message));
                return;
            }

            AddGenericReceiveHandler(shouldHandle, msg =>
            {
                handler(msg);
                return true;
            }, isRecover: false);
        }

        /// <summary>
        /// Registers a handler for commands of type <typeparamref name="T"/> when the predicate accepts them.
        /// </summary>
        /// <typeparam name="T">Type of command to handle.</typeparam>
        /// <param name="shouldHandle">Predicate that determines whether the handler accepts the command.</param>
        /// <param name="handler">Action invoked for an accepted command.</param>
        protected void Command<T>(Predicate<T> shouldHandle, Action<T> handler)
        {
            Command(handler, shouldHandle);
        }

        /// <summary>
        /// Registers a handler for incoming commands of the specified type.
        /// </summary>
        /// <param name="messageType">Type of command to handle.</param>
        /// <param name="handler">Action invoked for each matching command.</param>
        /// <param name="shouldHandle">Optional predicate that must return true for the handler to run.</param>
        protected void Command(Type messageType, Action<object> handler, Predicate<object>? shouldHandle = null)
        {
            EnsureMayConfigureCommandHandlers();

            // Same rationale as the generic Command<T>(Action<T>, ...) overload above.
            if (messageType == typeof(object) && shouldHandle == null)
            {
                CommandAny(handler);
                return;
            }

            AddTypedReceiveHandler(messageType, shouldHandle, msg =>
            {
                handler(msg);
                return true;
            }, isRecover: false);
        }

        /// <summary>
        /// Registers a handler for commands of the specified type when the predicate accepts them.
        /// </summary>
        /// <param name="messageType">Type of command to handle.</param>
        /// <param name="shouldHandle">Predicate that determines whether the handler accepts the command.</param>
        /// <param name="handler">Action invoked for an accepted command.</param>
        protected void Command(Type messageType, Predicate<object> shouldHandle, Action<object> handler)
        {
            Command(messageType, handler, shouldHandle);
        }

        /// <summary>
        /// Registers a handler for commands of type <typeparamref name="T"/> that reports whether it handled each command.
        /// </summary>
        /// <typeparam name="T">Type of command to handle.</typeparam>
        /// <param name="handler">Handler invoked for matching commands; return true when a command is handled.</param>
        protected void Command<T>(Func<T, bool> handler)
        {
            EnsureMayConfigureCommandHandlers();

            AddGenericReceiveHandler(null, handler, isRecover: false);
        }

        /// <summary>
        /// Registers a handler for commands of the specified type that reports whether it handled each command.
        /// </summary>
        /// <param name="messageType">Type of command to handle.</param>
        /// <param name="handler">Handler invoked for matching commands; return true when a command is handled.</param>
        protected void Command(Type messageType, Func<object, bool> handler)
        {
            EnsureMayConfigureCommandHandlers();
            AddTypedReceiveHandler(messageType, null, handler, isRecover: false);
        }

        /// <summary>
        /// Registers a handler for incoming commands of any type.
        /// </summary>
        /// <param name="handler">Action invoked for commands not handled by earlier registered handlers.</param>
        protected void Command(Action<object> handler)
        {
            EnsureMayConfigureCommandHandlers();
            _matchCommandBuilders.Peek().AddReceiveAnyHandler(handler);
        }

        /// <summary>
        /// Registers a catch-all handler for incoming commands.
        /// </summary>
        /// <param name="handler">Action invoked for each command not handled by an earlier registered handler.</param>
        protected void CommandAny(Action<object> handler)
        {
            EnsureMayConfigureCommandHandlers();
            _matchCommandBuilders.Peek().AddReceiveAnyHandler(handler);
        }

        private ReceiveActorHandlers CreateNewHandler(Action configure)
        {
            _matchCommandBuilders.Push(new ReceiveActorHandlers());
            configure();
            var newHandler = _matchCommandBuilders.Pop();
            return newHandler;
        }

        #endregion
    }
}
