//-----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Configuration;
using Akka.Event;
using Akka.Routing;
using Akka.Serialization;
using Akka.Serialization.V2;
using Akka.Util;
using Akka.Util.Internal;
using MessagePack;
using SerializerFoundation;

namespace Akka.Remote.Serialization;

/// <summary>
/// MessagePack envelope for remote deployment. Rejects deployment before entering the generated
/// codec when actor type resolution and construction are unavailable.
/// </summary>
internal sealed class DaemonMsgCreateMessagePackSerializer(ExtendedActorSystem actorSystem) : SerializerV2(actorSystem)
{
    private readonly DaemonMsgCreateMessagePackCodec _codec = new(actorSystem);

    internal const int SerializerId = 43;

    // Id 3 is a manifestless legacy serializer. A new V2 id requires an explicit token.
    internal const string CreateManifest = "a";

    public override int Identifier => SerializerId;

    public override string Manifest(object obj)
    {
        RequireDeployment(obj);
        return CreateManifest;
    }

    public override int Serialize(object obj, IBufferWriter<byte> writer) =>
        _codec.Serialize(ToWire(RequireDeployment(obj)), writer);

    public override int SizeHint(object obj)
    {
        RequireDeployment(obj);
        // Artery asks before Serialize. Avoid projecting both deployments twice just to
        // discover that a nested config or argument has no cheap size estimate.
        return UnknownSize;
    }

    public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest)
    {
        if (!AkkaFeatures.IsDynamicTypeLoadingSupported)
            throw RejectReceivedDeployment();

        return FromWire((DaemonCreateWire)_codec.Deserialize(bytes, manifest));
    }

    public override object Deserialize(ReadOnlySequence<byte> bytes, ReadOnlySequence<byte> manifest)
    {
        if (!AkkaFeatures.IsDynamicTypeLoadingSupported)
            throw RejectReceivedDeployment();

        return FromWire((DaemonCreateWire)_codec.Deserialize(bytes, manifest));
    }

    private static DaemonMsgCreate RequireDeployment(object obj)
    {
        if (obj is not DaemonMsgCreate message)
            throw new ArgumentException($"Cannot serialize [{obj.GetType()}] using [{nameof(DaemonMsgCreateMessagePackSerializer)}].", nameof(obj));

        if (!AkkaFeatures.IsDynamicTypeLoadingSupported)
            throw new SerializationException(AkkaFeatures.RemoteDeploymentUnsupported(PeerText.ForLog(message.Path)));

        return message;
    }

    private SerializationException RejectReceivedDeployment()
    {
        // The guard runs before any bytes are read, including the path and embedded application payloads.
        var message = AkkaFeatures.RemoteDeploymentUnsupported("DaemonMsgCreate");
        system.Log.Error("Dropped a remote deployment request received from another node. {0}", message);
        return new SerializationException(message);
    }

    private static DaemonCreateWire ToWire(DaemonMsgCreate message)
    {
        var props = message.Props;
        return new DaemonCreateWire(
            new DaemonPropsWire(new DeploymentActorType(props.Type), ToWire(props.Deploy), props.Arguments),
            ToWire(message.Deploy), message.Path, message.Supervisor);
    }

    private static DaemonDeployWire ToWire(Deploy deploy) => new(
        deploy.Path, deploy.Config,
        deploy.RouterConfig.Equals(NoRouter.Instance) ? null : deploy.RouterConfig,
        deploy.Scope == Deploy.NoScopeGiven ? null : deploy.Scope,
        deploy.Dispatcher, deploy.StashCapacity, deploy.Mailbox);

    private DaemonMsgCreate FromWire(DaemonCreateWire wire) => new(
        new Props(FromWire(wire.Props.Deploy), wire.Props.ActorType.Value, (object[])wire.Props.Arguments),
        FromWire(wire.Deploy), wire.Path, wire.Supervisor ?? system.DeadLetters);

    // Legacy deployment treats an absent config as empty and a nonpositive stash size as unspecified.
    private static Deploy FromWire(DaemonDeployWire wire) => new(
        wire.Path, (Config?)wire.Config ?? Config.Empty, (RouterConfig?)wire.Router ?? NoRouter.Instance,
        (Scope?)wire.Scope ?? Deploy.NoScopeGiven, wire.Dispatcher, wire.Mailbox,
        wire.StashCapacity > 0 ? wire.StashCapacity : Deploy.NoStashSize);
}

internal interface IDaemonCreateWire;

[AkkaSerializer<IDaemonCreateWire>("daemon-create-v2-codec", DaemonMsgCreateMessagePackSerializer.SerializerId)]
[AkkaSerializerFormatter<DeploymentActorType, DeploymentActorTypeFormatter>]
internal sealed partial class DaemonMsgCreateMessagePackCodec : AkkaSerializer
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}

[AkkaSerializable(Manifest = DaemonMsgCreateMessagePackSerializer.CreateManifest)]
internal sealed record DaemonCreateWire(
    [property: AkkaField(1)] DaemonPropsWire Props,
    [property: AkkaField(2)] DaemonDeployWire Deploy,
    [property: AkkaField(3)] string Path,
    [property: AkkaField(4)] IActorRef? Supervisor) : IDaemonCreateWire;

[AkkaSerializable]
internal readonly record struct DaemonPropsWire(
    [property: AkkaField(1)] DeploymentActorType ActorType,
    [property: AkkaField(2)] DaemonDeployWire Deploy,
    [property: AkkaField(3)] object?[] Arguments);

[AkkaSerializable]
internal readonly record struct DaemonDeployWire(
    [property: AkkaField(1)] string Path,
    [property: AkkaField(2)] object? Config,
    [property: AkkaField(3)] object? Router,
    [property: AkkaField(4)] object? Scope,
    [property: AkkaField(5)] string Dispatcher,
    [property: AkkaField(6)] int StashCapacity,
    [property: AkkaField(7)] string? Mailbox);

internal readonly struct DeploymentActorType
{
    public DeploymentActorType([DynamicallyAccessedMembers(Props.ActorTypeMembers)] Type value) => Value = value;

    [DynamicallyAccessedMembers(Props.ActorTypeMembers)]
    public Type Value { get; }
}

internal sealed class DeploymentActorTypeFormatter : IAkkaMessagePackFormatter<DeploymentActorType>
{
    public void Write(ref BufferWriterWriteBuffer writer, DeploymentActorType value) =>
        writer.WriteString(value.Value.TypeQualifiedName());

    public int SizeOf(DeploymentActorType value) => MessagePackSizes.SizeOfString(value.Value.TypeQualifiedName());

    public DeploymentActorType Read(ref MessagePackReader reader)
    {
        if (!AkkaFeatures.IsDynamicTypeLoadingSupported)
            throw new SerializationException(AkkaFeatures.RemoteDeploymentUnsupported("DaemonMsgCreate"));

        return Resolve(reader.ReadString() ?? throw new SerializationException("Missing remote actor type."));
    }

    [RequiresUnreferencedCode("Remote deployment resolves the actor type by name.")]
    private static DeploymentActorType Resolve(string typeName) => new(
        Type.GetType(typeName) ?? throw new SerializationException(
            $"Could not resolve actor type [{PeerText.ForLog(typeName)}] during DaemonMsgCreate deserialization."));
}
