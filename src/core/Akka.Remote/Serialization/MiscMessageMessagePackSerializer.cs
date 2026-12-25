//-----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
//-----------------------------------------------------------------------

#nullable enable
using Akka.Actor;
using Akka.Configuration;
using Akka.Remote.Routing;
using Akka.Routing;
using Akka.Serialization;
using Akka.Serialization.V2;

namespace Akka.Remote.Serialization;

internal interface IMiscellaneousWireMessage;

[AkkaSerializer<IMiscellaneousWireMessage>("akka-misc-v2", SerializerId)]
[AkkaSerializerIncludes<Identify>]
[AkkaSerializerIncludes<ActorIdentity>]
[AkkaSerializerIncludes<IActorRef>(Manifest = "AR")]
[AkkaSerializerIncludes<PoisonPill>]
[AkkaSerializerIncludes<Kill>]
[AkkaSerializerIncludes<IntentionalRestart>]
[AkkaSerializerIncludes<RemoteWatcher.Heartbeat>]
[AkkaSerializerIncludes<RemoteWatcher.HeartbeatRsp>]
[AkkaSerializerIncludes<RemoteScope>]
[AkkaSerializerIncludes<Config>(Manifest = "CF")]
[AkkaSerializerIncludes<FromConfig>(Manifest = "FC")]
[AkkaSerializerIncludes<DefaultResizer>(Manifest = "DR")]
[AkkaSerializerIncludes<RoundRobinPool>]
[AkkaSerializerIncludes<BroadcastPool>]
[AkkaSerializerIncludes<RandomPool>]
[AkkaSerializerIncludes<ScatterGatherFirstCompletedPool>]
[AkkaSerializerIncludes<TailChoppingPool>]
[AkkaSerializerIncludes<ConsistentHashingPool>]
[AkkaSerializerIncludes<RemoteRouterConfig>(Manifest = "RORRC")]
[AkkaSerializerIncludes<Status.Failure>(Manifest = "STF")]
[AkkaSerializerIncludes<Status.Success>]
[AkkaSerializerFormatter<IActorRef, MiscActorRefFormatter>]
[AkkaSerializerFormatter<Address, AddressFormatter>]
[AkkaSerializerFormatter<Config, MiscConfigFormatter>]
[AkkaSerializerFormatter<FromConfig, MiscMessageMessagePackSerializer.FromConfigFormatter>]
[AkkaSerializerFormatter<DefaultResizer, MiscDefaultResizerFormatter>]
[AkkaSerializerFormatter<RemoteRouterConfig, MiscMessageMessagePackSerializer.RemoteRouterConfigFormatter>]
[AkkaSerializerFormatter<Resizer, MiscMessageMessagePackSerializer.ResizerPayloadFormatter>]
[AkkaSerializerFormatter<Status.Failure, MiscMessageMessagePackSerializer.StatusFailureFormatter>]
internal sealed partial class MiscMessageMessagePackSerializer : AkkaSerializer
{
    internal const int SerializerId = 56;

    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}
