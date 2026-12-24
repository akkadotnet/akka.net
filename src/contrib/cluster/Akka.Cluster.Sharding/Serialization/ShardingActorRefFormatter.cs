// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>

#nullable enable
using Akka.Actor;
using Akka.Serialization.V2;
using MessagePack;
using SerializerFoundation;
using ActorSerialization = Akka.Serialization.Serialization;

namespace Akka.Cluster.Sharding.Serialization;

/// <summary>
/// Uses the same transport-aware actor paths as the default V2 actor-ref codec.
/// An empty path is resolved by the receiving provider as it is in id 13.
/// </summary>
internal sealed class ShardingActorRefFormatter(ExtendedActorSystem system) : IAkkaMessagePackFormatter<IActorRef>
{
    public void Write(ref BufferWriterWriteBuffer writer, IActorRef value) =>
        writer.WriteString(ActorSerialization.SerializedActorPath(value));

    public IActorRef Read(ref MessagePackReader reader) =>
        system.Provider.ResolveActorRef(reader.ReadString() ?? string.Empty);

    public int SizeOf(IActorRef value) => MessagePackSizes.SizeOfActorRef(value);
}
