//-----------------------------------------------------------------------
// <copyright file="RemoteActorRefProvider.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Internal;
using Akka.Annotations;
using Akka.Dispatch;
using Akka.Dispatch.SysMsg;
using Akka.Event;
using Akka.Remote.Artery;
using Akka.Remote.Configuration;
using Akka.Remote.Serialization;
using Akka.Serialization;
using Akka.Util;
using Akka.Util.Internal;
using Akka.Configuration;

namespace Akka.Remote
{
    /// <summary>
    /// INTERNAL API
    /// </summary>
    [InternalApi]
    public interface IRemoteActorRefProvider : IActorRefProvider
    {
        /// <summary>
        /// Remoting system daemon responsible for powering remote deployment capabilities.
        /// </summary>
        IInternalActorRef RemoteDaemon { get; }

        /// <summary>
        /// The remote death watcher.
        /// </summary>
        IActorRef RemoteWatcher { get; }

        /// <summary>
        /// The remote transport. Wraps all of the underlying physical network transports.
        /// </summary>
        RemoteTransport Transport { get; }

        /// <summary>
        /// The remoting settings
        /// </summary>
        RemoteSettings RemoteSettings { get; }

        /// <summary>
        /// Looks up local overrides for remote deployments
        /// </summary>
        /// <param name="p"></param>
        /// <returns></returns>
        Deploy LookUpRemotes(IEnumerable<string> p);

        /// <summary>
        /// Determines if a particular network address is assigned to any of this <see cref="ActorSystem"/>'s transports.
        /// </summary>
        /// <param name="address">The address to check.</param>
        /// <returns><c>true</c> if the address is assigned to any bound transports; false otherwise.</returns>
        bool HasAddress(Address address);

        /// <summary>
        /// INTERNAL API.
        ///
        /// Called in deserialization of incoming remote messages where the correct local address is known.
        /// </summary>
        /// <param name="path">The serialized actor path to resolve.</param>
        /// <param name="localAddress">The local transport address associated with the incoming message.</param>
        /// <returns>The local or remote actor reference represented by the path.</returns>
        IInternalActorRef ResolveActorRefWithLocalAddress(string path, Address localAddress);

        /// <summary>
        /// INTERNAL API: this is used by the <see cref="ActorRefResolveCache"/> via the public
        /// <see cref="IActorRefProvider.ResolveActorRef(string)"/> method.
        /// </summary>
        /// <param name="path">The path of the actor we intend to resolve.</param>
        /// <returns>An <see cref="IActorRef"/> if a match was found. Otherwise deadletters.</returns>
        IActorRef InternalResolveActorRef(string path);

        /// <summary>
        /// Requests creation of a remote actor on its target node and arranges termination watching for cleanup.
        /// </summary>
        /// <param name="actor">The remote actor reference to instantiate.</param>
        /// <param name="props">The actor properties used to create the remote actor.</param>
        /// <param name="deploy">The deployment settings for the actor.</param>
        /// <param name="supervisor">The actor that supervises the remote actor.</param>
        void UseActorOnNode(RemoteActorRef actor, Props props, Deploy deploy, IInternalActorRef supervisor);

        /// <summary>
        /// Marks a remote system as out of sync and prevents reconnects until the quarantine timeout elapses.
        /// </summary>
        /// <param name="address">Address of the remote system to be quarantined</param>
        /// <param name="uid">UID of the remote system, if the uid is not defined it will not be a strong quarantine but
        /// the current endpoint writer will be stopped (dropping system messages) and the address will be gated
        /// </param>
        void Quarantine(Address address, long? uid);
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    [InternalApi]
    public class RemoteActorRefProvider : IRemoteActorRefProvider
    {
        private readonly ILoggingAdapter _log;

