//-----------------------------------------------------------------------
// <copyright file="PersistencePluginProxy.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Akka.Configuration;
using Akka.Event;
using Akka.Util.Internal;

namespace Akka.Persistence.Journal
{
    /// <summary>
    /// Proxy that forwards persistence plugin requests to a journal or snapshot store on a local or remote actor system.
    /// </summary>
    public class PersistencePluginProxy : ActorBase, IWithUnboundedStash, IWithTimers
    {
        private const string InitTimeoutTimerKey = nameof(InitTimeoutTimerKey);
        
        /// <summary>
        /// Message that supplies the remote address of the target persistence plugin.
        /// </summary>
        public sealed class TargetLocation
        {
            /// <summary>
            /// Initializes the remote target location.
            /// </summary>
            /// <param name="address">Address of the actor system hosting the target plugin.</param>
            public TargetLocation(Address address)
            {
                Address = address;
            }

            /// <summary>
            /// Address of the actor system hosting the target plugin.
            /// </summary>
            public Address Address { get; private set; }
        }

        private sealed class InitTimeout
        {
            public static readonly InitTimeout Instance = new();
            private InitTimeout() { }
        }

        /// <summary>
        /// Sets the address used to locate the default journal and, when no custom snapshot plugin is configured, the default snapshot store.
        /// </summary>
        /// <param name="system">Actor system containing the persistence plugin proxies.</param>
        /// <param name="address">Address of the actor system hosting the target plugin.</param>
        public static void SetTargetLocation(ActorSystem system, Address address)
        {
            var persistence = Persistence.Instance.Apply(system);
            persistence.JournalFor(null).Tell(new TargetLocation(address));
            if (string.IsNullOrEmpty(system.Settings.Config.GetString("akka.persistence.snapshot-store.plugin", null)))
                persistence.SnapshotStoreFor(null).Tell(new TargetLocation(address));
        }

        /// <summary>
        /// Initializes the configured default journal and, when no custom snapshot plugin is configured, the default snapshot store.
        /// </summary>
        /// <param name="system">Actor system whose persistence plugins should be initialized.</param>
        public static void Start(ActorSystem system)
        {
            var persistence = Persistence.Instance.Apply(system);
            persistence.JournalFor(null);
            if (string.IsNullOrEmpty(system.Settings.Config.GetString("akka.persistence.snapshot-store.plugin", null)))
                persistence.SnapshotStoreFor(null);
        }

        private interface IPluginType
        {
            string Qualifier { get; }
        }

        private class Journal : IPluginType
        {
            public string Qualifier => "journal";
        }

        private class SnapshotStore : IPluginType
        {
            public string Qualifier => "snapshot-store";
        }

        private readonly Config _config;
        private readonly IPluginType _pluginType;
        private readonly TimeSpan _initTimeout;
        private readonly string _targetPluginId;
        private readonly bool _startTarget;
        private readonly Address _selfAddress;
        private readonly ILoggingAdapter _log = Context.GetLogger();

        /// <summary>
        /// Initializes a new instance of the <see cref="PersistencePluginProxy"/> class.
        /// </summary>
        /// <param name="config">The configuration used to configure the proxy.</param>
        /// <exception cref="ArgumentException">
        /// This exception is thrown when configuration is undefined for the plugin
        /// or an unknown plugin type is defined.
        /// </exception>
        public PersistencePluginProxy(Config config)
        {
            _config = config;
            var pluginId = Self.Path.Name;
            if (pluginId.Equals("akka.persistence.journal.proxy"))
                _pluginType = new Journal();
            else if (pluginId.Equals("akka.persistence.snapshot-store.proxy"))
                _pluginType = new SnapshotStore();
            else
                throw new ArgumentException($"Unknown plugin type: {pluginId}.");
            _initTimeout = config.GetTimeSpan("init-timeout", null);
            var key = "target-" + _pluginType.Qualifier + "-plugin";
            _targetPluginId = config.GetString(key, null);
            if (string.IsNullOrEmpty(_targetPluginId))
                throw new ArgumentException($"{pluginId}.{key} must be defined.");
            _startTarget = config.GetBoolean("start-target-" + _pluginType.Qualifier, false);

            _selfAddress = ((ExtendedActorSystem)Context.System).Provider.DefaultAddress;

            // the proxy sends the plugin protocol between nodes, and that protocol has no serializer of its own
            var serialization = Context.System.Serialization;
            serialization.UseObjectSerializer(typeof(IPersistenceMessage));
            serialization.UseObjectSerializer(typeof(DeleteMessagesSuccess));
            serialization.UseObjectSerializer(typeof(DeleteMessagesFailure));
        }

