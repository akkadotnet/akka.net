//-----------------------------------------------------------------------
// <copyright file="ClusterDaemon.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Dispatch;
using Akka.Event;
using Akka.Remote;
using Akka.Serialization.V2;
using Akka.Util;
using Akka.Util.Internal;
using Akka.Util.Internal.Collections;
using static Akka.Cluster.MembershipState;

namespace Akka.Cluster
{
    /// <summary>
    /// Base interface for all cluster messages. All ClusterMessage's are serializable.
    /// </summary>
    public interface IClusterMessage
    {
    }

    /// <summary>
    /// Cluster commands sent by the USER via <see cref="Cluster"/> extension.
    /// </summary>
    internal static class ClusterUserAction
    {
        /// <summary>
        /// Base message for cluster commands addressed to a node.
        /// </summary>
        internal abstract class BaseClusterUserAction
        {
            /// <summary>
            /// Creates a command addressed to a cluster node.
            /// </summary>
            /// <param name="address">The address of the node targeted by the command.</param>
            protected BaseClusterUserAction(Address address)
            {
                Address = address;
            }

            /// <summary>
            /// The address targeted by this command.
            /// </summary>
            [AkkaField(1)]
            public Address Address { get; }

            /// <summary>
            /// Compares this command with another command by target address.
            /// </summary>
            /// <param name="other">The command to compare.</param>
            /// <returns><c>true</c> when both commands target equal addresses.</returns>
            protected bool Equals(BaseClusterUserAction other)
            {
                return Equals(Address, other.Address);
            }

            /// <inheritdoc/>
            public override bool Equals(object obj)
            {
                if (ReferenceEquals(null, obj)) return false;
                if (ReferenceEquals(this, obj)) return true;
                if (obj.GetType() != GetType()) return false;
                return Equals((BaseClusterUserAction)obj);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return (Address != null ? Address.GetHashCode() : 0);
            }
        }

        /// <summary>
        /// Command to initiate join another node (represented by `address`).
        /// Join will be sent to the other node.
        /// </summary>
        internal sealed class JoinTo : BaseClusterUserAction, INoSerializationVerificationNeeded
        {
            /// <summary>
            /// Creates a command asking the specified node to join the cluster.
            /// </summary>
            /// <param name="address">The address of the node to join.</param>
            public JoinTo(Address address)
                : base(address)
            {
            }
        }

        /// <summary>
        /// Command to instruct a node to leave the cluster.
        /// </summary>
        // AKKASG056 reports the inherited Address as a byte change; this message has no earlier V2 bytes.
#pragma warning disable AKKASG056
        [AkkaSerializable(Manifest = Serialization.ClusterMessageSerializer.LeaveManifest)]
        internal sealed class Leave : BaseClusterUserAction, IClusterMessage
#pragma warning restore AKKASG056
        {
            public Leave(Address address)
                : base(address)
            { }
        }

        /// <summary>
        /// Command to mark node as down. This will remove it from the cluster membership
        /// even if there's no unanimous decision.
        /// </summary>
        // AKKASG056 reports the inherited Address as a byte change; this message has no earlier V2 bytes.
#pragma warning disable AKKASG056
        [AkkaSerializable(Manifest = Serialization.ClusterMessageSerializer.DownManifest)]
        internal sealed class Down : BaseClusterUserAction, IClusterMessage
#pragma warning restore AKKASG056
        {
            public Down(Address address)
                : base(address)
            {
            }
        }
    }

    /// <summary>
    /// Command to join the cluster. Sent when a node wants to join another node (the receiver).
    /// </summary>
    internal static class InternalClusterAction
    {
        /// <summary>
        /// Internal message carrying a request for a node to join, including its roles and application version.
        /// </summary>
        [AkkaSerializable(Manifest = Serialization.ClusterMessageSerializer.JoinManifest)]
        internal sealed class Join : IClusterMessage
        {
            private readonly UniqueAddress _node;
            private readonly ImmutableHashSet<string> _roles;

            /// <summary>
            /// Creates a join request for the specified node and member metadata.
            /// </summary>
            /// <param name="node">the node that wants to join the cluster</param>
            /// <param name="roles">The roles requested for the joining member.</param>
            /// <param name="appVersion">Application version</param>
            public Join(UniqueAddress node, ImmutableHashSet<string> roles, AppVersion appVersion)
            {
                _node = node;
                _roles = roles;
                AppVersion = appVersion ?? Util.AppVersion.Zero;
            }

            /// <summary>
            /// The unique identity of the joining node.
            /// </summary>
            [AkkaField(1)]
            public UniqueAddress Node { get { return _node; } }
            /// <summary>
            /// The roles requested by the joining node.
            /// </summary>
            public ImmutableHashSet<string> Roles { get { return _roles; } }

            // The wire view of the roles: the same set, written in a fixed order. See SortedRolesFormatter.
            [AkkaField(2)]
            internal Serialization.SortedRoles WireRoles => new(_roles);

            internal Join(UniqueAddress node, Serialization.SortedRoles wireRoles, AppVersion appVersion) : this(node, wireRoles.Roles, appVersion)
            {
            }

            [AkkaField(3)]
            public AppVersion AppVersion { get; }

            /// <inheritdoc/>
            public override bool Equals(object obj)
            {
                if (ReferenceEquals(null, obj)) return false;
                if (ReferenceEquals(this, obj)) return true;
                return obj is Join join && Equals(join);
            }

            private bool Equals(Join other)
            {
                return _node.Equals(other._node) && !_roles.Except(other._roles).Any() && AppVersion.Equals(other.AppVersion);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                unchecked
                {
                    return (_node.GetHashCode() * 397) ^ _roles.GetHashCode();
                }
            }

            /// <inheritdoc/>
            public override string ToString()
            {
                var roles = string.Join(",", Roles ?? ImmutableHashSet<string>.Empty);
                return $"{GetType()}: {Node} wants to join on Roles [{roles}]";
            }
        }

        /// <summary>
        /// Reply to Join
        /// </summary>
        [AkkaSerializable(Manifest = Serialization.ClusterMessageSerializer.WelcomeManifest)]
        internal sealed class Welcome : IClusterMessage
        {
            private readonly UniqueAddress _from;
            private readonly Gossip _gossip;

            /// <summary>
            /// Reply containing the responding node's identity and its current gossip state.
            /// </summary>
            /// <param name="from">the sender node in the cluster, i.e. the node that received the Join command</param>
            /// <param name="gossip">The current gossip state sent to the joining node.</param>
            public Welcome(UniqueAddress from, Gossip gossip)
            {
                _from = from;
                _gossip = gossip;
            }

            /// <summary>
            /// The unique address of the node sending this welcome response.
            /// </summary>
            [AkkaField(1)]
            public UniqueAddress From { get { return _from; } }

            /// <summary>
            /// The gossip state supplied with this welcome response.
            /// </summary>
            [AkkaField(2)]
            public Gossip Gossip { get { return _gossip; } }

            /// <inheritdoc/>
            public override bool Equals(object obj)
            {
                if (ReferenceEquals(null, obj)) return false;
                if (ReferenceEquals(this, obj)) return true;
                return obj is Welcome welcome && Equals(welcome);
            }

            private bool Equals(Welcome other)
            {
                return _from.Equals(other._from) && _gossip.ToString().Equals(other._gossip.ToString());
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                unchecked
                {
                    return (_from.GetHashCode() * 397) ^ _gossip.GetHashCode();
                }
            }

        }

        /// <summary>
        /// Command to initiate the process to join the specified
        /// seed nodes.
        /// </summary>
        internal sealed class JoinSeedNodes : IDeadLetterSuppression, INoSerializationVerificationNeeded
        {
            private readonly ImmutableList<Address> _seedNodes;

            /// <summary>
            /// Creates a new instance of the command.
            /// </summary>
            /// <param name="seedNodes">The list of seeds we wish to join.</param>
            public JoinSeedNodes(ImmutableList<Address> seedNodes)
            {
                _seedNodes = seedNodes;
            }

            /// <summary>
            /// The list of seeds we wish to join.
            /// </summary>
            public ImmutableList<Address> SeedNodes
            {
                get { return _seedNodes; }
            }
        }

        /// <summary>
        /// Start message of the process to join one of the seed nodes.
        /// The node sends <see cref="InitJoin"/> to all seed nodes, which replies
        /// with <see cref="InitJoinAck"/>. The first reply is used others are discarded.
        /// The node sends <see cref="Join"/> command to the seed node that replied first.
        /// If a node is uninitialized it will reply to `InitJoin` with
        /// <see cref="InitJoinNack"/>.
        /// </summary>
        internal class JoinSeenNode : INoSerializationVerificationNeeded
        {
        }

        /// <inheritdoc cref="JoinSeenNode"/>
        [AkkaSerializable(Manifest = Serialization.ClusterMessageSerializer.InitJoinManifest, AllowEmpty = true)]
        internal sealed class InitJoin : IClusterMessage, IDeadLetterSuppression
        {
            /// <inheritdoc/>
            public override bool Equals(object obj)
            {
                return obj is InitJoin;
            }

            private bool Equals(InitJoin other)
            {
                return true;
            }

            public override int GetHashCode()
            {
                return 1;
            }
        }

        /// <inheritdoc cref="JoinSeenNode"/>
        [AkkaSerializable(Manifest = Serialization.ClusterMessageSerializer.InitJoinAckManifest)]
        internal sealed class InitJoinAck : IClusterMessage, IDeadLetterSuppression
        {
            private readonly Address _address;

            /// <summary>
            /// Acknowledges an initial seed-node join probe and identifies the responding seed node.
            /// </summary>
            /// <param name="address">The address of the seed node that acknowledged the probe.</param>
            public InitJoinAck(Address address)
            {
                _address = address;
            }

            /// <summary>
            /// The address of the seed node that acknowledged the probe.
            /// </summary>
            [AkkaField(1)]
            public Address Address
            {
                get { return _address; }
            }

            /// <inheritdoc/>
            public override bool Equals(object obj)
            {
                if (ReferenceEquals(null, obj)) return false;
                if (ReferenceEquals(this, obj)) return true;
                return obj is InitJoinAck ack && Equals(ack);
            }

            private bool Equals(InitJoinAck other)
            {
                return Equals(_address, other._address);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return (_address != null ? _address.GetHashCode() : 0);
            }
        }

        /// <inheritdoc cref="JoinSeenNode"/>
        [AkkaSerializable(Manifest = Serialization.ClusterMessageSerializer.InitJoinNackManifest)]
        internal sealed class InitJoinNack : IClusterMessage, IDeadLetterSuppression
        {
            private readonly Address _address;

            /// <summary>
            /// Rejects an initial seed-node join probe because the receiver is not initialized.
            /// </summary>
            /// <param name="address">The address we attempted to join</param>
            public InitJoinNack(Address address)
            {
                _address = address;
            }

            /// <summary>
            /// The address of the seed node that rejected the probe.
            /// </summary>
            [AkkaField(1)]
            public Address Address
            {
                get { return _address; }
            }

            /// <inheritdoc/>
            public override bool Equals(object obj)
            {
                if (ReferenceEquals(null, obj)) return false;
                if (ReferenceEquals(this, obj)) return true;
                return obj is InitJoinNack nack && Equals(nack);
            }

            private bool Equals(InitJoinNack other)
            {
                return Equals(_address, other._address);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return (_address != null ? _address.GetHashCode() : 0);
            }
        }

        /// <summary>
        /// Signals that a member is confirmed to be exiting the cluster
        /// </summary>
        [AkkaSerializable(Manifest = Serialization.ClusterMessageSerializer.ExitingConfirmedManifest)]
        internal sealed class ExitingConfirmed : IClusterMessage, IDeadLetterSuppression
        {
            public ExitingConfirmed(UniqueAddress address)
            {
                Address = address;
            }

            /// <summary>
            /// The member's address
            /// </summary>
            [AkkaField(1)]
            public UniqueAddress Address { get; }

            private bool Equals(ExitingConfirmed other)
            {
                return Address.Equals(other.Address);
            }

            /// <inheritdoc/>
            public override bool Equals(object obj)
            {
                if (ReferenceEquals(null, obj)) return false;
                if (ReferenceEquals(this, obj)) return true;
                return obj is ExitingConfirmed confirmed && Equals(confirmed);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return Address.GetHashCode();
            }
        }

        /// <summary>
        /// Used to signal that a self-exiting event has completed.
        /// </summary>
        internal sealed class ExitingCompleted : INoSerializationVerificationNeeded
        {
            private ExitingCompleted() { }

            /// <summary>
            /// Singleton instance
            /// </summary>
            public static readonly ExitingCompleted Instance = new();
        }

        /// <summary>
        /// Marker interface for periodic tick messages
        /// </summary>
        internal interface ITick : INoSerializationVerificationNeeded { }

        /// <summary>
        /// Used to trigger the publication of gossip
        /// </summary>
        internal class GossipTick : ITick
        {
            private GossipTick() { }
            public static GossipTick Instance { get; } = new();
        }

        /// <summary>
        /// Internal tick that triggers an additional gossip attempt when the local gossip view may need faster dissemination.
        /// </summary>
        internal class GossipSpeedupTick : ITick
        {
            private GossipSpeedupTick() { }
            public static GossipSpeedupTick Instance { get; } = new();
        }

        /// <summary>
        /// Internal tick that triggers unreachable-member reaping.
        /// </summary>
        internal class ReapUnreachableTick : ITick
        {
            private ReapUnreachableTick() { }
            public static ReapUnreachableTick Instance { get; } = new();
        }

        /// <summary>
        /// Internal tick marker for cluster metrics work.
        /// </summary>
        internal class MetricsTick : ITick
        {
            private MetricsTick() { }
            public static MetricsTick Instance { get; } = new();
        }

        /// <summary>
        /// Internal tick that triggers periodic leader actions.
        /// </summary>
        internal class LeaderActionsTick : ITick
        {
            private LeaderActionsTick() { }
            public static LeaderActionsTick Instance { get; } = new();
        }

        /// <summary>
        /// Internal tick that triggers publication of internal cluster statistics.
        /// </summary>
        internal class PublishStatsTick : ITick
        {
            private PublishStatsTick() { }
            public static PublishStatsTick Instance { get; } = new();
        }

        /// <summary>
        /// Message asking the cluster daemon to send gossip to a member at the supplied address.
        /// </summary>
        internal sealed class SendGossipTo : INoSerializationVerificationNeeded
        {
            /// <summary>
            /// Creates a request to send gossip to the specified address.
            /// </summary>
            /// <param name="address">The address of the target cluster member.</param>
            public SendGossipTo(Address address)
            {
                Address = address;
            }

