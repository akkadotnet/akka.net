//-----------------------------------------------------------------------
// <copyright file="ClusterRemoteWatcher.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Akka.Actor;
using Akka.Dispatch;
using Akka.Event;
using Akka.Remote;
using Akka.Remote.Artery;

namespace Akka.Cluster
{
    /// <summary>
    /// Specialization of <see cref="Akka.Remote.RemoteWatcher"/> that keeps
    /// track of cluster member nodes and is responsible for watchees on cluster nodes.
    /// <see cref="Akka.Actor.AddressTerminated"/> is published when a node is removed from cluster
    /// 
    /// `RemoteWatcher` handles non-cluster nodes. `ClusterRemoteWatcher` will take
    /// over responsibility from `RemoteWatcher` if a watch is added before a node is member
    /// of the cluster and then later becomes cluster member.
    /// </summary>
    internal class ClusterRemoteWatcher : RemoteWatcher, IWithTimers
    {
        /// <summary>
        /// Factory method for <see cref="Akka.Remote.RemoteWatcher"/>
        /// </summary>
        /// <param name="failureDetector">The registry used to access address failure detectors.</param>
        /// <param name="heartbeatInterval">The interval between remote-watcher heartbeats.</param>
        /// <param name="unreachableReaperInterval">The interval at which unreachable watched addresses are reaped.</param>
        /// <param name="heartbeatExpectedResponseAfter">The timeout after which a heartbeat response is expected.</param>
        public new static Props Props(
            IFailureDetectorRegistry<Address> failureDetector,
            TimeSpan heartbeatInterval,
            TimeSpan unreachableReaperInterval,
            TimeSpan heartbeatExpectedResponseAfter)
        {
            return new Props(typeof(ClusterRemoteWatcher), new object[]
                {
                    failureDetector, 
                    heartbeatInterval, 
                    unreachableReaperInterval, 
                    heartbeatExpectedResponseAfter
                })
                .WithDispatcher(Dispatchers.InternalDispatcherId)
                .WithDeploy(Deploy.Local);
        }

        private readonly Cluster _cluster;
        private readonly ArteryRemoting? _artery;
        private readonly Dictionary<Address, UniqueAddress> _pendingCloses = new();
        private ImmutableHashSet<Address> _clusterNodes = ImmutableHashSet.Create<Address>();

        public ITimerScheduler Timers { get; set; } = null!;

        private sealed record DelayedAssociationClose(UniqueAddress Member) : INoSerializationVerificationNeeded;

        /// <summary>
        /// Creates a watcher that delegates non-cluster address monitoring to <see cref="RemoteWatcher"/> and tracks cluster membership.
        /// </summary>
        /// <param name="failureDetector">The registry used to access address failure detectors.</param>
        /// <param name="heartbeatInterval">The interval between remote-watcher heartbeats.</param>
        /// <param name="unreachableReaperInterval">The interval at which unreachable watched addresses are reaped.</param>
        /// <param name="heartbeatExpectedResponseAfter">The timeout after which a heartbeat response is expected.</param>
        public ClusterRemoteWatcher(
            IFailureDetectorRegistry<Address> failureDetector,
            TimeSpan heartbeatInterval,
            TimeSpan unreachableReaperInterval,
            TimeSpan heartbeatExpectedResponseAfter) :base(failureDetector, heartbeatInterval, unreachableReaperInterval, heartbeatExpectedResponseAfter)
        {
            _cluster = Cluster.Get(Context.System);
            _artery = RARP.For(Context.System).Provider.Transport as ArteryRemoting;
        }

        /// <summary>
        /// Starts the base watcher and subscribes to cluster member events.
        /// </summary>
        protected override void PreStart()
        {
            base.PreStart();
            _cluster.Subscribe(Self, new []{typeof(ClusterEvent.IMemberEvent)});
        }