        /// <summary>
        /// Stash used to hold requests while the proxy locates its target plugin.
        /// </summary>
        public IStash Stash { get; set; } = null!;

        public ITimerScheduler Timers { get; set; } = null!;

        /// <summary>
        /// Starts the target plugin locally or begins locating it at the configured remote address.
        /// </summary>
        protected override void PreStart()
        {
            if (_startTarget)
            {
                IActorRef target = null;
                if (_pluginType is Journal)
                {
                    if (_log.IsInfoEnabled)
                        _log.Info("Starting target journal [{0}]", _targetPluginId);
                    target = Persistence.Instance.Apply(Context.System).JournalFor(_targetPluginId);
                }
                else if (_pluginType is SnapshotStore)
                {
                    if (_log.IsInfoEnabled)
                        _log.Info("Starting target snapshot-store [{0}]", _targetPluginId);
                    target = Persistence.Instance.Apply(Context.System).SnapshotStoreFor(_targetPluginId);
                }
                Context.Become(Active(target, true));
            }
            else
            {
                var targetAddressKey = "target-" + _pluginType.Qualifier + "-address";
                var targetAddress = _config.GetString(targetAddressKey, null);
                if (!string.IsNullOrEmpty(targetAddress))
                {
                    try
                    {
                        if (_log.IsInfoEnabled)
                            _log.Info("Setting target {0} address to {1}", _pluginType.Qualifier, targetAddress);
                        SetTargetLocation(Context.System, Address.Parse(targetAddress));
                    }
                    catch (UriFormatException)
                    {
                        if (_log.IsWarningEnabled)
                            _log.Warning("Invalid URL provided for target {0} address: {1}", _pluginType.Qualifier,
                                targetAddress);
                    }
                }
                Timers.StartSingleTimer(InitTimeoutTimerKey, InitTimeout.Instance, _initTimeout, Self);
            }
            base.PreStart();
        }

        private TimeoutException TimeoutException()
        {
            return
                new TimeoutException(
                    $"Target {_pluginType.Qualifier} not initialized. Use `PersistencePluginProxy.SetTargetLocation` or set `target-{_pluginType.Qualifier}-address`.");
        }

        /// <summary>
        /// Handles target location and initialization timeout messages while the proxy is starting.
        /// </summary>
        /// <param name="message">Message received by the proxy.</param>
        /// <returns>true because initialization handles or stashes every message received in this state.</returns>
        protected override bool Receive(object message)
        {
            return Init(message);
        }

        private bool Init(object message)
        {
            if (message is TargetLocation location)
            {
                Context.SetReceiveTimeout(TimeSpan.FromSeconds(1)); // for retries
                Context.Become(Identifying(location.Address));
            }
            else if (message is InitTimeout)
            {
                if (_log.IsInfoEnabled)
                    _log.Info(
                        "Initialization timed-out (after {0}s), use `PersistencePluginProxy.SetTargetLocation` or set `target-{1}-address`",
                        _initTimeout.TotalSeconds, _pluginType.Qualifier);
                Context.Become(InitTimedOut());
                Stash.UnstashAll(); // will trigger appropriate failures
            }
            else if (message is Terminated)
            {
            }
            else
                Stash.Stash();
            return true;
        }

        private void BecomeIdentifying(Address address)
        {
            SendIdentify(address);
            Context.SetReceiveTimeout(TimeSpan.FromSeconds(1)); // for retries
            Context.Become(Identifying(address));
        }

        private void SendIdentify(Address address)
        {
            var sel = Context.ActorSelection(string.Format("{0}/system/{1}", new RootActorPath(address), _targetPluginId));
            if (_log.IsInfoEnabled)
                _log.Info("Trying to identify target + {0} at {1}", _pluginType.Qualifier, sel);
            sel.Tell(new Identify(_targetPluginId));
        }

        private Receive Identifying(Address address)
        {
            return message =>
            {
                if (message is ActorIdentity ai)
                {
                    if (_targetPluginId.Equals(ai.MessageId))
                    {
                        var target = ai.Subject;
                        if (_log.IsInfoEnabled)
                            _log.Info("Found target {0} at [{1}]", _pluginType.Qualifier, address);
                        Context.SetReceiveTimeout(null);
                        Context.Watch(target);
                        Stash.UnstashAll();
                        Context.Become(Active(target, address.Equals(_selfAddress)));
                    }
                    else
                    {
                        // will retry after ReceiveTimeout
                    }
                }
                else if (message is Terminated)
                {
                }
                else if (message is ReceiveTimeout)
                    SendIdentify(address);
                else return Init(message);
                return true;
            };
        }