            public Address Address { get; }

            /// <inheritdoc/>
            public override bool Equals(object obj)
            {
                var other = obj as SendGossipTo;
                if (other == null) return false;
                return Address.Equals(other.Address);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return Address.GetHashCode();
            }
        }

        /// <summary>
        /// INTERNAL API.
        ///
        /// Fire-and-forget message sent by the <see cref="Cluster"/> extension constructor to the
        /// <see cref="ClusterDaemon"/> to kick off non-blocking initialization of the cluster daemon
        /// tree. Carries the (still-constructing) <see cref="Cluster"/> instance so the daemons can
        /// create their children and hand the resolved core-daemon ref back to the extension via
        /// <see cref="Cluster.SetClusterCoreRef"/>.
        ///
        /// Local-only (<see cref="INoSerializationVerificationNeeded"/>), like the
        /// <c>GetClusterCoreRef</c> ask message it replaces.
        /// </summary>
        internal sealed class Init : INoSerializationVerificationNeeded
        {
            public Init(Cluster cluster)
            {
                Cluster = cluster;
            }

            public Cluster Cluster { get; }
        }

        /// <summary>
        /// Command to <see cref="Akka.Cluster.ClusterDaemon"/> to create a
        /// <see cref="OnMemberStatusChangedListener"/> that will be invoked
        /// when the current member is marked as up.
        /// </summary>
        public sealed class AddOnMemberUpListener : INoSerializationVerificationNeeded
        {
            /// <summary>
            /// Creates a listener that runs when the local member becomes up.
            /// </summary>
            /// <param name="callback">The callback to invoke when the local member is up.</param>
            public AddOnMemberUpListener(Action callback)
            {
                Callback = callback;
            }

            /// <summary>
            /// The callback to invoke when the local member is up.
            /// </summary>
            public Action Callback { get; }
        }

        /// <summary>
        /// Command to the <see cref="ClusterDaemon"/> to create a <see cref="OnMemberStatusChangedListener"/>
        /// that will be invoked when the current member is removed.
        /// </summary>
        public sealed class AddOnMemberRemovedListener : INoSerializationVerificationNeeded
        {
            /// <summary>
            /// Creates a listener that runs when the local member is removed.
            /// </summary>
            /// <param name="callback">The callback to invoke when the local member is removed.</param>
            public AddOnMemberRemovedListener(Action callback)
            {
                Callback = callback;
            }

            /// <summary>
            /// The callback to invoke when the local member is removed.
            /// </summary>
            public Action Callback { get; }
        }

        /// <summary>
        /// All messages related to creating or removing <see cref="Cluster"/> event subscriptions
        /// </summary>
        public interface ISubscriptionMessage : INoSerializationVerificationNeeded { }

        /// <summary>
        /// Subscribe an actor to new <see cref="Cluster"/> events.
        /// </summary>
        public sealed class Subscribe : ISubscriptionMessage
        {
            private readonly IActorRef _subscriber;
            private readonly ClusterEvent.SubscriptionInitialStateMode _initialStateMode;
            private readonly ImmutableHashSet<Type> _to;

            /// <summary>
            /// Creates a new subscription
            /// </summary>
            /// <param name="subscriber">The actor being subscribed to events.</param>
            /// <param name="initialStateMode">The initial state of the subscription.</param>
            /// <param name="to">The range of event types to which we'll be subscribing.</param>
            public Subscribe(IActorRef subscriber, ClusterEvent.SubscriptionInitialStateMode initialStateMode,
                ImmutableHashSet<Type> to)
            {
                _subscriber = subscriber;
                _initialStateMode = initialStateMode;
                _to = to;
            }

            /// <summary>
            /// The actor that is subscribed to cluster events.
            /// </summary>
            public IActorRef Subscriber
            {
                get { return _subscriber; }
            }

            /// <summary>
            /// The delivery mechanism for the initial cluster state.
            /// </summary>
            public ClusterEvent.SubscriptionInitialStateMode InitialStateMode
            {
                get { return _initialStateMode; }
            }

            /// <summary>
            /// The range of cluster events to which <see cref="Subscriber"/> is subscribed.
            /// </summary>
            public ImmutableHashSet<Type> To
            {
                get { return _to; }
            }
        }

        /// <summary>
        /// Removes an actor's subscription to a cluster event type.
        /// </summary>
        public sealed class Unsubscribe : ISubscriptionMessage, IDeadLetterSuppression
        {
            private readonly IActorRef _subscriber;
            private readonly Type _to;

            /// <summary>
            /// Creates an unsubscribe message for one subscriber and event type.
            /// </summary>
            /// <param name="subscriber">The actor whose subscription is removed.</param>
            /// <param name="to">The event type from which the actor is unsubscribed.</param>
            public Unsubscribe(IActorRef subscriber, Type to)
            {
                _to = to;
                _subscriber = subscriber;
            }

            /// <summary>
            /// The actor whose subscription is removed.
            /// </summary>
            public IActorRef Subscriber
            {
                get { return _subscriber; }
            }

            /// <summary>
            /// The event type from which the actor is unsubscribed.
            /// </summary>
            public Type To
            {
                get { return _to; }
            }
        }

        /// <summary>
        /// Requests delivery of the current cluster state to a receiver.
        /// </summary>
        public sealed class SendCurrentClusterState : ISubscriptionMessage
        {
            private readonly IActorRef _receiver;

            /// <summary>
            /// The actor that receives the current cluster state.
            /// </summary>
            public IActorRef Receiver
            {
                get { return _receiver; }
            }

            /// <summary>
            /// Creates a request to send the current state to <paramref name="receiver"/>.
            /// </summary>
            /// <param name="receiver">The actor to receive a <see cref="Akka.Cluster.ClusterEvent.CurrentClusterState"/> message.</param>
            public SendCurrentClusterState(IActorRef receiver)
            {
                _receiver = receiver;
            }
        }

        /// <summary>
        /// INTERNAL API.
        ///
        /// Marker interface for publication events from Akka.Cluster.
        /// </summary>
        /// <remarks>
        /// <see cref="INoSerializationVerificationNeeded"/> is not explicitly used on the JVM,
        /// but without it we run into serialization issues via https://github.com/akkadotnet/akka.net/issues/3724
        /// </remarks>
        private interface IPublishMessage : INoSerializationVerificationNeeded { }

        /// <summary>
        /// INTERNAL API.
        ///
        /// Used to publish Gossip and Membership changes inside Akka.Cluster.
        /// </summary>
        internal sealed class PublishChanges : IPublishMessage
        {
            /// <summary>
            /// Creates a new <see cref="PublishChanges"/> message with updated membership state.
            /// </summary>
            /// <param name="newState">The membership state to publish internally.</param>
            internal PublishChanges(MembershipState newState)
            {
                NewState = newState;
            }

            /// <summary>
            /// The gossip being published.
            /// </summary>
            public MembershipState NewState { get; }
        }

        /// <summary>
        /// INTERNAL API.
        ///
        /// Used to publish events out to the cluster.
        /// </summary>
        internal sealed class PublishEvent : IPublishMessage
        {
            private readonly ClusterEvent.IClusterDomainEvent _event;

            /// <summary>
            /// Creates a message that publishes the specified cluster domain event.
            /// </summary>
            /// <param name="event">The cluster domain event to publish.</param>
            internal PublishEvent(ClusterEvent.IClusterDomainEvent @event)
            {
                _event = @event;
            }

            /// <summary>
            /// The cluster domain event carried by this message.
            /// </summary>
            public ClusterEvent.IClusterDomainEvent Event
            {
                get { return _event; }
            }
        }
    }

    /// <summary>
    /// Supervisor managing the different Cluster daemons.
    /// </summary>
    internal sealed class ClusterDaemon : ReceiveActor, IWithUnboundedStash
    {
        private Cluster _cluster;

        private IActorRef _coreSupervisor;
        private readonly ClusterSettings _settings;
        private readonly ILoggingAdapter _log = Context.GetLogger();

        private readonly CoordinatedShutdown _coordShutdown = CoordinatedShutdown.Get(Context.System);
        private readonly TaskCompletionSource<Done> _clusterPromise = new();

        public IStash Stash { get; set; }

        /// <summary>
        /// Creates a new instance of the ClusterDaemon
        /// </summary>
        /// <param name="settings">The settings that will be used for the <see cref="Cluster"/>.</param>
        public ClusterDaemon(ClusterSettings settings)
        {
            // Important - don't use Cluster(context.system) in constructor because the Cluster
            // extension is still being constructed when this actor is created. Construction is now
            // non-blocking: the extension sends a fire-and-forget InternalClusterAction.Init as its
            // first message, and the child actors are created only when that Init is received. Any
            // cluster traffic that arrives before Init (Subscribe, JoinTo, listener registrations,
            // ...) is stashed by the Uninitialized behavior and replayed once initialized.
            _coreSupervisor = null;
            _settings = settings;

            AddCoordinatedLeave();

            Uninitialized();
        }

        private void Uninitialized()
        {
            Receive<InternalClusterAction.Init>(msg =>
            {
                // assign _cluster FIRST so PreRestart can re-init after a failed initialization
                _cluster = msg.Cluster;
                CreateChildren(msg.Cluster);
                _coreSupervisor.Forward(msg);
                Become(Initialized);
                Stash.UnstashAll();
            });

            // Buffer everything else (Subscribe / JoinTo / listener registrations, ...) until Init
            // has been processed and the child tree exists.
            ReceiveAny(_ => Stash.Stash());
        }

        private void Initialized()
        {
            Receive<InternalClusterAction.AddOnMemberUpListener>(msg =>
            {
                Context.ActorOf(
                    Props.Create(() => new OnMemberStatusChangedListener(_cluster, msg.Callback, MemberStatus.Up))
                        .WithDeploy(Deploy.Local));
            });

            Receive<InternalClusterAction.AddOnMemberRemovedListener>(msg =>
            {
                Context.ActorOf(
                    Props.Create(() => new OnMemberStatusChangedListener(_cluster, msg.Callback, MemberStatus.Removed))
                        .WithDeploy(Deploy.Local));
            });

            Receive<CoordinatedShutdownLeave.LeaveReq>(leave =>
            {
                var actor = Context.ActorOf(Props.Create(() => new CoordinatedShutdownLeave()));

                // forward the Ask request so the shutdown task gets completed
                actor.Forward(leave);
            });

            // Everything else (Subscribe, JoinTo, cluster state queries, ...) is forwarded to the
            // core supervisor, which forwards it on to the core daemon. Registration order matters
            // in a ReceiveActor: this catch-all MUST be registered last.
            ReceiveAny(msg => _coreSupervisor.Forward(msg));
        }

        protected override void PreRestart(Exception reason, object message)
        {
            // Default restart semantics stop the children, so the fresh instance lands back in the
            // Uninitialized behavior. The Init message that drove initialization has already been
            // consumed and will not be re-delivered, so re-send it to Self to re-create the child
            // tree; the Uninitialized stash catches any traffic that arrives in the meantime.
            base.PreRestart(reason, message);
            if (_cluster != null)
                Self.Tell(new InternalClusterAction.Init(_cluster));
        }

        private void AddCoordinatedLeave()
        {
            var sys = Context.System;
            var self = Self;
            _coordShutdown.AddTask(CoordinatedShutdown.PhaseClusterLeave, "leave", () =>
            {
                if (_cluster is null || _cluster.IsTerminated || _cluster.SelfMember.Status == MemberStatus.Down)
                {
                    return Task.FromResult(Done.Instance);
                }
                else
                {
                    var timeout = _coordShutdown.Timeout(CoordinatedShutdown.PhaseClusterLeave);
                    return self.Ask<Done>(CoordinatedShutdownLeave.LeaveReq.Instance, timeout);
                }
            });

            _coordShutdown.AddTask(CoordinatedShutdown.PhaseClusterShutdown, "wait-shutdown", () => _clusterPromise.Task);
        }

        private void CreateChildren(Cluster cluster)
        {
            _cluster = cluster;
            _coreSupervisor = Context.ActorOf(Props.Create<ClusterCoreSupervisor>(), "core");

            Context.ActorOf(ClusterHeartbeatReceiver.Props(cluster), "heartbeatReceiver");
        }

        protected override void PostStop()
        {
            _clusterPromise.TrySetResult(Done.Instance);
            if (_settings.RunCoordinatedShutdownWhenDown)
            {
                // if it was stopped due to leaving CoordinatedShutdown was started earlier
                _coordShutdown.Run(CoordinatedShutdown.ClusterDowningReason.Instance);
            }
        }
    }

    /// <summary>
    /// ClusterCoreDaemon and ClusterDomainEventPublisher can't be restarted because the state
    /// would be obsolete. Shutdown the member if any those actors crashed.
    /// </summary>
    internal class ClusterCoreSupervisor : ReceiveActor, IWithUnboundedStash
    {
        private Cluster _cluster;

        private IActorRef _publisher;
        private IActorRef _coreDaemon;

        private readonly ILoggingAdapter _log = Context.GetLogger();

        public IStash Stash { get; set; }

        /// <summary>
        /// Creates a new instance of the ClusterCoreSupervisor
        /// </summary>
        public ClusterCoreSupervisor()
        {
            // Important - don't use Cluster(Context.System) in constructor because the Cluster
            // extension is still being constructed when this actor is created. Construction is now
            // non-blocking: the child actors are created when InternalClusterAction.Init is received
            // (forwarded from the ClusterDaemon), at which point the resolved core-daemon ref is
            // handed back to the extension via Cluster.SetClusterCoreRef (replacing the old
            // Sender.Tell reply to the constructor's ask). Any traffic that arrives before Init is
            // stashed by the Uninitialized behavior and replayed once initialized.

            Uninitialized();
        }

        private void Uninitialized()
        {
            Receive<InternalClusterAction.Init>(msg =>
            {
                _cluster = msg.Cluster;
                CreateChildren(msg.Cluster);
                msg.Cluster.SetClusterCoreRef(_coreDaemon);
                Become(Initialized);
                Stash.UnstashAll();
            });

            // Defensive: the ClusterDaemon forwards Init before unstashing, so Init is normally the
            // first message here, but buffer anything that races ahead of it just in case.
            ReceiveAny(_ => Stash.Stash());
        }

        private void Initialized()
        {
            ReceiveAny(msg => _coreDaemon.Forward(msg));
        }

