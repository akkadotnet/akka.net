//-----------------------------------------------------------------------
// <copyright file="ClusterEvent.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection;
using Akka.Actor;
using Akka.Dispatch;
using Akka.Event;
using Akka.Util.Internal;
using Newtonsoft.Json;

namespace Akka.Cluster
{
    /// <summary>
    /// Domain events published to the event bus.
    /// Subscribe with:
    /// <code>
    /// var cluster = new Cluster(system);
    /// cluster.Subscribe(actorRef, typeof(IClusterDomainEvent));
    /// </code>
    /// </summary>
    public class ClusterEvent
    {
        /// <summary>
        /// The mode for getting the current state of the cluster upon first subscribing.
        /// </summary>
        public enum SubscriptionInitialStateMode
        {
            /// <summary>
            /// When using this subscription mode a snapshot of
            /// <see cref="CurrentClusterState"/> will be sent to the
            /// subscriber as the first message.
            /// </summary>
            InitialStateAsSnapshot,
            /// <summary>
            /// When using this subscription mode the events corresponding
            /// to the current state will be sent to the subscriber to mimic what you would
            /// have seen if you were listening to the events when they occurred in the past.
            /// </summary>
            InitialStateAsEvents
        }

        /// <summary>
        /// Get the initial state as a <see cref="CurrentClusterState"/> message.
        /// </summary>
        public static readonly SubscriptionInitialStateMode InitialStateAsSnapshot =
            SubscriptionInitialStateMode.InitialStateAsSnapshot;

        /// <summary>
        /// Get the current state of the cluster played back as a series of <see cref="IMemberEvent"/>
        /// and <see cref="IReachabilityEvent"/> messages.
        /// </summary>
        public static readonly SubscriptionInitialStateMode InitialStateAsEvents =
            SubscriptionInitialStateMode.InitialStateAsEvents;

        /// <summary>
        /// Marker interface for cluster domain events
        /// </summary>
        public interface IClusterDomainEvent : IDeadLetterSuppression, INoSerializationVerificationNeeded { }

        /// <summary>
        /// A snapshot of the current state of the <see cref="Cluster"/>
        /// </summary>
        public sealed class CurrentClusterState : INoSerializationVerificationNeeded
        {
            private readonly ImmutableSortedSet<Member> _members;
            private readonly ImmutableHashSet<Member> _unreachable;
            private readonly ImmutableHashSet<Address> _seenBy;
            private readonly Address _leader;
            private readonly ImmutableDictionary<string, Address> _roleLeaderMap;

            /// <summary>
            /// Creates a new instance of the current cluster state.
            /// </summary>
            public CurrentClusterState() : this(
                ImmutableSortedSet<Member>.Empty,
                ImmutableHashSet<Member>.Empty,
                ImmutableHashSet<Address>.Empty,
                null,
                ImmutableDictionary<string, Address>.Empty)
            { }

            /// <summary>
            /// Creates a new instance of the current cluster state.
            /// </summary>
            /// <param name="members">The current members of the cluster.</param>
            /// <param name="unreachable">The unreachable members of the cluster.</param>
            /// <param name="seenBy">The set of nodes who have seen us.</param>
            /// <param name="leader">The leader of the cluster.</param>
            /// <param name="roleLeaderMap">The list of role leaders.</param>
            public CurrentClusterState(
                ImmutableSortedSet<Member> members,
                ImmutableHashSet<Member> unreachable,
                ImmutableHashSet<Address> seenBy,
                Address leader,
                ImmutableDictionary<string, Address> roleLeaderMap)
            {
                _members = members;
                _unreachable = unreachable;
                _seenBy = seenBy;
                _leader = leader;
                _roleLeaderMap = roleLeaderMap;
            }

            /// <summary>
            /// Get current member list
            /// </summary>
            public ImmutableSortedSet<Member> Members
            {
                get { return _members; }
            }

            /// <summary>
            /// Get current unreachable set
            /// </summary>
            public ImmutableHashSet<Member> Unreachable
            {
                get { return _unreachable; }
            }

            /// <summary>
            /// Get current "seen-by" set
            /// </summary>
            public ImmutableHashSet<Address> SeenBy
            {
                get { return _seenBy; }
            }

            /// <summary>
            /// Get address of current leader, or null if noe
            /// </summary>
            public Address Leader
            {
                get { return _leader; }
            }

            /// <summary>
            /// All node roles in the cluster
            /// </summary>
            public ImmutableHashSet<string> AllRoles
            {
                get { return _roleLeaderMap.Keys.ToImmutableHashSet(); }
            }

