//-----------------------------------------------------------------------
// <copyright file="ClusterSingletonMessagePackSerializer.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using Akka.Actor;
using Akka.Serialization;
using Akka.Serialization.V2;

namespace Akka.Cluster.Tools.Singleton.Serialization;

/// <summary>
/// Source-generated MessagePack version of the singleton hand-over protocol. The legacy id 14
/// remains readable; id 54 becomes the default writer only with akka.actor.serialization-v2 enabled.
/// The hand-over messages carry <c>[AkkaSerializable]</c> directly; being fieldless singletons, they
/// read back as their own <c>Instance</c>.
/// </summary>
[AkkaSerializer<IClusterSingletonMessage>("akka-singleton-v2", SerializerId)]
internal sealed partial class ClusterSingletonMessagePackSerializer : AkkaSerializer
{
    internal const int SerializerId = 54;

    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}
