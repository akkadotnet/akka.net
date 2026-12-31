//-----------------------------------------------------------------------
// <copyright file="ActorBase.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using Akka.Actor.Internal;
using Akka.Actor.Scheduler;
using Akka.Event;
using Akka.Serialization.V2;

namespace Akka.Actor
{
    /// <summary>
    /// Classes for passing status back to the sender.
    /// Used for internal ACKing protocol, but also exposed as a utility class for user-specific ACKing if needed.
    /// </summary>
    public abstract class Status
    {
        /// <summary>
        /// Indicates the success of some operation which has been performed
        /// </summary>
        [AkkaSerializable(Manifest = "STS")]
        public sealed class Success : Status
        {
            public static readonly Success Instance = new(null);

            /// <summary>
            /// An optional value supplied by the operation that completed successfully.
            /// </summary>
            [AkkaField(1)]
            public readonly object Status;

            /// <summary>
            /// Initializes a successful status with an optional result value.
            /// </summary>
            /// <param name="status">The result value to carry with the success status.</param>
            public Success(object status)
            {
                Status = status;
            }

            public override string ToString() => Status is null ? "Success" : $"Success: {Status}";
        }

        /// <summary>
        /// Indicates the failure of some operation that was requested and includes an
        /// <see cref="Exception"/> describing the underlying cause of the problem.
        /// </summary>
        public sealed class Failure : Status
        {
            /// <summary>
            /// The cause of the failure
            /// </summary>
            public readonly Exception Cause;

            /// <summary>
            /// The source state of the failure
            /// It can be used to send the command message back
            /// </summary>
            public readonly object State;

            /// <summary>
            /// Initializes a new instance of the <see cref="Failure"/> class.
            /// </summary>
            /// <param name="cause">The cause of the failure</param>
            public Failure(Exception cause)
            {
                Cause = cause;
                State = null;
            }

            /// <summary>
            /// Initializes a new instance of the <see cref="Failure"/> class.
            /// </summary>
            /// <param name="cause">The cause of the failure</param>
            /// <param name="state">The source state of the failure</param>
            public Failure(Exception cause, object state)
            {
                Cause = cause;
                State = state;
            }

            public override string ToString()
                => State is null ? $"Failure: {Cause}" : $"Failure[{State}]: {Cause}";
        }
    }

    /// <summary>
    ///     Interface ILogReceive
    /// </summary>
    public interface ILogReceive
    {
    }

    /// <summary>
    /// Contains things needed by the framework
    /// </summary>
    public interface IInternalActor
    {
        /// <summary>Gets the context for this instance.</summary>
        /// <value>The context.</value>
        /// <exception cref="NotSupportedException">
        /// This exception is thrown if there is no active Context. The most likely cause is due to use of async operations from within this actor.
        /// </exception>
        IActorContext ActorContext { get; }
    }

    /// <summary>
    ///     Class ActorBase.
    /// </summary>
    public abstract partial class ActorBase : IInternalActor
    {
        private IActorRef _clearedSelf;
        private bool HasBeenCleared => _clearedSelf != null;

        /// <summary>
        ///     Initializes a new instance of the <see cref="ActorBase" /> class.
        /// </summary>
        /// <exception cref="ActorInitializationException">
        /// This exception is thrown when an actor is created using <c>new</c>. Always create actors using an ActorContext/System.
        /// </exception>
        protected ActorBase()
        {
            if (ActorCell.Current == null)
                throw new ActorInitializationException("Do not create actors using 'new', always create them using an ActorContext/System");

            if (this is IWithTimers withTimers)
                withTimers.Timers = new Scheduler.TimerScheduler(Context);

            Context.Become(Receive);
        }

        /// <summary>
        ///     Gets the sending ActorRef of the current message
        /// </summary>
        /// <value>The sender ActorRef</value>
        protected IActorRef Sender => Context.Sender;

        /// <summary>
        ///     Gets the self ActorRef
        /// </summary>
        /// <value>Self ActorRef</value>
        protected IActorRef Self => HasBeenCleared ? _clearedSelf : Context.Self;

        /// <summary>
        ///     Gets the context.
        /// </summary>
        /// <value>The context.</value>
        /// <exception cref="NotSupportedException">
        /// This exception is thrown if there is no active ActorContext. The most likely cause is due to use of async operations from within this actor.
        /// </exception>
        IActorContext IInternalActor.ActorContext => Context;

        /// <summary>
        ///     Gets the context.
        /// </summary>
        /// <value>The context.</value>
        /// <exception cref="NotSupportedException">
        /// This exception is thrown if there is no active Context. The most likely cause is due to use of async operations from within this actor.
        /// </exception>
        protected static IActorContext Context
        {
            get
            {
                var context = InternalCurrentActorCellKeeper.Current;
                if (context == null)
                    throw new NotSupportedException(
                        "There is no active ActorContext, this is most likely due to use of async operations from within this actor.");

                return context.ActorHasBeenCleared ? null : context;
            }
        }