        /// <summary>
        /// Stops the cluster daemon when a child fails, after logging the failure.
        /// </summary>
        /// <returns>A one-for-one strategy that stops this daemon after a child failure.</returns>
        protected override SupervisorStrategy SupervisorStrategy()
        {
            return new OneForOneStrategy(e =>
            {
                //TODO: JVM version matches NonFatal. Can / should we do something similar?
                _log.Error(e, "Cluster node [{0}] crashed, [{1}] - shutting down...",
                    _cluster?.SelfAddress, e);
                Self.Tell(PoisonPill.Instance);
                return Directive.Stop;
            });
        }

        /// <summary>
        /// Shuts down the cluster extension when the daemon stops.
        /// </summary>
        protected override void PostStop()
        {
            _cluster?.Shutdown();
        }

        private void CreateChildren(Cluster cluster)
        {
            _cluster = cluster;
            _publisher =
                Context.ActorOf(Props.Create(() => new ClusterDomainEventPublisher(_cluster.SelfUniqueAddress)).WithDispatcher(Context.Props.Dispatcher), "publisher");
            _coreDaemon = Context.ActorOf(Props.Create(() => new ClusterCoreDaemon(_cluster, _publisher)).WithDispatcher(Context.Props.Dispatcher), "daemon");
            Context.Watch(_coreDaemon);
        }
    }

    /// <summary>
    /// INTERNAL API
    ///
    /// Actor used to power the guts of the Akka.Cluster membership and gossip protocols.
    /// </summary>
    internal sealed class ClusterCoreDaemon : UntypedActor, IRequiresMessageQueue<IUnboundedMessageQueueSemantics>
    {
        private readonly Cluster _cluster;
        /// <summary>
        /// The current self-unique address.
        /// </summary>
        private readonly UniqueAddress _selfUniqueAddress;
        private const int NumberOfGossipsBeforeShutdownWhenLeaderExits = 5;
        private const int MaxGossipsBeforeShuttingDownMyself = 5;
        private const int MaxTicksBeforeShuttingDownMyself = 4;

        private readonly VectorClock.Node _vclockNode;

        internal static string VclockName(UniqueAddress node)
        {
            return node.Address + "-" + node.Uid;
        }

        private bool _isCurrentlyLeader;

        // note that self is not initially member,
        // and the SendGossip is not versioned for this 'Node' yet
        private MembershipState _membershipState;
        private Gossip LatestGossip => _membershipState.LatestGossip;

        private readonly bool _statsEnabled;
        private GossipStats _gossipStats = new();
        private ImmutableList<Address> _seedNodes;
        private IActorRef _seedNodeProcess;
        private int _seedNodeProcessCounter = 0; //for unique names
        private Deadline _joinSeedNodesDeadline;

        private readonly IActorRef _publisher;
        private int _leaderActionCounter = 0;
        private int _selfDownCounter = 0;

        private bool _exitingTasksInProgress = false;
        private readonly TaskCompletionSource<Done> _selfExiting = new();
        private readonly CoordinatedShutdown _coordShutdown = CoordinatedShutdown.Get(Context.System);
        private ImmutableHashSet<UniqueAddress> _exitingConfirmed = ImmutableHashSet<UniqueAddress>.Empty;


        /// <summary>
        /// Creates a new cluster core daemon instance.
        /// </summary>
        /// <param name="cluster">A reference to the <see cref="Cluster"/>.</param>
        /// <param name="publisher">A reference to the <see cref="ClusterDomainEventPublisher"/>.</param>
        public ClusterCoreDaemon(Cluster cluster, IActorRef publisher)
        {
            _cluster = cluster;
            _membershipState = new MembershipState(Gossip.Empty, _cluster.SelfUniqueAddress);
            _publisher = publisher;
            _selfUniqueAddress = _cluster.SelfUniqueAddress;
            _vclockNode = VectorClock.Node.Create(VclockName(_selfUniqueAddress));
            var settings = _cluster.Settings;
            var scheduler = _cluster.Scheduler;
            _seedNodes = _cluster.Settings.SeedNodes;

            _statsEnabled = settings.PublishStatsInterval.HasValue
                            && settings.PublishStatsInterval >= TimeSpan.Zero
                            && settings.PublishStatsInterval != TimeSpan.MaxValue;

            // start periodic gossip to random nodes in cluster
            _gossipTaskCancellable =
                scheduler.ScheduleTellRepeatedlyCancelable(
                    settings.PeriodicTasksInitialDelay.Max(settings.GossipInterval),
                    settings.GossipInterval,
                    Self,
                    InternalClusterAction.GossipTick.Instance,
                    Self);

            // start periodic cluster failure detector reaping (moving nodes condemned by the failure detector to unreachable list)
            _failureDetectorReaperTaskCancellable =
                scheduler.ScheduleTellRepeatedlyCancelable(
                    settings.PeriodicTasksInitialDelay.Max(settings.UnreachableNodesReaperInterval),
                    settings.UnreachableNodesReaperInterval,
                    Self,
                    InternalClusterAction.ReapUnreachableTick.Instance,
                    Self);

            // start periodic leader action management (only applies for the current leader)
            _leaderActionsTaskCancellable =
                scheduler.ScheduleTellRepeatedlyCancelable(
                    settings.PeriodicTasksInitialDelay.Max(settings.LeaderActionsInterval),
                    settings.LeaderActionsInterval,
                    Self,
                    InternalClusterAction.LeaderActionsTick.Instance,
                    Self);

            // start periodic publish of current stats
            if (settings.PublishStatsInterval != null && settings.PublishStatsInterval > TimeSpan.Zero && settings.PublishStatsInterval != TimeSpan.MaxValue)
            {
                _publishStatsTaskTaskCancellable =
                    scheduler.ScheduleTellRepeatedlyCancelable(
                        settings.PeriodicTasksInitialDelay.Max(settings.PublishStatsInterval.Value),
                        settings.PublishStatsInterval.Value,
                        Self,
                        InternalClusterAction.PublishStatsTick.Instance,
                        Self);
            }

            // register shutdown tasks
            AddCoordinatedLeave();
        }

        private void AddCoordinatedLeave()
        {
            var self = Self;
            _coordShutdown.AddTask(CoordinatedShutdown.PhaseClusterExiting, "wait-exiting", () =>
            {
                if (LatestGossip.Members.IsEmpty)
                    return Task.FromResult(Done.Instance); // not joined yet
                else
                    return _selfExiting.Task;
            });
            _coordShutdown.AddTask(CoordinatedShutdown.PhaseClusterExitingDone, "exiting-completed", () =>
            {
                if (_cluster.IsTerminated || _cluster.SelfMember.Status == MemberStatus.Down)
                    return TaskEx.Completed;
                else
                {
                    var timeout = _coordShutdown.Timeout(CoordinatedShutdown.PhaseClusterExitingDone);
                    return self.Ask(InternalClusterAction.ExitingCompleted.Instance, timeout).ContinueWith(_ => Done.Instance);
                }
            });
        }

        private static ActorSelection ClusterCore(Address address)
        {
            return Context.ActorSelection(new RootActorPath(address) / "system" / "cluster" / "core" / "daemon");
        }

        private readonly ICancelable _gossipTaskCancellable;
        private readonly ICancelable _failureDetectorReaperTaskCancellable;
        private readonly ICancelable _leaderActionsTaskCancellable;
        private readonly ICancelable _publishStatsTaskTaskCancellable;

        /// <inheritdoc cref="ActorBase.PreStart"/>
        protected override void PreStart()
        {
            Context.System.EventStream.Subscribe(Self, typeof(QuarantinedEvent));

            if (_cluster.DowningProvider.DowningActorProps != null)
            {
                var props = _cluster.DowningProvider.DowningActorProps;
                var propsWithDispatcher = props.Dispatcher == Deploy.NoDispatcherGiven
                    ? props.WithDispatcher(Context.Props.Dispatcher)
                    : props;

                Context.ActorOf(propsWithDispatcher, "downingProvider");
            }

            if (_seedNodes.IsEmpty)
            {
                _cluster.LogInfo("No seed-nodes configured, manual cluster join required");
            }
            else
            {
                Self.Tell(new InternalClusterAction.JoinSeedNodes(_seedNodes));
            }
        }

        /// <inheritdoc cref="ActorBase.PostStop"/>
        protected override void PostStop()
        {
            Context.System.EventStream.Unsubscribe(Self);
            _gossipTaskCancellable.Cancel();
            _failureDetectorReaperTaskCancellable.Cancel();
            _leaderActionsTaskCancellable.Cancel();
            _publishStatsTaskTaskCancellable?.Cancel();
            _selfExiting.TrySetResult(Done.Instance);
        }

        private void ExitingCompleted()
        {
            _cluster.LogInfo("Exiting completed.");
            // ExitingCompleted sent via CoordinatedShutdown to continue the leaving process.
            _exitingTasksInProgress = false;

            // status Removed also before joining
            if (_membershipState.SelfMember.Status != MemberStatus.Removed)
            {
                // mark as seen
                _membershipState = _membershipState.Seen();
                AssertLatestGossip();
                PublishMembershipState();

                // Let others know (best effort) before shutdown. Otherwise they will not see
                // convergence of the Exiting state until they have detected this node as
                // unreachable and the required downing has finished. They will still need to detect
                // unreachable, but Exiting unreachable will be removed without downing, i.e.
                // normally the leaving of a leader will be graceful without the need
                // for downing. However, if those final gossip messages never arrive it is
                // alright to require the downing, because that is probably caused by a
                // network failure anyway.
                SendGossipRandom(NumberOfGossipsBeforeShutdownWhenLeaderExits);

                // send ExitingConfirmed to two potential leaders
                var membersWithoutSelf = LatestGossip.Members.Where(m => !m.UniqueAddress.Equals(_selfUniqueAddress))
                    .ToImmutableSortedSet();
                var leader = _membershipState.LeaderOf(membersWithoutSelf);
                if (leader != null)
                {
                    ClusterCore(leader.Address).Tell(new InternalClusterAction.ExitingConfirmed(_selfUniqueAddress));
                    var leader2 =
                        _membershipState.LeaderOf(
                            membersWithoutSelf.Where(x => !x.UniqueAddress.Equals(leader)).ToImmutableSortedSet());
                    if (leader2 != null)
                    {
                        ClusterCore(leader2.Address).Tell(new InternalClusterAction.ExitingConfirmed(_selfUniqueAddress));
                    }
                }
            }

            Shutdown();
        }

        private void ReceiveExitingConfirmed(UniqueAddress node)
        {
            _cluster.LogInfo("Exiting confirmed [{0}]", node.Address);
            _exitingConfirmed = _exitingConfirmed.Add(node);
        }

        private void CleanupExitingConfirmed()
        {
            // in case the actual removal was performed by another leader node
            if (_exitingConfirmed.Any())
            {
                _exitingConfirmed = _exitingConfirmed.Where(n => LatestGossip.Members.Any(m => m.UniqueAddress.Equals(n))).ToImmutableHashSet();
            }
        }

        private bool ReceiveExitingCompleted(object message)
        {
            if (message is InternalClusterAction.ExitingCompleted)
            {
                ExitingCompleted();
                // complete the Ask
                Sender.Tell(Done.Instance);
                return true;
            }
            return false;
        }

        private void Uninitialized(object message)
        {
            switch (message)
            {
                case InternalClusterAction.InitJoin _:
                    {
                        _cluster.LogInfo("Received InitJoin message from [{0}], but this node is not initialized yet", Sender);
                        Sender.Tell(new InternalClusterAction.InitJoinNack(_cluster.SelfAddress));
                        break;
                    }
                case ClusterUserAction.JoinTo jt:
                    Join(jt.Address);
                    break;
                case InternalClusterAction.JoinSeedNodes js:
                    {
                        ResetJoinSeedNodesDeadline();
                        JoinSeedNodes(js.SeedNodes);
                        break;
                    }
                case InternalClusterAction.ISubscriptionMessage isub:
                    _publisher.Forward(isub);
                    break;
                case InternalClusterAction.ITick _:
                    if (_joinSeedNodesDeadline != null && _joinSeedNodesDeadline.IsOverdue) JoinSeedNodesWasUnsuccessful();
                    break;
                default:
                    if (!ReceiveExitingCompleted(message)) Unhandled(message);
                    break;
            }
        }

        private void TryingToJoin(object message, Address joinWith, Deadline deadline)
        {
            switch (message)
            {
                case InternalClusterAction.Welcome w:
                    Welcome(joinWith, w.From, w.Gossip);
                    break;
                case InternalClusterAction.InitJoin _:
                    {
                        _cluster.LogInfo("Received InitJoin message from [{0}], but this node is not initialized yet", Sender);
                        Sender.Tell(new InternalClusterAction.InitJoinNack(_cluster.SelfAddress));
                        break;
                    }

                case ClusterUserAction.JoinTo jt:
                    {
                        BecomeUninitialized();
                        Join(jt.Address);
                        break;
                    }
                case InternalClusterAction.JoinSeedNodes js:
                    {
                        ResetJoinSeedNodesDeadline();
                        BecomeUninitialized();
                        JoinSeedNodes(js.SeedNodes);
                        break;
                    }
                case InternalClusterAction.ISubscriptionMessage isub:
                    _publisher.Forward(isub);
                    break;
                case InternalClusterAction.ITick _:
                    {
                        if (_joinSeedNodesDeadline != null && _joinSeedNodesDeadline.IsOverdue)
                        {
                            JoinSeedNodesWasUnsuccessful();
                        }
                        else if (deadline != null && deadline.IsOverdue)
                        {
                            // join attempt failed, retry
                            BecomeUninitialized();
                            if (!_seedNodes.IsEmpty) JoinSeedNodes(_seedNodes);
                            else Join(joinWith);
                        }

                        break;
                    }
                default:
                    if (!ReceiveExitingCompleted(message)) Unhandled(message);
                    break;
            }
        }

        private void ResetJoinSeedNodesDeadline()
        {
            _joinSeedNodesDeadline = _cluster.Settings.ShutdownAfterUnsuccessfulJoinSeedNodes != null
                ? Deadline.Now + _cluster.Settings.ShutdownAfterUnsuccessfulJoinSeedNodes
                : null;
        }

        private void JoinSeedNodesWasUnsuccessful()
        {
            _log.Warning("Joining of seed-nodes [{0}] was unsuccessful after configured shutdown-after-unsuccessful-join-seed-nodes [{1}]. Running CoordinatedShutdown.",
                string.Join(", ", _seedNodes), _cluster.Settings.ShutdownAfterUnsuccessfulJoinSeedNodes);

            _joinSeedNodesDeadline = null;
            _coordShutdown.Run(CoordinatedShutdown.ClusterJoinUnsuccessfulReason.Instance);
        }

        private void BecomeUninitialized()
        {
            // make sure that join process is stopped
            StopSeedNodeProcess();
            Context.Become(Uninitialized);
        }