        /// <summary>
        /// Creates a new remote actor ref provider instance.
        /// </summary>
        /// <param name="systemName">Name of the actor system.</param>
        /// <param name="settings">The actor system settings.</param>
        /// <param name="eventStream">The <see cref="EventStream"/> instance used by this system.</param>
        public RemoteActorRefProvider(string systemName, Settings settings, EventStream eventStream)
        {
            settings.InjectTopLevelFallback(RemoteConfigFactory.Default());

            var remoteDeployer = new RemoteDeployer(settings);
            IInternalActorRef DeadLettersFactory(ActorPath path) => new RemoteDeadLetterActorRef(this, path, eventStream);
            _local = new LocalActorRefProvider(systemName, settings, eventStream, remoteDeployer, DeadLettersFactory);
            RemoteSettings = new RemoteSettings(settings.Config);
            Deployer = remoteDeployer;
            _log = _local.Log;
        }

        private readonly LocalActorRefProvider _local;
        private Internals _internals;
        private ActorSystemImpl _system;

        private Internals RemoteInternals
        {
            get { return _internals; }
        }

        /// <summary>
        /// Single source of truth for whether Artery (rather than classic DotNetty remoting) is the transport.
        /// </summary>
        internal static bool IsArteryEnabled(Config config)
        {
            return config.GetBoolean("akka.remote.artery.enabled", false);
        }

        private Internals CreateInternals()
        {
            // Artery TCP remoting (EXPERIMENTAL) is opt-in via `akka.remote.artery.enabled = on`;
            // classic DotNetty remoting (`Remoting`) remains the default. Read the flag directly
            // off `RemoteSettings.Config` rather than adding a new `RemoteSettings` property, to
            // avoid perturbing the approved public API surface (see design.md, "Provider
            // integration").
            var arteryEnabled = IsArteryEnabled(RemoteSettings.Config);
            RemoteTransport transport = arteryEnabled
                ? new ArteryRemoting(_system, this)
                : new Remoting(_system, this);

            var internals =
                new Internals(transport, _system.Serialization,
                    new RemoteSystemDaemon(_system, RootPath / "remote", RootGuardian, _remotingTerminator, _log));
            _local.RegisterExtraName("remote", internals.RemoteDaemon);
            return internals;
        }

        /// <summary>
        /// Remoting system daemon responsible for powering remote deployment capabilities.
        /// </summary>
        public IInternalActorRef RemoteDaemon { get { return RemoteInternals.RemoteDaemon; } }

        /// <summary>
        /// The remote transport. Wraps all of the underlying physical network transports.
        /// </summary>
        public RemoteTransport Transport { get { return RemoteInternals.Transport; } }

        /// <summary>
        /// The remoting settings
        /// </summary>
        public RemoteSettings RemoteSettings { get; private set; }

        /* these are only available after Init() is called */

        /// <inheritdoc/>
        public ActorPath RootPath
        {
            get { return _local.RootPath; }
        }

        /// <inheritdoc/>
        public IInternalActorRef RootGuardian { get { return _local.RootGuardian; } }

        /// <inheritdoc/>
        public LocalActorRef Guardian { get { return _local.Guardian; } }

        /// <inheritdoc/>
        public LocalActorRef SystemGuardian { get { return _local.SystemGuardian; } }

        /// <inheritdoc/>
        public IInternalActorRef TempContainer { get { return _local.TempContainer; } }

        /// <inheritdoc/>
        public IActorRef DeadLetters { get { return _local.DeadLetters; } }

        public IActorRef IgnoreRef => _local.IgnoreRef;

        /// <inheritdoc/>
        public Deployer Deployer { get; protected set; }

        /// <inheritdoc/>
        public Address DefaultAddress { get { return Transport?.DefaultAddress; } }

        private Information _serializationInformationCache;

        public Information SerializationInformation
        {
            get
            {
                if (_serializationInformationCache != null)
                    return _serializationInformationCache;

                if (Transport == null || Transport.DefaultAddress == null)
                    return _local.SerializationInformation; // address not know yet, access before complete init and binding

                var info = new Information(Transport.DefaultAddress, Transport.System);
                _serializationInformationCache = info;
                return info;
            }
        }

        /// <inheritdoc/>
        public Settings Settings { get { return _local.Settings; } }

