//-----------------------------------------------------------------------
// <copyright file="RemoteSystemDaemon.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Akka.Actor;
using Akka.Actor.Internal;
using Akka.Annotations;
using Akka.Dispatch.SysMsg;
using Akka.Event;
using Akka.Util;
using Akka.Util.Internal;
using Akka.Util.Internal.Collections;

namespace Akka.Remote
{
    /// <summary>
    /// INTERNAL API
    /// Used to mark that a message is meant as a system call and should not be traced
    /// </summary>
    [InternalApi]
    public interface IInternalRemotingMessage { }
    
    /// <summary>
    /// INTERNAL API
    /// </summary>
    internal interface IDaemonMsg:IInternalRemotingMessage { }

    /// <summary>
    ///  INTERNAL API
    /// </summary>
    internal sealed class DaemonMsgCreate : IDaemonMsg
    {
        /// <summary>
        ///     Initializes a new instance of the <see cref="DaemonMsgCreate" /> class.
        /// </summary>
        /// <param name="props">The props.</param>
        /// <param name="deploy">The deploy.</param>
        /// <param name="path">The path.</param>
        /// <param name="supervisor">The supervisor.</param>
        public DaemonMsgCreate(Props props, Deploy deploy, string path, IActorRef supervisor)
        {
            Props = props;
            Deploy = deploy;
            Path = path;
            Supervisor = supervisor;
        }

        /// <summary>
        ///     Gets the props.
        /// </summary>
        /// <value>The props.</value>
        public Props Props { get; private set; }

        /// <summary>
        ///     Gets the deploy.
        /// </summary>
        /// <value>The deploy.</value>
        public Deploy Deploy { get; private set; }

        /// <summary>
        ///     Gets the path.
        /// </summary>
        /// <value>The path.</value>
        public string Path { get; private set; }

        /// <summary>
        ///     Gets the supervisor.
        /// </summary>
        /// <value>The supervisor.</value>
        public IActorRef Supervisor { get; private set; }
    }

    /// <summary>
    ///  INTERNAL API
    /// 
    /// Internal system "daemon" actor for remote internal communication.
    /// 
    /// It acts as the brain of the remote that responds to system remote messages and executes actions accordingly.
    /// </summary>
    internal sealed class RemoteSystemDaemon : VirtualPathContainer
    {
        private readonly ActorSystemImpl _system;
        private readonly Switch _terminating = new(false);
        private readonly ConcurrentDictionary<IActorRef, IImmutableSet<IActorRef>> _parent2Children = new();
        private readonly IActorRef _terminator;

        /// <summary>
        ///     Initializes a new instance of the <see cref="RemoteSystemDaemon" /> class.
        /// </summary>
        /// <param name="system">The system.</param>
        /// <param name="path">The path.</param>
        /// <param name="parent">The parent.</param>
        /// <param name="terminator">The actor that receives <see cref="TerminationHookDone"/> after this daemon has no children.</param>
        /// <param name="log">The logger used by this daemon.</param>
        public RemoteSystemDaemon(ActorSystemImpl system, ActorPath path, IInternalActorRef parent,IActorRef terminator, ILoggingAdapter log)
            : base(system.Provider, path, parent, log)
        {
            _terminator = terminator;
            _system = system;
            AddressTerminatedTopic.Get(system).Subscribe(this);
        }

       
        private void TerminationHookDoneWhenNoChildren()
        {
            _terminating.WhileOn(() =>
            {
                if (!HasChildren)
                {
                    _terminator.Tell(TerminationHookDone.Instance, this);
                }
            });
        }