        /// <summary>
        /// Intercepts timer messages, invokes the current behavior, and reports unhandled messages.
        /// </summary>
        /// <param name="receive">The actor behavior currently handling messages.</param>
        /// <param name="message">The message being processed.</param>
        /// <returns><c>true</c> if the behavior handled the message or the message was intercepted; otherwise, <c>false</c>.</returns>
        protected internal virtual bool AroundReceive(Receive receive, object message)
        {
            if (message is TimerScheduler.ITimerMsg tm)
            {
                if (this is IWithTimers { Timers: TimerScheduler timers })
                {
                    switch (timers.InterceptTimerMsg(Context.System.Log, tm))
                    {
                        case IAutoReceivedMessage m:
                            ((ActorCell)Context).AutoReceiveMessage(new Envelope(m, Self));
                            return true;

                        case null:
                            // discard
                            return true;

                        case var m:
                            if (this is IActorStash)
                            {
                                var actorCell = (ActorCell)Context;
                                // this is important for stash interaction, as stash will look directly at currentMessage #24557
                                actorCell.CurrentMessage = m;
                            }
                            message = m;
                            break;
                    }
                }
                else
                {
                    // discard
                    return true;
                }
            }

            bool wasHandled;
            switch(message)
            {
                case IPayload payload when payload.TryGetContent(Context.System, out var content):
                    wasHandled = receive(content);
                    break;
                default:
                    wasHandled = receive(message);
                    break;
            }

            if (!wasHandled)
            {
                Unhandled(message);
            }
            return wasHandled;
        }

        /// <summary>
        ///     Processor for user defined messages.
        /// </summary>
        /// <param name="message">The message.</param>
        /// <returns><c>true</c> if this actor handles the message; otherwise, <c>false</c>.</returns>
        protected abstract bool Receive(object message);

        /// <summary>
        /// EmptyReceive is a Receive-delegate that matches no messages at all, ever.
        /// </summary>
        protected static Receive EmptyReceive { get { return _ => false; } }

        /// <summary>
        /// Is called when a message isn't handled by the current behavior of the actor
        /// by default it fails with either a <see cref="DeathPactException"/> (in
        /// case of an unhandled <see cref="Terminated"/> message) or publishes an <see cref="UnhandledMessage"/>
        /// to the actor's system's <see cref="EventStream"/>
        /// </summary>
        /// <param name="message">The unhandled message.</param>
        /// <exception cref="DeathPactException">
        /// This exception is thrown if the given <paramref name="message"/> is a <see cref="Terminated"/> message.
        /// </exception>
        protected virtual void Unhandled(object message)
        {
            if (message is Terminated terminatedMessage)
            {
                throw new DeathPactException(terminatedMessage.ActorRef);
            }
            Context.System.EventStream.Publish(new UnhandledMessage(message, Sender, Self));
        }

        /// <summary>
        /// Changes the actor's command behavior and replaces the current receive handler with the specified handler.
        /// </summary>
        /// <param name="receive">The new message handler.</param>
        protected void Become(Receive receive)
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
        protected void BecomeStacked(Receive receive)
        {
            Context.BecomeStacked(receive);
        }

        /// <summary>
        /// Reverts the Actor behavior to the previous one on the behavior stack.
        /// </summary>
        protected void UnbecomeStacked()
        {
            Context.UnbecomeStacked();
        }

        /// <summary>
        /// Sets the fallback value returned by <see cref="Self"/> after the actor context has been cleared.
        /// </summary>
        /// <param name="self">The fallback actor reference, usually dead letters.</param>
        internal void Clear(IActorRef self)
        {
            _clearedSelf = self;
        }

        /// <summary>
        /// Removes the fallback reference so <see cref="Self"/> again reads from the active actor context.
        /// </summary>
        internal void Unclear()
        {
            _clearedSelf = null;
        }

        /// <summary>
        /// <para>
        /// Defines the inactivity timeout after which the sending of a <see cref="ReceiveTimeout"/> message is triggered.
        /// When specified, the receive function should be able to handle a <see cref="ReceiveTimeout"/> message.
        /// </para>
        ///
        /// <para>
        /// Please note that the receive timeout might fire and enqueue the <see cref="ReceiveTimeout"/> message right after
        /// another message was enqueued; hence it is not guaranteed that upon reception of the receive
        /// timeout there must have been an idle period beforehand as configured via this method.
        /// </para>
        ///
        /// <para>
        /// Once set, the receive timeout stays in effect (i.e. continues firing repeatedly after inactivity
        /// periods). Pass in <c>null</c> to switch off this feature.
        /// </para>
        /// </summary>
        /// <param name="timeout">The timeout. Pass in <c>null</c> to switch off this feature.</param>
        protected void SetReceiveTimeout(TimeSpan? timeout)
        {
            Context.SetReceiveTimeout(timeout);
        }
    }
}