            /// <summary>
            /// Needed internally inside the <see cref="ClusterReadView"/>
            /// </summary>
            internal ImmutableDictionary<string, Address> RoleLeaderMap
            {
                get { return _roleLeaderMap; }
            }

            /// <summary>
            /// Get address of current leader, if any, within the role set
            /// </summary>
            /// <param name="role">The role we wish to check.</param>
            /// <returns>The address of the node who is the real leader, if any. Otherwise <c>null</c>.</returns>
            public Address RoleLeader(string role)
            {
                return _roleLeaderMap.GetOrElse(role, null);
            }

            /// <summary>
            /// return `true` if more than one `Version` among the members, which
            /// indicates that a rolling update is in progress
            /// </summary>
            public bool HasMoreThanOneAppVersion
            {
                get
                {
                    if (Members.IsEmpty)
                        return false;
                    else
                    {
                        var v = Members.Head().AppVersion;
                        return Members.Any(i => i.AppVersion != v);
                    }
                }
            }

            internal bool IsMemberUp(Address address) =>
                Members.Any(m => m.Address.Equals(address) && m.Status == MemberStatus.Up);

            /// <summary>
            /// Creates a deep copy of the <see cref="CurrentClusterState"/> and optionally allows you
            /// to specify different values for the outgoing objects
            /// </summary>
            /// <param name="members">Replacement member set, or <c>null</c> to retain the current set.</param>
            /// <param name="unreachable">Replacement unreachable-member set, or <c>null</c> to retain the current set.</param>
            /// <param name="seenBy">Replacement set of nodes that have seen the gossip version, or <c>null</c> to retain it.</param>
            /// <param name="leader">Replacement leader address, or <c>null</c> to retain the current leader.</param>
            /// <param name="roleLeaderMap">Replacement role-to-leader map, or <c>null</c> to retain the current map.</param>
            /// <returns>A new state containing the supplied values and retained values for omitted arguments.</returns>
            public CurrentClusterState Copy(
                ImmutableSortedSet<Member> members = null,
                ImmutableHashSet<Member> unreachable = null,
                ImmutableHashSet<Address> seenBy = null,
                Address leader = null,
                ImmutableDictionary<string, Address> roleLeaderMap = null)
            {
                return new CurrentClusterState(
                    members ?? _members,
                    unreachable ?? _unreachable,
                    seenBy ?? _seenBy,
                    leader ?? (_leader != null ? (Address)_leader.Clone() : null),
                    roleLeaderMap ?? _roleLeaderMap);
            }
        }

        /// <summary>
        /// This interface marks a given class as a membership event.
        /// The event is published when the state change is first seen on a node.
        /// The state change was performed by the leader when there was
        /// convergence on the leader node, i.e. all members had seen previous
        /// state.
        /// </summary>
        public interface IMemberEvent : IClusterDomainEvent
        {
            /// <summary>
            /// The node where the event occurred.
            /// </summary>
            Member Member { get; }
        }

        /// <summary>
        /// This class provides base functionality for defining state change events for cluster member nodes.
        /// </summary>
        public abstract class MemberStatusChange : IMemberEvent
        {
            /// <summary>
            /// The member whose status changed.
            /// </summary>
            protected readonly Member _member;

            /// <summary>
            /// Initializes a new instance of the <see cref="MemberStatusChange"/> class.
            /// </summary>
            /// <param name="member">The node that changed state.</param>
            /// <param name="validStatus">The state that the node changed towards.</param>
            /// <exception cref="ArgumentException">
            /// This exception is thrown if the node's current status doesn't match the given status, <paramref name="validStatus"/>.
            /// </exception>
            protected MemberStatusChange(Member member, MemberStatus validStatus)
            {
                if (member.Status != validStatus)
                    throw new ArgumentException($"Expected {validStatus} state, got: {member}");
                _member = member;
            }

            /// <summary>
            /// The cluster member node that changed status.
            /// </summary>
            public Member Member
            {
                get { return _member; }
            }

            
            public override bool Equals(object obj)
            {
                var other = obj as MemberStatusChange;
                if (other == null) return false;
                return _member.Equals(other._member);
            }

           
            public override int GetHashCode()
            {
                unchecked
                {
                    var hash = 17;
                    hash = hash * 23 + _member.GetHashCode();
                    return hash;
                }
            }

           
            public override string ToString()
            {
                return $"{GetType()}(Member={Member})";
            }
        }