        private void BecomeInitialized()
        {
            // start heartbeatSender here, and not in constructor to make sure that
            // heartbeating doesn't start before Welcome is received
            Context.ActorOf(Props.Create(() => new ClusterHeartbeatSender(_cluster)).WithDispatcher(_cluster.Settings.UseDispatcher),
                "heartbeatSender");
            // make sure that join process is stopped
            StopSeedNodeProcess();
            Context.Become(Initialized);
        }

        private void Initialized(object message)
        {
            if (message is GossipEnvelope ge)
            {
                var receivedType = ReceiveGossip(ge);
                if (_cluster.Settings.VerboseGossipReceivedLogging)
                    _log.Debug("Cluster Node [{0}] - Received gossip from [{1}] which was {2}.", _cluster.SelfAddress, ge.From, receivedType);
            }
            else if (message is GossipStatus gs)
            {
                ReceiveGossipStatus(gs);
            }
            else if (message is InternalClusterAction.GossipTick)
            {
                GossipTick();
            }
            else if (message is InternalClusterAction.GossipSpeedupTick)
            {
                GossipSpeedupTick();
            }
            else if (message is InternalClusterAction.ReapUnreachableTick)
            {
                ReapUnreachableMembers();
            }
            else if (message is InternalClusterAction.LeaderActionsTick)
            {
                LeaderActions();
            }
            else if (message is InternalClusterAction.PublishStatsTick)
            {
                PublishInternalStats();
            }
            else if (message is InternalClusterAction.InitJoin)
            {
                _cluster.LogInfo("Received InitJoin message from [{0}] to [{1}]", Sender, _selfUniqueAddress.Address);
                InitJoin();
            }
            else if (message is InternalClusterAction.Join @join)
            {
                Joining(@join.Node, @join.Roles, @join.AppVersion);
            }
            else if (message is ClusterUserAction.Down down)
            {
                Downing(down.Address);
            }
            else if (message is ClusterUserAction.Leave leave)
            {
                Leaving(leave.Address);
            }
            else if (message is InternalClusterAction.SendGossipTo sendGossipTo)
            {
                SendGossipTo(sendGossipTo.Address);
            }
            else if (message is InternalClusterAction.ISubscriptionMessage)
            {
                _publisher.Forward(message);
            }
            else if (message is QuarantinedEvent q)
            {
                Quarantined(new UniqueAddress(q.Address, q.Uid));
            }
            else if (message is ClusterUserAction.JoinTo jt)
            {
                _cluster.LogInfo("Trying to join [{0}] when already part of a cluster, ignoring", jt.Address);
            }
            else if (message is InternalClusterAction.JoinSeedNodes joinSeedNodes)
            {
                _cluster.LogInfo("Trying to join seed nodes [{0}] when already part of a cluster, ignoring",
                    joinSeedNodes.SeedNodes.Select(a => a.ToString()).Aggregate((a, b) => a + ", " + b));
            }
            else if (message is InternalClusterAction.ExitingConfirmed c)
            {
                ReceiveExitingConfirmed(c.Address);
            }
            else if (ReceiveExitingCompleted(message)) { }
            else
            {
                Unhandled(message);
            }
        }

        /// <inheritdoc cref="ActorBase.PreStart"/>
        protected override void OnReceive(object message)
        {
            Uninitialized(message);
        }

        /// <inheritdoc cref="ActorBase.Unhandled"/>
        protected override void Unhandled(object message)
        {
            if (message is InternalClusterAction.ITick or GossipEnvelope or GossipStatus or InternalClusterAction.ExitingConfirmed)
            {
                //do nothing
            }
            else
            {
                base.Unhandled(message);
            }
        }

        /// <summary>
        /// Begins the joining process.
        /// </summary>
        public void InitJoin()
        {
            var selfStatus = LatestGossip.GetMember(_selfUniqueAddress).Status;
            if (RemoveUnreachableWithMemberStatus.Contains(selfStatus))
            {
                _cluster.LogInfo("Sending InitJoinNack message from node [{0}] to [{1}]", _selfUniqueAddress.Address,
                    Sender);
                // prevents a Down and Exiting node from being used for joining
                Sender.Tell(new InternalClusterAction.InitJoinNack(_cluster.SelfAddress));
            }
            else
            {
                // TODO: add config checking
                _cluster.LogInfo("Sending InitJoinAck message from node [{0}] to [{1}]", _selfUniqueAddress.Address,
                    Sender);
                Sender.Tell(new InternalClusterAction.InitJoinAck(_cluster.SelfAddress));
            }
        }

        /// <summary>
        /// Attempts to join this node or one or more seed nodes.
        /// </summary>
        /// <param name="newSeedNodes">The list of seed node we're attempting to join.</param>
        public void JoinSeedNodes(ImmutableList<Address> newSeedNodes)
        {
            if (!newSeedNodes.IsEmpty)
            {
                StopSeedNodeProcess();
                _seedNodes = newSeedNodes; // keep them for retry
                if (newSeedNodes.SequenceEqual(ImmutableList.Create(_cluster.SelfAddress))) // self-join for a singleton cluster
                {
                    Self.Tell(new ClusterUserAction.JoinTo(_cluster.SelfAddress));
                    _seedNodeProcess = null;
                }
                else
                {
                    // use unique name of this actor, stopSeedNodeProcess doesn't wait for termination
                    _seedNodeProcessCounter += 1;
                    if (newSeedNodes.Head().Equals(_cluster.SelfAddress))
                    {
                        _seedNodeProcess = Context.ActorOf(Props.Create(() => new FirstSeedNodeProcess(_cluster, newSeedNodes))
                            .WithDispatcher(_cluster.Settings.UseDispatcher), "firstSeedNodeProcess-" + _seedNodeProcessCounter);
                    }
                    else
                    {
                        _seedNodeProcess = Context.ActorOf(Props.Create(() => new JoinSeedNodeProcess(_cluster, newSeedNodes))
                            .WithDispatcher(_cluster.Settings.UseDispatcher), "joinSeedNodeProcess-" + _seedNodeProcessCounter);
                    }
                }
            }
        }

        /// <summary>
        /// Try to join this cluster node with the node specified by `address`.
        /// It's only allowed to join from an empty state, i.e. when not already a member.
        /// A `Join(selfUniqueAddress)` command is sent to the node to join,
        /// which will reply with a `Welcome` message.
        /// </summary>
        /// <param name="address">The address of the node we're going to join.</param>
        /// <exception cref="InvalidOperationException">Join can only be done from an empty state</exception>
        public void Join(Address address)
        {
            if (address.Protocol != _cluster.SelfAddress.Protocol)
            {
                _log.Warning("Trying to join member with wrong protocol, but was ignored, expected [{0}] but was [{1}]",
                    _cluster.SelfAddress.Protocol, address.Protocol);
            }
            else if (address.System != _cluster.SelfAddress.System)
            {
                _log.Warning("Trying to join member with wrong ActorSystem name, but was ignored, expected [{0}] but was [{1}]",
                    _cluster.SelfAddress.System, address.System);
            }
            else
            {
                //TODO: Akka exception?
                if (!LatestGossip.Members.IsEmpty) throw new InvalidOperationException("Join can only be done from an empty state");

                // to support manual join when joining to seed nodes is stuck (no seed nodes available)
                StopSeedNodeProcess();

                if (address.Equals(_cluster.SelfAddress))
                {
                    BecomeInitialized();
                    Joining(_selfUniqueAddress, _cluster.SelfRoles, _cluster.Settings.AppVersion);
                }
                else
                {
                    var joinDeadline = _cluster.Settings.RetryUnsuccessfulJoinAfter == null
                        ? null
                        : Deadline.Now + _cluster.Settings.RetryUnsuccessfulJoinAfter;

                    Context.Become(m => TryingToJoin(m, address, joinDeadline));
                    ClusterCore(address).Tell(new InternalClusterAction.Join(_cluster.SelfUniqueAddress, _cluster.SelfRoles, _cluster.Settings.AppVersion));
                }
            }
        }

        /// <summary>
        /// Stops the seed node process after the cluster has started.
        /// </summary>
        public void StopSeedNodeProcess()
        {
            if (_seedNodeProcess != null)
            {
                // manual join, abort current seedNodeProcess
                Context.Stop(_seedNodeProcess);
                _seedNodeProcess = null;
            }
            else
            {
                // no seedNodeProcess in progress
            }
        }


        /// <summary>
        /// State transition to JOINING - new node joining.
        /// Received `Join` message and replies with `Welcome` message, containing
        /// current gossip state, including the new joining member.
        /// </summary>
        /// <param name="node">The unique address of the joining node.</param>
        /// <param name="roles">The roles, if any, of the joining node.</param>
        /// <param name="appVersion">The software version of the joining node.</param>
        public void Joining(UniqueAddress node, ImmutableHashSet<string> roles, AppVersion appVersion)
        {
            var selfStatus = LatestGossip.GetMember(_selfUniqueAddress).Status;
            if (!node.Address.Protocol.Equals(_cluster.SelfAddress.Protocol))
            {
                _log.Warning("Member with wrong protocol tried to join, but was ignored, expected [{0}] but was [{1}]",
                    _cluster.SelfAddress.Protocol, node.Address.Protocol);
            }
            else if (!node.Address.System.Equals(_cluster.SelfAddress.System))
            {
                _log.Warning("Member with wrong ActorSystem name tried to join, but was ignored, expected [{0}] but was [{1}]",
                    _cluster.SelfAddress.System, node.Address.System);
            }
            else if (RemoveUnreachableWithMemberStatus.Contains(selfStatus))
            {
                _cluster.LogInfo("Trying to join [{0}] to [{1}] member, ignoring. Use a member that is Up instead.",
                    node, selfStatus);
            }
            else
            {
                var localMembers = LatestGossip.Members;

                // check by address without uid to make sure that node with same host:port is not allowed
                // to join until previous node with that host:port has been removed from the cluster
                var localMember = localMembers.FirstOrDefault(m => m.Address.Equals(node.Address));
                if (localMember != null && localMember.UniqueAddress.Equals(node))
                {
                    // node retried join attempt, probably due to lost Welcome message
                    _cluster.LogInfo("Existing member [{0}] is joining again.", node);
                    if (!node.Equals(_selfUniqueAddress))
                    {
                        Sender.Tell(new InternalClusterAction.Welcome(_selfUniqueAddress, LatestGossip));
                    }
                }
                else if (localMember != null)
                {
                    // node restarted, same host:port as existing member, but with different uid
                    // safe to down and later remove existing member
                    // new node will retry join
                    _cluster.LogInfo("New incarnation of existing member [{0}] is trying to join. " +
                        "Existing will be removed from the cluster and then new member will be allowed to join.", node);
                    if (localMember.Status != MemberStatus.Down)
                    {
                        // we can confirm it as terminated/unreachable immediately
                        var newReachability = LatestGossip.Overview.Reachability.Terminated(
                            _cluster.SelfUniqueAddress, localMember.UniqueAddress);
                        var newOverview = LatestGossip.Overview.Copy(reachability: newReachability);
                        var newGossip = LatestGossip.Copy(overview: newOverview);
                        UpdateLatestGossip(newGossip);
                        Downing(localMember.Address);
                    }
                }
                else
                {
                    // remove the node from the failure detector
                    _cluster.FailureDetector.Remove(node.Address);

                    // add joining node as Joining
                    // add self in case someone else joins before self has joined (Set discards duplicates)
                    var newMembers = localMembers
                            .Add(Member.Create(node, roles, appVersion))
                            .Add(Member.Create(_cluster.SelfUniqueAddress, _cluster.SelfRoles, _cluster.Settings.AppVersion));
                    var newGossip = LatestGossip.Copy(members: newMembers);

                    UpdateLatestGossip(newGossip);



                    if (node.Equals(_selfUniqueAddress))
                    {
                        _cluster.LogInfo("Node [{0}] is JOINING itself (with roles [{1}], version [{2}]) and forming a new cluster", node.Address, string.Join(",", roles), appVersion);

                        if (localMembers.IsEmpty)
                        {
                            // important for deterministic oldest when bootstrapping
                            LeaderActions();
                        }
                    }
                    else
                    {
                        _cluster.LogInfo("Node [{0}] is JOINING, roles [{1}], version [{2}]", node.Address, string.Join(",", roles), appVersion);
                        Sender.Tell(new InternalClusterAction.Welcome(_selfUniqueAddress, LatestGossip));
                    }

                    PublishMembershipState();
                }
            }
        }

        /// <summary>
        /// Reply from Join request
        /// </summary>
        /// <param name="joinWith">The address of the seed node selected for the join.</param>
        /// <param name="from">The unique address of the node sending the welcome response.</param>
        /// <param name="gossip">The gossip state received from that node.</param>
        /// <exception cref="InvalidOperationException">Welcome can only be done from an empty state</exception>
        public void Welcome(Address joinWith, UniqueAddress from, Gossip gossip)
        {
            if (!LatestGossip.Members.IsEmpty) throw new InvalidOperationException("Welcome can only be done from an empty state");
            if (!joinWith.Equals(from.Address))
            {
                _cluster.LogInfo("Ignoring welcome from [{0}] when trying to join with [{1}]", from.Address, joinWith);
            }
            else
            {
                _cluster.LogInfo("Welcome from [{0}]", from.Address);
                _membershipState = _membershipState.Copy(gossip).Seen();
                AssertLatestGossip();
                PublishMembershipState();
                if (!from.Equals(_selfUniqueAddress))
                    GossipTo(from, Sender);
                BecomeInitialized();
            }
        }

        /// <summary>
        /// State transition to LEAVING.
        /// The node will eventually be removed by the leader, after hand-off in EXITING, and only after
        /// removal a new node with same address can join the cluster through the normal joining procedure.
        /// </summary>
        /// <param name="address">The address of the node who is leaving the cluster.</param>
        public void Leaving(Address address)
        {
            // only try to update if the node is available (in the member ring)
            foreach (var mem in LatestGossip.Members.Where(m => m.Address.Equals(address)))
            {
                if (mem.Status is MemberStatus.Joining or MemberStatus.WeaklyUp or MemberStatus.Up)
                {
                    // mark node as LEAVING
                    var newMembers = LatestGossip.Members
                        .Remove(mem).Add(mem.Copy(status: MemberStatus.Leaving));
                    var newGossip = LatestGossip.Copy(members: newMembers);

                    UpdateLatestGossip(newGossip);

                    _cluster.LogInfo("Marked address [{0}] as [{1}]", address, MemberStatus.Leaving);
                    PublishMembershipState();
                    // immediate gossip to speed up the leaving process
                    SendGossip();
                }
            }
        }