        /// <summary>
        ///     Tells the internal.
        /// </summary>
        /// <param name="message">The message.</param>
        /// <param name="sender">The sender.</param>
        protected override void TellInternal(object message, IActorRef sender)
        {
            //note: RemoteDaemon does not handle ActorSelection messages - those are handled directly by the RemoteActorRefProvider.
            if (message is IDaemonMsg)
            {
                Log.Debug("Received command [{0}] to RemoteSystemDaemon on [{1}]", message, Path.Address);
                if (message is DaemonMsgCreate create) HandleDaemonMsgCreate(create);
            }
            else if (message is ActorSelectionMessage recursive && recursive.Elements.Contains(SelectChildRecursive.Instance))
            {
                // Throwing here fails the root guardian when the selection arrives over Artery.
                Log.Debug("Dropping actor selection [{0}]: '**' is not supported under /remote", recursive);
            }
            else if (message is ActorSelectionMessage sel)
            {
                var iter = sel.Elements.Iterator();

                (IEnumerable<string>, object) Rec(IImmutableList<string> acc)
                {
                    while (true)
                    {
                        if (iter.IsEmpty())
                            return (acc.Reverse(), sel.Message);

                        // find child elements, and the message to send, which is a remaining ActorSelectionMessage
                        // in case of SelectChildPattern, otherwise the actual message of the selection
                        switch (iter.Next())
                        {
                            case SelectChildName n:
                                acc = ImmutableList.Create(n.Name).AddRange(acc);
                                continue;
                            case SelectParent p when !acc.Any():
                                continue;
                            case SelectParent p:
                                acc = acc.Skip(1).ToImmutableList();
                                continue;
                            case SelectChildPattern pat:
                                return (acc.Reverse(), sel.Copy(elements: new[] { pat }.Concat(iter.ToVector()).ToArray()));
                            default: // compiler ceremony - should never be hit
                                throw new InvalidOperationException("Unknown ActorSelectionPart []");
                        }
                    }
                }

                var (concatenatedChildNames, m) = Rec(ImmutableList<string>.Empty);

                var child = GetChild(concatenatedChildNames.ToList());
                if (child.IsNobody())
                {
                    // A malformed element cannot form a path: dead-letter at the daemon path instead.
                    ActorPath emptyPath;
                    try { emptyPath = Path / sel.Elements.Select(el => el.ToString()); }
                    catch (FormatException) { emptyPath = Path; }

                    var emptyRef = new EmptyLocalActorRef(_system.Provider, emptyPath, _system.EventStream);
                    emptyRef.Tell(sel, sender);
                }
                else
                {
                    child.Tell(m, sender);
                }
            }
            //Remote ActorSystem on another process / machine has died. 
            //Need to clean up any references to remote deployments here.
            else if (message is AddressTerminated addressTerminated)
            {
                //stop any remote actors that belong to this address
                ForEachChild(@ref =>
                {
                    if (@ref.Parent.Path.Address == addressTerminated.Address) _system.Stop(@ref);
                });
            }
            else if (message is Identify identify)
            {
                sender.Tell(new ActorIdentity(identify.MessageId, this));
            }
            else if (message is TerminationHook)
            {
                _terminating.SwitchOn(() =>
                {
                    TerminationHookDoneWhenNoChildren();
                    ForEachChild(c => _system.Stop(c));
                });
            }
        }

        /// <summary>
        /// Handles death-watch notifications for remote-deployed actors and forwards other system messages to the base container.
        /// </summary>
        /// <param name="message">The system message to send.</param>
        public override void SendSystemMessage(ISystemMessage message)
        {
            if (message is DeathWatchNotification deathWatchNotification)
            {
                if (deathWatchNotification.Actor is ActorRefWithCell child)
                {
                    if (child.IsLocal)
                    {

                        _terminating.Locked(() =>
                        {
                            var name = child.Path.Elements.Drop(1).Join("/");
                            RemoveChild(name, child);
                            var parent = child.Parent;
                            if (RemoveChildParentNeedsUnwatch(parent, child))
                            {
                                parent.SendSystemMessage(new Unwatch(parent, this));
                            }
                            TerminationHookDoneWhenNoChildren();

                        });
                    }
                }
                else
                {
                    var parent = deathWatchNotification.Actor;
                    if (parent is IActorRefScope parentWithScope && !parentWithScope.IsLocal)
                    {
                        _terminating.Locked(() =>
                        {
                            if (_parent2Children.TryRemove(parent, out var children))
                            {
                                foreach (var c in children)
                                {
                                    _system.Stop(c);
                                    var name = c.Path.Elements.Drop(1).Join("/");
                                    RemoveChild(name, c);
                                }
                                TerminationHookDoneWhenNoChildren();
                            }
                        });
                    }
                }
            }
            else
            {
                base.SendSystemMessage(message);
            }
        }