        /// <summary>
        /// This class represents a <see cref="MemberStatusChange"/> event where the
        /// cluster node changed its status to <see cref="MemberStatus.Joining"/>.
        /// </summary>
        public sealed class MemberJoined : MemberStatusChange
        {
            /// <summary>
            /// Initializes a new instance of the <see cref="MemberJoined"/> class.
            /// </summary>
            /// <param name="member">The node that changed state.</param>
            public MemberJoined(Member member)
                : base(member, MemberStatus.Joining) { }
        }

        /// <summary>
        /// This class represents a <see cref="MemberStatusChange"/> event where the
        /// cluster node changed its status to <see cref="MemberStatus.Up"/>.
        /// </summary>
        public sealed class MemberUp : MemberStatusChange
        {
            /// <summary>
            /// Initializes a new instance of the <see cref="MemberUp"/> class.
            /// </summary>
            /// <param name="member">The node that changed state.</param>
            public MemberUp(Member member)
                : base(member, MemberStatus.Up) { }
        }

        /// <summary>
        /// Member status changed to WeaklyUp.
        /// A joining member can be moved to <see cref="MemberStatus.WeaklyUp"/> if convergence
        /// cannot be reached, i.e. there are unreachable nodes.
        /// It will be moved to <see cref="MemberStatus.Up"/> when convergence is reached.
        /// </summary>
        public sealed class MemberWeaklyUp : MemberStatusChange
        {
            /// <summary>
            /// Initializes a new instance of the <see cref="MemberWeaklyUp"/> class.
            /// </summary>
            /// <param name="member">The node that changed state.</param>
            public MemberWeaklyUp(Member member)
                : base(member, MemberStatus.WeaklyUp) { }
        }

        /// <summary>
        /// This class represents a <see cref="MemberStatusChange"/> event where the
        /// cluster node changed its status to <see cref="MemberStatus.Leaving"/>.
        /// </summary>
        public sealed class MemberLeft : MemberStatusChange
        {
            /// <summary>
            /// Initializes a new instance of the <see cref="MemberJoined"/> class.
            /// </summary>
            /// <param name="member">The node that changed state.</param>
            public MemberLeft(Member member)
                : base(member, MemberStatus.Leaving) { }
        }

        /// <summary>
        /// This class represents a <see cref="MemberStatusChange"/> event where the
        /// cluster node changed its status to <see cref="MemberStatus.Exiting"/>.
        /// The node is removed when all members have seen the <see cref="MemberStatus.Exiting"/> status.
        /// </summary>
        public sealed class MemberExited : MemberStatusChange
        {
            /// <summary>
            /// Initializes a new instance of the <see cref="MemberJoined"/> class.
            /// </summary>
            /// <param name="member">The node that changed state.</param>
            public MemberExited(Member member)
                : base(member, MemberStatus.Exiting)
            {
            }
        }

        /// <summary>
        /// Member status changed to `MemberStatus.Down` and will be removed
        /// when all members have seen the `Down` status.
        /// </summary>
        public sealed class MemberDowned : MemberStatusChange
        {
            /// <summary>
            /// Initializes a new instance of the <see cref="MemberJoined"/> class.
            /// </summary>
            /// <param name="member">The node that changed state.</param>
            public MemberDowned(Member member)
                : base(member, MemberStatus.Down)
            {
            }
        }

        /// <summary>
        /// <para>
        /// This class represents a <see cref="MemberStatusChange"/> event where the
        /// cluster node changed its status to <see cref="MemberStatus.Removed"/>.
        /// </para>
        /// <para>
        /// When <see cref="MemberRemoved.PreviousStatus"/> is <see cref="MemberStatus.Down"/>
        /// the node was removed after being detected as unreachable and downed.
        /// </para>
        /// <para>
        /// When <see cref="MemberRemoved.PreviousStatus"/> is <see cref="MemberStatus.Exiting"/>
        /// the node was removed after graceful leaving and exiting.
        /// </para>
        /// </summary>
        public sealed class MemberRemoved : MemberStatusChange
        {
            /// <summary>
            /// The status of the node before the state change event.
            /// </summary>
            public MemberStatus PreviousStatus { get; }

