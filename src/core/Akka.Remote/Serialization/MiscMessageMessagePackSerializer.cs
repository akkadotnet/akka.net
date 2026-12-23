//-----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using Akka.Actor;
using Akka.Configuration;
using Akka.Remote.Routing;
using Akka.Routing;
using Akka.Serialization;
using Akka.Serialization.V2;
using AkkaSerialization = Akka.Serialization.Serialization;

namespace Akka.Remote.Serialization;

/// <summary>
/// Provides the transport scope and commits a complete miscellaneous message to the destination
/// after its application payloads have been serialized successfully.
/// </summary>
internal sealed class MiscMessageMessagePackSerializer(ExtendedActorSystem actorSystem) : SerializerV2(actorSystem)
{
    internal const int SerializerId = 56;
    private readonly MiscMessageMessagePackCodec _codec = new(actorSystem);

    public override int Identifier => SerializerId;

    public override string Manifest(object obj) => _codec.Manifest(obj);

    public override int SizeHint(object obj) =>
        WithTransport(obj, static (codec, message) => codec.SizeHint(message));

    public override byte[] ToBinary(object obj) =>
        WithTransport(obj, static (codec, message) => codec.ToBinary(message));

    public override int Serialize(object obj, IBufferWriter<byte> writer) =>
        WithTransport((Message: obj, Writer: writer), static (codec, state) =>
        {
            // Fieldless messages only write one empty MessagePack map. For the other messages,
            // a nested serializer or formatter can throw after encoding has started.
            if (state.Message is PoisonPill or Kill or IntentionalRestart or LocalScope or RemoteWatcher.Heartbeat)
                return codec.Serialize(state.Message, state.Writer);

            using var staged = new PooledPayloadWriter();
            var written = codec.Serialize(state.Message, staged);
            state.Writer.Write(staged.WrittenSpan);
            return written;
        });

    public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest) =>
        WithTransport((Bytes: bytes, Manifest: manifest),
            static (codec, state) => codec.Deserialize(state.Bytes, state.Manifest));

    public override object Deserialize(ReadOnlySequence<byte> bytes, ReadOnlySequence<byte> manifest) =>
        WithTransport((Bytes: bytes, Manifest: manifest),
            static (codec, state) => codec.Deserialize(state.Bytes, state.Manifest));

    private TResult WithTransport<TState, TResult>(TState state, Func<MiscMessageMessagePackCodec, TState, TResult> action)
    {
        var previous = AkkaSerialization.CurrentTransportInformation;
        try
        {
            if (previous is null)
                AkkaSerialization.CurrentTransportInformation = system.Provider.SerializationInformation;
            return action(_codec, state);
        }
        finally
        {
            AkkaSerialization.CurrentTransportInformation = previous;
        }
    }
}

internal interface IMiscellaneousWireMessage;

[AkkaSerializer<IMiscellaneousWireMessage>("akka-misc-v2-codec", MiscMessageMessagePackSerializer.SerializerId)]
[AkkaSerializerIncludes<Identify>]
[AkkaSerializerIncludes<ActorIdentity>(Manifest = "AID")]
[AkkaSerializerIncludes<IActorRef>(Manifest = "AR")]
[AkkaSerializerIncludes<PoisonPill>]
[AkkaSerializerIncludes<Kill>]
[AkkaSerializerIncludes<IntentionalRestart>]
[AkkaSerializerIncludes<RemoteWatcher.Heartbeat>]
[AkkaSerializerIncludes<RemoteWatcher.HeartbeatRsp>]
[AkkaSerializerIncludes<LocalScope>]
[AkkaSerializerIncludes<RemoteScope>(Manifest = "RS")]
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
[AkkaSerializerFormatter<ActorIdentity, MiscMessageMessagePackCodec.ActorIdentityFormatter>]
[AkkaSerializerFormatter<RemoteScope, MiscRemoteScopeFormatter>]
[AkkaSerializerFormatter<Config, MiscConfigFormatter>]
[AkkaSerializerFormatter<FromConfig, MiscMessageMessagePackCodec.FromConfigFormatter>]
[AkkaSerializerFormatter<DefaultResizer, MiscDefaultResizerFormatter>]
[AkkaSerializerFormatter<RemoteRouterConfig, MiscMessageMessagePackCodec.RemoteRouterConfigFormatter>]
[AkkaSerializerFormatter<Resizer, MiscMessageMessagePackCodec.ResizerPayloadFormatter>]
[AkkaSerializerFormatter<Status.Failure, MiscMessageMessagePackCodec.StatusFailureFormatter>]
internal sealed partial class MiscMessageMessagePackCodec : AkkaSerializer
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}