        /// <summary>
        /// This method is called when a member sees itself as Exiting or Down.
        /// </summary>
        public void Shutdown()
        {
            _cluster.Shutdown();
        }

        /// <summary>
        /// State transition to DOWN.
        /// Its status is set to DOWN.The node is also removed from the `seen` table.
        /// The node will eventually be removed by the leader, and only after removal a new node with same address can
        /// join the cluster through the normal joining procedure.
        /// </summary>
        /// <param name="address">The address of the member that will be downed.</param>
        public void Downing(Address address)
        {
            var localGossip = LatestGossip;
            var localMembers = localGossip.Members;
            var localOverview = localGossip.Overview;
            var localReachability = _membershipState.DcReachability;

            // check if the node to DOWN is in the 'members' set
            var found = false;
            foreach (var member in localMembers.Where(m => m.Address == address))
            {
                found = true;
                if (member.Status != MemberStatus.Down)
                {
                    if (localReachability.IsReachable(member.UniqueAddress))
                        _cluster.LogInfo("Marking node [{0}] as [{1}]", member.Address, MemberStatus.Down);
                    else
                        _cluster.LogInfo("Marking unreachable node [{0}] as [{1}]", member.Address, MemberStatus.Down);


                    var newGossip = localGossip.MarkAsDown(member); //update gossip
                    UpdateLatestGossip(newGossip);

                    PublishMembershipState();

                    if (address == _cluster.SelfAddress)
                    {
                        // spread the word quickly, without waiting for next gossip tick
                        SendGossipRandom(MaxGossipsBeforeShuttingDownMyself);
                    }
                    else
                    {
                        // try to gossip immediately to downed node, as a STONITH signal
                        GossipTo(member.UniqueAddress);
                    }
                }

                // if the previous statement did not evaluate to true, then this node is already being downed

            }

            if (!found)
            {
                _cluster.LogInfo("Ignoring down of unknown node [{0}]", address);
            }
        }

        /// <summary>
        /// Records the quarantined node as terminated in local reachability when it is a known member.
        /// </summary>
        /// <param name="node">The unique address of the quarantined node.</param>
        public void Quarantined(UniqueAddress node)
        {
            var localGossip = LatestGossip;
            if (localGossip.HasMember(node))
            {
                var newReachability = localGossip.Overview.Reachability.Terminated(_selfUniqueAddress, node);
                var newOverview = localGossip.Overview.Copy(reachability: newReachability);
                var newGossip = localGossip.Copy(overview: newOverview);
                UpdateLatestGossip(newGossip);
                _log.Warning("Cluster Node [{0}] - Marking node as TERMINATED [{1}], due to quarantine. Node roles [{2}]. It must still be marked as down before it's removed.",
                    Self, node.Address, string.Join(",", _cluster.SelfRoles));
                PublishMembershipState();
            }
        }

        /// <summary>
        /// Processes a gossip status from a known reachable member and responds according to the vector-clock comparison.
        /// </summary>
        /// <param name="status">The remote member's gossip version and identity.</param>
        public void ReceiveGossipStatus(GossipStatus status)
        {
            var from = status.From;
            if (!LatestGossip.HasMember(from))
                _cluster.LogInfo("Ignoring received gossip status from unknown [{0}]", from);
            else if (!LatestGossip.IsReachable(_selfUniqueAddress, from))
                _cluster.LogInfo("Ignoring received gossip status from unreachable [{0}]", from);
            else
            {
                var comparison = status.Version.CompareTo(LatestGossip.Version);
                switch (comparison)
                {
                    case VectorClock.Ordering.Same:
                        //same version
                        break;
                    case VectorClock.Ordering.After:
                        GossipStatusTo(from, Sender); //remote is newer
                        break;
                    default:
                        GossipTo(from, Sender); //conflicting or local is newer
                        break;
                }
            }
        }

        /// <summary>
        /// The types of gossip actions that receive gossip has performed.
        /// </summary>
        public enum ReceiveGossipType
        {
            /// <summary>
            /// Gossip is ignored because node was not part of cluster, unreachable, etc..
            /// </summary>
            Ignored,
            /// <summary>
            /// Gossip received is older than what we currently have
            /// </summary>
            Older,
            /// <summary>
            /// Gossip received is newer than what we currently have
            /// </summary>
            Newer,
            /// <summary>
            /// Gossip received is same as what we currently have
            /// </summary>
            Same,
            /// <summary>
            /// Gossip received is concurrent with what we haved, and then merged.
            /// </summary>
            Merge
        }

        /// <summary>
        /// The types of gossip actions that receive gossip has performed.
        /// </summary>
        /// <param name="envelope">The gossip payload.</param>
        /// <returns>A command indicating how the gossip should be handled.</returns>
        public ReceiveGossipType ReceiveGossip(GossipEnvelope envelope)
        {
            var from = envelope.From;
            var remoteGossip = envelope.Gossip;
            var localGossip = LatestGossip;

            if (remoteGossip.Equals(Gossip.Empty))
            {
                _log.Debug("Cluster Node [{0}] - Ignoring empty received gossip from [{1}] to protect against overload",
                    _cluster.SelfAddress, from);
                return ReceiveGossipType.Ignored;
            }
            if (!envelope.To.Equals(_selfUniqueAddress))
            {
                _cluster.LogInfo("Ignoring received gossip intended for someone else, from [{0}] to [{1}]. Our full address is [{2}]",
                    from.Address, envelope.To, _selfUniqueAddress);

                // TODO: if the gossip is received for a version of ourselves with a different UID, do we issue a Down command?

                return ReceiveGossipType.Ignored;
            }
            if (!localGossip.HasMember(from))
            {
                _cluster.LogInfo("Ignoring received gossip from unknown [{0}]", from);
                return ReceiveGossipType.Ignored;
            }
            if (!localGossip.IsReachable(_selfUniqueAddress, from))
            {
                _cluster.LogInfo("Ignoring received gossip from unreachable [{0}]", from);
                return ReceiveGossipType.Ignored;
            }
            if (remoteGossip.Members.All(m => !m.UniqueAddress.Equals(_selfUniqueAddress)))
            {
                _cluster.LogInfo("Ignoring received gossip that does not contain myself, from [{0}]", from);
                return ReceiveGossipType.Ignored;
            }

            var comparison = remoteGossip.Version.CompareTo(localGossip.Version);

            bool talkback;
            ReceiveGossipType gossipType;

            switch (comparison)
            {
                case VectorClock.Ordering.Same:
                    talkback = !_exitingTasksInProgress && !remoteGossip.SeenByNode(_selfUniqueAddress);
                    gossipType = ReceiveGossipType.Same;
                    break;
                case VectorClock.Ordering.Before:
                    //local is newer
                    talkback = true;
                    gossipType = ReceiveGossipType.Older;
                    break;
                case VectorClock.Ordering.After:
                    //remote is newer
                    talkback = !_exitingTasksInProgress && !remoteGossip.SeenByNode(_selfUniqueAddress);
                    gossipType = ReceiveGossipType.Newer;
                    break;
                default:
                    talkback = true;
                    gossipType = ReceiveGossipType.Merge;
                    break;
            }

            var winningGossip = SelectWinningGossip(localGossip, remoteGossip, comparison,
                m => _log.Debug("Cluster Node [{0}] - Pruned conflicting local gossip: {1}", _cluster.SelfAddress, m),
                m => _log.Debug("Cluster Node [{0}] - Pruned conflicting remote gossip: {1}", _cluster.SelfAddress, m));

            // Don't mark gossip state as seen while exiting is in progress, e.g.
            // shutting down singleton actors. This delays removal of the member until
            // the exiting tasks have been completed.
            if (_exitingTasksInProgress)
            {
                _membershipState = _membershipState.Copy(winningGossip);
            }
            else
            {
                _membershipState = _membershipState.Copy(winningGossip.Seen(_selfUniqueAddress));
            }

            AssertLatestGossip();

            // for all new joining nodes we remove them from the failure detector
            foreach (var node in LatestGossip.Members)
            {
                if (!localGossip.Members.Contains(node))
                {
                    _cluster.FailureDetector.Remove(node.Address);
                }

            }

            _log.Debug("Cluster Node [{0}] - Receiving gossip from [{1}]", _cluster.SelfAddress, from);

            if (comparison == VectorClock.Ordering.Concurrent)
            {
                _log.Debug("""
                           "Couldn't establish a causal relationship between "remote" gossip and "local" gossip - Remote[{0}] - Local[{1}] - merged them into [{2}]"
                           """,
                    remoteGossip, localGossip, winningGossip);
            }

            if (_statsEnabled)
            {
                switch (gossipType)
                {
                    case ReceiveGossipType.Merge:
                        _gossipStats = _gossipStats.IncrementMergeCount();
                        break;
                    case ReceiveGossipType.Same:
                        _gossipStats = _gossipStats.IncrementSameCount();
                        break;
                    case ReceiveGossipType.Newer:
                        _gossipStats = _gossipStats.IncrementNewerCount();
                        break;
                    case ReceiveGossipType.Older:
                        _gossipStats = _gossipStats.IncrementOlderCount();
                        break;
                }
            }

            PublishMembershipState();

            var selfStatus = LatestGossip.GetMember(_selfUniqueAddress).Status;
            if (selfStatus == MemberStatus.Exiting && !_exitingTasksInProgress)
            {
                // ExitingCompleted will be received via CoordinatedShutdown to continue
                // the leaving process. Meanwhile the gossip state is not marked as seen.
                _exitingTasksInProgress = true;
                if (_coordShutdown.ShutdownReason == null)
                    _cluster.LogInfo("Exiting, starting coordinated shutdown.");
                _selfExiting.TrySetResult(Done.Instance);
                _coordShutdown.Run(CoordinatedShutdown.ClusterLeavingReason.Instance);
            }

            if (selfStatus == MemberStatus.Down && localGossip.GetMember(_selfUniqueAddress).Status != MemberStatus.Down)
            {
                _log.Warning("Received gossip where this member has been downed, from [{0}]", from.Address);
                ShutdownSelfWhenDown();
            }

            if (talkback)
            {
                // send back gossip to sender() when sender() had different view, i.e. merge, or sender() had
                // older or sender() had newer
                GossipTo(from, Sender);
            }

            return gossipType;
        }

        /// <summary>
        /// Picks the gossip that wins an exchange, given how the incoming clock compares to the local one.
        ///
        /// Split out of <see cref="ReceiveGossip"/> so the branch selection can be driven directly by
        /// tests instead of re-implemented by them: a copy of this logic in a test would keep passing
        /// after this one changed.
        /// </summary>
        /// <param name="localGossip">The receiver's current gossip.</param>
        /// <param name="remoteGossip">The gossip that just arrived.</param>
        /// <param name="comparison">How <paramref name="remoteGossip"/>'s clock compares to the local one.</param>
        /// <param name="onPrunedLocal">Called for every local member whose clock entry the concurrent branch prunes.</param>
        /// <param name="onPrunedRemote">Called for every remote member whose clock entry the concurrent branch prunes.</param>
        internal static Gossip SelectWinningGossip(
            Gossip localGossip,
            Gossip remoteGossip,
            VectorClock.Ordering comparison,
            Action<Member> onPrunedLocal = null,
            Action<Member> onPrunedRemote = null)
        {
            switch (comparison)
            {
                // Tombstones are unioned only on the two branches where neither gossip descends from the
                // other: Same, where MergeTombstones does it, and the concurrent branch, where Gossip.Merge
                // does. The two branches that pick a strictly newer gossip keep the winner's tombstones and
                // nothing else.
                //
                // The winner is not behind on removals: a removal bumps the removing node's own clock
                // entry, so a gossip that dominates the loser's clock descends from every removal the loser
                // knows about. The tombstones the winner does not carry are the ones its own leader
                // deliberately pruned, and honouring those prunes is the point - unioning them back in
                // would undo every prune, and the leader would prune the same tombstones again on every
                // tick forever.
                case VectorClock.Ordering.Same:
                    return remoteGossip.MergeSeen(localGossip).MergeTombstones(localGossip);

                case VectorClock.Ordering.Before:
                    // local is newer
                    return localGossip;

                case VectorClock.Ordering.After:
                    // remote is newer
                    return remoteGossip;

                default:
                    // conflicting versions, merge
                    // We can see that a removal was done when it is not in one of the gossips has status
                    // Down or Exiting in the other gossip.
                    // Perform the same pruning (clear of VectorClock) as the leader did when removing a member.
                    // Removal of member itself is handled in merge (pickHighestPriority)
                    var prunedLocalGossip = localGossip.Members.Aggregate(localGossip, (g, m) =>
                    {
                        if (RemoveUnreachableWithMemberStatus.Contains(m.Status) && !remoteGossip.Members.Contains(m))
                        {
                            onPrunedLocal?.Invoke(m);
                            return g.Prune(VectorClock.Node.Create(VclockName(m.UniqueAddress)));
                        }
                        return g;
                    });

                    var prunedRemoteGossip = remoteGossip.Members.Aggregate(remoteGossip, (g, m) =>
                    {
                        if (RemoveUnreachableWithMemberStatus.Contains(m.Status) && !localGossip.Members.Contains(m))
                        {
                            onPrunedRemote?.Invoke(m);
                            return g.Prune(VectorClock.Node.Create(VclockName(m.UniqueAddress)));
                        }
                        return g;
                    });

                    return prunedRemoteGossip.Merge(prunedLocalGossip);
            }
        }

        /// <summary>
        /// Sends gossip and schedules two future intervals for more gossip
        /// </summary>
        public void GossipTick()
        {
            SendGossip();
            if (IsGossipSpeedupNeeded())
            {
#pragma warning disable AK1004
                _cluster.Scheduler.ScheduleTellOnce(new TimeSpan(_cluster.Settings.GossipInterval.Ticks / 3), Self,
                    InternalClusterAction.GossipSpeedupTick.Instance, ActorRefs.NoSender);
                _cluster.Scheduler.ScheduleTellOnce(new TimeSpan(_cluster.Settings.GossipInterval.Ticks * 2 / 3), Self,
                    InternalClusterAction.GossipSpeedupTick.Instance, ActorRefs.NoSender);
#pragma warning restore AK1004
            }
        }

        public void GossipSpeedupTick()
        {
            if (IsGossipSpeedupNeeded()) SendGossip();
        }

        public bool IsGossipSpeedupNeeded()
        {
            return LatestGossip.Members.Any(m => m.Status == MemberStatus.Down) ||
                LatestGossip.Overview.Seen.Count < LatestGossip.Members.Count / 2;
        }