            /// <summary>
            /// Initializes a new instance of the <see cref="MemberRemoved"/> class.
            /// </summary>
            /// <param name="member">The node that changed state.</param>
            /// <param name="previousStatus">The state that the node changed from.</param>
            /// <exception cref="ArgumentException">
            /// This exception is thrown if the node's current status doesn't match the <see cref="MemberStatus.Removed"/> status.
            /// </exception>
            public MemberRemoved(Member member, MemberStatus previousStatus)
                : base(member, MemberStatus.Removed)
            {
                if (member.Status != MemberStatus.Removed)
                    throw new ArgumentException($"Expected Removed status, got {member}");
                PreviousStatus = previousStatus;
            }

            /// <inheritdoc/>
            public override bool Equals(object obj)
            {
                if (obj is not MemberRemoved other) return false;
                return _member.Equals(other._member) && PreviousStatus == other.PreviousStatus;
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                unchecked
                {
                    var hash = 17;
                    hash = hash * +base.GetHashCode();
                    hash = hash * 23 + PreviousStatus.GetHashCode();
                    return hash;
                }
            }
        }

        /// <summary>
        /// Leader of the cluster members changed. Published when the state change
        /// is first seen on a node.
        /// </summary>
        public sealed class LeaderChanged : IClusterDomainEvent
        {
            private readonly Address _leader;

            /// <summary>
            /// Creates an event for the new cluster leader, if one is present.
            /// </summary>
            /// <param name="leader">The new leader address, or <c>null</c> when there is no leader.</param>
            public LeaderChanged(Address leader)
            {
                _leader = leader;
            }

            /// <summary>
            /// Address of current leader, or null if none
            /// </summary>
            public Address Leader
            {
                get { return _leader; }
            }

           
            public override bool Equals(object obj)
            {
                var other = obj as LeaderChanged;
                if (other == null) return false;
                return (_leader == null && other._leader == null) || (_leader != null && _leader.Equals(other._leader));
            }

           
            public override int GetHashCode()
            {
                unchecked
                {
                    var hash = 17;
                    hash = hash * 23 + (_leader == null ? 0 : _leader.GetHashCode());
                    return hash;
                }
            }

           
            public override string ToString()
            {
                return $"LeaderChanged(NewLeader={Leader})";
            }
        }

        /// <summary>
        /// First member (leader) of the members within a role set changed.
        /// Published when the state change is first seen on a node.
        /// </summary>
        public sealed class RoleLeaderChanged : IClusterDomainEvent
        {
            private readonly Address _leader;
            private readonly string _role;

            /// <summary>
            /// Creates an event for a role's new leader, if one is present.
            /// </summary>
            /// <param name="role">The role whose leader changed.</param>
            /// <param name="leader">The new leader address, or <c>null</c> when there is no leader for the role.</param>
            public RoleLeaderChanged(string role, Address leader)
            {
                _role = role;
                _leader = leader;
            }

            /// <summary>
            /// Address of current leader, or null if none
            /// </summary>
            public Address Leader
            {
                get { return _leader; }
            }

            /// <summary>
            /// The role for which the leader changed.
            /// </summary>
            public string Role
            {
                get { return _role; }
            }

           
            public override int GetHashCode()
            {
                unchecked
                {
                    var hash = 17;
                    hash = hash * 23 + _role.GetHashCode();
                    hash = hash * 23 + (_leader == null ? 0 : _leader.GetHashCode());
                    return hash;
                }
            }

           
            public override bool Equals(object obj)
            {
                var other = obj as RoleLeaderChanged;
                if (other == null) return false;
                return _role.Equals(other._role)
                    && ((_leader == null && other._leader == null) || (_leader != null && _leader.Equals(other._leader)));
            }

           
            public override string ToString()
            {
                return $"RoleLeaderChanged(Leader={Leader}, Role={Role})";
            }
        }

        /// <summary>
        /// Indicates that the <see cref="Cluster"/> plugin is shutting down.
        /// </summary>
        public sealed class ClusterShuttingDown : IClusterDomainEvent, IDeadLetterSuppression
        {
            private ClusterShuttingDown()
            {
            }

            /// <summary>
            /// Singleton instance.
            /// </summary>
            public static readonly IClusterDomainEvent Instance = new ClusterShuttingDown();

           
            public override string ToString()
            {
                return "ClusterShuttingDown";
            }
        }

        /// <summary>
        /// A marker interface to facilitate the subscription of
        /// both <see cref="Akka.Cluster.ClusterEvent.UnreachableMember"/> and <see cref="Akka.Cluster.ClusterEvent.ReachableMember"/>.
        /// </summary>
        public interface IReachabilityEvent : IClusterDomainEvent
        {
        }