        /// <summary>
        ///     Handles the daemon MSG create.
        /// </summary>
        /// <param name="message">The message.</param>
        private void HandleDaemonMsgCreate(DaemonMsgCreate message)
        {
            var supervisor = (IInternalActorRef) message.Supervisor;
            var parent = supervisor;
            Props props = message.Props;
            // The path comes from the peer: a malformed name makes the rebuild throw, so drop the message instead.
            ActorPath childPath = null, p = null;
            IEnumerable<string> subPath = null;
            try
            {
                if (ActorPath.TryParse(message.Path, out childPath))
                {
                    subPath = childPath.ElementsWithUid.Drop(1).ToList(); //drop the /remote
                    p = Path/subPath;
                }
            }
            catch (FormatException ex)
            {
                Log.Warning("Ignoring DaemonMsgCreate with malformed path [{0}]: {1}", PeerText.ForLog(message.Path), PeerText.ForLog(ex.Message));
                return;
            }

            if(p != null)
            {
                var s = subPath.Join("/");
                var i = s.IndexOf("#", StringComparison.Ordinal);
                var childName = i < 0 ? s : s.Substring(0, i); // extract the name without the UID
                var localProps = props; //.WithDeploy(new Deploy(Scope.Local));

                bool isTerminating = !_terminating.WhileOff(() =>
                {
                    IInternalActorRef actor = _system.Provider.ActorOf(_system, localProps, supervisor, p, false,
                    message.Deploy, true, false);
                   
                    AddChild(childName, actor);
                    actor.SendSystemMessage(new Watch(actor, this));
                    actor.Start();
                    if (AddChildParentNeedsWatch(parent, actor))
                    {
                        //TODO: figure out why current transport is not set when this message is sent
                        parent.SendSystemMessage(new Watch(parent, this));
                    }
                });
                if (isTerminating)
                {
                    Log.Error("Skipping [{0}] to RemoteSystemDaemon on [{1}] while terminating", message, p.Address);
                }
                
            }
            else
            {
                Log.Debug("remote path does not match path from message [{0}]", message);
            }
        }

        /// <summary>
        ///     Find the longest matching path which we know about and return that <see cref="IActorRef"/>
        ///     (or ask that <see cref="IActorRef"/> to continue searching if elements are left).
        /// </summary>
        /// <param name="name">The name.</param>
        /// <returns>ActorRef.</returns>
        public override IActorRef GetChild(IReadOnlyList<string> name)
        {
            var path = name.Join("/");
            var n = 0;
            while (true)
            {
                string s;
                long uid;
                try
                {
                    (s, uid) = ActorCell.GetNameAndUid(path);
                }
                catch (FormatException ex)
                {
                    // A malformed name can match no child, like an unknown one.
                    Log.Warning("Ignoring malformed child name [{0}]: {1}", PeerText.ForLog(path), PeerText.ForLog(ex.Message));
                    return Nobody.Instance;
                }

                if (TryGetChild(s, out var child))
                {
                    if (uid != ActorCell.UndefinedUid && uid != child.Path.Uid)
                        return Nobody.Instance;
                    return n == 0 ? child : child.GetChild(name.TakeRight(n).ToList());
                }

                var last = path.LastIndexOf("/", StringComparison.Ordinal);
                if (last == -1)
                    return Nobody.Instance;
                path = path.Substring(0, last);
                n++;
            }
        }

        private bool AddChildParentNeedsWatch(IActorRef parent, IActorRef child)
        {
            const bool weDontHaveTailRecursion = true;
            while (weDontHaveTailRecursion)
            {
                if (_parent2Children.TryAdd(parent, ImmutableHashSet<IActorRef>.Empty.Add(child)))
                    return true; //child was successfully added

                if (_parent2Children.TryGetValue(parent, out var children))
                    if (_parent2Children.TryUpdate(parent, children.Add(child), children))
                        return false; //child successfully added
            }
        }

        private bool RemoveChildParentNeedsUnwatch(IActorRef parent, IActorRef child)
        {
            const bool weDontHaveTailRecursion = true;
            while (weDontHaveTailRecursion)
            {
                if (!_parent2Children.TryGetValue(parent, out var children)) 
                    return false; //parent is missing, so child does not need to be removed

                if (_parent2Children.TryUpdate(parent, children.Remove(child), children))
                    return true; //child was removed
            }
        }
    }
}