        private void SendGossipRandom(int n)
        {
            if (!IsSingletonCluster && n > 0)
            {
                var localGossip = LatestGossip;
                var possibleTargets =
                    localGossip.Members.Where(m => _membershipState.ValidNodeForGossip(m.UniqueAddress))
                        .Select(m => m.UniqueAddress)
                        .ToList();
                var randomTargets = possibleTargets.Count <= n ? possibleTargets : possibleTargets.Shuffle().Slice(0, n);
                randomTargets.ForEach(GossipTo);
            }
        }

        /// <summary>
        /// Initiates a new round of gossip.
        /// </summary>
        public void SendGossip()
        {
            if (!IsSingletonCluster)
            {
                var localGossip = LatestGossip;

                ImmutableList<UniqueAddress> preferredGossipTarget;

                if (ThreadLocalRandom.Current.NextDouble() < AdjustedGossipDifferentViewProbability)
                {
                    // If it's time to try to gossip to some nodes with a different view
                    // gossip to a random alive member with preference to a member with older gossip version
                    preferredGossipTarget = ImmutableList.CreateRange(localGossip.Members.Where(m => !localGossip.SeenByNode(m.UniqueAddress)
                        && _membershipState.ValidNodeForGossip(m.UniqueAddress)).Select(m => m.UniqueAddress));
                }
                else
                {
                    preferredGossipTarget = ImmutableList<UniqueAddress>.Empty;
                }

                if (!preferredGossipTarget.IsEmpty)
                {
                    var peer = SelectRandomNode(preferredGossipTarget);
                    // send full gossip because it has different view
                    GossipTo(peer);
                }
                else
                {
                    // Fall back to localGossip; important to preserve the original order
                    var peer =
                        SelectRandomNode(
                            ImmutableList.CreateRange(
                                localGossip.Members.Where(m => _membershipState.ValidNodeForGossip(m.UniqueAddress))
                                    .Select(m => m.UniqueAddress)));

                    if (peer != null)
                    {
                        if (localGossip.SeenByNode(peer)) GossipStatusTo(peer);
                        else GossipTo(peer);
                    }
                }
            }
        }

        /// <summary>
        /// For large clusters we should avoid shooting down individual
        /// nodes. Therefore the probability is reduced for large clusters
        /// </summary>
        public double AdjustedGossipDifferentViewProbability
        {
            get
            {
                var size = LatestGossip.Members.Count;
                var low = _cluster.Settings.ReduceGossipDifferentViewProbability;
                var high = low * 3;
                // start reduction when cluster is larger than configured ReduceGossipDifferentViewProbability
                if (size <= low)
                    return _cluster.Settings.GossipDifferentViewProbability;

                // don't go lower than 1/10 of the configured GossipDifferentViewProbability
                var minP = _cluster.Settings.GossipDifferentViewProbability / 10;
                if (size >= high) return minP;
                // linear reduction of the probability with increasing number of nodes
                // from ReduceGossipDifferentViewProbability at ReduceGossipDifferentViewProbability nodes
                // to ReduceGossipDifferentViewProbability / 10 at ReduceGossipDifferentViewProbability * 3 nodes
                // i.e. default from 0.8 at 400 nodes, to 0.08 at 1600 nodes
                var k = (minP - _cluster.Settings.GossipDifferentViewProbability) / (high - low);
                return _cluster.Settings.GossipDifferentViewProbability + (size - low) * k;
            }
        }

        /// <summary>
        /// Runs periodic leader actions, such as member status transitions, assigning partitions etc.
        /// </summary>
        public void LeaderActions()
        {
            if (_membershipState.IsLeader(_selfUniqueAddress))
            {
                // only run the leader actions if we are the LEADER
                if (!_isCurrentlyLeader)
                {
                    _cluster.LogInfo("is the new leader among reachable nodes (more leaders may exist)");
                    _isCurrentlyLeader = true;
                }
                const int firstNotice = 20;
                const int periodicNotice = 60;
                if (_membershipState.Convergence(_exitingConfirmed))
                {
                    if (_leaderActionCounter >= firstNotice)
                        _cluster.LogInfo("Leader can perform its duties again");
                    _leaderActionCounter = 0;
                    LeaderActionsOnConvergence();
                }
                else
                {
                    _leaderActionCounter += 1;

                    if (_cluster.Settings.AllowWeaklyUpMembers && (_leaderActionCounter * _cluster.Settings.LeaderActionsInterval.TotalMilliseconds) >= _cluster.Settings.WeaklyUpAfter.TotalMilliseconds)
                        MoveJoiningToWeaklyUp();

                    if (_leaderActionCounter == firstNotice || _leaderActionCounter % periodicNotice == 0)
                    {
                        _cluster.LogInfo(
                            "Leader can currently not perform its duties, reachability status: [{0}], member status: [{1}]",
                            _membershipState.DcReachabilityExcludingDownedObservers,
                            string.Join(", ", LatestGossip.Members
                                .Select(m => string.Format("${0} ${1} seen=${2}",
                                    m.Address,
                                    m.Status,
                                    LatestGossip.SeenByNode(m.UniqueAddress)))));
                    }
                }
            }
            else if (_isCurrentlyLeader)
            {
                _cluster.LogInfo("is no longer leader");
                _isCurrentlyLeader = false;
            }

            CleanupExitingConfirmed();
            ShutdownSelfWhenDown();
        }

        private void MoveJoiningToWeaklyUp()
        {
            var localGossip = LatestGossip;
            var localMembers = localGossip.Members;
            var enoughMembers = IsMinNrOfMembersFulfilled();

            bool IsJoiningToWeaklyUp(Member m) => m.Status == MemberStatus.Joining
                                                  && enoughMembers
                                                  && _membershipState.DcReachabilityExcludingDownedObservers.IsReachable(m.UniqueAddress);

            var changedMembers = localMembers
                .Where(IsJoiningToWeaklyUp)
                .Select(m => m.Copy(MemberStatus.WeaklyUp))
                .ToImmutableSortedSet();

            if (!changedMembers.IsEmpty)
            {
                // replace changed members
                var newMembers = Member.PickNextTransition(localMembers, changedMembers);
                var newGossip = localGossip.Copy(members: newMembers);
                UpdateLatestGossip(newGossip);

                // log status change
                foreach (var m in changedMembers)
                {
                    _cluster.LogInfo("Leader is moving node [{0}] to [{1}]", m.Address, m.Status);
                }

                PublishMembershipState();
                if (_cluster.Settings.PublishStatsInterval == TimeSpan.Zero) PublishInternalStats();
            }
        }

        private void ShutdownSelfWhenDown()
        {
            if (LatestGossip.GetMember(_selfUniqueAddress).Status == MemberStatus.Down)
            {
                // When all reachable have seen the state this member will shutdown itself when it has
                // status Down. The down commands should spread before we shutdown.
                var unreachable = LatestGossip.Overview.Reachability.AllUnreachableOrTerminated;
                var downed = LatestGossip.Members.Where(m => m.Status == MemberStatus.Down)
                    .Select(m => m.UniqueAddress).ToList();
                if (_selfDownCounter >= MaxTicksBeforeShuttingDownMyself || downed.All(node => unreachable.Contains(node) || LatestGossip.SeenByNode(node)))
                {
                    // the reason for not shutting down immediately is to give the gossip a chance to spread
                    // the downing information to other downed nodes, so that they can shutdown themselves
                    _cluster.LogInfo("Node has been marked as DOWN. Shutting down myself");
                    // not crucial to send gossip, but may speedup removal since fallback to failure detection is not needed
                    // if other downed know that this node has seen the version
                    SendGossipRandom(MaxGossipsBeforeShuttingDownMyself);
                    Shutdown();
                }
                else
                {
                    _selfDownCounter++;
                }
            }
        }

        /// <summary>
        /// If akka.cluster.min-rn-of-members or akka.cluster.roles.[rolename].min-nr-of-members is set,
        /// this function will check to see if that threshold is met.
        /// </summary>
        /// <returns>
        /// <c>true</c> if the setting isn't enabled or is satisfied.
        /// <c>false</c> is the setting is enabled and unsatisfied.
        /// </returns>
        public bool IsMinNrOfMembersFulfilled()
        {
            return LatestGossip.Members.Count >= _cluster.Settings.MinNrOfMembers
                && _cluster.Settings
                    .MinNrOfMembersOfRole
                    .All(x => LatestGossip.Members.Count(c => c.HasRole(x.Key)) >= x.Value);
        }