        /// <summary>
        /// Base event carrying a member whose reachability state changed.
        /// </summary>
        public abstract class ReachabilityEvent : IReachabilityEvent
        {
            private readonly Member _member;

            /// <summary>
            /// Creates a reachability event for the specified member.
            /// </summary>
            /// <param name="member">The member whose reachability changed.</param>
            protected ReachabilityEvent(Member member)
            {
                _member = member;
            }

            /// <summary>
            /// The member whose reachability changed.
            /// </summary>
            public Member Member
            {
                get { return _member; }
            }

           
            public override bool Equals(object obj)
            {
                var other = obj as ReachabilityEvent;
                if (other == null) return false;
                return _member.Equals(other._member);
            }

           
            public override int GetHashCode()
            {
                unchecked
                {
                    var hash = 17;
                    hash = hash * 23 + _member.GetHashCode();
                    return hash;
                }
            }

           
            public override string ToString()
            {
                return $"{GetType()}(Member={Member})";
            }
        }

        /// <summary>
        /// A member is considered as unreachable by the failure detector.
        /// </summary>
        public sealed class UnreachableMember : ReachabilityEvent
        {
            /// <summary>
            /// Creates an event indicating that the member is unreachable.
            /// </summary>
            /// <param name="member">The member detected as unreachable.</param>
            public UnreachableMember(Member member)
                : base(member)
            {
            }
        }

        /// <summary>
        /// A member is considered as reachable by the failure detector
        /// after having been unreachable.
        /// <see cref="Akka.Cluster.ClusterEvent.UnreachableMember"/>
        /// </summary>
        public sealed class ReachableMember : ReachabilityEvent
        {
            /// <summary>
            /// Creates an event indicating that a previously unreachable member is reachable again.
            /// </summary>
            /// <param name="member">The member detected as reachable again.</param>
            public ReachableMember(Member member)
                : base(member)
            {
            }
        }

        /// <summary>
        /// The nodes that have seen current version of the Gossip.
        /// </summary>
        internal sealed class SeenChanged : IClusterDomainEvent
        {
            private readonly bool _convergence;
            private readonly ImmutableHashSet<Address> _seenBy;

            /// <summary>
            /// Creates an internal event describing gossip convergence and the nodes that have seen this version.
            /// </summary>
            /// <param name="convergence">Whether the cluster has converged on the current gossip version.</param>
            /// <param name="seenBy">The nodes that have seen this gossip version.</param>
            public SeenChanged(bool convergence, ImmutableHashSet<Address> seenBy)
            {
                _convergence = convergence;
                _seenBy = seenBy;
            }

            /// <summary>
            /// Whether the cluster has converged on the current gossip version.
            /// </summary>
            public bool Convergence
            {
                get { return _convergence; }
            }

            /// <summary>
            /// The nodes that have seen the current gossip version.
            /// </summary>
            public ImmutableHashSet<Address> SeenBy
            {
                get { return _seenBy; }
            }

            /// <inheritdoc/>
            public override bool Equals(object obj)
            {
                var other = obj as SeenChanged;
                if (other == null) return false;
                return _convergence.Equals(other._convergence) && _seenBy.SequenceEqual(other._seenBy);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                unchecked
                {
                    var hash = 17;
                    hash = hash * 23 + _convergence.GetHashCode();

                    foreach (var t in _seenBy)
                    {
                        hash = hash * 23 + t.GetHashCode();
                    }

                    return hash;
                }
            }
        }

        /// <summary>
        /// Internal event carrying an updated cluster reachability table.
        /// </summary>
        internal sealed class ReachabilityChanged : IClusterDomainEvent
        {
            private readonly Reachability _reachability;

            /// <summary>
            /// Creates an event containing the supplied reachability table.
            /// </summary>
            /// <param name="reachability">The current reachability table.</param>
            public ReachabilityChanged(Reachability reachability)
            {
                _reachability = reachability;
            }

            /// <summary>
            /// The reachability table carried by this event.
            /// </summary>
            public Reachability Reachability
            {
                get { return _reachability; }
            }

            /// <inheritdoc/>
            public override bool Equals(object obj)
            {
                var other = obj as ReachabilityChanged;
                if (other == null) return false;
                return _reachability.Equals(other._reachability);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                unchecked
                {
                    var hash = 17;
                    hash = hash * 23 + _reachability.GetHashCode();
                    return hash;
                }
            }
        }

