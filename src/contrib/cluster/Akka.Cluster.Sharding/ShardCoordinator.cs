//-----------------------------------------------------------------------
// <copyright file="ShardCoordinator.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Sharding.Serialization;
using Akka.Event;
using Akka.Serialization.V2;

namespace Akka.Cluster.Sharding
{
    using ShardId = String;

    /// <summary>
    /// Singleton coordinator that decides where to allocate shards.
    /// </summary>
    internal class ShardCoordinator
    {
        #region Message types internal

        /// <summary>
        /// Used as a special termination message from <see cref="ClusterSharding"/>
        /// </summary>
        internal sealed class Terminate : IDeadLetterSuppression, INoSerializationVerificationNeeded
        {
            public static readonly Terminate Instance = new();

            private Terminate()
            {
            }
        }

        /// <summary>
        /// Messages sent to the coordinator.
        /// </summary>
        internal interface ICoordinatorCommand : IClusterShardingSerializable { }

        /// <summary>
        /// Messages sent from the coordinator.
        /// </summary>
        internal interface ICoordinatorMessage : IClusterShardingSerializable { }

        /// <summary>
        /// <see cref="Sharding.ShardRegion"/> registers to <see cref="ShardCoordinator"/>, until it receives <see cref="RegisterAck"/>.
        /// </summary>
        [Serializable]
        [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.RegisterManifest)]
        internal sealed class Register : ICoordinatorCommand, IDeadLetterSuppression, IEquatable<Register>, IShardingWireMessage
        {
            /// <summary>
            /// Reference to a shard region actor.
            /// </summary>
            [AkkaField(1)]
            internal readonly IActorRef ShardRegion;

            /// <summary>
            /// The shards that the region runs or would start again, or <c>null</c> if it runs a version that doesn't report them.
            /// </summary>
            [AkkaField(2)]
            internal readonly IImmutableSet<ShardId>? Shards;

            /// <summary>
            /// Creates a new <see cref="Register"/> request for a given <paramref name="shardRegion"/>.
            /// </summary>
            /// <param name="shardRegion">The region actor registering with the coordinator.</param>
            /// <param name="shards">The shards that the region runs or would start again.</param>
            public Register(IActorRef shardRegion, IImmutableSet<ShardId>? shards = null)
            {
                ShardRegion = shardRegion;
                Shards = shards;
            }

            #region Equals

            /// <inheritdoc/>
            public override bool Equals(object? obj)
            {
                return Equals(obj as Register);
            }

            public bool Equals(Register? other)
            {
                if (other is null) return false;
                if (ReferenceEquals(other, this)) return true;

                return ShardRegion.Equals(other.ShardRegion)
                    && (Shards ?? ImmutableHashSet<ShardId>.Empty).SetEquals(other.Shards ?? ImmutableHashSet<ShardId>.Empty);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return ShardRegion.GetHashCode();
            }

            /// <inheritdoc/>
            public override string ToString() => $"Register({ShardRegion}, [{string.Join(", ", Shards ?? ImmutableHashSet<ShardId>.Empty)}])";

            #endregion
        }

