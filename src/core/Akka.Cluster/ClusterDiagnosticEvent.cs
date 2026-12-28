//-----------------------------------------------------------------------
// <copyright file="ClusterDiagnosticEvent.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System.Collections.Immutable;
using Akka.Actor;
using Akka.Event;

namespace Akka.Cluster;

/// <summary>Local diagnostic notification. Subscribe on the deciding node's EventStream.</summary>
public interface IClusterDiagnosticEvent : IDeadLetterSuppression, INoSerializationVerificationNeeded { }

/// <summary>The membership operation requested locally.</summary>
public enum MembershipOperation
{
    /// <summary>Force removal.</summary>
    Down,
    /// <summary>Request graceful departure.</summary>
    Leave
}

/// <summary>Origin of a membership request.</summary>
public enum MembershipRequestSource
{
    /// <summary>Cluster API caller.</summary>
    Api,
    /// <summary>Split brain resolver.</summary>
    SplitBrainResolver,
    /// <summary>Automatic downing after a timeout.</summary>
    AutoDown,
    /// <summary>This node leaving as part of <see cref="Akka.Actor.CoordinatedShutdown"/>.</summary>
    CoordinatedShutdown
}

/// <summary>
/// A request, before processing by the cluster core. Member and reachability are unknown
/// when the requesting node's local snapshot does not contain the target.
/// </summary>
public sealed record MembershipChangeRequested(UniqueAddress RequestedBy, Address Target,
    Member? Member, bool? IsReachable, MembershipOperation Operation, MembershipRequestSource Source,
    string? Reason) : IClusterDiagnosticEvent;

/// <summary>Why the resolver applied its final decision.</summary>
public enum SplitBrainDecisionCause
{
    /// <summary>Normal strategy outcome.</summary>
    Strategy,
    /// <summary>The resolver holds the lease.</summary>
    LeaseAcquired,
    /// <summary>The lease was unavailable and the decision was reversed.</summary>
    LeaseNotAcquired,
    /// <summary>Reachability did not stabilize in time.</summary>
    Unstable,
    /// <summary>A cluster peer quarantined this node.</summary>
    Quarantined,
    /// <summary>Computing the down set failed and the resolver fell back to downing all.</summary>
    Fallback
}

/// <summary>Which members the resolver chose to down.</summary>
public enum SplitBrainDecisionType
{
    /// <summary>Down the unreachable members.</summary>
    DownUnreachable,
    /// <summary>Down the reachable members, including this node.</summary>
    DownReachable,
    /// <summary>Down all members.</summary>
    DownAll,
    /// <summary>
    /// Down the indirectly connected members, plus any the strategy selects when a clean
    /// partition or crash happens at the same time.
    /// </summary>
    DownIndirectlyConnected,
    /// <summary>Down the reachable and the indirectly connected members.</summary>
    DownReachableAndIndirectlyConnected,
    /// <summary>Down only this node.</summary>
    DownSelf
}

/// <summary>
/// Final resolver outcome before any down requests. Strategy is the configured
/// <c>active-strategy</c> name, such as <c>keep-majority</c>. Decision is the effective
/// decision, after any lease result. Member identities include their incarnation.
/// </summary>
public sealed record SplitBrainDecision(UniqueAddress DecidedBy, string Strategy, SplitBrainDecisionType Decision,
    SplitBrainDecisionCause Cause, ImmutableHashSet<UniqueAddress> Downed,
    ImmutableHashSet<UniqueAddress> Kept, ImmutableHashSet<UniqueAddress> IndirectlyConnected,
    int UnreachableCount) : IClusterDiagnosticEvent
{
    /// <summary>Whether the resolver selected its own node for downing.</summary>
    public bool DownSelf => Downed.Contains(DecidedBy);
}