        /// <summary>
        /// Internal event carrying the latest gossip and vector-clock statistics.
        /// </summary>
        internal sealed class CurrentInternalStats : IClusterDomainEvent
        {
            private readonly GossipStats _gossipStats;
            private readonly VectorClockStats _vclockStats;

            /// <summary>
            /// Creates an event containing the latest internal cluster statistics.
            /// </summary>
            /// <param name="gossipStats">Statistics about the current gossip state.</param>
            /// <param name="vclockStats">Statistics about the vector clock used by gossip.</param>
            public CurrentInternalStats(GossipStats gossipStats, VectorClockStats vclockStats)
            {
                _gossipStats = gossipStats;
                _vclockStats = vclockStats;
            }

            /// <summary>
            /// Statistics about the current gossip state.
            /// </summary>
            public GossipStats GossipStats
            {
                get { return _gossipStats; }
            }

            /// <summary>
            /// Vector-clock statistics; this property retains the historical <c>SeenBy</c> name.
            /// </summary>
            public VectorClockStats SeenBy
            {
                get { return _vclockStats; }
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                unchecked
                {
                    var hash = 17;
                    hash = hash * 23 + _gossipStats.GetHashCode();
                    hash = hash * 23 + _vclockStats.GetHashCode();
                    return hash;
                }
            }

            /// <inheritdoc/>
            public override bool Equals(object obj)
            {
                var other = obj as CurrentInternalStats;
                if (other == null) return false;
                return _gossipStats.Equals(other._gossipStats) && _vclockStats.Equals(other._vclockStats);
            }
        }

       /// <summary>
       /// INTERNAL API
       /// </summary>
       internal static ImmutableList<UnreachableMember> DiffUnreachable(MembershipState oldState, MembershipState newState)
       {
            if (ReferenceEquals(newState, oldState))
            {
                return ImmutableList<UnreachableMember>.Empty;
            }

            var oldUnreachableNodes = oldState.Overview.Reachability.AllUnreachableOrTerminated;
            return newState.Overview.Reachability.AllUnreachableOrTerminated
                    .Where(node => !oldUnreachableNodes.Contains(node) && !node.Equals(newState.SelfUniqueAddress))
                    .Select(node => new UnreachableMember(newState.LatestGossip.GetMember(node)))
                    .ToImmutableList();
        }

       /// <summary>
       /// INTERNAL API
       /// </summary>
        internal static ImmutableList<ReachableMember> DiffReachable(MembershipState oldState, MembershipState newState)
        {
            if (ReferenceEquals(newState, oldState))
            {
                return ImmutableList<ReachableMember>.Empty;
            }

            return oldState.Overview.Reachability.AllUnreachable
                    .Where(node => newState.LatestGossip.HasMember(node) && newState.Overview.Reachability.IsReachable(node) 
                                                             && !node.Equals(newState.SelfUniqueAddress))
                    .Select(node => new ReachableMember(newState.LatestGossip.GetMember(node)))
                    .ToImmutableList();
        }

        /// <summary>
        /// Compares two <see cref="Gossip"/> instances and uses them to publish the appropriate <see cref="IMemberEvent"/>
        /// for any given change to the membership of the current cluster.
        /// </summary>
        /// <param name="oldState">The previous gossip instance.</param>
        /// <param name="newState">The new gossip instance.</param>
        /// <returns>A possibly empty set of membership events to be published to all subscribers.</returns>
        internal static ImmutableList<IMemberEvent> DiffMemberEvents(MembershipState oldState, MembershipState newState)
        {
            if (ReferenceEquals(newState, oldState))
            {
                return ImmutableList<IMemberEvent>.Empty;
            }

            var newMembers = newState.Members.Except(oldState.Members);

            var membersGroupedByAddress = newState.Members
                .Concat(oldState.Members)
                .GroupBy(m => m.UniqueAddress);

            var changedMembers = membersGroupedByAddress
                .Where(g => g.Count() == 2
                && (g.First().Status != g.Skip(1).First().Status
                    || g.First().UpNumber != g.Skip(1).First().UpNumber))
                .Select(g => g.First());

            var memberEvents = CollectMemberEvents(newMembers.Union(changedMembers));
            var removedMembers = oldState.Members.Except(newState.Members);
            var removedEvents = removedMembers.Select(m => new MemberRemoved(m.Copy(status: MemberStatus.Removed), m.Status));

            // Publish removals first. If one diff replaces an incarnation at the same address
            // (old UID removed, new UID added), subscribers that track members by Address must
            // see the old UID leave before the new UID arrives. See https://github.com/akkadotnet/akka.net/issues/8993
            return removedEvents.Concat(memberEvents).ToImmutableList();
        }