        /// <inheritdoc/>
        public Task TerminationTask { get { return _local.TerminationTask; } }

        private IInternalActorRef InternalDeadLetters { get { return (IInternalActorRef)_local.DeadLetters; } }

        /// <inheritdoc/>
        public ActorPath TempPath()
        {
            return _local.TempPath();
        }

        /// <inheritdoc/>
        public void RegisterTempActor(IInternalActorRef actorRef, ActorPath path)
        {
            _local.RegisterTempActor(actorRef, path);
        }

        /// <inheritdoc/>
        public void UnregisterTempActor(ActorPath path)
        {
            _local.UnregisterTempActor(path);
        }

        /// <inheritdoc/>
        public FutureActorRef<T> CreateFutureRef<T>(TaskCompletionSource<T> tcs)
        {
            return _local.CreateFutureRef(tcs);
        }

        private IActorRef _remotingTerminator;        
        private IActorRef _remoteWatcher;

        private ActorRefResolveThreadLocalCache _actorRefResolveThreadLocalCache;
        private ActorPathThreadLocalCache _actorPathThreadLocalCache;

        /// <summary>
        /// The remote death watcher.
        /// </summary>
        public IActorRef RemoteWatcher => _remoteWatcher;
        private IActorRef _remoteDeploymentWatcher;

        /// <inheritdoc/>
        public virtual void Init(ActorSystemImpl system)
        {
            _system = system;

            _actorRefResolveThreadLocalCache = ActorRefResolveThreadLocalCache.For(system);
            _actorPathThreadLocalCache = ActorPathThreadLocalCache.For(system);

            _local.Init(system);

            _remotingTerminator =
                _system.SystemActorOf(
                    RemoteSettings.ConfigureDispatcher(Props.Create(() => new RemotingTerminator(_local.SystemGuardian))),
                    "remoting-terminator");

            _internals = CreateInternals();                              

            _remotingTerminator.Tell(RemoteInternals);

            Transport.Start();
            _remoteWatcher = CreateRemoteWatcher(system);
            _remoteDeploymentWatcher = CreateRemoteDeploymentWatcher(system);
        }

        /// <summary>
        /// Creates the remote watcher actor with its configured heartbeat failure detector.
        /// </summary>
        /// <param name="system">The actor system in which the remote watcher is created.</param>
        /// <returns>The actor reference of the remote watcher.</returns>
        protected virtual IActorRef CreateRemoteWatcher(ActorSystemImpl system)
        {
            var failureDetector = CreateRemoteWatcherFailureDetector(system);
            return system.SystemActorOf(RemoteSettings.ConfigureDispatcher(
                Akka.Remote.RemoteWatcher.Props(
                    failureDetector,
                    RemoteSettings.WatchHeartBeatInterval,
                    RemoteSettings.WatchUnreachableReaperInterval,
                    RemoteSettings.WatchHeartbeatExpectedResponseAfter)), "remote-watcher");
        }

        /// <summary>
        /// Creates the actor that cleans up references to terminated remote-deployed actors.
        /// </summary>
        /// <param name="system">The actor system in which the watcher is created.</param>
        /// <returns>The actor reference of the remote deployment watcher.</returns>
        protected virtual IActorRef CreateRemoteDeploymentWatcher(ActorSystemImpl system)
        {
            return system.SystemActorOf(RemoteSettings.ConfigureDispatcher(Props.Create<RemoteDeploymentWatcher>()),
                "remote-deployment-watcher");
        }

        /// <summary>
        /// Creates a registry of remote-address failure detectors using the configured implementation.
        /// </summary>
        /// <param name="system">The actor system associated with remote watching.</param>
        /// <returns>A registry that monitors remote addresses.</returns>
        protected DefaultFailureDetectorRegistry<Address> CreateRemoteWatcherFailureDetector(ActorSystem system)
        {
            return new DefaultFailureDetectorRegistry<Address>(() =>
                FailureDetectorLoader.Load(RemoteSettings.WatchFailureDetectorImplementationClass,
                RemoteSettings.WatchFailureDetectorConfig, _system));
        }

