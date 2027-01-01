//-----------------------------------------------------------------------
// <copyright file="DistributedData.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Dispatch.SysMsg;
using Akka.Event;
using Akka.Pattern;

namespace Akka.DistributedData
{
    /// <summary>
    /// Akka extension for convenient configuration and use of the
    /// <see cref="Akka.DistributedData.Replicator"/>. Configuration settings are defined in the
    /// `akka.cluster.ddata` section, see `reference.conf`.
    /// </summary>
    public class DistributedData : IExtension
    {
        private readonly ReplicatorSettings _settings;
        private readonly ActorSystem _system;

        /// <summary>
        /// Returns true if the cluster has terminated or this member does not have the configured replica role.
        /// When either condition holds as the extension is constructed, its <see cref="Replicator"/> is set to dead letters.
        /// </summary>
        public bool IsTerminated => Cluster.Cluster.Get(_system).IsTerminated || (!string.IsNullOrEmpty(_settings.Role) && !Cluster.Cluster.Get(_system).SelfRoles.Contains(_settings.Role));

        /// <summary>
        /// Actor reference of the <see cref="Akka.DistributedData.Replicator"/>.
        /// </summary>
        public IActorRef Replicator { get; }

        /// <summary>
        /// Checks if a durable store for this extension is configured and in use.
        /// </summary>
        public bool IsDurable => _settings.IsDurable;

        /// <summary>
        /// Gets the distributed-data extension for an actor system.
        /// </summary>
        /// <param name="system">The actor system that owns the extension.</param>
        /// <returns>The distributed-data extension associated with <paramref name="system"/>.</returns>
        public static DistributedData Get(ActorSystem system) =>
            system.WithExtension<DistributedData, DistributedDataProvider>();

        /// <summary>
        /// Creates the extension, loads its settings, and starts the replicator when the local cluster member is eligible to host replicas.
        /// </summary>
        /// <param name="system">The extended actor system that owns the extension.</param>
        public DistributedData(ExtendedActorSystem system)
        {
            system.Settings.InjectTopLevelFallback(DefaultConfig());
            var config = system.Settings.Config.GetConfig("akka.cluster.distributed-data");
            if (config.IsNullOrEmpty())
                throw ConfigurationException.NullOrEmptyConfig<DistributedData>("akka.cluster.distributed-data");

            _settings = ReplicatorSettings.Create(config);
            _system = system;
            if (IsTerminated)
            {
                var log = Logging.GetLogger(_system, GetType());
                var cluster = Cluster.Cluster.Get(_system);
                if (cluster.IsTerminated)
                {
                    log.Warning("Replicator points to dead letters, because Cluster is terminated.");
                }
                else
                {
                    log.Warning(
                        "Replicator points to dead letters. Make sure the cluster node is not terminated and has the proper role. " +
                        "Node has roles [{0}], Distributed Data is configured for role [{1}]",
                        string.Join(",", cluster.SelfRoles),
                        _settings.Role);
                }
                Replicator = system.DeadLetters;
            }
            else
            {
                var name = config.GetString("name", null);
                var supervised = _settings.RestartReplicatorOnFailure;
                var topLevelName = supervised ? name + "Supervisor" : name;
                var replicatorProps = supervised
                    ? GetSupervisedReplicator(_settings, name)
                    : Akka.DistributedData.Replicator.Props(_settings);

                // Replicators find each other by path. v1.5 nodes only look under /user, so stay there until
                // Serialization V2 is on, which requires every node to be on v1.6. While that switch is rolled out,
                // the forwarder at the other path keeps nodes with it on and nodes with it off replicating.
                if (system.Settings.Config.GetBoolean(Akka.Serialization.Serialization.SerializationV2Key, false))
                {
                    Replicator = system.SystemActorOf(replicatorProps, topLevelName);
                    system.ActorOf(GetForwarder(Replicator, supervised ? name : null), topLevelName);
                }
                else
                {
                    Replicator = system.ActorOf(replicatorProps, topLevelName);
                    system.SystemActorOf(GetForwarder(Replicator, supervised ? name : null), topLevelName);
                }
            }
        }

