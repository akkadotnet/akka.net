//-----------------------------------------------------------------------
// <copyright file="BuiltInActors.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using Akka.Actor.Internal;
using Akka.Dispatch;
using Akka.Dispatch.SysMsg;
using Akka.Event;

namespace Akka.Actor
{
    /// <summary>
    ///     Class EventStreamActor.
    /// </summary>
    public class EventStreamActor : ActorBase
    {
        /// <summary>
        ///     Processor for user defined messages.
        /// </summary>
        /// <param name="message">The message.</param>
        /// <returns>Always <c>true</c>; this actor accepts every user message.</returns>
        protected override bool Receive(object message)
        {
            return true;
        }
    }

    /// <summary>
    ///     Class GuardianActor.
    /// </summary>
    public class GuardianActor : ActorBase, IRequiresMessageQueue<IUnboundedMessageQueueSemantics>
    {
        /// <summary>
        /// Handles guardian control messages and routes other messages to dead letters.
        /// </summary>
        /// <param name="message">The message sent to the guardian.</param>
        /// <returns>Always <c>true</c>; unknown messages are published as dead letters.</returns>
        protected override bool Receive(object message)
        {
            if (message is Terminated terminated)
            {
                if (TerminationTrace.Enabled)
                    TerminationTrace.Write($"[{Self.Path}] GuardianActor observed {terminated.ActorRef.Path} stop; stopping self");
                Context.Stop(Self);
            }
            else if (message is StopChild child)
                Context.Stop(child.Child);
            else
                Context.System.DeadLetters.Tell(new DeadLetter(message, Sender, Self), Sender);
            return true;
        }

        /// <summary>
        /// Runs when the guardian starts; this startup hook performs no actions.
        /// </summary>
        protected override void PreStart()
        {
            // guardian MUST NOT lose its children during restart
        }
    }

    /// <summary>
    /// System guardian.
    ///
    /// Root actor for all actors under the /system path.
    /// </summary>
    public class SystemGuardianActor : ActorBase, IRequiresMessageQueue<IUnboundedMessageQueueSemantics>
    {
        private readonly IActorRef _userGuardian;
        private readonly HashSet<IActorRef> _terminationHooks;

        /// <summary>
        /// Creates the root system guardian, which coordinates shutdown with the user guardian and registered termination hooks.
        /// </summary>
        /// <param name="userGuardian">The user guardian whose termination begins system-guardian shutdown.</param>
        public SystemGuardianActor(IActorRef userGuardian)
        {
            _userGuardian = userGuardian;
            _terminationHooks = new HashSet<IActorRef>();
        }

        /// <summary>
        /// Processor for messages that are sent to the root system guardian
        /// </summary>
        /// <param name="message">The message sent to the system guardian.</param>
        /// <returns>Always <c>true</c>; unsupported messages are published as dead letters.</returns>
        protected override bool Receive(object message)
        {
            var terminated = message as Terminated;
            if (terminated != null)
            {
                var terminatedActor = terminated.ActorRef;
                if (_userGuardian.Equals(terminatedActor))
                {
                    if (TerminationTrace.Enabled)
                        TerminationTrace.Write($"[{Self.Path}] SystemGuardianActor observed user guardian stop; notifying {_terminationHooks.Count} termination hook(s)");
                    // time for the systemGuardian to stop, but first notify all the
                    // termination hooks, they will reply with TerminationHookDone
                    // and when all are done the systemGuardian is stopped
                    Context.Become(Terminating);
                    foreach (var terminationHook in _terminationHooks)
                    {
                        terminationHook.Tell(TerminationHook.Instance);
                    }
                    StopWhenAllTerminationHooksDone();
                }
                else
                {
                    // a registered, and watched termination hook terminated before
                    // termination process of guardian has started
                    _terminationHooks.Remove(terminatedActor);
                }
                return true;
            }

            var stopChild = message as StopChild;
            if (stopChild != null)
            {
                Context.Stop(stopChild.Child);
                return true;
            }
            var sender = Sender;

            var registerTerminationHook = message as RegisterTerminationHook;
            if (registerTerminationHook != null && !ReferenceEquals(sender, Context.System.DeadLetters))
            {
                _terminationHooks.Add(sender);
                Context.Watch(sender);
                return true;
            }
            Context.System.DeadLetters.Tell(new DeadLetter(message, sender, Self), sender);
            return true;
        }

        private bool Terminating(object message)
        {
            var terminated = message as Terminated;
            if (terminated != null)
            {
                StopWhenAllTerminationHooksDone(terminated.ActorRef);
                return true;
            }
            var sender = Sender;

            var terminationHookDone = message as TerminationHookDone;
            if (terminationHookDone != null)
            {
                StopWhenAllTerminationHooksDone(sender);
                return true;
            }
            Context.System.DeadLetters.Tell(new DeadLetter(message, sender, Self), sender);
            return true;
        }

