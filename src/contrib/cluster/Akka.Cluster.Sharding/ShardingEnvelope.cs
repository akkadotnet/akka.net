//-----------------------------------------------------------------------
// <copyright file="ShardingEnvelope.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using Akka.Actor;
using Akka.Cluster.Sharding.Serialization;
using Akka.Serialization.V2;

namespace Akka.Cluster.Sharding;

/// <summary>
/// <para>Default envelope type that may be used with Cluster Sharding.</para>
/// <para>
/// The alternative way of routing messages through sharding is to not use envelopes,
/// and have the message types themselves carry identifiers.
/// </para>
/// </summary>
[AkkaSerializable(Manifest = ClusterShardingMessageSerializer.ShardingEnvelopeManifest)]
public sealed class ShardingEnvelope: IWrappedMessage, IClusterShardingSerializable, IEquatable<ShardingEnvelope>, IShardingWireMessage
{
    [AkkaField(1)]
    public string EntityId { get; }
    // Older senders can put a null payload on the wire.
    [AkkaField(2)]
    internal object? Payload { get; init; }

    public object Message => Payload!;

    public ShardingEnvelope(string entityId, object message) : this(entityId)
    {
        Payload = message;
    }

    internal ShardingEnvelope(string entityId)
    {
        EntityId = entityId;
    }
    
    public override string ToString() => $"ShardingEnvelope({EntityId}, {Message})";

    public bool Equals(ShardingEnvelope? other)
    {
        if (ReferenceEquals(null, other)) return false;
        if (ReferenceEquals(this, other)) return true;
        return EntityId == other.EntityId && Equals(Payload, other.Payload);
    }

    public override bool Equals(object? obj)
    {
        return ReferenceEquals(this, obj) || obj is ShardingEnvelope other && Equals(other);
    }

    public override int GetHashCode()
    {
        unchecked
        {
            return (EntityId.GetHashCode() * 397) ^ (Payload?.GetHashCode() ?? 0);
        }
    }
}