        private Props GetForwarder(IActorRef replicator, string childName) =>
            Props.Create(() => new ReplicatorForwarder(replicator, childName))
                .WithDeploy(Deploy.Local)
                .WithDispatcher(_settings.Dispatcher);

        /// <summary>
        /// Passes messages sent to the path this node's replicator doesn't use on to the replicator, keeping the sender.
        /// A supervised replicator is a child of its supervisor, so <c>childName</c> adds a forwarder at the child's path.
        /// </summary>
        private sealed class ReplicatorForwarder : UntypedActor
        {
            private readonly IActorRef _replicator;

            public ReplicatorForwarder(IActorRef replicator, string childName)
            {
                _replicator = replicator;
                if (childName != null)
                    Context.ActorOf(Props.Create(() => new ReplicatorForwarder(replicator, null)).WithDispatcher(Context.Props.Dispatcher), childName);
            }

            protected override void OnReceive(object message) => _replicator.Forward(message);
        }

        private static Props GetSupervisedReplicator(ReplicatorSettings settings, string name) => BackoffSupervisor.Props(
                        Backoff.OnStop(
                                childProps: Akka.DistributedData.Replicator.Props(settings),
                                childName: name,
                                minBackoff: TimeSpan.FromSeconds(3),
                                maxBackoff: TimeSpan.FromSeconds(300),
                                randomFactor: 0.2,
                                maxNrOfRetries: -1)
                            .WithFinalStopMessage(m => m is Terminate))
                    .WithDeploy(Deploy.Local).WithDispatcher(settings.Dispatcher);

        

        /// <summary>
        /// Loads the default distributed-data HOCON configuration resource.
        /// </summary>
        /// <returns>The configuration from the packaged <c>Akka.DistributedData.reference.conf</c> resource.</returns>
        public static Config DefaultConfig() =>
            ConfigurationFactory.FromResource<DistributedData>("Akka.DistributedData.reference.conf");

        #region async API

        private TimeSpan GetAskTimeout(TimeSpan? consistencyTimeout)
        {
            var askTimeout = _system.Settings.AskTimeout;
            if (askTimeout <= TimeSpan.Zero || consistencyTimeout is not { Ticks: > 0 } timeout)
                return askTimeout;

            // Leave time for the replicator to send its consistency result before Ask expires.
            var replyTimeout = timeout + TimeSpan.FromSeconds(1);
            return replyTimeout > askTimeout ? replyTimeout : askTimeout;
        }

        /// <summary>
        /// Asynchronously returns list of locally known keys.
        /// </summary>
        /// <returns>A task that completes with the key identifiers currently stored in the local replicator; deleted keys are omitted.</returns>
        public async Task<IImmutableSet<string>> GetKeysAsync(CancellationToken cancellation = default (CancellationToken))
        {
            var response = await Replicator.Ask(Dsl.GetKeyIds, timeout: null, cancellationToken: cancellation);
            switch (response)
            {
                case GetKeysIdsResult success:
                    return success.Keys;
                case Status.Failure failure:
                    ExceptionDispatchInfo.Capture(failure.Cause).Throw();
                    return null;
                default: throw new NotSupportedException("Unknown response type: " + response);
            }
        }

