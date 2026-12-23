//-----------------------------------------------------------------------
// <copyright file="SystemMessageMessagePackSerializer.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Dispatch.SysMsg;
using Akka.Serialization;
using Akka.Serialization.V2;

namespace Akka.Remote.Serialization;

/// <summary>
/// Maps system messages defined in Akka to the generated MessagePack protocol. Legacy id 22
/// remains registered for reads, and id 62 writes only under the Serialization V2 switch.
/// </summary>
internal sealed class SystemMessageMessagePackSerializer(ExtendedActorSystem system) : SerializerV2(system)
{
    internal const int SerializerId = 62;
    private readonly SystemMessageMessagePackCodec _codec = new(system);

    public override int Identifier => SerializerId;

    public override string Manifest(object obj) => obj switch
    {
        Create => SystemMessageManifests.Create,
        Recreate => SystemMessageManifests.Recreate,
        Suspend => SystemMessageManifests.Suspend,
        Resume => SystemMessageManifests.Resume,
        Terminate => SystemMessageManifests.Terminate,
        Supervise => SystemMessageManifests.Supervise,
        Watch value when value.GetType() == typeof(Watch) => SystemMessageManifests.Watch,
        Unwatch => SystemMessageManifests.Unwatch,
        Failed => SystemMessageManifests.Failed,
        DeathWatchNotification => SystemMessageManifests.DeathWatchNotification,
        _ => throw Unsupported(obj)
    };

    public override byte[] ToBinary(object obj) => _codec.ToBinary(ToWire(obj));

    public override int Serialize(object obj, IBufferWriter<byte> writer)
    {
        var wire = ToWire(obj);
        if (wire is not (CreateWire { Cause: not null } or RecreateWire { Cause: not null }
            or ResumeWire { Cause: not null } or FailedWire { Cause: not null }))
            return _codec.Serialize(wire, writer);

        // Exception getters are user code and a late failure must leave the caller's buffer intact.
        using var staged = new PooledPayloadWriter();
        _codec.Serialize(wire, staged);
        staged.WrittenSpan.CopyTo(writer.GetSpan(staged.WrittenCount));
        writer.Advance(staged.WrittenCount);
        return staged.WrittenCount;
    }

    public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest)
        => FromWire(_codec.Deserialize(bytes, manifest));

    public override object Deserialize(ReadOnlySequence<byte> bytes, ReadOnlySequence<byte> manifest)
        => FromWire(_codec.Deserialize(bytes, manifest));

    private static ISystemMessageWire ToWire(object obj) => obj switch
    {
        Create value => new CreateWire(value.Failure),
        Recreate value => new RecreateWire(value.Cause),
        Suspend => SuspendWire.Instance,
        Resume value => new ResumeWire(value.CausedByFailure),
        Terminate => TerminateWire.Instance,
        Supervise value => new SuperviseWire(Path(value.Child), value.Async),
        Watch value when value.GetType() == typeof(Watch) => new WatchWire(Path(value.Watchee), Path(value.Watcher)),
        Unwatch value => new UnwatchWire(Path(value.Watchee), Path(value.Watcher)),
        Failed value => new FailedWire(Path(value.Child), value.Cause, value.Uid),
        DeathWatchNotification value => new DeathWatchNotificationWire(
            Path(value.Actor), value.ExistenceConfirmed, value.AddressTerminated),
        _ => throw Unsupported(obj)
    };

    private SystemMessage FromWire(object wire) => wire switch
    {
        CreateWire value => new Create(value.Cause switch
        {
            null => null,
            ActorInitializationException initialization => initialization,
            Exception cause => new ActorInitializationException(cause.Message, cause)
        }),
        RecreateWire value => new Recreate(value.Cause),
        SuspendWire => new Suspend(),
        ResumeWire value => new Resume(value.Cause),
        TerminateWire => new Terminate(),
        SuperviseWire value => new Supervise(Resolve(value.Child), value.Async),
        WatchWire value => new Watch((IInternalActorRef)Resolve(value.Watchee)!, (IInternalActorRef)Resolve(value.Watcher)!),
        UnwatchWire value => new Unwatch((IInternalActorRef)Resolve(value.Watchee)!, (IInternalActorRef)Resolve(value.Watcher)!),
        FailedWire value => new Failed(Resolve(value.Child), value.Cause, value.Uid),
        DeathWatchNotificationWire value => new DeathWatchNotification(system.Provider.ResolveActorRef(value.Actor),
            value.ExistenceConfirmed, value.AddressTerminated),
        _ => throw new SerializationException($"Unsupported system-message payload [{wire.GetType()}].")
    };

    private static string Path(IActorRef? actor) => Akka.Serialization.Serialization.SerializedActorPath(actor);
    private IActorRef? Resolve(string path) => string.IsNullOrEmpty(path) ? null : system.Provider.ResolveActorRef(path);

    private static ArgumentException Unsupported(object obj)
        => new($"Unsupported system message [{obj?.GetType()}].", nameof(obj));
}