        private static IEnumerable<IMemberEvent> CollectMemberEvents(IEnumerable<Member> members)
        {
            foreach (var member in members)
            {
                switch (member.Status)
                {
                    case MemberStatus.Joining:
                        yield return new MemberJoined(member);
                        break;
                    case MemberStatus.WeaklyUp:
                        yield return new MemberWeaklyUp(member);
                        break;
                    case MemberStatus.Up:
                        yield return new MemberUp(member);
                        break;
                    case MemberStatus.Leaving:
                        yield return new MemberLeft(member);
                        break;
                    case MemberStatus.Exiting:
                        yield return new MemberExited(member);
                        break;
                    case MemberStatus.Down:
                        yield return new MemberDowned(member);
                        break;
                }
            }
        }

        /// <summary>
        /// INTERNAL API
        /// </summary>
        internal static ImmutableList<LeaderChanged> DiffLeader(MembershipState oldState, MembershipState newState)
        {
            var newLeader = newState.Leader;
            if (newLeader == oldState.Leader)
                return ImmutableList<LeaderChanged>.Empty;

            return ImmutableList.Create(new LeaderChanged(newLeader?.Address));
        }

        /// <summary>
        /// INTERNAL API
        /// </summary>
        internal static ImmutableHashSet<RoleLeaderChanged> DiffRolesLeader(MembershipState oldState, MembershipState newState)
        {
            return InternalDiffRolesLeader(oldState, newState).ToImmutableHashSet();
        }

        private static IEnumerable<RoleLeaderChanged> InternalDiffRolesLeader(MembershipState oldState, MembershipState newState)
        {
            foreach (var role in oldState.LatestGossip.AllRoles.Union(newState.LatestGossip.AllRoles))
            {
                var newLeader = newState.RoleLeader(role);
                if (newLeader != oldState.RoleLeader(role))
                    yield return new RoleLeaderChanged(role, newLeader?.Address);
            }
        }

        /// <summary>
        /// INTERNAL API
        /// </summary>
        internal static ImmutableList<SeenChanged> DiffSeen(MembershipState oldState, MembershipState newState)
        {
            if (ReferenceEquals(newState, oldState))
            {
                return ImmutableList<SeenChanged>.Empty;
            }

            var newConvergence = newState.Convergence(ImmutableHashSet<UniqueAddress>.Empty);
            var newSeenBy = newState.LatestGossip.SeenBy;
            if (!newConvergence.Equals(oldState.Convergence(ImmutableHashSet<UniqueAddress>.Empty)) || !newSeenBy.SequenceEqual(oldState.LatestGossip.SeenBy))
            {
                return ImmutableList.Create(new SeenChanged(newConvergence, newSeenBy.Select(s => s.Address).ToImmutableHashSet()));
            }

            return ImmutableList<SeenChanged>.Empty;
        }

        /// <summary>
        /// INTERNAL API
        /// </summary>
        internal static ImmutableList<ReachabilityChanged> DiffReachability(MembershipState oldState, MembershipState newState)
        {
            if (newState.Overview.Reachability.Equals(oldState.Overview.Reachability))
                return ImmutableList<ReachabilityChanged>.Empty;

            return ImmutableList.Create(new ReachabilityChanged(newState.Overview.Reachability));
        }
    }

    /// <summary>
    /// INTERNAL API.
    ///
    /// Publishes <see cref="ClusterEvent"/>s out to all subscribers.
    /// </summary>
    internal sealed class ClusterDomainEventPublisher : ReceiveActor, IRequiresMessageQueue<IUnboundedMessageQueueSemantics>
    {
        private readonly UniqueAddress _selfUniqueAddress;
        private readonly MembershipState _emptyMembershipState;
        private MembershipState _membershipState;

        /// <summary>
        /// Default constructor for ClusterDomainEventPublisher.
        /// </summary>
        public ClusterDomainEventPublisher(UniqueAddress selfUniqueAddress)
        {
            _selfUniqueAddress = selfUniqueAddress;
            _emptyMembershipState = new MembershipState(Gossip.Empty, selfUniqueAddress);
            _eventStream = Context.System.EventStream;
            _membershipState = _emptyMembershipState;

            Receive<InternalClusterAction.PublishChanges>(p => PublishChanges(p.NewState));
            Receive<ClusterEvent.CurrentInternalStats>(currentStats => PublishInternalStats(currentStats));
            Receive<InternalClusterAction.SendCurrentClusterState>(receiver => SendCurrentClusterState(receiver.Receiver));
            Receive<InternalClusterAction.Subscribe>(sub => Subscribe(sub.Subscriber, sub.InitialStateMode, sub.To));
            Receive<InternalClusterAction.Unsubscribe>(unsub => Unsubscribe(unsub.Subscriber, unsub.To));
            Receive<InternalClusterAction.PublishEvent>(evt => Publish(evt));
        }