        /// <summary>
        /// Creates an actor reference locally or remotely according to the effective deployment scope.
        /// </summary>
        /// <param name="system">The actor system that creates the actor reference.</param>
        /// <param name="props">The actor properties for the new actor.</param>
        /// <param name="supervisor">The parent actor reference responsible for supervision.</param>
        /// <param name="path">The actor path to assign.</param>
        /// <param name="systemService"><c>true</c> when creating an actor system service, which is always local.</param>
        /// <param name="deploy">Deployment settings supplied for this actor.</param>
        /// <param name="lookupDeploy"><c>true</c> to look up additional deployment settings by logical path.</param>
        /// <param name="async">Whether local actor creation should use asynchronous initialization.</param>
        /// <exception cref="ActorInitializationException">
        /// This exception is thrown when the remote deployment to the specified <paramref name="path"/> fails.
        /// </exception>
        /// <exception cref="ConfigurationException">
        /// This exception is thrown when either the scope of the deployment is local
        /// or the specified <paramref name="props"/> is invalid for deployment to the specified <paramref name="path"/>.
        /// </exception>
        /// <returns>The internal actor reference for the local or remote actor.</returns>
        public IInternalActorRef ActorOf(ActorSystemImpl system, Props props, IInternalActorRef supervisor, ActorPath path, bool systemService, Deploy deploy, bool lookupDeploy, bool async)
        {
            if (systemService) return LocalActorOf(system, props, supervisor, path, true, deploy, lookupDeploy, async);

            /*
            * This needs to deal with "mangled" paths, which are created by remote
            * deployment, also in this method. The scheme is the following:
            *
            * Whenever a remote deployment is found, create a path on that remote
            * address below "remote", including the current system’s identification
            * as "sys@host:port" (typically; it will use whatever the remote
            * transport uses). This means that on a path up an actor tree each node
            * change introduces one layer or "remote/scheme/sys@host:port/" within the URI.
            *
            * Example:
            *
            * akka.tcp://sys@home:1234/remote/akka/sys@remote:6667/remote/akka/sys@other:3333/user/a/b/c
            *
            * means that the logical parent originates from "akka.tcp://sys@other:3333" with
            * one child (may be "a" or "b") being deployed on "akka.tcp://sys@remote:6667" and
            * finally either "b" or "c" being created on "akka.tcp://sys@home:1234", where
            * this whole thing actually resides. Thus, the logical path is
            * "/user/a/b/c" and the physical path contains all remote placement
            * information.
            *
            * Deployments are always looked up using the logical path, which is the
            * purpose of the lookupRemotes internal method.
            */

            var elements = path.Elements;
            Deploy configDeploy = null;
            if (lookupDeploy)
            {
                if (elements.Head().Equals("user")) configDeploy = Deployer.Lookup(elements.Drop(1));
                else if (elements.Head().Equals("remote")) configDeploy = LookUpRemotes(elements);
            }

            //merge all of the fallbacks together
            var deployment = new List<Deploy>() { deploy, configDeploy }.Where(x => x != null).Aggregate(Deploy.None, (deploy1, deploy2) => deploy2.WithFallback(deploy1));
            var propsDeploy = new List<Deploy>() { props.Deploy, deployment }.Where(x => x != null)
                .Aggregate(Deploy.None, (deploy1, deploy2) => deploy2.WithFallback(deploy1));

            //match for remote scope
            if (propsDeploy.Scope is RemoteScope remoteScope)
            {
                var addr = remoteScope.Address;

                //Even if this actor is in RemoteScope, it might still be a local address
                if (HasAddress(addr))
                {
                    return LocalActorOf(system, props, supervisor, path, false, deployment, false, async);
                }

                //check for correct scope configuration
                if (props.Deploy.Scope is LocalScope)
                {
                    throw new ConfigurationException($"configuration requested remote deployment for local-only Props at {path}");
                }

                try
                {
                    try
                    {
                        // for consistency we check configuration of dispatcher and mailbox locally
                        var dispatcher = _system.Dispatchers.Lookup(props.Dispatcher);
                        var mailboxType = _system.Mailboxes.GetMailboxType(props, dispatcher.Configurator.Config);
                    }
                    catch (Exception ex)
                    {
                        throw new ConfigurationException(
                            $"Configuration problem while creating {path} with dispatcher [{props.Dispatcher}] and mailbox [{props.Mailbox}]", ex);
                    }
                    var localAddress = Transport.LocalAddressForRemote(addr);
                    var rpath = (new RootActorPath(addr) / "remote" / localAddress.Protocol / localAddress.HostPort() /
                                 path.Elements.ToArray()).
                        WithUid(path.Uid);
                    var remoteRef = CreateRemoteRef(props, supervisor, localAddress, rpath, deployment);
                    return remoteRef;
                }
                catch (Exception ex)
                {
                    throw new ActorInitializationException($"Remote deployment failed for [{path}]", ex);
                }

            }
            else
            {
                return LocalActorOf(system, props, supervisor, path, false, deployment, false, async);
            }
        }