internal static class SystemMessageManifests
{
    internal const string Create = "Akka.Dispatch.SysMsg.Create, Akka";
    internal const string Recreate = "Akka.Dispatch.SysMsg.Recreate, Akka";
    internal const string Suspend = "Akka.Dispatch.SysMsg.Suspend, Akka";
    internal const string Resume = "Akka.Dispatch.SysMsg.Resume, Akka";
    internal const string Terminate = "Akka.Dispatch.SysMsg.Terminate, Akka";
    internal const string Supervise = "Akka.Dispatch.SysMsg.Supervise, Akka";
    internal const string Watch = "Akka.Dispatch.SysMsg.Watch, Akka";
    internal const string Unwatch = "Akka.Dispatch.SysMsg.Unwatch, Akka";
    internal const string Failed = "Akka.Dispatch.SysMsg.Failed, Akka";
    internal const string DeathWatchNotification = "Akka.Dispatch.SysMsg.DeathWatchNotification, Akka";
}

[AkkaSerializer<ISystemMessageWire>("akka-system-msg-v2", SystemMessageMessagePackSerializer.SerializerId)]
[AkkaSerializerFormatter<Exception, ExceptionMessagePackFormatter>]
internal sealed partial class SystemMessageMessagePackCodec : AkkaSerializer
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}

internal interface ISystemMessageWire;

[AkkaSerializable(Manifest = SystemMessageManifests.Create)]
internal sealed record CreateWire([property: AkkaField(1)] Exception? Cause) : ISystemMessageWire;

[AkkaSerializable(Manifest = SystemMessageManifests.Recreate)]
internal sealed record RecreateWire([property: AkkaField(1)] Exception? Cause) : ISystemMessageWire;

[AkkaSerializable(Manifest = SystemMessageManifests.Suspend, AllowEmpty = true)]
internal sealed record SuspendWire : ISystemMessageWire
{
    public static SuspendWire Instance { get; } = new();
}

[AkkaSerializable(Manifest = SystemMessageManifests.Resume)]
internal sealed record ResumeWire([property: AkkaField(1)] Exception? Cause) : ISystemMessageWire;

[AkkaSerializable(Manifest = SystemMessageManifests.Terminate, AllowEmpty = true)]
internal sealed record TerminateWire : ISystemMessageWire
{
    public static TerminateWire Instance { get; } = new();
}

[AkkaSerializable(Manifest = SystemMessageManifests.Supervise)]
internal sealed record SuperviseWire([property: AkkaField(1)] string Child, [property: AkkaField(2)] bool Async) : ISystemMessageWire;

[AkkaSerializable(Manifest = SystemMessageManifests.Watch)]
internal sealed record WatchWire([property: AkkaField(1)] string Watchee, [property: AkkaField(2)] string Watcher) : ISystemMessageWire;

[AkkaSerializable(Manifest = SystemMessageManifests.Unwatch)]
internal sealed record UnwatchWire([property: AkkaField(1)] string Watchee, [property: AkkaField(2)] string Watcher) : ISystemMessageWire;

[AkkaSerializable(Manifest = SystemMessageManifests.Failed)]
internal sealed record FailedWire([property: AkkaField(1)] string Child, [property: AkkaField(2)] Exception? Cause,
    [property: AkkaField(3)] long Uid) : ISystemMessageWire;

[AkkaSerializable(Manifest = SystemMessageManifests.DeathWatchNotification)]
internal sealed record DeathWatchNotificationWire([property: AkkaField(1)] string Actor,
    [property: AkkaField(2)] bool ExistenceConfirmed, [property: AkkaField(3)] bool AddressTerminated) : ISystemMessageWire;