        /// <summary>
        /// Stops the base watcher and unsubscribes from cluster events.
        /// </summary>
        protected override void PostStop()
        {
            base.PostStop();
            _cluster.Unsubscribe(Self);
        }

        /// <summary>
        /// Handles initial cluster state and membership events, forwarding other messages to the base watcher.
        /// </summary>
        /// <param name="message">The message received by this actor.</param>
        protected override void OnReceive(object message)
        {
            switch (message)
            {
                case ClusterEvent.CurrentClusterState state:
                    _clusterNodes =
                        state.Members.Select(m => m.Address).Where(a => a != _cluster.SelfAddress).ToImmutableHashSet();
                    foreach (var node in _clusterNodes) TakeOverResponsibility(node);
                    Unreachable.ExceptWith(_clusterNodes);
                    return;
                case ClusterEvent.MemberUp up:
                    MemberUp(up.Member);
                    return;
                case ClusterEvent.MemberJoined joined:
                    CloseOldIncarnation(joined.Member);
                    return;
                case ClusterEvent.MemberWeaklyUp weaklyUp:
                    MemberUp(weaklyUp.Member);
                    return;
                case ClusterEvent.MemberRemoved removed:
                    MemberRemoved(removed.Member, removed.PreviousStatus);
                    return;
                case DelayedAssociationClose delayed:
                    CloseRemovedAssociation(delayed.Member);
                    return;
                case ClusterEvent.IMemberEvent _:
                    return; // not interesting
            }

            base.OnReceive(message);
        }

        private void MemberUp(Member member)
        {
            if (!member.Address.Equals(_cluster.SelfAddress))
            {
                CloseOldIncarnation(member);
                _clusterNodes = _clusterNodes.Add(member.Address);
                TakeOverResponsibility(member.Address);
                Unreachable.Remove(member.Address);
            }
        }

        private void MemberRemoved(Member member, MemberStatus previousStatus)
        {
            if (!member.Address.Equals(_cluster.SelfAddress))
            {
                _clusterNodes = _clusterNodes.Remove(member.Address);
                if (previousStatus == MemberStatus.Down)
                {
                    Quarantine(member.Address, member.UniqueAddress.Uid);
                }
                else if (_artery is not null)
                {
                    _pendingCloses[member.Address] = member.UniqueAddress;
                    Timers.StartSingleTimer(member.Address, new DelayedAssociationClose(member.UniqueAddress),
                        _cluster.Settings.QuarantineRemovedNodeAfter);
                }
                PublishAddressTerminated(member.Address);
            }
        }

        private void CloseOldIncarnation(Member member)
        {
            // Closing the current old UID drains its queued work, as in Pekko's quarantineOldIncarnation.
            if (_pendingCloses.TryGetValue(member.Address, out var previous) && !previous.Equals(member.UniqueAddress))
                CloseRemovedAssociation(previous);
        }

        private void CloseRemovedAssociation(UniqueAddress member)
        {
            if (_pendingCloses.TryGetValue(member.Address, out var pending) && pending.Equals(member))
            {
                _pendingCloses.Remove(member.Address);
                Timers.Cancel(member.Address);
                _artery?.CloseAssociation(member.Address, member.Uid, "the cluster member was removed");
            }
        }

        /// <summary>
        /// Delegates watching to the base watcher only while the target address is not a cluster member.
        /// </summary>
        /// <param name="watchee">The actor reference whose remote node may need to be watched.</param>
        protected override void WatchNode(IInternalActorRef watchee)
        {
            if (!_clusterNodes.Contains(watchee.Path.Address)) base.WatchNode(watchee);
        }

        /// <summary>
        /// When a cluster node is added this class takes over the
        /// responsibility for watchees on that node already handled
        /// by base RemoteWatcher.
        /// </summary>
        private void TakeOverResponsibility(Address address)
        {
            if (WatchingNodes.Contains(address))
            {
                Log.Debug("Cluster is taking over responsibility of node: {0}", address);
                UnwatchNode(address);
            }
        }
    }
}