        /// <summary>
        /// Looks up local overrides for remote deployments
        /// </summary>
        /// <param name="p"></param>
        /// <returns></returns>
        public Deploy LookUpRemotes(IEnumerable<string> p)
        {
            if (p == null || !p.Any()) return Deploy.None;
            if (p.Head().Equals("remote")) return LookUpRemotes(p.Drop(3));
            if (p.Head().Equals("user")) return Deployer.Lookup(p.Drop(1));
            return Deploy.None;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool HasAddress(Address address)
        {
            return RootPath.Address.Equals(address) || Transport.Addresses.Contains(address);
        }

        /// <summary>
        /// Gets the root guardian reference for a local address or a remote root path.
        /// </summary>
        /// <param name="address">The address of the actor system whose root guardian is requested.</param>
        /// <returns>The local root guardian when the address belongs to this provider; otherwise, a remote root reference.</returns>
        public IActorRef RootGuardianAt(Address address)
        {
            if (HasAddress(address))
            {
                return RootGuardian;
            }
            return CreateRemoteRef(new RootActorPath(address), Transport.LocalAddressForRemote(address));
        }

        private IInternalActorRef LocalActorOf(ActorSystemImpl system, Props props, IInternalActorRef supervisor,
            ActorPath path, bool systemService, Deploy deploy, bool lookupDeploy, bool async)
        {
            return _local.ActorOf(system, props, supervisor, path, systemService, deploy, lookupDeploy, async);
        }

        /// <summary>
        /// INTERNAL API.
        ///
        /// Called in deserialization of incoming remote messages where the correct local address is known.
        /// </summary>
        /// <param name="path">The serialized actor path to resolve.</param>
        /// <param name="localAddress">The local transport address associated with the incoming message.</param>
        /// <returns>Dead letters for a null path. When the parsed address does not belong to this provider, a remote reference using <paramref name="localAddress"/>; errors from creating that reference propagate. For an address owned by this provider, the root guardian for a root path, or the result of local path resolution.</returns>
        public IInternalActorRef ResolveActorRefWithLocalAddress(string path, Address localAddress)
        {
            if (path is null)
            {
                _log.Debug("resolve of unknown path [{0}] failed", path);
                return InternalDeadLetters;
            }

            ActorPath actorPath;
            if (_actorPathThreadLocalCache != null)
            {
                actorPath = _actorPathThreadLocalCache.Cache.GetOrCompute(path);
            }
            else // cache not initialized yet
            {
                ActorPath.TryParse(path, out actorPath);
            }

            if (!HasAddress(actorPath?.Address))
                return CreateRemoteRef(actorPath, localAddress);

            //the actor's local address was already included in the ActorPath

            if (actorPath is RootActorPath)
                return RootGuardian;

            return (IInternalActorRef)ResolveActorRef(path); // so we can use caching
        }


        /// <summary>
        /// Used to create <see cref="RemoteActorRef"/> instances upon deserialiation inside the Akka.Remote pipeline.
        /// </summary>
        /// <param name="actorPath">The remote path of the actor on its physical location on the network.</param>
        /// <param name="localAddress">The local path of the actor.</param>
        /// <returns>An <see cref="IInternalActorRef"/> instance.</returns>
        protected virtual IInternalActorRef CreateRemoteRef(ActorPath actorPath, Address localAddress)
        {
            return new RemoteActorRef(Transport, localAddress, actorPath, ActorRefs.Nobody, Props.None, Deploy.None);
        }
        
        /// <summary>
        /// Used to create <see cref="RemoteActorRef"/> instances upon remote deployment to another <see cref="ActorSystem"/>.
        /// </summary>
        /// <param name="props">Props of the remotely deployed actor.</param>
        /// <param name="supervisor">A reference to the local parent actor responsible for supervising the remotely deployed one.</param>
        /// <param name="localAddress">The local address of this actor.</param>
        /// <param name="rpath">The remote actor path.</param>
        /// <param name="deployment">The deployment included in this Props.</param>
        /// <returns>An <see cref="IInternalActorRef"/> instance.</returns>
        protected virtual IInternalActorRef CreateRemoteRef(Props props, IInternalActorRef supervisor, Address localAddress, ActorPath rpath, Deploy deployment)
        {
            return new RemoteActorRef(Transport, localAddress, rpath, supervisor, props, deployment);
        }

        /// <summary>
        /// Resolves a deserialized path into an <see cref="IActorRef"/>
        /// </summary>
        /// <param name="path">The path of the actor we are attempting to resolve.</param>
        /// <returns>A local <see cref="IActorRef"/> if it exists, <see cref="ActorRefs.Nobody"/> otherwise.</returns>
        public IActorRef ResolveActorRef(string path)
        {
            if (IgnoreActorRef.IsIgnoreRefPath(path))
                return IgnoreRef;

            // using thread local LRU cache, which will call InternalResolveActorRef
            // if the value is not cached
            if (_actorRefResolveThreadLocalCache == null)
            {
                // cache not initialized yet, should never happen
                return InternalResolveActorRef(path); 
            }
            return _actorRefResolveThreadLocalCache.Cache.GetOrCompute(path);
        }

        /// <summary>
        /// INTERNAL API: this is used by the <see cref="ActorRefResolveCache"/> via the public
        /// <see cref="ResolveActorRef(string)"/> method.
        /// </summary>
        /// <param name="path">The path of the actor we intend to resolve.</param>
        /// <returns>An <see cref="IActorRef"/> if a match was found. Otherwise nobody.</returns>
        public IActorRef InternalResolveActorRef(string path)
        {
            if (path == string.Empty)
                return ActorRefs.NoSender;

            if (path != null && _actorPathThreadLocalCache != null && _actorPathThreadLocalCache.Cache.TryGet(path, out var cachedPath))
                return ResolveActorRef(cachedPath);

            if (ActorPath.TryParse(path, out var actorPath))
                return ResolveActorRef(actorPath);

            _log.Debug("resolve of unknown path [{0}] failed", path);
            return DeadLetters;
        }


        /// <summary>
        /// Resolves an actor path to a local actor reference or constructs a remote actor reference for its address.
        /// </summary>
        /// <param name="actorPath">The actor path to resolve.</param>
        /// <returns>The resolved local actor reference, or a reference that sends to the remote path; if a remote reference cannot be created, returns an empty local actor reference.</returns>
        public IActorRef ResolveActorRef(ActorPath actorPath)
        {
            if (HasAddress(actorPath.Address))
            {
                return _local.ResolveActorRef(RootGuardian, actorPath.ElementsWithUid);
            }
            try
            {
                return CreateRemoteRef(actorPath, Transport.LocalAddressForRemote(actorPath.Address));
            }
            catch (Exception ex)
            {
                _log.Warning("Error while resolving address [{0}] due to [{1}]", actorPath.Address, ex.Message);
                return new EmptyLocalActorRef(this, RootPath, _local.EventStream);
            }
        }

        /// <summary>
        /// Used to translate an incoming address into an external one
        /// </summary>
        /// <param name="address">The incoming address</param>
        /// <returns>The remote Address, if applicable. If not applicable <c>null</c> may be returned.</returns>
        public Address GetExternalAddressFor(Address address)
        {
            if (HasAddress(address)) 
                return _local.RootPath.Address;

            if (string.IsNullOrEmpty(address.Host) || !address.Port.HasValue)
                return null;

            try
            {
                return Transport.LocalAddressForRemote(address);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Sends a remote deployment request to the node hosting the actor and registers the reference for termination cleanup.
        /// </summary>
        /// <param name="actor">The reference representing the remotely deployed actor.</param>
        /// <param name="props">The properties used to create the remote actor.</param>
        /// <param name="deploy">The actor's deployment settings.</param>
        /// <param name="supervisor">The actor that supervises the remote actor.</param>
        public void UseActorOnNode(RemoteActorRef actor, Props props, Deploy deploy, IInternalActorRef supervisor)
        {
            _log.Debug("[{0}] Instantiating Remote Actor [{1}]", RootPath, actor.Path);
            IActorRef remoteNode = ResolveActorRef(new RootActorPath(actor.Path.Address) / "remote");

            // The receiving node would have to resolve the actor type by name and construct it by reflection.
            // Nothing may throw here: for a router this runs while its routees are being created. The watch below
            // still goes out, so the supervisor finds out that the child does not exist.
            if (AkkaFeatures.IsDynamicTypeLoadingSupported)
                remoteNode.Tell(new DaemonMsgCreate(props, deploy, actor.Path.ToSerializationFormat(), supervisor));
            else
                _log.Error("{0}", AkkaFeatures.RemoteDeploymentUnsupported(actor.Path.ToString()));

            _remoteDeploymentWatcher.Tell(new RemoteDeploymentWatcher.WatchRemote(actor, supervisor));
        }

        /// <summary>
        /// Marks a remote system as out of sync and prevents reconnects until the quarantine timeout elapses.
        /// </summary>
        /// <param name="address">Address of the remote system to be quarantined</param>
        /// <param name="uid">UID of the remote system, if the uid is not defined it will not be a strong quarantine but
        /// the current endpoint writer will be stopped (dropping system messages) and the address will be gated
        /// </param>
        public void Quarantine(Address address, long? uid)
        {
            Transport.Quarantine(address, uid);
        }


        #region Internals

        /// <summary>
        /// All of the private internals used by <see cref="RemoteActorRefProvider"/>, namely its transport
        /// registry, remote serializers, and the <see cref="RemoteDaemon"/> instance.
        /// </summary>
        private class Internals : INoSerializationVerificationNeeded
        {
            /// <summary>
            /// Holds the transport, serializer, and remote daemon used by the actor reference provider.
            /// </summary>
            /// <param name="transport">The remote transport.</param>
            /// <param name="serialization">The serializer registry used by remoting.</param>
            /// <param name="remoteDaemon">The daemon actor that handles remote deployment requests.</param>
            public Internals(RemoteTransport transport, Akka.Serialization.Serialization serialization, IInternalActorRef remoteDaemon)
            {
                Transport = transport;
                Serialization = serialization;
                RemoteDaemon = remoteDaemon;
            }

            /// <summary>
            /// Gets the transport used by this provider.
            /// </summary>
            public RemoteTransport Transport { get; private set; }

            /// <summary>
            /// Gets the serializer registry used by this provider.
            /// </summary>
            public Akka.Serialization.Serialization Serialization { get; private set; }

            /// <summary>
            /// Gets the remote system daemon actor reference.
            /// </summary>
            public IInternalActorRef RemoteDaemon { get; private set; }
        }

        #endregion

        #region RemotingTerminator

        /// <summary>
        /// Responsible for shutting down the <see cref="RemoteDaemon"/> and all transports
        /// when the <see cref="ActorSystem"/> is being shutdown.
        /// </summary>
        private class RemotingTerminator : ActorBase, IRequiresMessageQueue<IUnboundedMessageQueueSemantics>
        {
            private readonly IActorRef _systemGuardian;
            private readonly ILoggingAdapter _log;

            public RemotingTerminator(IActorRef systemGuardian)
            {
                _systemGuardian = systemGuardian;

                // can't use normal Logger.GetLogger(this IActorContext) here due to https://github.com/akkadotnet/akka.net/issues/4530
                _log = Logging.GetLogger(Context.System.EventStream, "remoting-terminator");
                Become(Uninitialized());
            }

            protected override bool Receive(object message) => EmptyReceive(message);

            private Receive Uninitialized()
            {
                return (object message) =>
                {
                    if (message is Internals internals)
                    {
                        _systemGuardian.Tell(RegisterTerminationHook.Instance);
                        Become(Idle(internals));
                    }
                    return false;
                };
            }

            private Receive Idle(Internals internals)
            {
                return (object message) =>
                {
                    if (message is TerminationHook)
                    {
                        if (TerminationTrace.Enabled)
                            TerminationTrace.Write($"[{Self.Path}] RemotingTerminator received TerminationHook");
                        _log.Info("Shutting down remote daemon.");
                        internals.RemoteDaemon.Tell(TerminationHook.Instance);
                        Become(WaitDaemonShutdown(internals));
                        return true;
                    }
                    return false;
                };
            }

            private Receive WaitDaemonShutdown(Internals internals)
            {
                // TODO: state timeout
                return (object message) =>
                {
                    if (message is TerminationHookDone)
                    {
                        if (TerminationTrace.Enabled)
                            TerminationTrace.Write($"[{Self.Path}] RemotingTerminator observed remote daemon stop; starting transport shutdown");
                        _log.Info("Remote daemon shut down; proceeding with flushing remote transports.");
                        internals.Transport.Shutdown()
                            .ContinueWith(shutdown =>
                                {
                                    if (TerminationTrace.Enabled)
                                        TerminationTrace.Write($"[{_systemGuardian.Path}] RemotingTerminator transport shutdown completed ({shutdown.Status})");
                                    return TransportShutdown.Instance;
                                },
                                TaskContinuationOptions.ExecuteSynchronously)
                            .PipeTo(Self);
                        Become(WaitTransportShutdown());
                        return true;
                    }
                    return false;
                };
            }

            private Receive WaitTransportShutdown()
            {
                return (object message) =>
                {
                    _log.Info("Remoting shut down.");
                    if (TerminationTrace.Enabled)
                        TerminationTrace.Write($"[{Self.Path}] RemotingTerminator sending TerminationHookDone; stopping self");
                    _systemGuardian.Tell(TerminationHookDone.Instance);
                    Context.Stop(Self);
                    return true;
                };
            }

            public sealed class TransportShutdown
            {
                private TransportShutdown() { }
                public static TransportShutdown Instance { get; } = new();

                public override string ToString()
                {
                    return "<TransportShutdown>";
                }
            }
        }

        #endregion

        private class RemoteDeadLetterActorRef : DeadLetterActorRef
        {
            public RemoteDeadLetterActorRef(IActorRefProvider provider, ActorPath actorPath, EventStream eventStream)
                : base(provider, actorPath, eventStream)
            {
            }

            protected override void TellInternal(object message, IActorRef sender)
            {
                var deadLetter = message as DeadLetter;
            
                if (message is EndpointManager.Send send)
                {
                    if (send.Seq == null)
                    {
                        base.TellInternal(send.Message, send.SenderOption ?? ActorRefs.NoSender);
                    }
                }
                else if (deadLetter?.Message is EndpointManager.Send deadSend)
                {
                    if (deadSend.Seq == null)
                    {
                        base.TellInternal(deadSend.Message, deadSend.SenderOption ?? ActorRefs.NoSender);
                    }
                }
                else
                {
                    base.TellInternal(message, sender);
                }
            }
        }
    }
}