        /// <inheritdoc cref="ActorBase.PreRestart"/>
        protected override void PreRestart(Exception reason, object message)
        {
            // don't postStop when restarted, no children to stop
        }

        /// <inheritdoc cref="ActorBase.PostStop"/>
        protected override void PostStop()
        {
            // publish the final removed state before shutting down
            Publish(ClusterEvent.ClusterShuttingDown.Instance);
            PublishChanges(_emptyMembershipState);
        }

        private readonly EventStream _eventStream;

        /// <summary>
        /// The current snapshot state corresponding to latest gossip
        /// to mimic what you would have seen if you were listening to the events.
        /// </summary>
        private void SendCurrentClusterState(IActorRef receiver)
        {
            var unreachable = _membershipState.LatestGossip.Overview.Reachability
                .AllUnreachableOrTerminated.Where(x => x != _selfUniqueAddress)
                .Select(x => _membershipState.LatestGossip.GetMember(x))
                .ToImmutableHashSet();

            var state = new ClusterEvent.CurrentClusterState(
                members: _membershipState.Members,
                unreachable: unreachable,
                seenBy: _membershipState.LatestGossip.SeenBy.Select(s => s.Address).ToImmutableHashSet(),
                leader: _membershipState.Leader?.Address,
                roleLeaderMap: _membershipState.LatestGossip.AllRoles
                    .ToImmutableDictionary(r => r, r =>
                  {
                      var leader = _membershipState.RoleLeader(r);
                      return leader?.Address;
                  }));
            receiver.Tell(state);
        }

        private void Subscribe(IActorRef subscriber, ClusterEvent.SubscriptionInitialStateMode initMode, ImmutableHashSet<Type> to)
        {
            if (initMode == ClusterEvent.SubscriptionInitialStateMode.InitialStateAsEvents)
            {
                void Pub(object @event)
                {
                    var eventType = @event.GetType();
                    if (to.Any(o => o.IsAssignableFrom(eventType))) subscriber.Tell(@event);
                }

                PublishDiff(_emptyMembershipState, _membershipState, Pub);
            }
            else if (initMode == ClusterEvent.SubscriptionInitialStateMode.InitialStateAsSnapshot)
            {
                SendCurrentClusterState(subscriber);
            }

            foreach (var t in to) _eventStream.Subscribe(subscriber, t);
        }

        private void Unsubscribe(IActorRef subscriber, Type to)
        {
            if (to == null) _eventStream.Unsubscribe(subscriber);
            else _eventStream.Unsubscribe(subscriber, to);
        }

        private void PublishChanges(MembershipState newState)
        {
            var oldState = _membershipState;
            // keep the latest state to be sent to new subscribers
            _membershipState = newState;
            PublishDiff(oldState, newState, Publish);
        }

        private static void PublishDiff(MembershipState oldState, MembershipState newState, Action<object> pub)
        {
            foreach (var @event in ClusterEvent.DiffMemberEvents(oldState, newState)) pub(@event);
            foreach (var @event in ClusterEvent.DiffUnreachable(oldState, newState)) pub(@event);
            foreach (var @event in ClusterEvent.DiffReachable(oldState, newState)) pub(@event);
            foreach (var @event in ClusterEvent.DiffLeader(oldState, newState)) pub(@event);
            foreach (var @event in ClusterEvent.DiffRolesLeader(oldState, newState)) pub(@event);
            // publish internal SeenState for testing purposes
            foreach (var @event in ClusterEvent.DiffSeen(oldState, newState)) pub(@event);
            foreach (var @event in ClusterEvent.DiffReachability(oldState, newState)) pub(@event);
        }

        private void PublishInternalStats(ClusterEvent.CurrentInternalStats currentStats)
        {
            Publish(currentStats);
        }

        private void Publish(object @event)
        {
            _eventStream.Publish(@event);
        }

        private void ClearState()
        {
            _membershipState = _emptyMembershipState;
        }
    }
}