        /// <summary>
        /// <see cref="ShardRegion"/> in proxy only mode registers to <see cref="ShardCoordinator"/>, until it receives <see cref="RegisterAck"/>.
        /// </summary>
        [Serializable]
        [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.RegisterProxyManifest)]
        internal sealed class RegisterProxy : ICoordinatorCommand, IDeadLetterSuppression, IEquatable<RegisterProxy>, IShardingWireMessage
        {
            /// <summary>
            /// Reference to a shard region proxy actor.
            /// </summary>
            [AkkaField(1)]
            internal readonly IActorRef ShardRegionProxy;

            /// <summary>
            /// Creates a new <see cref="RegisterProxy"/> request for a given <paramref name="shardRegionProxy"/>.
            /// </summary>
            /// <param name="shardRegionProxy">The proxy actor registering with the coordinator.</param>
            public RegisterProxy(IActorRef shardRegionProxy)
            {
                ShardRegionProxy = shardRegionProxy;
            }

            #region Equals

            /// <inheritdoc/>
            public override bool Equals(object? obj)
            {
                return Equals(obj as RegisterProxy);
            }

            public bool Equals(RegisterProxy? other)
            {
                if (other is null) return false;
                if (ReferenceEquals(other, this)) return true;

                return ShardRegionProxy.Equals(other.ShardRegionProxy);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return ShardRegionProxy.GetHashCode();
            }

            /// <inheritdoc/>
            public override string ToString() => $"RegisterProxy({ShardRegionProxy})";

            #endregion
        }

        /// <summary>
        /// Acknowledgement from <see cref="ShardCoordinator"/> that <see cref="Register"/> or <see cref="RegisterProxy"/> was successful.
        /// </summary>
        [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.RegisterAckManifest)]
        internal sealed class RegisterAck : ICoordinatorMessage, IEquatable<RegisterAck>, IShardingWireMessage
        {
            /// <summary>
            /// Gets the coordinator actor reference returned in the registration acknowledgement.
            /// </summary>
            [AkkaField(1)]
            internal readonly IActorRef Coordinator;

            /// <summary>
            /// Creates a successful registration acknowledgement containing the coordinator reference.
            /// </summary>
            /// <param name="coordinator">The coordinator actor that accepted the registration.</param>
            public RegisterAck(IActorRef coordinator)
            {
                Coordinator = coordinator;
            }

            #region Equals

            /// <inheritdoc/>
            public override bool Equals(object? obj)
            {
                return Equals(obj as RegisterAck);
            }

            public bool Equals(RegisterAck? other)
            {
                if (other is null) return false;
                if (ReferenceEquals(other, this)) return true;

                return Coordinator.Equals(other.Coordinator);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return Coordinator.GetHashCode();
            }

            /// <inheritdoc/>
            public override string ToString() => $"RegisterAck({Coordinator})";

            #endregion
        }


        /// <summary>
        /// <see cref="ShardRegion"/> requests the location of a shard by sending this message
        /// to the <see cref="ShardCoordinator"/>.
        /// </summary>
        [Serializable]
        [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.GetShardHomeManifest)]
        internal sealed class GetShardHome : ICoordinatorCommand, IDeadLetterSuppression, IEquatable<GetShardHome>, IShardingWireMessage
        {
            /// <summary>
            /// Gets the shard id whose responsible region is requested.
            /// </summary>
            [AkkaField(1)]
            internal readonly ShardId Shard;

            /// <summary>
            /// Creates a request for the coordinator to resolve a shard's responsible region.
            /// </summary>
            /// <param name="shard">The id of the shard to resolve.</param>
            public GetShardHome(ShardId shard)
            {
                Shard = shard;
            }

            #region Equals

            /// <inheritdoc/>
            public override bool Equals(object? obj)
            {
                return Equals(obj as GetShardHome);
            }

            public bool Equals(GetShardHome? other)
            {
                if (other is null) return false;
                if (ReferenceEquals(other, this)) return true;

                return Shard.Equals(other.Shard);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return Shard.GetHashCode();
            }

            /// <inheritdoc/>
            public override string ToString() => $"GetShardHome({Shard})";

            #endregion
        }

        /// <summary>
        /// <see cref="ShardCoordinator"/> replies with this message for <see cref="GetShardHome"/> requests.
        /// </summary>
        [Serializable]
        [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.ShardHomeManifest)]
        internal sealed class ShardHome : ICoordinatorMessage, IEquatable<ShardHome>, IShardingWireMessage
        {
            /// <summary>
            /// Gets the shard id associated with this region reference.
            /// </summary>
            [AkkaField(1)]
            internal readonly ShardId Shard;
            /// <summary>
            /// Gets the actor reference of the region responsible for the shard.
            /// </summary>
            [AkkaField(2)]
            internal readonly IActorRef Ref;

            /// <summary>
            /// Creates a shard-home reply containing the shard id and its responsible region.
            /// </summary>
            /// <param name="shard">The id of the shard.</param>
            /// <param name="ref">The actor reference of the region responsible for the shard.</param>
            public ShardHome(ShardId shard, IActorRef @ref)
            {
                Shard = shard;
                Ref = @ref;
            }

            #region Equals

            /// <inheritdoc/>
            public override bool Equals(object? obj)
            {
                return Equals(obj as ShardHome);
            }

            public bool Equals(ShardHome? other)
            {
                if (other is null) return false;
                if (ReferenceEquals(other, this)) return true;

                return Shard.Equals(other.Shard)
                    && Ref.Equals(other.Ref);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                unchecked
                {
                    int hashCode = Shard.GetHashCode();
                    hashCode = (hashCode * 397) ^ Ref.GetHashCode();
                    return hashCode;
                }
            }

            /// <inheritdoc/>
            public override string ToString() => $"ShardHome(shardId:{Shard}, ref:{Ref})";

            #endregion
        }

        /// <summary>
        /// <see cref="ShardCoordinator"/> informs a <see cref="ShardRegion"/> that it is hosting this shard
        /// </summary>
        [Serializable]
        [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.HostShardManifest)]
        internal sealed class HostShard : ICoordinatorMessage, IEquatable<HostShard>, IShardingWireMessage
        {
            /// <summary>
            /// Gets the id of the shard the coordinator has asked this region to host.
            /// </summary>
            [AkkaField(1)]
            internal readonly ShardId Shard;

            /// <summary>
            /// Creates a request for a region to host the specified shard.
            /// </summary>
            /// <param name="shard">The id of the shard to host.</param>
            public HostShard(ShardId shard)
            {
                Shard = shard;
            }

            #region Equals

            /// <inheritdoc/>
            public override bool Equals(object? obj)
            {
                return Equals(obj as HostShard);
            }

            public bool Equals(HostShard? other)
            {
                if (other is null) return false;
                if (ReferenceEquals(other, this)) return true;

                return Shard.Equals(other.Shard);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return Shard.GetHashCode();
            }

            /// <inheritdoc/>
            public override string ToString() => $"HostShard({Shard})";

            #endregion
        }

        /// <summary>
        /// Acknowledges that a region accepted hosting a shard; it does not confirm that the shard has initialized.
        /// </summary>
        [Serializable]
        [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.ShardStartedManifest)]
        internal sealed class ShardStarted : ICoordinatorMessage, IEquatable<ShardStarted>, IShardingWireMessage
        {
            /// <summary>
            /// Gets the id of the shard whose hosting was acknowledged.
            /// </summary>
            [AkkaField(1)]
            internal readonly ShardId Shard;

            /// <summary>
            /// Creates an acknowledgement that the region accepted hosting the requested shard.
            /// </summary>
            /// <param name="shard">The id of the shard whose hosting was accepted.</param>
            public ShardStarted(ShardId shard)
            {
                Shard = shard;
            }

            #region Equals

            /// <inheritdoc/>
            public override bool Equals(object? obj)
            {
                return Equals(obj as ShardStarted);
            }

            public bool Equals(ShardStarted? other)
            {
                if (other is null) return false;
                if (ReferenceEquals(other, this)) return true;

                return Shard.Equals(other.Shard);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return Shard.GetHashCode();
            }

            /// <inheritdoc/>
            public override string ToString() => $"ShardStarted({Shard})";

            #endregion
        }

        /// <summary>
        /// <see cref="ShardCoordinator" /> initiates rebalancing process by sending this message
        /// to all registered <see cref="ShardRegion" /> actors (including proxy only). They are
        /// supposed to discard their known location of the shard, i.e. start buffering
        /// incoming messages for the shard. They reply with <see cref="BeginHandOffAck" />.
        /// When all have replied the <see cref="ShardCoordinator" /> continues by sending
        /// <see cref="HandOff" /> to the <see cref="ShardRegion" /> responsible for the shard.
        /// </summary>
        [Serializable]
        [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.BeginHandOffManifest)]
        internal sealed class BeginHandOff : ICoordinatorMessage, IEquatable<BeginHandOff>, IShardingWireMessage
        {
            /// <summary>
            /// Gets the id of the shard whose handoff is being prepared.
            /// </summary>
            [AkkaField(1)]
            internal readonly ShardId Shard;

            /// <summary>
            /// Creates a notification asking regions to stop routing to the shard before handoff.
            /// </summary>
            /// <param name="shard">The id of the shard entering handoff.</param>
            public BeginHandOff(ShardId shard)
            {
                Shard = shard;
            }

            #region Equals

            /// <inheritdoc/>
            public override bool Equals(object? obj)
            {
                return Equals(obj as BeginHandOff);
            }

            public bool Equals(BeginHandOff? other)
            {
                if (other is null) return false;
                if (ReferenceEquals(other, this)) return true;

                return Shard.Equals(other.Shard);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return Shard.GetHashCode();
            }

            /// <inheritdoc/>
            public override string ToString() => $"BeginHandOff({Shard})";

            #endregion
        }


        /// <summary>
        /// Acknowledgement of <see cref="BeginHandOff"/>
        /// </summary>
        [Serializable]
        [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.BeginHandOffAckManifest)]
        internal sealed class BeginHandOffAck : ICoordinatorCommand, IEquatable<BeginHandOffAck>, IShardingWireMessage
        {
            /// <summary>
            /// Gets the id of the shard for which a region acknowledged <see cref="BeginHandOff"/>.
            /// </summary>
            [AkkaField(1)]
            internal readonly ShardId Shard;

            /// <summary>
            /// Creates an acknowledgement that a region has received the begin-handoff request.
            /// </summary>
            /// <param name="shard">The id of the shard entering handoff.</param>
            public BeginHandOffAck(ShardId shard)
            {
                Shard = shard;
            }

            #region Equals

            /// <inheritdoc/>
            public override bool Equals(object? obj)
            {
                return Equals(obj as BeginHandOffAck);
            }

            public bool Equals(BeginHandOffAck? other)
            {
                if (other is null) return false;
                if (ReferenceEquals(other, this)) return true;

                return Shard.Equals(other.Shard);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return Shard.GetHashCode();
            }

            /// <inheritdoc/>
            public override string ToString() => $"BeginHandOffAck({Shard})";

            #endregion
        }

        /// <summary>
        /// When all <see cref="ShardRegion"/> actors have acknowledged the <see cref="BeginHandOff"/> the
        /// <see cref="ShardCoordinator"/> sends this message to the <see cref="ShardRegion"/> responsible for the
        /// shard. The <see cref="ShardRegion"/> is supposed to stop all entities in that shard and when
        /// all entities have terminated reply with <see cref="ShardStopped"/> to the <see cref="ShardCoordinator"/>.
        /// </summary>
        [Serializable]
        [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.HandOffManifest)]
        internal sealed class HandOff : ICoordinatorMessage, IEquatable<HandOff>, IShardingWireMessage
        {
            /// <summary>
            /// Gets the id of the shard whose entities should be stopped for handoff.
            /// </summary>
            [AkkaField(1)]
            internal readonly ShardId Shard;

            /// <summary>
            /// Creates a request for the responsible region to stop entities in a shard for handoff.
            /// </summary>
            /// <param name="shard">The id of the shard to hand off.</param>
            public HandOff(ShardId shard)
            {
                Shard = shard;
            }

            #region Equals

            /// <inheritdoc/>
            public override bool Equals(object? obj)
            {
                return Equals(obj as HandOff);
            }

            public bool Equals(HandOff? other)
            {
                if (other is null) return false;
                if (ReferenceEquals(other, this)) return true;

                return Shard.Equals(other.Shard);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return Shard.GetHashCode();
            }

            /// <inheritdoc/>
            public override string ToString() => $"HandOff({Shard})";

            #endregion
        }

        /// <summary>
        /// Reply to <see cref="HandOff"/> when all entities in the shard have been terminated.
        /// </summary>
        [Serializable]
        [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.ShardStoppedManifest)]
        internal sealed class ShardStopped : ICoordinatorCommand, IEquatable<ShardStopped>, IShardingWireMessage
        {
            /// <summary>
            /// Gets the id of the shard whose handoff has completed.
            /// </summary>
            [AkkaField(1)]
            internal readonly ShardId Shard;

            /// <summary>
            /// Creates a notification that the shard's entities have stopped for handoff.
            /// </summary>
            /// <param name="shard">The id of the stopped shard.</param>
            public ShardStopped(ShardId shard)
            {
                Shard = shard;
            }

            #region Equals

            /// <inheritdoc/>
            public override bool Equals(object? obj)
            {
                return Equals(obj as ShardStopped);
            }

            public bool Equals(ShardStopped? other)
            {
                if (other is null) return false;
                if (ReferenceEquals(other, this)) return true;

                return Shard.Equals(other.Shard);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return Shard.GetHashCode();
            }

            /// <inheritdoc/>
            public override string ToString() => $"ShardStopped({Shard})";

            #endregion
        }


        /// <summary>
        /// Notification when the entire shard region has stopped
        /// </summary>
        [Serializable]
        [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.RegionStoppedManifest)]
        internal sealed class RegionStopped : ICoordinatorCommand, IEquatable<RegionStopped>, IShardingWireMessage
        {
            /// <summary>
            /// Gets the actor reference of the shard region that stopped.
            /// </summary>
            [AkkaField(1)]
            internal IActorRef ShardRegion { get; }

            /// <summary>
            /// Creates a notification that a shard region actor has stopped.
            /// </summary>
            /// <param name="shardRegion">The actor reference of the stopped region.</param>
            public RegionStopped(IActorRef shardRegion)
            {
                ShardRegion = shardRegion;
            }

            #region Equals

            /// <inheritdoc/>
            public override bool Equals(object? obj)
            {
                return Equals(obj as RegionStopped);
            }

            public bool Equals(RegionStopped? other)
            {
                if (other is null) return false;
                if (ReferenceEquals(other, this)) return true;

                return ShardRegion.Equals(other.ShardRegion);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return ShardRegion.GetHashCode();
            }

            /// <inheritdoc/>
            public override string ToString() => $"RegionStopped({ShardRegion})";

            #endregion
        }


        /// <summary>
        /// <see cref="Sharding.ShardRegion"/> requests full handoff to be able to shutdown gracefully.
        /// </summary>
        [Serializable]
        [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.GracefulShutdownReqManifest)]
        internal sealed class GracefulShutdownRequest : ICoordinatorCommand, IDeadLetterSuppression, IEquatable<GracefulShutdownRequest>, IShardingWireMessage
        {
            /// <summary>
            /// Gets the region requesting graceful handoff of its hosted shards.
            /// </summary>
            [AkkaField(1)]
            internal readonly IActorRef ShardRegion;

            /// <summary>
            /// Creates a request for the coordinator to hand off all shards hosted by a region.
            /// </summary>
            /// <param name="shardRegion">The region actor requesting graceful shutdown.</param>
            public GracefulShutdownRequest(IActorRef shardRegion)
            {
                ShardRegion = shardRegion;
            }

            #region Equals

            /// <inheritdoc/>
            public override bool Equals(object? obj)
            {
                return Equals(obj as GracefulShutdownRequest);
            }

            public bool Equals(GracefulShutdownRequest? other)
            {
                if (other is null) return false;
                if (ReferenceEquals(other, this)) return true;

                return ShardRegion.Equals(other.ShardRegion);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return ShardRegion.GetHashCode();
            }

            /// <inheritdoc/>
            public override string ToString() => $"GracefulShutdownRequest({ShardRegion})";

            #endregion
        }

        /// <summary>
        /// DomainEvents for the persistent state of the event sourced ShardCoordinator
        /// </summary>
        public interface IDomainEvent : IClusterShardingSerializable { }

        /// <summary>
        /// Coordinator state-change event recording shard-region registration. Persistence-backed coordinators journal this event; the distributed-data coordinator applies it to replicated state.
        /// </summary>
        [Serializable]
        [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.ShardRegionRegisteredManifest)]
        public sealed class ShardRegionRegistered : IDomainEvent, IEquatable<ShardRegionRegistered>, IShardingWireMessage
        {
            /// <summary>
            /// Gets the actor reference of the registered shard region.
            /// </summary>
            [AkkaField(1)]
            internal readonly IActorRef Region;

            /// <summary>
            /// Creates an event recording shard-region registration.
            /// </summary>
            /// <param name="region">The actor reference of the registered region.</param>
            public ShardRegionRegistered(IActorRef region)
            {
                Region = region;
            }

            #region Equals

            /// <inheritdoc/>
            public override bool Equals(object? obj)
            {
                return Equals(obj as ShardRegionRegistered);
            }

            public bool Equals(ShardRegionRegistered? other)
            {
                if (other is null) return false;
                if (ReferenceEquals(other, this)) return true;

                return Region.Equals(other.Region);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return Region.GetHashCode();
            }

            /// <inheritdoc/>
            public override string ToString() => $"ShardRegionRegistered({Region})";

            #endregion
        }

        /// <summary>
        /// Coordinator state-change event recording registration of a proxy-only shard region. Persistence-backed coordinators journal this event; the distributed-data coordinator applies it to replicated state.
        /// </summary>
        [Serializable]
        [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.ShardRegionProxyRegisteredManifest)]
        public sealed class ShardRegionProxyRegistered : IDomainEvent, IEquatable<ShardRegionProxyRegistered>, IShardingWireMessage
        {
            /// <summary>
            /// Gets the actor reference of the registered shard-region proxy.
            /// </summary>
            [AkkaField(1)]
            internal readonly IActorRef RegionProxy;

            /// <summary>
            /// Creates an event recording shard-region proxy registration.
            /// </summary>
            /// <param name="regionProxy">The actor reference of the registered proxy.</param>
            public ShardRegionProxyRegistered(IActorRef regionProxy)
            {
                RegionProxy = regionProxy;
            }

            #region Equals

            /// <inheritdoc/>
            public override bool Equals(object? obj)
            {
                return Equals(obj as ShardRegionProxyRegistered);
            }

            public bool Equals(ShardRegionProxyRegistered? other)
            {
                if (other is null) return false;
                if (ReferenceEquals(other, this)) return true;

                return RegionProxy.Equals(other.RegionProxy);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return RegionProxy.GetHashCode();
            }

            /// <inheritdoc/>
            public override string ToString() => $"ShardRegionProxyRegistered({RegionProxy})";

            #endregion
        }

        /// <summary>
        /// Coordinator state-change event recording termination of a registered shard region. Persistence-backed coordinators journal this event; the distributed-data coordinator applies it to replicated state.
        /// </summary>
        [Serializable]
        [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.ShardRegionTerminatedManifest)]
        public sealed class ShardRegionTerminated : IDomainEvent, IEquatable<ShardRegionTerminated>, IShardingWireMessage
        {
            /// <summary>
            /// Gets the actor reference of the terminated shard region.
            /// </summary>
            [AkkaField(1)]
            internal readonly IActorRef Region;

            /// <summary>
            /// Creates an event recording shard-region termination.
            /// </summary>
            /// <param name="region">The actor reference of the terminated region.</param>
            public ShardRegionTerminated(IActorRef region)
            {
                Region = region;
            }

            #region Equals

            /// <inheritdoc/>
            public override bool Equals(object? obj)
            {
                return Equals(obj as ShardRegionTerminated);
            }

            public bool Equals(ShardRegionTerminated? other)
            {
                if (other is null) return false;
                if (ReferenceEquals(other, this)) return true;

                return Region.Equals(other.Region);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return Region.GetHashCode();
            }

            /// <inheritdoc/>
            public override string ToString() => $"ShardRegionTerminated({Region})";

            #endregion
        }

        /// <summary>
        /// Coordinator state-change event recording termination of a registered shard-region proxy. Persistence-backed coordinators journal this event; the distributed-data coordinator applies it to replicated state.
        /// </summary>
        [Serializable]
        [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.ShardRegionProxyTerminatedManifest)]
        public sealed class ShardRegionProxyTerminated : IDomainEvent, IEquatable<ShardRegionProxyTerminated>, IShardingWireMessage
        {
            /// <summary>
            /// Gets the actor reference of the terminated proxy.
            /// </summary>
            [AkkaField(1)]
            internal readonly IActorRef RegionProxy;

            /// <summary>
            /// Creates an event recording shard-region proxy termination.
            /// </summary>
            /// <param name="regionProxy">The actor reference of the terminated proxy.</param>
            public ShardRegionProxyTerminated(IActorRef regionProxy)
            {
                RegionProxy = regionProxy;
            }

            #region Equals

            /// <inheritdoc/>
            public override bool Equals(object? obj)
            {
                return Equals(obj as ShardRegionProxyTerminated);
            }

            public bool Equals(ShardRegionProxyTerminated? other)
            {
                if (other is null) return false;
                if (ReferenceEquals(other, this)) return true;

                return RegionProxy.Equals(other.RegionProxy);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return RegionProxy.GetHashCode();
            }

            /// <inheritdoc/>
            public override string ToString() => $"ShardRegionProxyTerminated({RegionProxy})";

            #endregion
        }

        /// <summary>
        /// Coordinator state-change event recording allocation of a shard to a region. Persistence-backed coordinators journal this event; the distributed-data coordinator applies it to replicated state.
        /// </summary>
        [Serializable]
        [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.ShardHomeAllocatedManifest)]
        public sealed class ShardHomeAllocated : IDomainEvent, IEquatable<ShardHomeAllocated>, IShardingWireMessage
        {
            /// <summary>
            /// Gets the id of the allocated shard.
            /// </summary>
            [AkkaField(1)]
            internal readonly ShardId Shard;
            /// <summary>
            /// Gets the region responsible for the allocated shard.
            /// </summary>
            [AkkaField(2)]
            internal readonly IActorRef Region;

            /// <summary>
            /// Creates an event recording the region assignment for a shard.
            /// </summary>
            /// <param name="shard">The id of the allocated shard.</param>
            /// <param name="region">The actor reference of the region assigned to the shard.</param>
            public ShardHomeAllocated(ShardId shard, IActorRef region)
            {
                Shard = shard;
                Region = region;
            }

            #region Equals

            /// <inheritdoc/>
            public override bool Equals(object? obj)
            {
                return Equals(obj as ShardHomeAllocated);
            }

            public bool Equals(ShardHomeAllocated? other)
            {
                if (other is null) return false;
                if (ReferenceEquals(other, this)) return true;

                return Shard.Equals(other.Shard)
                    && Region.Equals(other.Region);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                unchecked
                {
                    int hashCode = Shard.GetHashCode();
                    hashCode = (hashCode * 397) ^ Region.GetHashCode();
                    return hashCode;
                }
            }

            /// <inheritdoc/>
            public override string ToString() => $"ShardHomeAllocated(shard:{Shard}, region:{Region})";

            #endregion
        }

        /// <summary>
        /// Coordinator state-change event recording removal of a shard's region assignment. Persistence-backed coordinators journal this event; the distributed-data coordinator applies it to replicated state.
        /// </summary>
        [Serializable]
        [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.ShardHomeDeallocatedManifest)]
        public sealed class ShardHomeDeallocated : IDomainEvent, IEquatable<ShardHomeDeallocated>, IShardingWireMessage
        {
            /// <summary>
            /// Gets the id of the shard whose allocation was removed.
            /// </summary>
            [AkkaField(1)]
            internal readonly ShardId Shard;

            /// <summary>
            /// Creates an event recording shard deallocation.
            /// </summary>
            /// <param name="shard">The id of the deallocated shard.</param>
            public ShardHomeDeallocated(ShardId shard)
            {
                Shard = shard;
            }

            #region Equals

            /// <inheritdoc/>
            public override bool Equals(object? obj)
            {
                return Equals(obj as ShardHomeDeallocated);
            }

            public bool Equals(ShardHomeDeallocated? other)
            {
                if (other is null) return false;
                if (ReferenceEquals(other, this)) return true;

                return Shard.Equals(other.Shard);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return Shard.GetHashCode();
            }

            /// <inheritdoc/>
            public override string ToString() => $"ShardHomeDeallocated({Shard})";

            #endregion
        }

        /// <summary>
        /// Singleton persistence event marking coordinator initialization.
        /// </summary>
        [Serializable]
        public sealed class ShardCoordinatorInitialized : IDomainEvent, IEquatable<ShardCoordinatorInitialized>
        {
            public static readonly ShardCoordinatorInitialized Instance = new();

            private ShardCoordinatorInitialized()
            {
            }

            #region Equals

            /// <inheritdoc/>
            public override bool Equals(object? obj)
            {
                return Equals(obj as ShardCoordinatorInitialized);
            }

            public bool Equals(ShardCoordinatorInitialized? other)
            {
                if (other is null) return false;
                return true;
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return 0;
            }

            /// <inheritdoc/>
            public override string ToString() => "ShardCoordinatorInitialized";

            #endregion
        }


        /// <summary>
        /// Internal signal that the coordinator's backing state has finished initialization.
        /// </summary>
        [Serializable]
        internal sealed class StateInitialized : INoSerializationVerificationNeeded
        {
            /// <summary>
            /// The singleton signal that the coordinator's backing state is initialized.
            /// </summary>
            public static readonly StateInitialized Instance = new();

            private StateInitialized() { }
        }

        /// <summary>
        /// State of the shard coordinator.
        /// Was also used as the persistent state in the old persistent coordinator.
        /// </summary>
        [Serializable]
        [AkkaSerializable(Manifest = ClusterShardingMessageSerializer.CoordinatorStateManifest)]
        internal sealed class CoordinatorState : IClusterShardingSerializable, IEquatable<CoordinatorState>, IShardingWireMessage
        {
            /// <summary>
            /// Empty coordinator state with no registered regions, proxies, or shard allocations.
            /// </summary>
            public static readonly CoordinatorState Empty = new();

            /// <summary>
            /// Region for each shard.
            /// </summary>
            [AkkaField(1)]
            internal readonly IImmutableDictionary<ShardId, IActorRef> Shards;

            /// <summary>
            /// Shards for each region.
            /// </summary>
            internal readonly IImmutableDictionary<IActorRef, IImmutableList<ShardId>> Regions;

            /// <summary>
            /// Registered regions serialized by the V2 coordinator state format.
            /// </summary>
            [AkkaField(2)]
            internal readonly IImmutableSet<IActorRef> RegionRefs;
            /// <summary>
            /// Registered region proxies that can route messages but do not host shards.
            /// </summary>
            [AkkaField(3)]
            internal readonly IImmutableSet<IActorRef> RegionProxies;
            /// <summary>
            /// Shard ids remembered after their former region terminated or their allocation was removed.
            /// </summary>
            [AkkaField(4)]
            internal readonly IImmutableSet<ShardId> UnallocatedShards;

            internal readonly bool RememberEntities;

            private CoordinatorState() : this(
                shards: ImmutableDictionary<ShardId, IActorRef>.Empty,
                regions: ImmutableDictionary<IActorRef, IImmutableList<ShardId>>.Empty,
                regionProxies: ImmutableHashSet<IActorRef>.Empty,
                unallocatedShards: ImmutableHashSet<ShardId>.Empty,
                rememberEntities: false)
            { }

            /// <summary>
            /// Creates coordinator state from its shard allocations, registered regions and proxies, and remembered unallocated shards.
            /// </summary>
            /// <param name="shards">A map from allocated shard ids to their hosting regions.</param>
            /// <param name="regions">A map from registered regions to their allocated shard ids.</param>
            /// <param name="regionProxies">The registered proxy-only regions.</param>
            /// <param name="unallocatedShards">Remembered shard ids that currently have no hosting region.</param>
            /// <param name="rememberEntities">Whether shard ids are retained for later reallocation when their region terminates.</param>
            public CoordinatorState(
                IImmutableDictionary<ShardId, IActorRef> shards,
                IImmutableDictionary<IActorRef, IImmutableList<ShardId>> regions,
                IImmutableSet<IActorRef> regionProxies,
                IImmutableSet<ShardId> unallocatedShards,
                bool rememberEntities = false)
            {
                Shards = shards;
                Regions = regions;
                RegionRefs = regions.Keys.ToImmutableHashSet();
                RegionProxies = regionProxies;
                UnallocatedShards = unallocatedShards;
                RememberEntities = rememberEntities;
            }

            // The wire stores registered regions and allocations. Rebuild the inverse index on read;
            // RememberEntities comes from the coordinator's local settings.
            internal CoordinatorState(
                IImmutableDictionary<ShardId, IActorRef> shards,
                IImmutableSet<IActorRef> regionRefs,
                IImmutableSet<IActorRef> regionProxies,
                IImmutableSet<ShardId> unallocatedShards)
                : this(shards, RebuildRegions(shards, regionRefs), regionProxies, unallocatedShards)
            {
            }

            private static IImmutableDictionary<IActorRef, IImmutableList<ShardId>> RebuildRegions(
                IImmutableDictionary<ShardId, IActorRef> shards, IImmutableSet<IActorRef> regionRefs)
            {
                var regions = ImmutableDictionary.CreateBuilder<IActorRef, IImmutableList<ShardId>>();
                foreach (var region in regionRefs)
                    regions.Add(region, ImmutableList<ShardId>.Empty);
                foreach (var (shard, region) in shards)
                    regions[region] = regions[region].Add(shard);
                return regions.ToImmutable();
            }

            public CoordinatorState WithRememberEntities(bool enabled)
            {
                if (enabled)
                    return Copy(rememberEntities: enabled);
                else
                    return Copy(unallocatedShards: ImmutableHashSet<ShardId>.Empty, rememberEntities: enabled);
            }

            public bool IsEmpty
            {
                get
                {
                    return Shards.Count == 0 && Regions.Count == 0 && RegionProxies.Count == 0;
                }
            }

            public IImmutableSet<ShardId> AllShards
            {
                get
                {
                    return Shards.Keys.Union(UnallocatedShards).ToImmutableHashSet();
                }
            }

            public override string ToString()
            {
                return $"CoordinatorState({string.Join("", Shards.Select(i => $"[{i.Key}: {i.Value}]"))})";
            }

            /// <summary>
            /// Applies a recognized coordinator domain event and returns the resulting immutable state.
            /// </summary>
            /// <param name="e">The coordinator event to apply.</param>
            /// <exception cref="ArgumentException">An event conflicts with the current state, such as registering an existing region or allocating an already allocated shard.</exception>
            /// <returns>The state after applying the event; events that require no state change return the current state.</returns>
            public CoordinatorState Updated(IDomainEvent e)
            {
                switch (e)
                {
                    case ShardRegionRegistered message:
                        if (Regions.ContainsKey(message.Region))
                            throw new ArgumentException($"Region {message.Region} already registered: {this}", nameof(e));

                        return Copy(regions: Regions.SetItem(message.Region, ImmutableList<ShardId>.Empty));

                    case ShardRegionProxyRegistered message:
                        if (RegionProxies.Contains(message.RegionProxy))
                            throw new ArgumentException($"Region proxy {message.RegionProxy} already registered: {this}", nameof(e));

                        return Copy(regionProxies: RegionProxies.Add(message.RegionProxy));

                    case ShardRegionTerminated message:
                        {
                            if (!Regions.TryGetValue(message.Region, out var shardRegions))
                                throw new ArgumentException($"Terminated region {message.Region} not registered: {this}", nameof(e));

                            var newUnallocatedShards = RememberEntities ? UnallocatedShards.Union(shardRegions) : UnallocatedShards;
                            return Copy(
                                regions: Regions.Remove(message.Region),
                                shards: Shards.RemoveRange(shardRegions),
                                unallocatedShards: newUnallocatedShards);
                        }

                    case ShardRegionProxyTerminated message:
                        if (!RegionProxies.Contains(message.RegionProxy))
                            throw new ArgumentException($"Terminated region proxy {message.RegionProxy} not registered: {this}", nameof(e));

                        return Copy(regionProxies: RegionProxies.Remove(message.RegionProxy));

                    case ShardHomeAllocated message:
                        {
                            if (!Regions.TryGetValue(message.Region, out var shardRegions))
                                throw new ArgumentException($"Region {message.Region} not registered: {this}", nameof(e));
                            if (Shards.ContainsKey(message.Shard))
                                throw new ArgumentException($"Shard {message.Shard} already allocated: {this}", nameof(e));

                            var newUnallocatedShards = RememberEntities ? UnallocatedShards.Remove(message.Shard) : UnallocatedShards;
                            return Copy(
                                shards: Shards.SetItem(message.Shard, message.Region),
                                regions: Regions.SetItem(message.Region, shardRegions.Add(message.Shard)),
                                unallocatedShards: newUnallocatedShards);
                        }
                    case ShardHomeDeallocated message:
                        {
                            if (!Shards.TryGetValue(message.Shard, out var region))
                                throw new ArgumentException($"Shard {message.Shard} not allocated: {this}", nameof(e));
                            if (!Regions.TryGetValue(region, out var shardRegions))
                                throw new ArgumentException($"Region {region} for shard {message.Shard} not registered: {this}", nameof(e));

                            var newUnallocatedShards = RememberEntities ? UnallocatedShards.Add(message.Shard) : UnallocatedShards;
                            return Copy(
                                shards: Shards.Remove(message.Shard),
                                regions: Regions.SetItem(region, shardRegions.Where(s => s != message.Shard).ToImmutableList()),
                                unallocatedShards: newUnallocatedShards);
                        }
                    case ShardCoordinatorInitialized _:
                        return this;
                }

                return this;
            }

            /// <summary>
            /// Returns coordinator state with the specified components replaced and all other components retained.
            /// </summary>
            /// <param name="shards">Replacement map from allocated shard ids to hosting regions, or <see langword="null"/> to retain the current map.</param>
            /// <param name="regions">Replacement map from registered regions to their shard ids, or <see langword="null"/> to retain the current map.</param>
            /// <param name="regionProxies">Replacement set of registered proxies, or <see langword="null"/> to retain the current set.</param>
            /// <param name="unallocatedShards">Replacement set of remembered, currently unallocated shard ids, or <see langword="null"/> to retain the current set.</param>
            /// <param name="rememberEntities">Replacement remembered-entities flag, or <see langword="null"/> to retain the current value.</param>
            /// <returns>This instance if no replacement values are supplied; otherwise a new coordinator state with the requested values.</returns>
            public CoordinatorState Copy(
                IImmutableDictionary<ShardId, IActorRef>? shards = null,
                IImmutableDictionary<IActorRef, IImmutableList<ShardId>>? regions = null,
                IImmutableSet<IActorRef>? regionProxies = null,
                IImmutableSet<ShardId>? unallocatedShards = null,
                bool? rememberEntities = null)
            {
                if (shards == null && regions == null && regionProxies == null && unallocatedShards == null && rememberEntities == null) return this;

                return new CoordinatorState(
                    shards ?? Shards,
                    regions ?? Regions,
                    regionProxies ?? RegionProxies,
                    unallocatedShards ?? UnallocatedShards,
                    rememberEntities ?? RememberEntities);
            }

            #region Equals

            /// <inheritdoc/>
            public override bool Equals(object? obj)
            {
                return Equals(obj as CoordinatorState);
            }

            public bool Equals(CoordinatorState? other)
            {
                if (other is null) return false;
                if (ReferenceEquals(other, this)) return true;

                return Shards.SequenceEqual(other.Shards)
                    && Regions.Keys.SequenceEqual(other.Regions.Keys)
                    && RegionProxies.SequenceEqual(other.RegionProxies)
                    && UnallocatedShards.SequenceEqual(other.UnallocatedShards)
                    && RememberEntities.Equals(other.RememberEntities);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                unchecked
                {
                    int hashCode = 13;

                    foreach (var v in Shards)
                        hashCode = (hashCode * 397) ^ v.Key.GetHashCode();

                    foreach (var v in Regions)
                        hashCode = (hashCode * 397) ^ v.Key.GetHashCode();

                    foreach (var v in RegionProxies)
                        hashCode = (hashCode * 397) ^ v.GetHashCode();

                    foreach (var v in UnallocatedShards)
                        hashCode = (hashCode * 397) ^ v.GetHashCode();

                    return hashCode;
                }
            }

            #endregion
        }


        #endregion

        #region Message types

        /// <summary>
        /// Periodic message to trigger rebalance.
        /// </summary>
        private sealed class RebalanceTick
        {
            /// <summary>
            /// Singleton tick that asks the coordinator to evaluate shard rebalancing.
            /// </summary>
            public static readonly RebalanceTick Instance = new();

            private RebalanceTick() { }
        }

        /// <summary>
        /// End of rebalance process performed by <see cref="RebalanceWorker"/>.
        /// </summary>
        internal sealed class RebalanceDone : INoSerializationVerificationNeeded
        {
            /// <summary>
            /// Gets the id of the shard processed by the rebalance worker.
            /// </summary>
            public readonly ShardId Shard;
            /// <summary>
            /// Gets whether the handoff worker signaled successful completion; <see langword="false"/> indicates timeout.
            /// </summary>
            public readonly bool Ok;

            /// <summary>
            /// Creates a result message reporting completion status for a shard handoff.
            /// </summary>
            /// <param name="shard">The id of the shard processed by the worker.</param>
            /// <param name="ok">Whether the worker signaled successful handoff completion.</param>
            public RebalanceDone(ShardId shard, bool ok)
            {
                Shard = shard;
                Ok = ok;
            }
        }

        /// <summary>
        /// Check if we've received a shard start request.
        /// </summary>
        [Serializable]
        private sealed class ResendShardHost
        {
            /// <summary>
            /// Gets the id of the shard for which the coordinator is retrying the host request.
            /// </summary>
            public readonly ShardId Shard;
            /// <summary>
            /// Gets the region currently recorded as responsible for the shard.
            /// </summary>
            public readonly IActorRef Region;

            /// <summary>
            /// Creates a retry message for a shard-host request that has not been acknowledged.
            /// </summary>
            /// <param name="shard">The id of the shard to request again.</param>
            /// <param name="region">The region expected to host the shard.</param>
            public ResendShardHost(ShardId shard, IActorRef region)
            {
                Shard = shard;
                Region = region;
            }
        }

        /// <summary>
        /// Internal message deferring a region-termination update until the cluster-removal margin has elapsed.
        /// </summary>
        [Serializable]
        private sealed class DelayedShardRegionTerminated
        {
            /// <summary>
            /// Gets the actor reference of the region whose termination is being applied.
            /// </summary>
            public readonly IActorRef Region;

            /// <summary>
            /// Creates a delayed termination message for a shard region.
            /// </summary>
            /// <param name="region">The actor reference of the terminated region.</param>
            public DelayedShardRegionTerminated(IActorRef region)
            {
                Region = region;
            }
        }

        /// <summary>
        /// Result of <see cref="IShardAllocationStrategy.AllocateShard"/> is piped to self with this message.
        /// </summary>
        [Serializable]
        private sealed class AllocateShardResult : INoSerializationVerificationNeeded
        {
            /// <summary>
            /// Gets the shard id for the completed asynchronous allocation request.
            /// </summary>
            public readonly ShardId Shard;
            /// <summary>
            /// Gets the selected region, or <see langword="null"/> when allocation failed.
            /// </summary>
            public readonly IActorRef? ShardRegion;
            /// <summary>
            /// Gets the actor that requested the shard's location.
            /// </summary>
            public readonly IActorRef GetShardHomeSender;

            /// <summary>
            /// Creates a message carrying the result of an allocation-strategy request.
            /// </summary>
            /// <param name="shard">The id of the shard being allocated.</param>
            /// <param name="shardRegion">The selected region, or <see langword="null"/> if the allocation operation failed.</param>
            /// <param name="getShardHomeSender">The actor that requested the shard's location.</param>
            public AllocateShardResult(ShardId shard, IActorRef? shardRegion, IActorRef getShardHomeSender)
            {
                Shard = shard;
                ShardRegion = shardRegion;
                GetShardHomeSender = getShardHomeSender;
            }

            /// <inheritdoc/>
            public override string ToString() => $"AllocateShardResult(shard:{Shard}, shardRegion:{ShardRegion}, sender:{GetShardHomeSender})";
        }

        /// <summary>
        /// Result of <see cref="IShardAllocationStrategy.Rebalance"/> is piped to self with this message.
        /// </summary>
        [Serializable]
        private sealed class RebalanceResult : INoSerializationVerificationNeeded
        {
            /// <summary>
            /// Gets the shard ids selected by the allocation strategy for rebalance.
            /// </summary>
            public readonly IImmutableSet<ShardId> Shards;

            /// <summary>
            /// Creates a message carrying the result of a rebalance-strategy request.
            /// </summary>
            /// <param name="shards">The shard ids selected for this rebalance round.</param>
            public RebalanceResult(IImmutableSet<ShardId> shards)
            {
                Shards = shards;
            }

            /// <inheritdoc/>
            public override string ToString() => $"RebalanceResult({string.Join(", ", Shards)})";
        }

        #endregion

        /// <summary>
        /// INTERNAL API. Rebalancing process is performed by this actor.
        /// It sends <see cref="BeginHandOff"/> to all <see cref="ShardRegion"/> actors followed
        /// by <see cref="HandOff"/> to the <see cref="ShardRegion"/> responsible for
        /// the shard. When the handoff is completed it sends <see cref="RebalanceDone"/> to its parent
        /// <see cref="ShardCoordinator"/>. If the process takes longer than the `handOffTimeout` it
        /// also sends <see cref="RebalanceDone"/>.
        /// </summary>
