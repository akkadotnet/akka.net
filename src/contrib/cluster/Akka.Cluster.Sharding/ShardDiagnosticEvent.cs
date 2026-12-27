//-----------------------------------------------------------------------
// <copyright file="ShardDiagnosticEvent.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System.Collections.Immutable;
using Akka.Actor;

namespace Akka.Cluster.Sharding;

/// <summary>Progress of one hand-off on the coordinator node.</summary>
public enum ShardHandOffPhase
{
    /// <summary>The worker is asking regions to stop routing to the old home.</summary>
    Started,
    /// <summary>The old home released the shard. Allocation happens separately.</summary>
    Completed,
    /// <summary>The worker timed out waiting for acknowledgements or shard shutdown.</summary>
    TimedOut
}

/// <summary>
/// Local hand-off notification. The worker path including its UID identifies the round.
/// IsRebalance is false for region shutdown. See <see cref="ShardAllocated"/> for the next home.
/// </summary>
public sealed record ShardHandOff(string TypeName, string ShardId, IActorRef FromRegion,
    bool IsRebalance, string RoundId, ShardHandOffPhase Phase) : IClusterDiagnosticEvent;

/// <summary>The coordinator removed a region and its remaining shard assignments.</summary>
public sealed record ShardRegionRemoved(string TypeName, IActorRef Region,
    IImmutableList<string> ShardIds) : IClusterDiagnosticEvent;

/// <summary>The coordinator committed a shard home.</summary>
public sealed record ShardAllocated(string TypeName, string ShardId, IActorRef Region) : IClusterDiagnosticEvent;

/// <summary>The allocation strategy failed to select a home for this shard.</summary>
public sealed record ShardAllocationFailed(string TypeName, string ShardId) : IClusterDiagnosticEvent;