        private void StopWhenAllTerminationHooksDone(IActorRef terminatedActor)
        {
            _terminationHooks.Remove(terminatedActor);
            if (TerminationTrace.Enabled)
                TerminationTrace.Write($"[{Self.Path}] SystemGuardianActor observed termination hook {terminatedActor.Path} finish; {_terminationHooks.Count} remaining");
            StopWhenAllTerminationHooksDone();
        }

        private void StopWhenAllTerminationHooksDone()
        {
            if (_terminationHooks.Count == 0)
            {
                var actorSystem = Context.System;
                if (TerminationTrace.Enabled)
                    TerminationTrace.Write($"[{Self.Path}] SystemGuardianActor.StopDefaultLoggers entry");
                actorSystem.EventStream.StopDefaultLoggers(actorSystem);
                if (TerminationTrace.Enabled)
                    TerminationTrace.Write($"[{Self.Path}] SystemGuardianActor.StopDefaultLoggers exit; stopping self");
                Context.Stop(Self);
            }
        }

        /// <summary>
        /// Leaves the guardian's children intact when the guardian restarts.
        /// </summary>
        /// <param name="reason">The exception that caused the restart.</param>
        /// <param name="message">The message being processed when the exception occurred.</param>
        protected override void PreRestart(Exception reason, object message)
        {
            //Guardian MUST NOT lose its children during restart
            //Intentionally left blank
        }
    }

    /// <summary>
    /// Message envelopes may implement this trait for better logging, such as logging of
    /// message class name of the wrapped message instead of the envelope class name.
    /// </summary>
    public interface IWrappedMessage
    {
        object Message { get; }
    }

    public static class WrappedMessage
    {
        public static object Unwrap(object message)
        {
            while (message is IWrappedMessage wm)
            {
                message = wm.Message;
            }
            return message;
        }

        internal static bool IsDeadLetterSuppressedAnywhere(object message)
        {
            var isSuppressed = message is IDeadLetterSuppression;
            while(!isSuppressed && message is IWrappedMessage wm)
            {
                message = wm.Message;
                isSuppressed = message is IDeadLetterSuppression;
            }
            
            return isSuppressed;
        }
    }

    /// <summary>
    ///     Class DeadLetterActorRef.
    /// </summary>
    public class DeadLetterActorRef : EmptyLocalActorRef
    {
        private readonly EventStream _eventStream;

        /// <summary>
        /// Creates the dead-letters reference for the specified path and event stream.
        /// </summary>
        /// <param name="provider">The actor reference provider that owns this reference.</param>
        /// <param name="path">The actor path represented by this reference.</param>
        /// <param name="eventStream">The event stream to which dead letters are published.</param>
        public DeadLetterActorRef(IActorRefProvider provider, ActorPath path, EventStream eventStream)
            : base(provider, path, eventStream)
        {
            _eventStream = eventStream;
        }

        /// <summary>
        /// Replies to identify requests and publishes other unhandled messages as dead letters.
        /// </summary>
        /// <param name="message">The message to handle or publish as a dead letter.</param>
        /// <param name="sender">The actor that sent the message.</param>
        /// <exception cref="InvalidMessageException">This exception is thrown if the given <paramref name="message"/> is undefined.</exception>
        protected override void TellInternal(object message, IActorRef sender)
        {
            switch (message)
            {
                case null:
                    throw new InvalidMessageException("Message is null");
                case Identify i:
                    sender.Tell(new ActorIdentity(i.MessageId, ActorRefs.Nobody));
                    return;
                case DeadLetter d:
                {
                    if (!SpecialHandle(d.Message, d.Sender)) { _eventStream.Publish(d); }
                    return;
                }
            }

            if (!SpecialHandle(message, sender)) { _eventStream.Publish(new DeadLetter(message, sender.IsNobody() ? Provider.DeadLetters : sender, this)); }
        }

        /// <summary>
        /// Handles watch requests for the dead-letters reference before delegating other supported controls to the base implementation.
        /// </summary>
        /// <param name="message">The message to handle.</param>
        /// <param name="sender">The actor that sent the message.</param>
        /// <returns><c>true</c> if the watch request or a base-supported control message was handled or suppressed; otherwise, <c>false</c>.</returns>
        protected override bool SpecialHandle(object message, IActorRef sender)
        {
            if (message is Watch w)
            {
                if (!w.Watchee.Equals(this) && !w.Watcher.Equals(this))
                {
                    w.Watcher.SendSystemMessage(new DeathWatchNotification(w.Watchee, existenceConfirmed: false, addressTerminated: false));
                }
                return true;
            }
            return base.SpecialHandle(message, sender);
        }
    }
}
