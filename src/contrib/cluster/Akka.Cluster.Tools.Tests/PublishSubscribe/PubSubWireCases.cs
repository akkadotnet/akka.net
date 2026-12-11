//-----------------------------------------------------------------------
// <copyright file="PubSubWireCases.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System.Collections.Immutable;
using Akka.Actor;
using Akka.Cluster.Tools.PublishSubscribe;
using Akka.Cluster.Tools.PublishSubscribe.Internal;
using Akka.Cluster.Tools.PublishSubscribe.Serialization;
using Status = Akka.Cluster.Tools.PublishSubscribe.Internal.Status;

namespace Akka.Cluster.Tools.Tests.PublishSubscribe;

internal static class PubSubWireCases
{
    public static readonly Address Owner = new("akka.tcp", "pubsub", "10.0.0.1", 2552);
    public static readonly Address OtherOwner = new("akka.tcp", "pubsub", "10.0.0.2", 2552);

    // One entry per map: dictionaries are written in hash order, which varies between processes, so the snapshots stay stable.
    // The registered ref is a fixed remote path so its bytes do not depend on a random uid.
    public static (object Message, string Manifest, string Name)[] Create(ExtendedActorSystem system) =>
    [
        (new Status(ImmutableDictionary<Address, long>.Empty.Add(Owner, 63_900_000_000_017), true),
            DistributedPubSubMessageSerializer.StatusManifest, "Status"),
        (new Delta(ImmutableList.Create(
            new Bucket(Owner, 63_900_000_000_019, ImmutableDictionary<string, ValueHolder>.Empty.Add("/system/distributedPubSubMediator/orders",
                new ValueHolder(63_900_000_000_019, system.Provider.ResolveActorRef(Owner + "/system/distributedPubSubMediator/orders#1724")))),
            new Bucket(OtherOwner, 23, ImmutableDictionary<string, ValueHolder>.Empty.Add("/user/gone", new ValueHolder(23, null))))),
            DistributedPubSubMessageSerializer.DeltaManifest, "Delta"),
        (new Send("/user/service", "hello", true), DistributedPubSubMessageSerializer.SendManifest, "Send"),
        (new SendToAll("/user/service", "hello", true), DistributedPubSubMessageSerializer.SendToAllManifest, "SendToAll"),
        (new Publish("orders", "hello", sendOneMessageToEachGroup: true), DistributedPubSubMessageSerializer.PublishManifest, "Publish"),
        (new Publish("orders", null), DistributedPubSubMessageSerializer.PublishManifest, "PublishNull"),
        (new SendToOneSubscriber("hello"), DistributedPubSubMessageSerializer.SendToOneSubscriberManifest, "SendToOneSubscriber")
    ];
}