        /// <summary>
        /// Asynchronously tries to get a replicated value of type <typeparamref name="T"/> stored 
        /// under a given <paramref name="key"/>, while trying to achieve provided read 
        /// <paramref name="consistency"/>. If no value was found under provided key, a null value will be returned.
        /// 
        /// If no <paramref name="consistency"/> will be provided, a <see cref="ReadLocal"/> will be used.
        /// </summary>
        /// <exception cref="DataDeletedException">Thrown if value under provided <paramref name="key"/> was permamently deleted. That key can't be used anymore.</exception>
        /// <exception cref="TimeoutException">Thrown if get request consistency was not achieved within possible time limit attached to a provided read <paramref name="consistency"/>.</exception>
        /// <typeparam name="T">Replicated data type to get.</typeparam>
        /// <param name="key">Key under which a replicated data is stored.</param>
        /// <param name="consistency">A read consistency requested for this write.</param>
        /// <param name="cancellation">Cancellation token used to cancel request prematurelly if needed.</param>
        /// <returns>A task which may return a replicated data value or throw an exception.</returns>
        public async Task<T> GetAsync<T>(IKey<T> key, IReadConsistency consistency = null, CancellationToken cancellation = default(CancellationToken)) 
            where T : class, IReplicatedData<T>
        {
            var id = Guid.NewGuid();
            var response = await Replicator.Ask(Dsl.Get(key, consistency, id), GetAskTimeout(consistency?.Timeout), cancellation);
            switch (response)
            {
                case GetSuccess success:
                    if (Equals(id, success.Request))
                        return success.Get(key);
                    else throw new NotSupportedException($"Received response id [{success.Request}] and request correlation id [{id}] are different.");
                case NotFound notFound: return null;
                case DataDeleted deleted: throw new DataDeletedException($"Cannot retrieve data under key [{key}]. It has been permanently deleted and the key cannot be reused.");
                case GetFailure failure: throw new TimeoutException($"Couldn't retrieve the data under key [{key}] within consistency constraints {consistency} and under provided timeout.");
                case Status.Failure failure:
                    ExceptionDispatchInfo.Capture(failure.Cause).Throw();
                    return default(T);
                default: throw new NotSupportedException("Unknown response type: " + response);
            }
        }

        /// <summary>
        /// Asynchronously tries to update a replicated value stored under provided <paramref name="key"/> 
        /// with a <paramref name="replica"/> value within write <paramref name="consistency"/> boundaries. 
        /// In case of possible conflict a <see cref="IReplicatedData{T}.Merge(T)"/> operation will be performed.
        ///  
        /// If no <paramref name="consistency"/> will be provided, a <see cref="WriteLocal"/> will be used.
        /// Keep in mind that failure doesn't mean that write has failed, only that consistency limits were 
        /// not fulfilled. The value will be probably further updated as propagated using gossip protocol.
        /// </summary>
        /// <exception cref="DataDeletedException">Thrown if value under provided <paramref name="key"/> was permamently deleted. That key can't be used anymore.</exception>
        /// <exception cref="TimeoutException">Thrown if update request consistency was not achieved within possible time limit attached to a provided read <paramref name="consistency"/>.</exception>
        /// <typeparam name="T">Replicated data type to update.</typeparam>
        /// <param name="key">Key under which a replicated data is stored.</param>
        /// <param name="replica">Value used to perform an update.</param>
        /// <param name="consistency">A write consistency requested for this write.</param>
        /// <param name="cancellation">Cancellation token used to cancel request prematurelly if needed.</param>
        /// <returns>A task which may complete successfully if update was confirmed within provided consistency or throw an exception.</returns>
        public async Task UpdateAsync<T>(IKey<T> key, T replica, IWriteConsistency consistency = null, CancellationToken cancellation = default(CancellationToken)) 
            where T : IReplicatedData<T>
        {
            var id = Guid.NewGuid();
            var response = await Replicator.Ask(Dsl.Update(key, replica, consistency, id, old => old.Merge(replica)),
                GetAskTimeout(consistency?.Timeout), cancellation);
            switch (response)
            {
                case UpdateSuccess success:
                    if (Equals(id, success.Request))
                        return;
                    else throw new NotSupportedException($"Received response id [{success.Request}] and request correlation id [{id}] are different.");
                case DataDeleted deleted: throw new DataDeletedException($"Cannot store data under key [{key}]. It has been permanently deleted and the key cannot be reused.");
                case ModifyFailure failure: ExceptionDispatchInfo.Capture(failure.Cause).Throw(); return;
                case StoreFailure failure: ExceptionDispatchInfo.Capture(failure.Cause).Throw(); return;
                case UpdateTimeout timeout: throw new TimeoutException($"Couldn't confirm update of the data under key [{key}] within consistency constraints {consistency} and under provided timeout.");
                case Status.Failure failure: ExceptionDispatchInfo.Capture(failure.Cause).Throw(); return;
                default: throw new NotSupportedException("Unknown response type: " + response);
            }
        }