        /// <summary>
        /// Leader actions are as follows:
        /// 1. Move JOINING     => UP                   -- When a node joins the cluster
        /// 2. Move LEAVING     => EXITING              -- When all partition handoff has completed
        /// 3. Non-exiting remain                       -- When all partition handoff has completed
        /// 4. Move unreachable EXITING => REMOVED      -- When all nodes have seen the EXITING node as unreachable (convergence) -
        ///                                                 remove the node from the node ring and seen table
        /// 5. Move unreachable DOWN/EXITING => REMOVED -- When all nodes have seen that the node is DOWN/EXITING (convergence) -
        ///                                                 remove the node from the node ring and seen table
        /// 7. Updating the vclock version for the changes
        /// 8. Updating the `seen` table
        /// 9. Update the state with the new gossip
        /// </summary>
        public void LeaderActionsOnConvergence()
        {
            var localGossip = LatestGossip;
            var localMembers = localGossip.Members;
            var localOverview = localGossip.Overview;

            var enoughMembers = IsMinNrOfMembersFulfilled();

            var removedUnreachable =
                localOverview.Reachability.AllUnreachableOrTerminated.Select(localGossip.GetMember)
                    .Where(m => RemoveUnreachableWithMemberStatus.Contains(m.Status))
                    .ToImmutableHashSet();

            var removedExitingConfirmed =
                _exitingConfirmed.Where(x => localGossip.GetMember(x).Status == MemberStatus.Exiting)
                .ToImmutableHashSet();

            var upNumber = 0;
            var changedMembers = localMembers.Select(m =>
            {
                if (IsJoiningUp(m))
                {
                    // Move JOINING => UP (once all nodes have seen that this node is JOINING, i.e. we have a convergence)
                    // and minimum number of nodes have joined the cluster
                    if (upNumber == 0)
                    {
                        // It is alright to use same upNumber as already used by a removed member, since the upNumber
                        // is only used for comparing age of current cluster members (Member.isOlderThan)
                        var youngest = localGossip.YoungestMember;
                        upNumber = 1 + (youngest.UpNumber == int.MaxValue ? 0 : youngest.UpNumber);
                    }
                    else
                    {
                        upNumber += 1;
                    }
                    return m.CopyUp(upNumber);
                }

                if (m.Status == MemberStatus.Leaving)
                {
                    // Move LEAVING => EXITING (once we have a convergence on LEAVING
                    // *and* if we have a successful partition handoff)
                    return m.Copy(MemberStatus.Exiting);
                }

                return null;
            }).Where(m => m != null).ToImmutableSortedSet();

            var hasChanges = !removedUnreachable.IsEmpty || !removedExitingConfirmed.IsEmpty || !changedMembers.IsEmpty;
            var updatedGossip = localGossip;

            if (hasChanges)
            {
                // handle changes

                // replace changed members
                var updatedMembers = Member.PickNextTransition(changedMembers, localMembers).ToImmutableSortedSet();

                var removed = removedUnreachable.Select(u => u.UniqueAddress)
                    .ToImmutableHashSet()
                    .Union(removedExitingConfirmed);

                // RemoveAll strips each removed node from the members, the `seen` table, the `reachability`
                // table and the vector clock, and records a tombstone for it, all in one step. The tombstone
                // is what stops a peer that still holds the member from putting it back on the next merge.
                updatedGossip = localGossip.Copy(members: updatedMembers)
                    .RemoveAll(removed, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            }

            // Expired tombstones are dropped here, on the leader, on a tick that has already established
            // convergence. A quiet tick drops nothing, PruneTombstones hands back the same instance, and the
            // reference check below skips the update - otherwise every converged tick would bump the vector
            // clock and reset the `seen` table, and the cluster would never settle.
            var removeTombstonesEarlierThan = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                                              - (long)_cluster.Settings.PruneGossipTombstonesAfter.TotalMilliseconds;
            var newGossip = updatedGossip.PruneTombstones(removeTombstonesEarlierThan);

            if (ReferenceEquals(newGossip, localGossip))
                return;

            if (hasChanges && !_exitingTasksInProgress && newGossip.GetMember(_selfUniqueAddress).Status == MemberStatus.Exiting)
            {
                // Leader is moving itself from Leaving to Exiting.
                // ExitingCompleted will be received via CoordinatedShutdown to continue
                // the leaving process. Meanwhile the gossip state is not marked as seen.

                _exitingTasksInProgress = true;
                if (_coordShutdown.ShutdownReason == null)
                    _cluster.LogInfo("Exiting (leader), starting coordinated shutdown.");
                _selfExiting.TrySetResult(Done.Instance);
                _coordShutdown.Run(CoordinatedShutdown.ClusterLeavingReason.Instance);
            }

            UpdateLatestGossip(newGossip);

            if (hasChanges)
            {
                _exitingConfirmed = _exitingConfirmed.Except(removedExitingConfirmed);

                // log status changes
                foreach (var m in changedMembers)
                    _cluster.LogInfo("Leader is moving node [{0}] to [{1}]", m.Address, m.Status);

                //log the removal of unreachable nodes
                foreach (var m in removedUnreachable)
                {
                    var status = m.Status == MemberStatus.Exiting ? "exiting" : "unreachable";
                    _cluster.LogInfo("Leader is removing {0} node [{1}]", status, m.Address);
                }

                foreach (var m in removedExitingConfirmed)
                {
                    _cluster.LogInfo("Leader is removing confirmed Exiting node [{0}]", m.Address);
                }
            }

            PublishMembershipState();

            if (hasChanges)
                GossipExitingMembersToOldest(changedMembers.Where(i => i.Status == MemberStatus.Exiting).ToArray());

            return;

            bool IsJoiningUp(Member m) => m.Status is MemberStatus.Joining or MemberStatus.WeaklyUp && enoughMembers;
        }

        /// <summary>
        /// Gossip the Exiting change to the two oldest nodes for quick dissemination to potential Singleton nodes
        /// </summary>
        /// <param name="exitingMembers"></param>
        private void GossipExitingMembersToOldest(IReadOnlyCollection<Member> exitingMembers)
        {
            var targets = GossipTargetsForExitingMembers(LatestGossip, exitingMembers);
            if (targets != null && targets.Any())
            {
                if (_log.IsDebugEnabled)
                    _log.Debug(
                      "Cluster Node [{0}] - Gossip exiting members [{1}] to the two oldest (per role) [{2}] (singleton optimization).",
                      _selfUniqueAddress, string.Join(", ", exitingMembers), string.Join(", ", targets));

                foreach (var m in targets)
                    GossipTo(m.UniqueAddress);
            }
        }

        /// <summary>
        /// Reaps the unreachable members according to the failure detector's verdict.
        /// </summary>
        public void ReapUnreachableMembers()
        {
            if (!IsSingletonCluster)
            {
                // only scrutinize if we are a non-singleton cluster

                var localGossip = LatestGossip;
                var localOverview = localGossip.Overview;
                var localMembers = localGossip.Members;

                var newlyDetectedUnreachableMembers =
                    localMembers.Where(member => !(
                        member.UniqueAddress.Equals(_selfUniqueAddress) ||
                        localOverview.Reachability.Status(_selfUniqueAddress, member.UniqueAddress) == Reachability.ReachabilityStatus.Unreachable ||
                        localOverview.Reachability.Status(_selfUniqueAddress, member.UniqueAddress) == Reachability.ReachabilityStatus.Terminated ||
                        _cluster.FailureDetector.IsAvailable(member.Address))).ToImmutableSortedSet();

                var newlyDetectedReachableMembers = localOverview.Reachability.AllUnreachableFrom(_selfUniqueAddress)
                        .Where(node => !node.Equals(_selfUniqueAddress) && _cluster.FailureDetector.IsAvailable(node.Address))
                        .Select(localGossip.GetMember).ToImmutableHashSet();

                if (!newlyDetectedUnreachableMembers.IsEmpty || !newlyDetectedReachableMembers.IsEmpty)
                {
                    var newReachability1 = newlyDetectedUnreachableMembers.Aggregate(
                        localOverview.Reachability,
                        (reachability, m) => reachability.Unreachable(_selfUniqueAddress, m.UniqueAddress));

                    var newReachability2 = newlyDetectedReachableMembers.Aggregate(
                        newReachability1,
                        (reachability, m) => reachability.Reachable(_selfUniqueAddress, m.UniqueAddress));

                    if (!ReferenceEquals(newReachability2, localOverview.Reachability))
                    {
                        var newOverview = localOverview.Copy(reachability: newReachability2);
                        var newGossip = localGossip.Copy(overview: newOverview);

                        UpdateLatestGossip(newGossip);

                        var partitioned = newlyDetectedUnreachableMembers.Partition(m => m.Status == MemberStatus.Exiting);
                        var exiting = partitioned.Item1;
                        var nonExiting = partitioned.Item2;

                        if (!nonExiting.IsEmpty)
                            _log.Warning("Cluster Node [{0}] - Marking node(s) as UNREACHABLE [{1}]. Node roles [{2}]",
                                _cluster.SelfAddress, nonExiting.Select(m => m.ToString()).Aggregate((a, b) => a + ", " + b), string.Join(",", _cluster.SelfRoles));

                        if (!exiting.IsEmpty)
                            _cluster.LogInfo("Cluster Node [{0}] - Marking exiting node(s) as UNREACHABLE [{1}]. This is expected and they will be removed.",
                                _cluster.SelfAddress, exiting.Select(m => m.ToString()).Aggregate((a, b) => a + ", " + b));

                        if (!newlyDetectedReachableMembers.IsEmpty)
                            _cluster.LogInfo("Marking node(s) as REACHABLE [{0}]. Node roles [{1}]", newlyDetectedReachableMembers.Select(m => m.ToString()).Aggregate((a, b) => a + ", " + b), string.Join(",", _cluster.SelfRoles));

                        PublishMembershipState();
                    }
                }
            }
        }

        /// <summary>
        /// Selects one node at random from the supplied list.
        /// </summary>
        /// <param name="nodes">The candidate nodes.</param>
        /// <returns>A randomly selected node, or <c>null</c> if the list is empty.</returns>
        public UniqueAddress SelectRandomNode(ImmutableList<UniqueAddress> nodes)
        {
            if (nodes.IsEmpty) return null;
            return nodes[ThreadLocalRandom.Current.Next(nodes.Count)];
        }

        /// <summary>
        /// Returns <c>true</c> if this is a one node cluster. <c>false</c> otherwise.
        /// </summary>
        public bool IsSingletonCluster
        {
            get { return LatestGossip.IsSingletonCluster; }
        }

        public UniqueAddress SelfUniqueAddress1
        {
            get { return _selfUniqueAddress; }
        }

        /// <summary>
        /// needed for tests
        /// </summary>
        /// <param name="address">The address of the member to receive gossip.</param>
        public void SendGossipTo(Address address)
        {
            foreach (var m in LatestGossip.Members)
            {
                if (m.Address.Equals(address))
                    GossipTo(m.UniqueAddress);
            }
        }

        /// <summary>
        /// Gossips latest gossip to a node.
        /// </summary>
        /// <param name="node">The address of the node we want to send gossip to.</param>
        public void GossipTo(UniqueAddress node)
        {
            if (_membershipState.ValidNodeForGossip(node))
                ClusterCore(node.Address).Tell(new GossipEnvelope(_selfUniqueAddress, node, LatestGossip));
        }

        /// <summary>
        /// Sends the latest gossip to a valid member using the supplied destination reference.
        /// </summary>
        /// <param name="node">The unique address of the target member.</param>
        /// <param name="destination">The actor reference to which the gossip envelope is sent.</param>
        public void GossipTo(UniqueAddress node, IActorRef destination)
        {
            if (_membershipState.ValidNodeForGossip(node))
                destination.Tell(new GossipEnvelope(_selfUniqueAddress, node, LatestGossip));
        }

        /// <summary>
        /// Sends the local gossip version to a valid member using its cluster-core path.
        /// </summary>
        /// <param name="node">The unique address of the target member.</param>
        public void GossipStatusTo(UniqueAddress node)
        {
            if (_membershipState.ValidNodeForGossip(node))
                ClusterCore(node.Address).Tell(new GossipStatus(_selfUniqueAddress, LatestGossip.Version));
        }

        /// <summary>
        /// Sends the local gossip version to a valid member using the supplied destination reference.
        /// </summary>
        /// <param name="node">The unique address of the target member.</param>
        /// <param name="destination">The actor reference to which the gossip status is sent.</param>
        public void GossipStatusTo(UniqueAddress node, IActorRef destination)
        {
            if (_membershipState.ValidNodeForGossip(node))
                destination.Tell(new GossipStatus(_selfUniqueAddress, LatestGossip.Version));
        }

        /// <summary>
        /// The Exiting change is gossiped to the two oldest nodes for quick dissemination to potential Singleton nodes
        /// </summary>
        /// <param name="latestGossip"></param>
        /// <param name="exitingMembers"></param>
        /// <returns></returns>
        public static IReadOnlyCollection<Member> GossipTargetsForExitingMembers(Gossip latestGossip, IReadOnlyCollection<Member> exitingMembers)
        {
            if (exitingMembers.Count > 0)
            {
                var roles = exitingMembers.SelectMany(m => m.Roles);
                var membersSortedByAge = latestGossip.Members
                    .OrderBy(m => m, Member.AgeOrdering).ToImmutableHashSet();
                var targets = new HashSet<Member>();

                var t = membersSortedByAge.Take(2).ToArray(); // 2 oldest of all nodes
                targets.UnionWith(t);

                foreach (var role in roles)
                {
                    t = membersSortedByAge.Where(i => i.HasRole(role)).Take(2).ToArray(); // 2 oldest with the role
                    if (t.Length > 0)
                        targets.UnionWith(t);
                }

                return targets;
            }
            return null;
        }

        /// <summary>
        /// Updates the local gossip with the latest received from over the network.
        /// </summary>
        /// <remarks>
        /// Every change this node makes to the gossip goes through here, and every call increments this
        /// node's vector clock entry. Tombstone writes and tombstone pruning must keep using this path.
        /// A tombstone written or pruned without a clock bump would be invisible to the causal comparison
        /// in <see cref="ReceiveGossip"/>, so peers could not tell which side holds the newer removal set.
        /// Only the equal-clock and concurrent branches union tombstones now, so an unstamped write has
        /// nothing to fall back on: a peer that is causally ahead wins outright and the write is gone.
        /// </remarks>
        /// <param name="gossip">The new gossip to merge with our own.</param>
        public void UpdateLatestGossip(Gossip gossip)
        {
            // Updating the vclock version for the changes
            var versionedGossip = gossip.Increment(_vclockNode);

            Gossip PickLatest()
            {
                if (_exitingTasksInProgress)
                    return versionedGossip.ClearSeen();
                else
                {
                    // Nobody else has seen this gossip but us
                    var seenVersionedGossip = versionedGossip.OnlySeen(_selfUniqueAddress);

                    // Update the state with the new gossip
                    return seenVersionedGossip;
                }
            }

            // Don't mark gossip state as seen while exiting is in progress, e.g.
            // shutting down singleton actors. This delays removal of the member until
            // the exiting tasks have been completed.
            var newGossip = PickLatest();
            _membershipState = _membershipState.Copy(newGossip);
            AssertLatestGossip();
        }

        /// <summary>
        /// Asserts that the gossip is valid and only contains information for current members of the cluster.
        /// </summary>
        /// <exception cref="InvalidOperationException">Thrown if the VectorClock is corrupt and has not been pruned properly.</exception>
        public void AssertLatestGossip()
        {
            if (Cluster.IsAssertInvariantsEnabled && LatestGossip.Version.Versions.Count > LatestGossip.Members.Count)
            {
                throw new InvalidOperationException($"Too many vector clock entries in gossip state {LatestGossip}");
            }
        }

        /// <summary>
        /// Publishes gossip to other nodes in the cluster.
        /// </summary>
        public void PublishMembershipState()
        {
            if (_cluster.Settings.VerboseGossipReceivedLogging)
                _log.Debug("Cluster Node [{0}] - New gossip published [{1}]", _selfUniqueAddress, _membershipState.LatestGossip);

            _publisher.Tell(new InternalClusterAction.PublishChanges(_membershipState));
            if (_cluster.Settings.PublishStatsInterval == TimeSpan.Zero)
            {
                PublishInternalStats();
            }
        }

        /// <summary>
        /// Publishes the current gossip counters and vector-clock summary on the cluster event bus.
        /// </summary>
        public void PublishInternalStats()
        {
            var vclockStats = new VectorClockStats(LatestGossip.Version.Versions.Count,
                LatestGossip.Members.Count(m => LatestGossip.SeenByNode(m.UniqueAddress)));

            _publisher.Tell(new ClusterEvent.CurrentInternalStats(_gossipStats, vclockStats));
        }

        private readonly ILoggingAdapter _log = Context.GetLogger();
    }

    /// <summary>
    /// INTERNAL API
    ///
    /// Sends <see cref="InternalClusterAction.InitJoin"/> to all seed nodes (except itself) and expect
    /// <see cref="InternalClusterAction.InitJoinAck"/> reply back. The seed node that replied first
    /// will be used and joined to. <see cref="InternalClusterAction.InitJoinAck"/> replies received after
    /// the first one are ignored.
    ///
    /// Retries if no <see cref="InternalClusterAction.InitJoinAck"/> replies are received within the
    /// <see cref="ClusterSettings.SeedNodeTimeout"/>. When at least one reply has been received it stops itself after
    /// an idle <see cref="ClusterSettings.SeedNodeTimeout"/>.
    ///
    /// The seed nodes can be started in any order, but they will not be "active" until they have been
    /// able to join another seed node (seed1.)
    ///
    /// They will retry the join procedure.
    ///
    /// Possible scenarios:
    ///  1. seed2 started, but doesn't get any ack from seed1 or seed3
    ///  2. seed3 started, doesn't get any ack from seed1 or seed3 (seed2 doesn't reply)
    ///  3. seed1 is started and joins itself
    ///  4. seed2 retries the join procedure and gets an ack from seed1, and then joins to seed1
    ///  5. seed3 retries the join procedure and gets acks from seed2 first, and then joins to seed2
    /// </summary>
    internal sealed class JoinSeedNodeProcess : UntypedActor
    {
        private readonly ILoggingAdapter _log = Context.GetLogger();

        private readonly ImmutableList<Address> _seeds;
        private readonly ImmutableList<Address> _otherSeeds;
        private readonly Address _selfAddress;
        private int _attempts = 0;

        /// <summary>
        /// Creates a seed-node join process that probes the configured seed addresses.
        /// </summary>
        /// <param name="cluster">The cluster instance whose local address and join timeout are used.</param>
        /// <param name="seeds">The seed-node addresses to probe.</param>
        /// <exception cref="ArgumentException">
        /// This exception is thrown when either the list of specified <paramref name="seeds"/> is empty
        /// or the first listed seed is a reference to the <see cref="IActorContext.System">IUntypedActorContext.System</see>'s address.
        /// </exception>
        public JoinSeedNodeProcess(Cluster cluster, ImmutableList<Address> seeds)
        {
            _selfAddress = cluster.SelfAddress;
            _seeds = seeds;
            _otherSeeds = _seeds.Remove(_selfAddress);
            if (seeds.IsEmpty || seeds.Head() == _selfAddress)
                throw new ArgumentException("Join seed node should not be done");
            Context.SetReceiveTimeout(cluster.Settings.SeedNodeTimeout);
        }

        /// <summary>
        /// Starts the first round of seed-node probes.
        /// </summary>
        protected override void PreStart()
        {
            Self.Tell(new InternalClusterAction.JoinSeenNode());
        }

        /// <summary>
        /// Handles probe start messages, seed acknowledgements, rejections, and receive timeouts.
        /// </summary>
        /// <param name="message">The seed-join protocol message or receive-timeout notification.</param>
        protected override void OnReceive(object message)
        {
            switch (message)
            {
                case InternalClusterAction.JoinSeenNode _:
                    {
                        //send InitJoin to all seed nodes (except myself)
                        foreach (var path in _otherSeeds
                            .Select(y => Context.ActorSelection(Context.Parent.Path.ToStringWithAddress(y))))
                        {
                            path.Tell(new InternalClusterAction.InitJoin());
                        }
                        _attempts++;
                        break;
                    }
                case InternalClusterAction.InitJoinAck initJoinAck:
                    //first InitJoinAck reply
                    Context.Parent.Tell(new ClusterUserAction.JoinTo(initJoinAck.Address));
                    Context.Become(Done);
                    break;
                case InternalClusterAction.InitJoinNack _:
                    break; //that seed was uninitialized
                case ReceiveTimeout _:
                    {
                        if (_attempts >= 2)
                            _log.Warning(
                                "Couldn't join seed nodes after [{0}] attempts, will try again. seed-nodes=[{1}]",
                                _attempts, string.Join(",", _seeds.Where(x => !x.Equals(_selfAddress))));
                        //no InitJoinAck received - try again
                        Self.Tell(new InternalClusterAction.JoinSeenNode());
                        break;
                    }
                default:
                    Unhandled(message);
                    break;
            }
        }