#nullable enable
        internal class RebalanceWorker : ActorBase, IWithTimers
        {
            public sealed class ShardRegionTerminated : INoSerializationVerificationNeeded
            {
                public ShardRegionTerminated(IActorRef region)
                {
                    Region = region;
                }

                public IActorRef Region { get; }
            }

            /// <summary>
            /// Creates local actor properties for a worker that coordinates a shard handoff.
            /// </summary>
            /// <param name="typeName">The entity type name used in worker logs.</param>
            /// <param name="shard">The shard id to hand off.</param>
            /// <param name="shardRegionFrom">The region currently hosting the shard.</param>
            /// <param name="handOffTimeout">The timeout for the handoff operation.</param>
            /// <param name="regions">The registered regions and proxies that must acknowledge before handoff proceeds.</param>
            /// <param name="isRebalance"><see langword="true"/> when the handoff is part of rebalancing; <see langword="false"/> when it is for region shutdown.</param>
            /// <returns>Actor properties for the handoff worker.</returns>
            public static Props Props(
                string typeName,
                string shard,
                IActorRef shardRegionFrom,
                TimeSpan handOffTimeout,
                IEnumerable<IActorRef> regions,
                bool isRebalance) =>
                Actor.Props.Create(() => new RebalanceWorker(typeName, shard, shardRegionFrom, handOffTimeout, regions, isRebalance));

            private readonly string _typeName;
            private readonly ShardId _shard;
            private readonly IActorRef _shardRegionFrom;
            private readonly ISet<IActorRef> _remaining;
            private readonly bool _isRebalance;
            private bool _shardRegionFromTerminated;
            private ILoggingAdapter? _log;

            private ILoggingAdapter Log { get { return _log ??= Context.GetLogger(); } }

            public ITimerScheduler Timers { get; set; } = null!;

            /// <summary>
            /// Creates a worker that asks regions to stop routing to a shard, then asks its current region to stop the shard.
            /// </summary>
            /// <param name="typeName">The entity type name used in worker logs.</param>
            /// <param name="shard">The shard id to hand off.</param>
            /// <param name="shardRegionFrom">The region currently hosting the shard.</param>
            /// <param name="handOffTimeout">The timeout for the handoff operation.</param>
            /// <param name="regions">The registered regions and proxies that must acknowledge before handoff proceeds.</param>
            /// <param name="isRebalance"><see langword="true"/> when the handoff is part of rebalancing; <see langword="false"/> when it is for region shutdown.</param>
            public RebalanceWorker(
                string typeName,
                string shard,
                IActorRef shardRegionFrom,
                TimeSpan handOffTimeout,
                IEnumerable<IActorRef> regions,
                bool isRebalance)
            {
                _typeName = typeName;
                _shard = shard;
                _shardRegionFrom = shardRegionFrom;
                _isRebalance = isRebalance;

                PublishHandOff(ShardHandOffPhase.Started);
                _remaining = new HashSet<IActorRef>(regions);
                foreach (var region in _remaining)
                {
                    region.Tell(new BeginHandOff(shard));
                }

                if (isRebalance)
                    Log.Debug("{0}: Rebalance [{1}] from [{2}] regions", typeName, shard, regions.Count());
                else
                    Log.Debug("{0}: Shutting down shard [{1}] from region [{2}]. Asking [{3}] region(s) to hand-off shard",
                        _typeName,
                        shard,
                        shardRegionFrom,
                        regions.Count());

                Timers.StartSingleTimer("hand-off-timeout", ReceiveTimeout.Instance, handOffTimeout);
            }

            /// <summary>
            /// Handles acknowledgements and region termination during the handoff phases, and reports timeout when a phase exceeds its deadline.
            /// </summary>
            /// <param name="message">A begin-handoff acknowledgement, region-termination notification, or handoff timeout.</param>
            /// <returns><c>true</c> when the message is handled in the current phase; otherwise <c>false</c>.</returns>
            protected override bool Receive(object message)
            {
                switch (message)
                {
                    case BeginHandOffAck hoa when _shard == hoa.Shard:
                        Log.Debug("{0}: BeginHandOffAck for shard [{1}] received from [{2}].", _typeName, _shard, Sender);
                        Acked(Sender);
                        return true;
                    case ShardRegionTerminated t:
                        if (t.Region.Equals(_shardRegionFrom))
                            _shardRegionFromTerminated = true;
                        if (_remaining.Contains(t.Region))
                        {
                            Log.Debug("{0}: ShardRegion [{1}] terminated while waiting for BeginHandOffAck for shard [{2}].", _typeName, t.Region, _shard);
                        }
                        Acked(t.Region);
                        return true;
                    case ReceiveTimeout _:
                        if (_isRebalance)
                            Log.Debug("{0}: Rebalance of [{1}] from [{2}] timed out", _typeName, _shard, _shardRegionFrom);
                        else
                            Log.Debug("{0}: Shutting down [{1}] shard from [{2}] timed out", _typeName, _shard, _shardRegionFrom);
                        Done(false);
                        return true;
                }
                return false;
            }

            private void Acked(IActorRef shardRegion)
            {
                _remaining.Remove(shardRegion);
                if (_remaining.Count == 0)
                {
                    if (_shardRegionFromTerminated)
                    {
                        Done(true);
                        return;
                    }

                    Log.Debug("{0}: All shard regions acked, handing off shard [{1}].", _typeName, _shard);
                    _shardRegionFrom.Tell(new HandOff(_shard));
                    Context.Become(StoppingShard);
                }
                else
                {
                    Log.Debug("{0}: Remaining shard regions for shard [{1}]: {2}", _typeName, _shard, _remaining.Count);
                }
            }

            private bool StoppingShard(object message)
            {
                switch (message)
                {
                    case ShardStopped ms when _shard == ms.Shard:
                        Done(true);
                        return true;
                    case ReceiveTimeout _:
                        Done(false);
                        return true;
                    case ShardRegionTerminated t when t.Region.Equals(_shardRegionFrom):
                        Log.Debug("{0}: ShardRegion [{1}] terminated while waiting for ShardStopped for shard [{2}].", _typeName, t.Region, _shard);
                        Done(true);
                        return true;
                }
                return false;
            }

            private void PublishHandOff(ShardHandOffPhase phase)
            {
                Context.System.EventStream.Publish(new ShardHandOff(_typeName, _shard, _shardRegionFrom,
                    _isRebalance, Self.Path.ToSerializationFormat(), phase));
            }

            private void Done(bool ok)
            {
                PublishHandOff(ok ? ShardHandOffPhase.Completed : ShardHandOffPhase.TimedOut);
                Context.Parent.Tell(new RebalanceDone(_shard, ok));
                Context.Stop(Self);
            }
        }

        private readonly IActorContext _context;
        private readonly Action<IDomainEvent, Action<IDomainEvent>> _update;
        private readonly Action _unstashOneGetShardHomeRequest;

        private readonly IActorRef _ignoreRef;
        private readonly Cluster _cluster;
        private readonly CoordinatedShutdown _coordShutdown;
        private readonly TimeSpan _removalMargin;
        private readonly int _minMembers;
        private bool _allRegionsRegistered = false;

        // rebalanceInProgress for the ShardId keys, pending GetShardHome requests by the ActorRef values
        private ImmutableDictionary<string, ImmutableHashSet<IActorRef>> _rebalanceInProgress = ImmutableDictionary<string, ImmutableHashSet<IActorRef>>.Empty;
        private ImmutableHashSet<IActorRef> _rebalanceWorkers = ImmutableHashSet<IActorRef>.Empty;
        private ImmutableDictionary<string, ICancelable> _unAckedHostShards = ImmutableDictionary<string, ICancelable>.Empty;
        // regions that have requested handoff, for graceful shutdown
        private ImmutableHashSet<IActorRef> _gracefulShutdownInProgress = ImmutableHashSet<IActorRef>.Empty;
        private bool _waitingForLocalRegionToTerminate = false;
        private ImmutableHashSet<IActorRef> _aliveRegions = ImmutableHashSet<IActorRef>.Empty;
        private ImmutableHashSet<IActorRef> _regionTerminationInProgress = ImmutableHashSet<IActorRef>.Empty;
        private readonly ICancelable _rebalanceTask;

        internal string TypeName { get; }
        internal ClusterShardingSettings Settings { get; }
        internal IShardAllocationStrategy AllocationStrategy { get; }
        internal ILoggingAdapter Log { get; }
        internal bool VerboseDebug { get; }
        internal CoordinatorState State { get; set; }


        public ShardCoordinator(
            string typeName,
            ClusterShardingSettings settings,
            IShardAllocationStrategy allocationStrategy,

            IActorContext context,
            ILoggingAdapter log,
            bool verboseDebug,
            Action<IDomainEvent, Action<IDomainEvent>> update,
            Action unstashOneGetShardHomeRequest

            )
        {
            TypeName = typeName;
            Settings = settings;
            AllocationStrategy = allocationStrategy;
            _context = context;
            Log = log;
            VerboseDebug = verboseDebug;
            _update = update;
            _unstashOneGetShardHomeRequest = unstashOneGetShardHomeRequest;

            _ignoreRef = context.System.IgnoreRef;

            _cluster = Cluster.Get(context.System);
            _coordShutdown = CoordinatedShutdown.Get(context.System);
            _removalMargin = _cluster.DowningProvider.DownRemovalMargin;

            if (string.IsNullOrEmpty(settings.Role))
                _minMembers = _cluster.Settings.MinNrOfMembers;
            else
                _minMembers = _cluster.Settings.MinNrOfMembersOfRole.GetValueOrDefault(settings.Role, 1);

            State = CoordinatorState.Empty.WithRememberEntities(settings.RememberEntities);

            _rebalanceTask = context.System.Scheduler.ScheduleTellRepeatedlyCancelable(Settings.TuningParameters.RebalanceInterval, Settings.TuningParameters.RebalanceInterval, context.Self, RebalanceTick.Instance, ActorRefs.NoSender);

            _cluster.Subscribe(context.Self, ClusterEvent.SubscriptionInitialStateMode.InitialStateAsEvents, new[] { typeof(ClusterEvent.ClusterShuttingDown) });
        }


        internal void PreStart()
        {
            switch (AllocationStrategy)
            {
                case IStartableAllocationStrategy strategy:
                    strategy.Start();
                    break;
                case IActorSystemDependentAllocationStrategy strategy:
                    strategy.Start(_context.System);
                    break;
            }
        }

        internal void PostStop()
        {
            _rebalanceTask.Cancel();
            _cluster.Unsubscribe(_context.Self);
        }

        internal bool IsMember(IActorRef region)
        {
            var regionAddress = region.Path.Address;
            return regionAddress.Equals(_context.Self.Path.Address) || _cluster.State.IsMemberUp(regionAddress);
        }

        internal bool Active(object message)
        {
            switch (message)
            {
                case Register m:
                    if (IsMember(m.ShardRegion))
                    {
                        Log.Debug("{0}: ShardRegion registered: [{1}]", TypeName, m.ShardRegion);
                        _aliveRegions = _aliveRegions.Add(m.ShardRegion);
                        if (State.Regions.ContainsKey(m.ShardRegion))
                        {
                            m.ShardRegion.Tell(new RegisterAck(_context.Self));
                            ReconcileHostedShards(m);
                            AllocateShardHomesForRememberEntities();
                        }
                        else
                        {
                            _gracefulShutdownInProgress = _gracefulShutdownInProgress.Remove(m.ShardRegion);
                            Update(new ShardRegionRegistered(m.ShardRegion), evt =>
                            {
                                State = State.Updated(evt);
                                _context.Watch(m.ShardRegion);
                                m.ShardRegion.Tell(new RegisterAck(_context.Self));
                                ReconcileHostedShards(m);
                                AllocateShardHomesForRememberEntities();
                            });
                        }
                    }
                    else
                    {
                        Log.Debug("{0}: ShardRegion [{1}] was not registered since the coordinator currently does not know about a node of that region",
                            TypeName,
                            m.ShardRegion);
                    }
                    return true;
                case RegisterProxy m:
                    if (IsMember(m.ShardRegionProxy))
                    {
                        Log.Debug("{0}: ShardRegion proxy registered: [{1}]", TypeName, m.ShardRegionProxy);
                        if (State.RegionProxies.Contains(m.ShardRegionProxy))
                            m.ShardRegionProxy.Tell(new RegisterAck(_context.Self));
                        else
                        {
                            Update(new ShardRegionProxyRegistered(m.ShardRegionProxy), evt =>
                            {
                                State = State.Updated(evt);
                                _context.Watch(m.ShardRegionProxy);
                                m.ShardRegionProxy.Tell(new RegisterAck(_context.Self));
                            });
                        }
                    }
                    return true;
                case GetShardHome m:
                    if (!HandleGetShardHome(m.Shard))
                    {
                        // location not know, yet
                        var activeRegions = State.Regions.RemoveRange(_gracefulShutdownInProgress).RemoveRange(_regionTerminationInProgress);
                        if (activeRegions.Count > 0)
                        {
                            var getShardHomeSender = _context.Sender;
                            Task<IActorRef> regionTask;
                            try
                            {
                                regionTask = AllocationStrategy.AllocateShard(getShardHomeSender, m.Shard, activeRegions);
                            }
                            catch (Exception)
                            {
                                PublishAllocationFailure(m.Shard);
                                throw;
                            }

                            // if task completed successfully right away, just continue
                            if (regionTask.Status == TaskStatus.RanToCompletion)
                                ContinueGetShardHome(m.Shard, regionTask.Result, getShardHomeSender);
                            else
                            {
                                regionTask.PipeTo(_context.Self,
                                    success: region => new AllocateShardResult(m.Shard, region, getShardHomeSender),
                                    failure: e =>
                                    {
                                        Log.Error(e, "{0}: Shard [{1}] allocation failed.", TypeName, m.Shard);
                                        return new AllocateShardResult(m.Shard, null, getShardHomeSender);
                                    });
                            }
                        }
                    }
                    return true;

                case AllocateShardResult m when m.ShardRegion == null:
                    PublishAllocationFailure(m.Shard);
                    Log.Debug("{0}: Shard [{1}] allocation failed. It will be retried.", TypeName, m.Shard);
                    return true;

                case AllocateShardResult m when m.ShardRegion != null:
                    ContinueGetShardHome(m.Shard, m.ShardRegion, m.GetShardHomeSender);
                    return true;

                case BeginHandOffAck _:
                    // the answer to ReconcileHostedShards, a rebalance worker gets its own
                    return true;

                case ShardStarted m:
                    if (_unAckedHostShards.TryGetValue(m.Shard, out var cancel))
                    {
                        cancel.Cancel();
                        _unAckedHostShards = _unAckedHostShards.Remove(m.Shard);
                    }
                    return true;

                case ShardStopped m:
                    if (!_rebalanceInProgress.ContainsKey(m.Shard) && _unAckedHostShards.ContainsKey(m.Shard))
                    {
                        // A region answers HostShard at once, so this one was sent before the region received it.
                        // It is about an earlier incarnation of the shard, and the region is about to start the next one.
                        Log.Debug("{0}: Ignoring ShardStopped for shard [{1}] from [{2}] - HostShard has not been acknowledged yet.",
                            TypeName, m.Shard, _context.Sender);
                        return true;
                    }

                    // Ported from Pekko: clean up unAckedHostShards when shard reports stopped
                    if (_unAckedHostShards.TryGetValue(m.Shard, out var stopCancel))
                    {
                        stopCancel.Cancel();
                        _unAckedHostShards = _unAckedHostShards.Remove(m.Shard);
                    }

                    // Safety net: if no rebalance is in progress for this shard (RebalanceWorker
                    // already timed out), deallocate the shard so it can be reallocated elsewhere.
                    // This prevents the shard from being endlessly recreated via GetShardHome/ShardHome.
                    if (!_rebalanceInProgress.ContainsKey(m.Shard)
                        && State.Shards.TryGetValue(m.Shard, out var currentOwner))
                    {
                        // #8146: only deallocate if the sender is the current owner (legitimate
                        // late arrival after RebalanceWorker timeout). Ignore stale backups from
                        // an old region after the shard was successfully reallocated elsewhere.
                        if (currentOwner.Equals(_context.Sender))
                        {
                            Log.Info("{0}: Shard [{1}] stopped - performing late deallocation " +
                                     "(rebalance worker timed out). Sender [{2}] matches current owner.",
                                TypeName, m.Shard, _context.Sender);
                            // defer requests for the shard home until the old home has been removed, as for a rebalance
                            _rebalanceInProgress = _rebalanceInProgress.SetItem(m.Shard, ImmutableHashSet<IActorRef>.Empty);
                            Update(new ShardHomeDeallocated(m.Shard), evt =>
                            {
                                State = State.Updated(evt);
                                Log.Debug("{0}: Shard [{1}] deallocated (late)", TypeName, m.Shard);
                                ClearRebalanceInProgress(m.Shard);
                                AllocateShardHomesForRememberEntities();
                                _context.Self.Tell(new GetShardHome(m.Shard), _ignoreRef);
                            });
                        }
                        else
                        {
                            Log.Debug("{0}: Ignoring stale ShardStopped for shard [{1}] from [{2}] - " +
                                      "shard is now allocated to [{3}].",
                                TypeName, m.Shard, _context.Sender, currentOwner);
                        }
                    }
                    return true;

                case ResendShardHost m:
                    {
                        if (State.Shards.TryGetValue(m.Shard, out var region) && region.Equals(m.Region))
                            SendHostShardMsg(m.Shard, region);
                        else
                        {
                            //Reallocated to another region
                        }
                    }
                    return true;

                case RebalanceTick _:
                    // optimisation: don't rebalance with un-acked shards, will cause unnecessary rebalance
                    if (State.Regions.Count > 0 && _unAckedHostShards.IsEmpty)
                    {
                        var shardsTask = AllocationStrategy.Rebalance(State.Regions, _rebalanceInProgress.Keys.ToImmutableHashSet());
                        if (shardsTask.IsCompleted && !shardsTask.IsFaulted)
                            ContinueRebalance(shardsTask.Result);
                        else
                        {
                            shardsTask.PipeTo(_context.Self,
                                success: shards => new RebalanceResult(shards),
                                failure: _ => new RebalanceResult(ImmutableHashSet<ShardId>.Empty));
                        }
                    }
                    return true;

                case RebalanceResult m:
                    ContinueRebalance(m.Shards);
                    return true;

                case RebalanceDone m:
                    _rebalanceWorkers = _rebalanceWorkers.Remove(_context.Sender);

                    if (m.Ok)
                    {
                        Log.Debug("{0}: Shard [{1}] deallocation completed successfully.", TypeName, m.Shard);

                        // The shard could have been removed by ShardRegionTerminated
                        if (State.Shards.ContainsKey(m.Shard))
                        {
                            Update(new ShardHomeDeallocated(m.Shard), evt =>
                            {
                                Log.Debug("{0}: Shard [{1}] deallocated after", TypeName, m.Shard);
                                State = State.Updated(evt);
                                ClearRebalanceInProgress(m.Shard);
                                AllocateShardHomesForRememberEntities();
                                _context.Self.Tell(new GetShardHome(m.Shard), _ignoreRef);
                            });
                        }
                        else
                        {
                            ClearRebalanceInProgress(m.Shard);
                        }
                    }
                    else
                    {
                        Log.Warning("{0}: Shard [{1}] deallocation didn't complete within [{2}].",
                            TypeName,
                            m.Shard,
                            Settings.TuningParameters.HandOffTimeout);

                        // If that was due to a graceful region shutdown, the region is still shutting down, so it must not
                        // get new shards. It repeats its request, and then the hand-off of this shard starts again.
                        ClearRebalanceInProgress(m.Shard);
                    }
                    return true;

                case GracefulShutdownRequest m:
                    if (!_gracefulShutdownInProgress.Contains(m.ShardRegion))
                    {
                        if (State.Regions.TryGetValue(m.ShardRegion, out var shards))
                        {
                            if (Log.IsDebugEnabled)
                            {
                                if (VerboseDebug)
                                    Log.Debug("{0}: Graceful shutdown of{1} region [{2}] with [{3}] shards [{4}] started",
                                        TypeName,
                                        m.ShardRegion.Path.Address.HasLocalScope ? " local" : "",
                                        m.ShardRegion,
                                        shards.Count,
                                        string.Join(", ", shards));
                                else
                                    Log.Debug("{0}: Graceful shutdown of region [{1}] with [{2}] shards", TypeName, m.ShardRegion, shards.Count);
                            }
                            _gracefulShutdownInProgress = _gracefulShutdownInProgress.Add(m.ShardRegion);
                            ShutdownShards(m.ShardRegion, shards.ToImmutableHashSet());
                        }
                        else
                        {
                            Log.Debug("{0}: Unknown region requested graceful shutdown [{1}]", TypeName, m.ShardRegion);
                        }
                    }
                    else if (State.Regions.TryGetValue(m.ShardRegion, out var hostedShards))
                    {
                        // the region repeats its request until it has stopped, so retry the hand-offs that timed out
                        var remainingShards = hostedShards.Where(s => !_rebalanceInProgress.ContainsKey(s)).ToImmutableHashSet();
                        if (remainingShards.Count > 0)
                        {
                            Log.Debug("{0}: Retrying graceful shutdown of region [{1}] with [{2}] remaining shards",
                                TypeName, m.ShardRegion, remainingShards.Count);
                            ShutdownShards(m.ShardRegion, remainingShards);
                        }
                    }
                    return true;

                case GetClusterShardingStats m:

                    var tasks = _aliveRegions.Select(regionActor => (Region: regionActor, Task: regionActor.Ask<ShardRegionStats>(GetShardRegionStats.Instance, m.Timeout))).ToImmutableList();
                    Task.WhenAll(tasks.Select(i => i.Task)).ContinueWith(ps =>
                    {
                        if (ps.IsFaulted || ps.IsCanceled)
                            return new ClusterShardingStats(ImmutableDictionary<Address, ShardRegionStats>.Empty);

                        var regions = tasks.Where(i => !i.Task.IsCanceled && !i.Task.IsFaulted).ToImmutableDictionary(i =>
                        {
                            Address regionAddress = i.Region.Path.Address;
                            Address address = (regionAddress.HasLocalScope && regionAddress.System == _cluster.SelfAddress.System) ? _cluster.SelfAddress : regionAddress;
                            return address;
                        }, j => j.Task.Result);

                        return new ClusterShardingStats(regions);
                    }).PipeTo(_context.Sender);
                    return true;

                case ClusterEvent.ClusterShuttingDown _:
                    Log.Debug("{0}: Shutting down ShardCoordinator", TypeName);
                    // can't stop because supervisor will start it again,
                    // it will soon be stopped when singleton is stopped
                    _context.Become(ShuttingDown);
                    return true;

                case GetCurrentRegions _:
                    var reply = new CurrentRegions(State.Regions.Keys.Select(r =>
                        string.IsNullOrEmpty(r.Path.Address.Host) ? _cluster.SelfAddress : r.Path.Address).ToImmutableHashSet());
                    _context.Sender.Tell(reply);
                    return true;

                case Terminate _:
                    HandleTerminate();
                    return true;
            }

            return ReceiveTerminated(message);
        }

        /// <summary>
        /// <c>true</c> when this node is on its way out of the cluster. A <c>ClusterSingletonManager</c>
        /// hand-over is not always a shutdown, so the coordinator may only tear the local <see cref="ShardRegion"/>
        /// down along with itself when the node is leaving.
        /// </summary>
        /// <remarks>
        /// <see cref="Cluster.SelfMember"/> reads a snapshot that a separate actor updates, so it can lag by one
        /// mailbox hop. The only route where that matters is a self <c>MemberDowned</c>, and on a <c>Down</c> the
        /// <see cref="ShardRegion"/> already skips its own graceful shutdown, so a stale read costs nothing.
        /// <c>Removed</c> is deliberately not in the list: the read view synthesizes a <c>Removed</c> self member
        /// whenever self is absent from its snapshot, including before the node has joined, and a real removal
        /// stops the singleton manager outright, so no termination message is sent in that state.
        /// </remarks>
        private bool SelfIsLeavingCluster
        {
            get
            {
                if (_cluster.IsTerminated)
                    return true;
                if (_coordShutdown.ShutdownReason != null)
                    return true;
                // Leaving matters on its own: a peer can send HandOverToMe as soon as the leader moves us to
                // Exiting, and that can beat the gossip that makes us run CoordinatedShutdown. In that window
                // ShutdownReason is still null.
                return _cluster.SelfMember.Status
                    is MemberStatus.Leaving or MemberStatus.Exiting or MemberStatus.Down;
            }
        }

        private void HandleTerminate()
        {
            // A hand-over is not always a shutdown. While a cluster forms, two members of the same role can both
            // reach Oldest; the loser hands the singleton over and stays in the cluster. Stopping our own
            // ShardRegion there is permanent: ClusterShardingGuardian watches the region and drops it from
            // ClusterSharding's cache, so ClusterSharding.Get(sys).ShardRegion(typeName) throws for the rest
            // of the process. The region only goes down with the coordinator when it is already handing off
            // (the coordinated-shutdown path, which runs cluster-sharding-shutdown-region before cluster-exiting)
            // or when this node is leaving.
            var localRegionHandingOff = _gracefulShutdownInProgress.Any(i => i.Path.Address.HasLocalScope);
            var localRegionAlive = _aliveRegions.Any(i => i.Path.Address.HasLocalScope);

            if (localRegionHandingOff || (localRegionAlive && SelfIsLeavingCluster))
            {
                foreach (var region in _aliveRegions.Where(i => i.Path.Address.HasLocalScope))
                {
                    // region will get this from taking part in coordinated shutdown, but for good measure
                    region.Tell(GracefulShutdown.Instance);
                }

                Log.Debug("{0}: Deferring coordinator termination until local region has terminated", TypeName);
                _waitingForLocalRegionToTerminate = true;
            }
            else
            {
                if (localRegionAlive)
                    Log.Debug(
                        "{0}: Coordinator singleton is handing over while this node stays in the cluster (self is [{1}]). Leaving the local ShardRegion running.",
                        TypeName,
                        _cluster.SelfMember.Status);

                if (_rebalanceInProgress.Count == 0)
                    Log.Debug("{0}: Received termination message.", TypeName);
                else if (Log.IsDebugEnabled)
                {
                    if (VerboseDebug)
                        Log.Debug("{0}: Received termination message. Rebalance in progress of [{1}] shards [{2}].",
                            TypeName,
                            _rebalanceInProgress.Count,
                            string.Join(", ", _rebalanceInProgress.Keys));
                    else
                        Log.Debug("{0}: Received termination message. Rebalance in progress of [{1}] shards.",
                            TypeName,
                            _rebalanceInProgress.Count);
                }
                _context.Stop(_context.Self);
            }
        }

        private void ClearRebalanceInProgress(string shard)
        {
            if (_rebalanceInProgress.TryGetValue(shard, out var pendingGetShardHome))
            {
                var msg = new GetShardHome(shard);
                foreach (var getShardHomeSender in pendingGetShardHome)
                {
                    _context.Self.Tell(msg, getShardHomeSender);
                }
                _rebalanceInProgress = _rebalanceInProgress.Remove(shard);
            }
        }

        /// <summary>
        /// The deallocation of a shard could not be stored, so the shard keeps its home. The region that has stopped it
        /// reports that again when it is told that it still is the home.
        /// </summary>
        internal void DeallocationRejected(ShardId shard)
        {
            Log.Warning("{0}: Deallocation of shard [{1}] was rejected. It will be retried.", TypeName, shard);
            ClearRebalanceInProgress(shard);
        }

        private void DeferGetShardHomeRequest(ShardId shard, IActorRef from)
        {
            Log.Debug(
                "{0}: GetShardHome [{1}] request from [{2}] deferred, because rebalance is in progress for this shard. " +
                "It will be handled when rebalance is done.",
                TypeName,
                shard,
                from);
            _rebalanceInProgress = _rebalanceInProgress.SetItem(shard, _rebalanceInProgress.GetValueOrDefault(shard, ImmutableHashSet<IActorRef>.Empty).Add(from));
        }

        /// <summary>
        ///
        /// </summary>
        /// <param name="shard"></param>
        /// <returns>`true` if the message could be handled without state update, i.e.
        ///     the shard location was known or the request was deferred or ignored</returns>
        internal bool HandleGetShardHome(ShardId shard)
        {
            if (_rebalanceInProgress.ContainsKey(shard))
            {
                DeferGetShardHomeRequest(shard, _context.Sender);
                _unstashOneGetShardHomeRequest(); // continue unstashing
                return true;
            }
            else if (!HasAllRegionsRegistered())
            {
                Log.Debug("{0}: GetShardHome [{1}] request from [{2}] ignored, because not all regions have registered yet.",
                    TypeName,
                    shard,
                    _context.Sender);
                return true;
            }
            else
            {
                if (State.Shards.TryGetValue(shard, out var shardRegionRef))
                {
                    if (_regionTerminationInProgress.Contains(shardRegionRef))
                        Log.Debug("{0}: GetShardHome [{1}] request ignored, due to region [{2}] termination in progress.",
                            TypeName,
                            shard,
                            shardRegionRef);
                    else
                        _context.Sender.Tell(new ShardHome(shard, shardRegionRef));

                    _unstashOneGetShardHomeRequest(); // continue unstashing
                    return true;
                }
                else
                {
                    return false; // location not known, yet, caller will handle allocation
                }
            }
        }

        internal bool ReceiveTerminated(object message)
        {
            switch (message)
            {
                case Terminated t:
                    if (State.Regions.ContainsKey(t.ActorRef))
                    {
                        if (_removalMargin != TimeSpan.Zero && t.AddressTerminated && _aliveRegions.Contains(t.ActorRef))
                        {
                            _context.System.Scheduler.ScheduleTellOnce(_removalMargin, _context.Self, new DelayedShardRegionTerminated(t.ActorRef), ActorRefs.NoSender);
                            _regionTerminationInProgress = _regionTerminationInProgress.Add(t.ActorRef);
                        }
                        else
                            RegionTerminated(t.ActorRef);
                    }
                    else if (State.RegionProxies.Contains(t.ActorRef))
                    {
                        RegionProxyTerminated(t.ActorRef);
                    }
                    return true;

                case RegionStopped s:
                    Log.Debug("{0}: ShardRegion stopped: [{1}]", TypeName, s.ShardRegion);
                    RegionTerminated(s.ShardRegion);
                    return true;

                case DelayedShardRegionTerminated t:
                    RegionTerminated(t.Region);
                    return true;
            }
            return false;
        }

        private void Update<TEvent>(TEvent e, Action<TEvent> handler) where TEvent : IDomainEvent
        {
            _update(e, evn => handler((TEvent)evn));
        }

        internal void WatchStateActors()
        {

            // Optimization:
            // Consider regions that don't belong to the current cluster to be terminated.
            // This is an optimization that makes it operationally faster and reduces the
            // amount of lost messages during startup.
            var nodes = _cluster.State.Members.Select(i => i.Address).ToImmutableHashSet();
            foreach (var i in State.Regions)
            {
                //case (ref, _) =>
                var a = i.Key.Path.Address;
                if (a.HasLocalScope || nodes.Contains(a))
                    _context.Watch(i.Key);
                else
                    RegionTerminated(i.Key); // not part of cluster
            }
            foreach (var @ref in State.RegionProxies)
            {
                var a = @ref.Path.Address;
                if (a.HasLocalScope || nodes.Contains(a))
                    _context.Watch(@ref);
                else
                    RegionProxyTerminated(@ref); // not part of cluster
            }

            // Let the quick (those not involving failure detection) Terminated messages
            // be processed before starting to reply to GetShardHome.
            // This is an optimization that makes it operational faster and reduces the
            // amount of lost messages during startup.
            _context.System.Scheduler.ScheduleTellOnce(TimeSpan.FromMilliseconds(500), _context.Self, StateInitialized.Instance, ActorRefs.NoSender);
        }

        internal void ReceiveStateInitialized()
        {
            foreach (var i in State.Shards)
                SendHostShardMsg(i.Key, i.Value);
            AllocateShardHomesForRememberEntities();
        }

        private bool HasAllRegionsRegistered()
        {
            // the check is only for startup, i.e. once all have registered we don't check more
            if (_allRegionsRegistered)
                return true;
            else
            {
                _allRegionsRegistered = _aliveRegions.Count >= _minMembers;
                return _allRegionsRegistered;
            }
        }

        private void RegionTerminated(IActorRef @ref)
        {
            foreach (var rw in _rebalanceWorkers)
                rw.Tell(new RebalanceWorker.ShardRegionTerminated(@ref));
            if (State.Regions.TryGetValue(@ref, out var shards))
            {
                if (Log.IsDebugEnabled)
                {
                    Log.Debug("{0}: ShardRegion terminated{1}: [{2}]",
                        TypeName,
                        _gracefulShutdownInProgress.Contains(@ref) ? " (gracefully)" : "",
                        @ref);
                }
                _regionTerminationInProgress = _regionTerminationInProgress.Add(@ref);
                foreach (var s in shards)
                {
                    _context.Self.Tell(new GetShardHome(s), _ignoreRef);
                }

                Update(new ShardRegionTerminated(@ref), evt =>
                {
                    State = State.Updated(evt);
                    _context.System.EventStream.Publish(new ShardRegionRemoved(TypeName, @ref, shards));
                    _gracefulShutdownInProgress = _gracefulShutdownInProgress.Remove(@ref);
                    _regionTerminationInProgress = _regionTerminationInProgress.Remove(@ref);
                    _aliveRegions = _aliveRegions.Remove(@ref);
                    AllocateShardHomesForRememberEntities();

                    if (@ref.Path.Address.HasLocalScope && _waitingForLocalRegionToTerminate)
                    {
                        // handoff optimization: singleton told coordinator to stop but we deferred stop until the local region
                        // had completed the handoff
                        Log.Debug("{0}: Local region stopped, terminating coordinator", TypeName);
                        HandleTerminate();
                    }
                });
            }
        }

        private void RegionProxyTerminated(IActorRef @ref)
        {
            foreach (var rw in _rebalanceWorkers)
                rw.Tell(new RebalanceWorker.ShardRegionTerminated(@ref));
            if (State.RegionProxies.Contains(@ref))
            {
                Log.Debug("{0}: ShardRegion proxy terminated: [{1}]", TypeName, @ref);
                Update(new ShardRegionProxyTerminated(@ref), evt =>
                {
                    State = State.Updated(evt);
                });
            }
        }

        private bool ShuttingDown(object message)
        {
            // ignore all
            return true;
        }

        private void SendHostShardMsg(ShardId shard, IActorRef region)
        {
            region.Tell(new HostShard(shard));
            var cancel = _context.System.Scheduler.ScheduleTellOnceCancelable(Settings.TuningParameters.ShardStartTimeout, _context.Self, new ResendShardHost(shard, region), ActorRefs.NoSender);
            _unAckedHostShards = _unAckedHostShards.SetItem(shard, cancel);
        }

        internal void AllocateShardHomesForRememberEntities()
        {
            if (Settings.RememberEntities && State.UnallocatedShards.Count > 0)
            {
                foreach (var shard in State.UnallocatedShards)
                {
                    _context.Self.Tell(new GetShardHome(shard), _ignoreRef);
                }
            }
        }

        /// <summary>
        /// The recovered state can be wrong about what a region runs, for example when a second cluster wrote to the same
        /// journal. Keep a shard where it runs if it has no home, and stop it if its home is another region.
        /// </summary>
        private void ReconcileHostedShards(Register registration)
        {
            if (registration.Shards is null)
                return;

            var region = registration.ShardRegion;
            foreach (var shard in registration.Shards)
            {
                if (State.Shards.TryGetValue(shard, out var home) && home.Equals(region))
                    continue;

                if (home is null
                    && !_rebalanceInProgress.ContainsKey(shard)
                    && !_gracefulShutdownInProgress.Contains(region)
                    && !_regionTerminationInProgress.Contains(region))
                {
                    Log.Info("{0}: Shard [{1}] has no home, but already runs at [{2}]. Allocating it there.", TypeName, shard, region);
                    ContinueGetShardHome(shard, region, _ignoreRef);
                }
                else
                {
                    Log.Warning("{0}: Shard [{1}] runs at [{2}], but its home is [{3}]. Stopping it at [{2}].",
                        TypeName, shard, region, home?.ToString() ?? "not decided yet");
                    // not a rebalance, the shard keeps its home. The region forgets that it was the home, then stops the shard.
                    region.Tell(new BeginHandOff(shard), _context.Self);
                    region.Tell(new HandOff(shard), _context.Self);
                }
            }
        }

        private void PublishAllocationFailure(ShardId shard)
        {
            _context.System.EventStream.Publish(new ShardAllocationFailed(TypeName, shard));
        }

        private void ContinueGetShardHome(ShardId shard, IActorRef region, IActorRef getShardHomeSender)
        {
            if (_rebalanceInProgress.ContainsKey(shard))
            {
                DeferGetShardHomeRequest(shard, getShardHomeSender);
            }
            else
            {
                if (State.Shards.TryGetValue(shard, out var @ref))
                {
                    getShardHomeSender.Tell(new ShardHome(shard, @ref));
                }
                else
                {
                    if (State.Regions.ContainsKey(region) && !_gracefulShutdownInProgress.Contains(region) && !_regionTerminationInProgress.Contains(region))
                    {
                        Update(new ShardHomeAllocated(shard, region), evt =>
                        {
                            State = State.Updated(evt);
                            _context.System.EventStream.Publish(new ShardAllocated(TypeName, shard, region));

                            Log.Debug("{0}: Shard [{1}] allocated at [{2}]",
                              TypeName,
                              evt.Shard,
                              evt.Region);

                            SendHostShardMsg(evt.Shard, evt.Region);
                            getShardHomeSender.Tell(new ShardHome(evt.Shard, evt.Region));
                        });
                    }
                    else
                    {
                        if (VerboseDebug)
                            Log.Debug("{0}: Allocated region [{1}] for shard [{2}] is not (any longer) one of the registered regions: {3}",
                                TypeName,
                                region,
                                shard,
                                State);
                        else
                            Log.Debug("{0}: Allocated region [{1}] for shard [{2}] is not (any longer) one of the registered regions.",
                              TypeName,
                              region,
                              shard);
                    }
                }
            }
        }

        /// <summary>
        /// Start a RebalanceWorker to manage the shard rebalance.
        /// Does nothing if the shard is already in the process of being rebalanced.
        /// </summary>
        /// <param name="shard"></param>
        /// <param name="from"></param>
        /// <param name="handOffTimeout"></param>
        /// <param name="isRebalance"></param>
        private void StartShardRebalanceIfNeeded(
            ShardId shard,
            IActorRef from,
            TimeSpan handOffTimeout,
            bool isRebalance)
        {
            if (!_rebalanceInProgress.ContainsKey(shard))
            {
                _rebalanceInProgress = _rebalanceInProgress.SetItem(shard, ImmutableHashSet<IActorRef>.Empty);
                _rebalanceWorkers = _rebalanceWorkers.Add(_context.ActorOf(
                    RebalanceWorker.Props(
                        TypeName,
                        shard,
                        from,
                        handOffTimeout,
                        State.Regions.Keys.Union(State.RegionProxies),
                        isRebalance: isRebalance)
                    .WithDispatcher(_context.Props.Dispatcher)));
            }
            else if (!isRebalance)
            {
                // Graceful shutdown requested for a shard that is already being rebalanced (#8148).
                // The existing RebalanceWorker will continue; the shutdown intent is deferred
                // until the current rebalance completes.
                Log.Info(
                    "{0}: Graceful shutdown handoff for shard [{1}] from [{2}] skipped - " +
                    "rebalance already in progress. The existing rebalance worker will complete first.",
                    TypeName, shard, from);
            }
        }

        private void ContinueRebalance(IImmutableSet<ShardId> shards)
        {
            if (Log.IsInfoEnabled && (shards.Count > 0 || _rebalanceInProgress.Count > 0))
            {
                Log.Info("{0}: Starting rebalance for shards [{1}]. Current shards rebalancing: [{2}]",
                    TypeName,
                    string.Join(", ", shards),
                    string.Join(", ", _rebalanceInProgress.Keys));
            }
            foreach (var shard in shards)
            {
                // optimisation: check if not already in progress before fetching region
                if (!_rebalanceInProgress.ContainsKey(shard))
                {
                    if (State.Shards.TryGetValue(shard, out var region))
                    {
                        Log.Debug("{0}: Rebalance shard [{1}] from [{2}]", TypeName, shard, region);
                        StartShardRebalanceIfNeeded(shard, region, Settings.TuningParameters.HandOffTimeout, isRebalance: true);
                    }
                    else
                    {
                        Log.Debug("{0}: Rebalance of non-existing shard [{1}] is ignored", TypeName, shard);
                    }
                }
            }
        }

        private void ShutdownShards(IActorRef shuttingDownRegion, IImmutableSet<ShardId> shards)
        {
            if (Log.IsInfoEnabled && shards.Count > 0)
            {
                Log.Info("{0}: Starting shutting down shards [{1}] due to region shutting down.",
                    TypeName, string.Join(", ", shards));
            }
            foreach (var shard in shards)
            {
                StartShardRebalanceIfNeeded(shard, shuttingDownRegion, Settings.TuningParameters.HandOffTimeout, isRebalance: false);
            }
        }
    }
}