        private Receive Active(IActorRef targetJournal, bool targetAtThisNode)
        {
            return message =>
            {
                if (message is TargetLocation location)
                {
                    var address = location.Address;
                    if (targetAtThisNode && !address.Equals(_selfAddress))
                        BecomeIdentifying(address);
                }
                else if (message is Terminated terminated)
                {
                    if (terminated.ActorRef.Equals(targetJournal))
                    {
                        Context.Unwatch(targetJournal);
                        Context.Become(InitTimedOut());
                    }
                }
                else if (message is InitTimeout)
                {
                }
                else
                    targetJournal.Forward(message);
                return true;
            };
        }

        private Receive InitTimedOut()
        {
            return message =>
            {
                if (message is IJournalRequest)
                {
                    // exhaustive match
                    if (message is WriteMessages w)
                    {
                        var atomicWriteCount = w.Messages.Count(m => m is AtomicWrite);
                        w.PersistentActor.Tell(new WriteMessagesFailed(TimeoutException(), atomicWriteCount));
                        foreach (var m in w.Messages)
                        {
                            if (m is AtomicWrite)
                            {
                                foreach (var p in (IEnumerable<IPersistentRepresentation>)m.Payload)
                                {
                                    w.PersistentActor.Tell(new WriteMessageFailure(p, TimeoutException(),
                                        w.ActorInstanceId));
                                }
                            }
                            else if (m is NonPersistentMessage)
                            {
                                w.PersistentActor.Tell(new LoopMessageSuccess(m.Payload, w.ActorInstanceId));
                            }
                        }
                    }
                    else if (message is ReplayMessages messages)
                    {
                        messages.PersistentActor.Tell(new ReplayMessagesFailure(TimeoutException()));
                    }
                    else if (message is DeleteMessagesTo to)
                    {
                        to.PersistentActor.Tell(new DeleteMessagesFailure(TimeoutException(), to.ToSequenceNr));
                    }
                }
                else if (message is ISnapshotRequest)
                {
                    // exhaustive match
                    if (message is LoadSnapshot snapshot)
                    {
                        Sender.Tell(new LoadSnapshotFailed(TimeoutException()));
                    }
                    else if (message is SaveSnapshot saveSnapshot)
                    {
                        Sender.Tell(new SaveSnapshotFailure(saveSnapshot.Metadata, TimeoutException()));
                    }
                    else if (message is DeleteSnapshot deleteSnapshot)
                    {
                        Sender.Tell(new DeleteSnapshotFailure(deleteSnapshot.Metadata, TimeoutException()));
                    }
                    else if (message is DeleteSnapshots snapshots)
                    {
                        Sender.Tell(new DeleteSnapshotsFailure(snapshots.Criteria, TimeoutException()));
                    }
                }
                else if (message is TargetLocation location)
                {
                    BecomeIdentifying(location.Address);
                }
                else if (message is Terminated)
                {
                }
                else
                {
                    var exception = TimeoutException();
                    if (_log.IsErrorEnabled)
                        _log.Error(exception, "Failed PersistencePluginProxyRequest: {0}", exception.Message);
                }
                return true;
            };
        }
    }

    /// <summary>
    /// <see cref="PersistencePluginProxyExtension"/> is an <see cref="IExtension"/> that enables initialization
    /// of the <see cref="PersistencePluginProxy"/> via configuration, without requiring any code changes or the
    /// creation of any actors.
    /// </summary>
    public class PersistencePluginProxyExtension : ExtensionIdProvider<PersistencePluginProxyExtension>, IExtension
    {
        /// <summary>
        /// Initializes the proxy extension for an actor system.
        /// </summary>
        /// <param name="system">Actor system whose persistence plugins should be initialized.</param>
        public PersistencePluginProxyExtension(ActorSystem system)
        {
            PersistencePluginProxy.Start(system);
        }

        /// <summary>
        /// Creates the persistence plugin proxy extension for an actor system.
        /// </summary>
        /// <param name="system">Actor system that owns the extension.</param>
        /// <returns>The initialized persistence plugin proxy extension.</returns>
        public override PersistencePluginProxyExtension CreateExtension(ExtendedActorSystem system)
        {
            return new PersistencePluginProxyExtension(system);
        }
    }
}