        private void Done(object message)
        {
            switch (message)
            {
                case InternalClusterAction.InitJoinAck _:
                    //already received one, skip the rest
                    break;
                case ReceiveTimeout _:
                    Context.Stop(Self);
                    break;
            }
        }
    }

    /// <summary>
    /// INTERNAL API
    ///
    /// Used only for the first seed node.
    /// Sends <see cref="InternalClusterAction.InitJoin"/> to all seed nodes except itself.
    /// If other seed nodes are not part of the cluster yet they will reply with
    /// <see cref="InternalClusterAction.InitJoinNack"/> or not respond at all and then the
    /// first seed node will join itself to initialize the new cluster. When the first seed
    /// node is restarted, and some other seed node is part of the cluster it will reply with
    /// <see cref="InternalClusterAction.InitJoinAck"/> and then the first seed node will
    /// join that other seed node to join the existing cluster.
    /// </summary>
    internal sealed class FirstSeedNodeProcess : UntypedActor
    {
        private readonly ILoggingAdapter _log = Context.GetLogger();

        private readonly ImmutableList<Address> _seeds;
        private ImmutableList<Address> _remainingSeeds;
        private readonly Address _selfAddress;
        private readonly Cluster _cluster;
        private readonly Deadline _timeout;
        private readonly ICancelable _retryTaskToken;

        /// <summary>
        /// Launches a new instance of the "first seed node" joining process.
        /// </summary>
        /// <param name="cluster">The cluster instance whose address, scheduler, and seed-node timeout are used.</param>
        /// <param name="seeds">The set of seed nodes to join.</param>
        /// <exception cref="ArgumentException">
        /// This exception is thrown when either the number of specified <paramref name="seeds"/> is less than or equal to 1
        /// or the first listed seed is a reference to the <see cref="IActorContext.System">IUntypedActorContext.System</see>'s address.
        /// </exception>
        public FirstSeedNodeProcess(Cluster cluster, ImmutableList<Address> seeds)
        {
            _cluster = cluster;
            _selfAddress = _cluster.SelfAddress;

            if (seeds.Count <= 1 || seeds.Head() != _selfAddress)
                throw new ArgumentException("Join seed node should not be done");

            _seeds = seeds;
            _remainingSeeds = seeds.Remove(_selfAddress);
            _timeout = Deadline.Now + _cluster.Settings.SeedNodeTimeout;
            _retryTaskToken = Context.System.Scheduler.ScheduleTellRepeatedlyCancelable(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), Self, new InternalClusterAction.JoinSeenNode(), Self);
            Self.Tell(new InternalClusterAction.JoinSeenNode());
        }

        protected override void PostStop()
        {
            _retryTaskToken.Cancel();
        }

        protected override void OnReceive(object message)
        {
            switch (message)
            {
                case InternalClusterAction.JoinSeenNode _ when _timeout.HasTimeLeft:
                    {
                        // send InitJoin to remaining seed nodes (except myself)
                        foreach (var seed in _remainingSeeds.Select(
                            x => Context.ActorSelection(Context.Parent.Path.ToStringWithAddress(x))))
                            seed.Tell(new InternalClusterAction.InitJoin());
                        break;
                    }
                case InternalClusterAction.JoinSeenNode _:
                    {
                        if (_log.IsDebugEnabled)
                        {
                            _log.Debug("Couldn't join other seed nodes, will join myself. seed-nodes=[{0}]", string.Join(",", _seeds));
                        }
                        // no InitJoinAck received, initialize new cluster by joining myself
                        Context.Parent.Tell(new ClusterUserAction.JoinTo(_selfAddress));
                        Context.Stop(Self);
                        break;
                    }
                case InternalClusterAction.InitJoinAck initJoinAck:
                    _log.Info("Received InitJoinAck message from [{0}] to [{1}]", initJoinAck.Address, _selfAddress);
                    // first InitJoinAck reply, join existing cluster
                    Context.Parent.Tell(new ClusterUserAction.JoinTo(initJoinAck.Address));
                    Context.Stop(Self);
                    break;
                case InternalClusterAction.InitJoinNack initJoinNack:
                    {
                        _log.Info("Received InitJoinNack message from [{0}] to [{1}]", initJoinNack.Address, _selfAddress);
                        _remainingSeeds = _remainingSeeds.Remove(initJoinNack.Address);
                        if (_remainingSeeds.IsEmpty)
                        {
                            // initialize new cluster by joining myself when nacks from all other seed nodes
                            Context.Parent.Tell(new ClusterUserAction.JoinTo(_selfAddress));
                            Context.Stop(Self);
                        }

                        break;
                    }
                default:
                    Unhandled(message);
                    break;
            }
        }
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    internal sealed class GossipStats
    {
        /// <summary>
        /// Total number of gossip messages received and classified by the cluster core daemon.
        /// </summary>
        public readonly long ReceivedGossipCount;
        /// <summary>
        /// Number of received gossip messages that caused a merge.
        /// </summary>
        public readonly long MergeCount;
        /// <summary>
        /// Number of received gossip messages with the same version as local gossip.
        /// </summary>
        public readonly long SameCount;
        /// <summary>
        /// Number of received gossip messages with a newer version than local gossip.
        /// </summary>
        public readonly long NewerCount;
        /// <summary>
        /// Number of received gossip messages with an older version than local gossip.
        /// </summary>
        public readonly long OlderCount;

        /// <summary>
        /// Creates gossip counters with the specified initial values.
        /// </summary>
        /// <param name="receivedGossipCount">The total number of received gossip messages.</param>
        /// <param name="mergeCount">The number of messages that caused a merge.</param>
        /// <param name="sameCount">The number of messages with the same version.</param>
        /// <param name="newerCount">The number of messages with a newer version.</param>
        /// <param name="olderCount">The number of messages with an older version.</param>
        public GossipStats(long receivedGossipCount = 0L,
            long mergeCount = 0L,
            long sameCount = 0L,
            long newerCount = 0L, long olderCount = 0L)
        {
            ReceivedGossipCount = receivedGossipCount;
            MergeCount = mergeCount;
            SameCount = sameCount;
            NewerCount = newerCount;
            OlderCount = olderCount;
        }

        /// <summary>
        /// Returns a copy with the merge and total-received counters incremented.
        /// </summary>
        /// <returns>A copy with both counters increased by one.</returns>
        public GossipStats IncrementMergeCount()
        {
            return Copy(mergeCount: MergeCount + 1, receivedGossipCount: ReceivedGossipCount + 1);
        }

        /// <summary>
        /// Returns a copy with the same-version and total-received counters incremented.
        /// </summary>
        /// <returns>A copy with both counters increased by one.</returns>
        public GossipStats IncrementSameCount()
        {
            return Copy(sameCount: SameCount + 1, receivedGossipCount: ReceivedGossipCount + 1);
        }

        /// <summary>
        /// Returns a copy with the newer-version and total-received counters incremented.
        /// </summary>
        /// <returns>A copy with both counters increased by one.</returns>
        public GossipStats IncrementNewerCount()
        {
            return Copy(newerCount: NewerCount + 1, receivedGossipCount: ReceivedGossipCount + 1);
        }

        /// <summary>
        /// Returns a copy with the older-version and total-received counters incremented.
        /// </summary>
        /// <returns>A copy with both counters increased by one.</returns>
        public GossipStats IncrementOlderCount()
        {
            return Copy(olderCount: OlderCount + 1, receivedGossipCount: ReceivedGossipCount + 1);
        }

        /// <summary>
        /// Creates a copy, replacing the counters supplied by non-null arguments.
        /// </summary>
        /// <param name="receivedGossipCount">The replacement total-received count, or <c>null</c> to retain the current count.</param>
        /// <param name="mergeCount">The replacement merge count, or <c>null</c> to retain the current count.</param>
        /// <param name="sameCount">The replacement same-version count, or <c>null</c> to retain the current count.</param>
        /// <param name="newerCount">The replacement newer-version count, or <c>null</c> to retain the current count.</param>
        /// <param name="olderCount">The replacement older-version count, or <c>null</c> to retain the current count.</param>
        /// <returns>A copy with specified values replaced and omitted values retained.</returns>
        public GossipStats Copy(long? receivedGossipCount = null,
            long? mergeCount = null,
            long? sameCount = null,
            long? newerCount = null, long? olderCount = null)
        {
            return new GossipStats(receivedGossipCount ?? ReceivedGossipCount,
                mergeCount ?? MergeCount,
                sameCount ?? SameCount,
                newerCount ?? NewerCount,
                olderCount ?? OlderCount);
        }

        #region Operator overloads

        /// <summary>
        /// Combines two statistics together to create new statistics.
        /// </summary>
        /// <param name="a">The first set of statistics to combine.</param>
        /// <param name="b">The second statistics to combine.</param>
        /// <returns>A new <see cref="GossipStats"/> that is a combination of the two specified statistics.</returns>
        public static GossipStats operator +(GossipStats a, GossipStats b)
        {
            return new GossipStats(a.ReceivedGossipCount + b.ReceivedGossipCount,
                a.MergeCount + b.MergeCount,
                a.SameCount + b.SameCount,
                a.NewerCount + b.NewerCount,
                a.OlderCount + b.OlderCount);
        }

        /// <summary>
        /// Decrements the first set of statistics, <paramref name="a"/>, using the second set of statistics, <paramref name="b"/>.
        /// </summary>
        /// <param name="a">The set of statistics to decrement.</param>
        /// <param name="b">The set of statistics used to decrement.</param>
        /// <returns>A new <see cref="GossipStats"/> that is calculated by decrementing <paramref name="a"/> by <paramref name="b"/>.</returns>
        public static GossipStats operator -(GossipStats a, GossipStats b)
        {
            return new GossipStats(a.ReceivedGossipCount - b.ReceivedGossipCount,
                a.MergeCount - b.MergeCount,
                a.SameCount - b.SameCount,
                a.NewerCount - b.NewerCount,
                a.OlderCount - b.OlderCount);
        }

        #endregion
    }

    /// <summary>
    /// INTERNAL API
    ///
    /// The supplied callback will be run once when the current cluster member has the same status.
    /// </summary>
    internal class OnMemberStatusChangedListener : ReceiveActor
    {
        private readonly Action _callback;
        private readonly MemberStatus _status;
        private readonly ILoggingAdapter _log = Context.GetLogger();
        private readonly Cluster _cluster;

        private Type To
        {
            get
            {
                switch (_status)
                {
                    case MemberStatus.Up:
                        return typeof(ClusterEvent.MemberUp);
                    case MemberStatus.Removed:
                        return typeof(ClusterEvent.MemberRemoved);
                    default:
                        throw new ArgumentException($"Expected Up or Removed in OnMemberStatusChangedListener, got [{_status}]");
                }
            }
        }

        /// <summary>
        /// Calls a callback once the local member reaches the requested Up or Removed status.
        /// </summary>
        /// <param name="cluster">The cluster whose local member status is observed.</param>
        /// <param name="callback">The action invoked when the target status is observed.</param>
        /// <param name="targetStatus">The member status that triggers the callback.</param>
        /// <exception cref="ArgumentException">
        /// This exception is thrown when the specified <paramref name="targetStatus"/> is invalid.
        /// Acceptable values are: <see cref="MemberStatus.Up"/> | <see cref="MemberStatus.Removed"/>.
        /// </exception>
        public OnMemberStatusChangedListener(Cluster cluster, Action callback, MemberStatus targetStatus)
        {
            _cluster = cluster;
            _callback = callback;
            _status = targetStatus;

            Receive<ClusterEvent.CurrentClusterState>(state =>
            {
                if (state.Members.Any(IsTriggered))
                    Done();
            });

            Receive<ClusterEvent.MemberUp>(up =>
            {
                if (IsTriggered(up.Member))
                    Done();
            });

            Receive<ClusterEvent.MemberRemoved>(removed =>
            {
                if (IsTriggered(removed.Member))
                    Done();
            });
        }

        /// <inheritdoc cref="ActorBase.PreStart"/>
        /// <exception cref="ArgumentException">
        /// This exception is thrown when the current status neither <see cref="MemberStatus.Up"/> or <see cref="MemberStatus.Removed"/>.
        /// </exception>
        protected override void PreStart()
        {
            _cluster.Subscribe(Self, To);
        }

        /// <inheritdoc cref="ActorBase.PostStop"/>
        protected override void PostStop()
        {
            // execute MemberRemoved hooks if we are shutting down
            if (_status == MemberStatus.Removed)
                Done();
            _cluster.Unsubscribe(Self);
        }

        private void Done()
        {
            try
            {
                _callback.Invoke();
            }
            catch (Exception ex)
            {
                _log.Error(ex, "[{0}] callback failed with [{1}]", To.Name, ex.Message);
            }
            finally
            {
                Context.Stop(Self);
            }
        }

        private bool IsTriggered(Member m)
        {
            return m.UniqueAddress == _cluster.SelfUniqueAddress && m.Status == _status;
        }
    }

    /// <summary>
    /// Snapshot of vector-clock size and the number of cluster members that have seen the latest gossip version.
    /// </summary>
    internal sealed class VectorClockStats
    {
        /// <summary>
        /// Creates a vector-clock statistics snapshot.
        /// </summary>
        /// <param name="versionSize">The number of node entries in the vector clock.</param>
        /// <param name="seenLatest">The number of current members that have seen the latest gossip version.</param>
        public VectorClockStats(int versionSize = 0, int seenLatest = 0)
        {
            VersionSize = versionSize;
            SeenLatest = seenLatest;
        }

        /// <summary>
        /// The number of node entries in the vector clock.
        /// </summary>
        public int VersionSize { get; }
        /// <summary>
        /// The number of current members that have seen the latest gossip version.
        /// </summary>
        public int SeenLatest { get; }

        /// <inheritdoc/>
        public override bool Equals(object obj)
        {
            var other = obj as VectorClockStats;
            if (other == null) return false;
            return VersionSize == other.VersionSize &&
                   SeenLatest == other.SeenLatest;
        }

        /// <inheritdoc/>
        public override int GetHashCode()
        {
            unchecked
            {
                return (VersionSize * 397) ^ SeenLatest;
            }
        }
    }
}