        /// <summary>
        /// Asynchronously tries to delete a replicated value stored under provided <paramref name="key"/> within 
        /// specified <paramref name="consistency"/> boundaries. Once deleted, provided key can no longer be used.
        /// As deletion must be remembered, deleted keys will occupy a small portion of memory, producing a garbadge.
        /// 
        /// If no <paramref name="consistency"/> will be provided, a <see cref="WriteLocal"/> will be used.
        /// Keep in mind that failure doesn't mean that delete has failed, only that consistency limits were 
        /// not fulfilled. The deletion will be propagated using gossip protocol.
        /// </summary>
        /// <exception cref="TimeoutException">Thrown if update request consistency was not achieved within possible time limit attached to a provided read <paramref name="consistency"/>.</exception>
        /// <typeparam name="T">Replicated data type to update.</typeparam>
        /// <param name="key">Key under which a replicated data is stored.</param>
        /// <param name="consistency">A consistency level requested for this deletion.</param>
        /// <param name="cancellation">Cancellation token used to cancel request prematurelly if needed.</param>
        /// <returns></returns>
        public async Task DeleteAsync<T>(IKey<T> key, IWriteConsistency consistency = null, CancellationToken cancellation = default(CancellationToken)) where T : IReplicatedData<T>
        {
            var id = Guid.NewGuid();
            var response = await Replicator.Ask(Dsl.Delete(key, consistency, id), GetAskTimeout(consistency?.Timeout), cancellation);
            switch (response)
            {
                case DeleteSuccess success:
                    if (Equals(id, success.Request))
                        return;
                    else throw new NotSupportedException($"Received response id [{success.Request}] and request correlation id [{id}] are different.");
                case ReplicationDeleteFailure failure: throw new TimeoutException($"Couldn't confirm deletion of the data under key [{key}] within consistency constraints {consistency} and under provided timeout.");
                case StoreFailure failure: ExceptionDispatchInfo.Capture(failure.Cause).Throw(); return;
                case DataDeleted deleted: throw new DataDeletedException($"Cannot store data under key [{key}]. It has been permanently deleted and the key cannot be reused.");
                case Status.Failure failure: ExceptionDispatchInfo.Capture(failure.Cause).Throw(); return;
                default: throw new NotSupportedException("Unknown response type: " + response);
            }
        }

        #endregion
    }

    /// <summary>
    /// Provides <see cref="DistributedData"/> as an actor-system extension.
    /// </summary>
    public class DistributedDataProvider : ExtensionIdProvider<DistributedData>
    {
        /// <summary>
        /// Creates the distributed-data extension for the supplied actor system.
        /// </summary>
        /// <param name="system">The extended actor system that owns the extension.</param>
        /// <returns>The initialized distributed-data extension.</returns>
        public override DistributedData CreateExtension(ExtendedActorSystem system) => new(system);
    }

    public static class DistributedDataExtensions
    {
        /// <summary>
        /// Returns th <see cref="DistributedData"/> extension configured for provided 
        /// <paramref name="system"/>. Configuration is supplied automatically from HOCON 
        /// config under the path: `akka.cluster.distributed-data`
        /// </summary>
        public static DistributedData DistributedData(this ActorSystem system)
        {
            return Akka.DistributedData.DistributedData.Get(system);
        }
    }
}
