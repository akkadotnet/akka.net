//-----------------------------------------------------------------------
// <copyright file="ClusterExtensionSamples.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka;
using Akka.Actor;
using Akka.Cluster;
using Akka.Event;
using Akka.Hosting;
using Microsoft.Extensions.Hosting;

// Samples for docs/articles/clustering/cluster-extension.md.
// These only need to compile: running them needs a cluster provider, which binds a real TCP port.

namespace DocsExamples.Clustering.ClusterExtensionUsage
{
    #region cluster-listener
    public sealed class ClusterMembershipListener : ReceiveActor
    {
        private readonly ILoggingAdapter _log = Context.GetLogger();
        private readonly Cluster _cluster = Cluster.Get(Context.System);

        public ClusterMembershipListener()
        {
            Receive<ClusterEvent.MemberUp>(up => _log.Info("Member is Up: {Member}", up.Member));
            Receive<ClusterEvent.UnreachableMember>(unreachable =>
                _log.Info("Member detected as unreachable: {Member}", unreachable.Member));
            Receive<ClusterEvent.MemberRemoved>(removed =>
                _log.Info("Member is Removed: {Member} after {PreviousStatus}", removed.Member, removed.PreviousStatus));

            // joined, left, exited, etc. arrive too because we subscribed to IMemberEvent
            Receive<ClusterEvent.IMemberEvent>(_ => { });
        }

        protected override void PreStart()
        {
            // replay current membership as MemberUp etc. events, then deliver every future change
            _cluster.Subscribe(Self, ClusterEvent.SubscriptionInitialStateMode.InitialStateAsEvents,
                typeof(ClusterEvent.IMemberEvent), typeof(ClusterEvent.UnreachableMember));
        }

        protected override void PostStop()
        {
            // unsubscribe from everything; Unsubscribe(Self, typeof(...)) drops a single event type
            _cluster.Unsubscribe(Self);
        }
    }
    #endregion

    public static class ClusterListenerSetup
    {
        #region cluster-listener-hosting
        public static AkkaConfigurationBuilder WithClusterListener(this AkkaConfigurationBuilder builder)
        {
            // call after WithClustering; the actor subscribes in PreStart, before this node has joined
            return builder.WithActors((system, _) =>
            {
                system.ActorOf(Props.Create<ClusterMembershipListener>(), "cluster-listener");
            });
        }
        #endregion
    }

    public sealed class ReportClusterState
    {
        public static readonly ReportClusterState Instance = new();

        private ReportClusterState()
        {
        }
    }

    #region cluster-state-snapshot
    public sealed class ClusterStateReporter : ReceiveActor
    {
        private readonly ILoggingAdapter _log = Context.GetLogger();
        private readonly Cluster _cluster = Cluster.Get(Context.System);

        public ClusterStateReporter()
        {
            // arrives once after Subscribe, then again for every SendCurrentClusterState call
            Receive<ClusterEvent.CurrentClusterState>(state =>
                _log.Info("{MemberCount} members, {UnreachableCount} unreachable, leader is {Leader}",
                    state.Members.Count, state.Unreachable.Count, state.Leader));

            Receive<ReportClusterState>(_ => _cluster.SendCurrentClusterState(Self));

            Receive<ClusterEvent.IMemberEvent>(change => _log.Info("Membership changed: {Change}", change));
        }

        protected override void PreStart()
        {
            _cluster.Subscribe(Self, ClusterEvent.SubscriptionInitialStateMode.InitialStateAsSnapshot,
                typeof(ClusterEvent.IMemberEvent));
        }

        protected override void PostStop() => _cluster.Unsubscribe(Self);
    }
    #endregion

    #region cluster-wait-for-member-up
    public static class ClusterReadiness
    {
        public static async Task WhenMemberUpAsync(ActorSystem system, CancellationToken cancellationToken = default)
        {
            // Cluster.Get only hands you the extension - the node may not have joined yet
            var cluster = Cluster.Get(system);

            var memberUp = new TaskCompletionSource<Done>(TaskCreationOptions.RunContinuationsAsynchronously);
            cluster.RegisterOnMemberUp(() => memberUp.TrySetResult(Done.Instance)); // runs at once if already Up

            using (cancellationToken.Register(() => memberUp.TrySetCanceled(cancellationToken)))
            {
                await memberUp.Task.ConfigureAwait(false);
            }
        }
    }

    public sealed class OrderImportService : BackgroundService
    {
        private readonly ActorSystem _system;

        public OrderImportService(ActorSystem system) => _system = system;

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await ClusterReadiness.WhenMemberUpAsync(_system, stoppingToken);

            // this node is Up: its shard regions and singleton proxies can do work from here on
            var upMembers = Cluster.Get(_system).State.Members.Count(m => m.Status == MemberStatus.Up);
            _system.Log.Info("Starting order import with {UpMembers} members Up", upMembers);
        }
    }
    #endregion

    #region cluster-diagnostic-reader
    public sealed class ClusterDecisionLogger : ReceiveActor
    {
        private readonly ILoggingAdapter _log = Context.GetLogger();

        public ClusterDecisionLogger()
        {
            Receive<SplitBrainDecision>(decision => _log.Warning(
                "Split brain resolver {Strategy} on {DecidedBy}: {Decision} because of {Cause}, downing [{Downed}]",
                decision.Strategy, decision.DecidedBy, decision.Decision, decision.Cause,
                string.Join(", ", decision.Downed)));

            Receive<MembershipChangeRequested>(request => _log.Info(
                "{Operation} of {Target} requested by {Source}: {Reason}",
                request.Operation, request.Target, request.Source, request.Reason ?? "no reason given"));

            // sharding hand-off and allocation events implement the same interface
            Receive<IClusterDiagnosticEvent>(other => _log.Info("Cluster diagnostic event: {Event}", other));
        }

        // local EventStream only: run one of these on every node you want decisions from
        protected override void PreStart() =>
            Context.System.EventStream.Subscribe(Self, typeof(IClusterDiagnosticEvent));

        protected override void PostStop() => Context.System.EventStream.Unsubscribe(Self);
    }
    #endregion

    public static class ClusterLeaveSamples
    {
        #region cluster-leave-retry
        public static async Task<bool> TryLeaveClusterAsync(ActorSystem system, TimeSpan perAttempt, int attempts)
        {
            var cluster = Cluster.Get(system);

            for (var attempt = 1; attempt <= attempts; attempt++)
            {
                using var timeout = new CancellationTokenSource(perAttempt);
                try
                {
                    // every call sends Leave again; all of them complete once this node is Removed
                    await cluster.LeaveAsync(timeout.Token);
                    return true;
                }
                catch (OperationCanceledException)
                {
                    system.Log.Warning("Not removed from the cluster after attempt {Attempt}, sending Leave again", attempt);
                }
            }

            return false; // let CoordinatedShutdown or the process exit take it from here
        }
        #endregion
    }
}
