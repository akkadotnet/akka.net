//-----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Configuration;
using Akka.Remote.Routing;
using Akka.Routing;
using Akka.Serialization;
using Akka.Serialization.V2;
using MessagePack;
using SerializerFoundation;
using AkkaSerialization = Akka.Serialization.Serialization;

namespace Akka.Remote.Serialization;

internal sealed class MiscActorRefFormatter(ExtendedActorSystem system) : IAkkaMessagePackFormatter<IActorRef>
{
    private const string NobodyPath = "nobody";

    public void Write(ref BufferWriterWriteBuffer writer, IActorRef value) => writer.WriteString(Path(value));

    public IActorRef Read(ref MessagePackReader reader)
    {
        var path = reader.ReadString() ?? throw new SerializationException("Missing actor reference path.");
        return path == NobodyPath ? ActorRefs.Nobody : system.Provider.ResolveActorRef(path);
    }

    public int SizeOf(IActorRef value) => MessagePackSizes.SizeOfString(Path(value));

    private static string Path(IActorRef value) =>
        value is Nobody ? NobodyPath : AkkaSerialization.SerializedActorPath(value);
}

internal sealed class MiscConfigFormatter : IAkkaMessagePackFormatter<Config>
{
    public void Write(ref BufferWriterWriteBuffer writer, Config value) => writer.WriteString(Render(value));

    public Config Read(ref MessagePackReader reader)
    {
        var text = reader.ReadString() ?? throw new SerializationException("Missing configuration text.");
        return text.Length == 0 ? Config.Empty : ConfigurationFactory.ParseString(text);
    }

    public int SizeOf(Config value) => value.IsEmpty ? MessagePackSizes.SizeOfString(string.Empty) : SerializerV2.UnknownSize;

    private static string Render(Config config) => config.IsEmpty ? string.Empty : config.Root.ToString();
}

internal sealed class MiscRemoteScopeFormatter : IAkkaMessagePackFormatter<RemoteScope>
{
    public void Write(ref BufferWriterWriteBuffer writer, RemoteScope value) => MiscAddressFormat.Write(ref writer, value.Address);

    public RemoteScope Read(ref MessagePackReader reader) => new(MiscAddressFormat.Read(ref reader));

    public int SizeOf(RemoteScope value) => MiscAddressFormat.Formatter.SizeOf(value.Address);
}

internal static class MiscAddressFormat
{
    internal static readonly AddressFormatter Formatter = new();

    internal static void Write(ref BufferWriterWriteBuffer writer, Address address)
    {
        if (address.Host is null)
            throw new ArgumentException("A remote routing address requires a hostname.", nameof(address));
        Formatter.Write(ref writer, address);
    }

    internal static Address Read(ref MessagePackReader reader)
    {
        var address = Formatter.Read(ref reader);
        if (address.Host is null)
            throw new SerializationException("Missing remote routing hostname.");
        return address.Port == 0 ? new Address(address.Protocol, address.System, address.Host) : address;
    }
}

internal sealed class MiscDefaultResizerFormatter : IAkkaMessagePackFormatter<DefaultResizer>
{
    private const int FieldCount = 7;

    public void Write(ref BufferWriterWriteBuffer writer, DefaultResizer value)
    {
        writer.WriteArrayHeader(FieldCount);
        writer.WriteInt32(value.LowerBound);
        writer.WriteInt32(value.UpperBound);
        writer.WriteInt32(value.PressureThreshold);
        writer.WriteDouble(value.RampupRate);
        writer.WriteDouble(value.BackoffThreshold);
        writer.WriteDouble(value.BackoffRate);
        writer.WriteInt32(value.MessagesPerResize);
    }

    public DefaultResizer Read(ref MessagePackReader reader)
    {
        var count = reader.ReadArrayHeader();
        if (count < FieldCount)
            throw new SerializationException("Incomplete default resizer.");
        var resizer = new DefaultResizer(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(),
            reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble(), reader.ReadInt32());
        for (var index = FieldCount; index < count; index++)
            reader.Skip();
        return resizer;
    }

    public int SizeOf(DefaultResizer value) =>
        MessagePackSizes.SizeOfArrayHeader(FieldCount) +
        MessagePackSizes.SizeOfInt32(value.LowerBound) + MessagePackSizes.SizeOfInt32(value.UpperBound) +
        MessagePackSizes.SizeOfInt32(value.PressureThreshold) + MessagePackSizes.SizeOfDouble(value.RampupRate) +
        MessagePackSizes.SizeOfDouble(value.BackoffThreshold) + MessagePackSizes.SizeOfDouble(value.BackoffRate) +
        MessagePackSizes.SizeOfInt32(value.MessagesPerResize);
}

internal sealed partial class MiscMessageMessagePackCodec
{
    // Only the standalone AR manifest maps Nobody to a sentinel. ActorIdentity resolves the
    // subject through the provider, where an empty path represents an unresolved selection.
    // Nobody has no transport address, so preserve its unqualified marker for that lookup.
    internal sealed class ActorIdentityFormatter(MiscMessageMessagePackCodec codec) : IAkkaMessagePackFormatter<ActorIdentity>
    {
        public void Write(ref BufferWriterWriteBuffer writer, ActorIdentity value)
        {
            writer.WriteArrayHeader(2);
            codec.WriteEnvelopePayload(ref writer, value.MessageId);
            if (value.Subject is Nobody)
                writer.WriteString(value.Subject.Path.ToSerializationFormat());
            else
                WriteActorRef(ref writer, value.Subject);
        }

        public ActorIdentity Read(ref MessagePackReader reader) => Read(ref reader, default);

        public ActorIdentity Read(ref MessagePackReader reader, in ReadOnlySequence<byte> source)
        {
            var count = reader.ReadArrayHeader();
            if (count < 2)
                throw new SerializationException("Incomplete actor identity.");
            var id = codec.ReadEnvelopePayload(ref reader, in source);
            var subject = codec.ReadActorRef(ref reader);
            for (var index = 2; index < count; index++)
                reader.Skip();
            return new ActorIdentity(id, subject);
        }

        public int SizeOf(ActorIdentity value)
        {
            var idSize = codec.SizeOfEnvelopePayload(value.MessageId);
            return idSize < 0
                ? SerializerV2.UnknownSize
                : checked(MessagePackSizes.SizeOfArrayHeader(2) + idSize + (value.Subject is Nobody
                    ? MessagePackSizes.SizeOfString(value.Subject.Path.ToSerializationFormat())
                    : MessagePackSizes.SizeOfActorRef(value.Subject)));
        }
    }

    internal sealed class StatusFailureFormatter(MiscMessageMessagePackCodec codec) : IAkkaMessagePackFormatter<Status.Failure>
    {
        private readonly ExceptionMessagePackFormatter _exception = new();

        public void Write(ref BufferWriterWriteBuffer writer, Status.Failure value)
        {
            writer.WriteArrayHeader(2);
            if (value.Cause is { } cause)
                _exception.Write(ref writer, cause);
            else
                writer.WriteNil();
            codec.WriteEnvelopePayload(ref writer, value.State);
        }

        public Status.Failure Read(ref MessagePackReader reader) => Read(ref reader, default);

        public Status.Failure Read(ref MessagePackReader reader, in ReadOnlySequence<byte> source)
        {
            var count = reader.ReadArrayHeader();
            if (count < 2)
                throw new SerializationException("Incomplete failure status.");
            var cause = reader.TryReadNil() ? null : _exception.Read(ref reader);
            var state = codec.ReadEnvelopePayload(ref reader, in source);
            for (var index = 2; index < count; index++)
                reader.Skip();
            return new Status.Failure(cause, state);
        }

        public int SizeOf(Status.Failure value)
        {
            if (value.Cause is not null)
                return SerializerV2.UnknownSize;
            var stateSize = codec.SizeOfEnvelopePayload(value.State);
            return stateSize < 0
                ? SerializerV2.UnknownSize
                : checked(MessagePackSizes.SizeOfArrayHeader(2) + MessagePackSizes.SizeOfNil() + stateSize);
        }
    }

    internal sealed class ResizerPayloadFormatter(MiscMessageMessagePackCodec codec) : IAkkaMessagePackFormatter<Resizer>
    {
        public void Write(ref BufferWriterWriteBuffer writer, Resizer value) => codec.WriteEnvelopePayload(ref writer, value);

        public Resizer Read(ref MessagePackReader reader) => Read(ref reader, default);

        public Resizer Read(ref MessagePackReader reader, in ReadOnlySequence<byte> source) =>
            codec.ReadEnvelopePayload<Resizer>(ref reader, in source);

        public int SizeOf(Resizer value) => codec.SizeOfEnvelopePayload(value);
    }

    internal sealed class FromConfigFormatter(MiscMessageMessagePackCodec codec) : IAkkaMessagePackFormatter<FromConfig>
    {
        public void Write(ref BufferWriterWriteBuffer writer, FromConfig value)
        {
            if (UsesSingleton(value))
            {
                writer.WriteNil();
                return;
            }

            writer.WriteArrayHeader(2);
            codec.WriteEnvelopePayload(ref writer, value.Resizer);
            writer.WriteString(value.RouterDispatcher);
        }

        public FromConfig Read(ref MessagePackReader reader) => Read(ref reader, default);

        public FromConfig Read(ref MessagePackReader reader, in ReadOnlySequence<byte> source)
        {
            if (reader.TryReadNil())
                return FromConfig.Instance;

            var count = reader.ReadArrayHeader();
            if (count < 2)
                throw new SerializationException("Incomplete FromConfig router.");
            var resizer = (Resizer?)codec.ReadEnvelopePayload(ref reader, in source);
            var dispatcher = Pool.NormalizeRouterDispatcher(reader.ReadString()!);
            for (var index = 2; index < count; index++)
                reader.Skip();
            return new FromConfig(resizer, Pool.DefaultSupervisorStrategy, dispatcher);
        }

        public int SizeOf(FromConfig value)
        {
            if (UsesSingleton(value))
                return MessagePackSizes.SizeOfNil();
            var resizerSize = codec.SizeOfEnvelopePayload(value.Resizer);
            return resizerSize < 0
                ? SerializerV2.UnknownSize
                : checked(MessagePackSizes.SizeOfArrayHeader(2) + resizerSize + MessagePackSizes.SizeOfString(value.RouterDispatcher));
        }

        private static bool UsesSingleton(FromConfig value) =>
            ReferenceEquals(value, FromConfig.Instance) ||
            (value.Resizer is null && string.IsNullOrEmpty(value.RouterDispatcher));
    }

    internal sealed class RemoteRouterConfigFormatter(MiscMessageMessagePackCodec codec) : IAkkaMessagePackFormatter<RemoteRouterConfig>
    {
        public void Write(ref BufferWriterWriteBuffer writer, RemoteRouterConfig value)
        {
            writer.WriteArrayHeader(2);
            codec.WriteEnvelopePayload(ref writer, value.Local);
            writer.WriteArrayHeader(value.Nodes.Count);
            foreach (var node in value.Nodes)
                MiscAddressFormat.Write(ref writer, node);
        }

        public RemoteRouterConfig Read(ref MessagePackReader reader) => Read(ref reader, default);

        public RemoteRouterConfig Read(ref MessagePackReader reader, in ReadOnlySequence<byte> source)
        {
            var count = reader.ReadArrayHeader();
            if (count < 2)
                throw new SerializationException("Incomplete remote router.");
            var pool = codec.ReadEnvelopePayload<Pool>(ref reader, in source);
            var nodes = new Address[reader.ReadArrayHeader()];
            for (var index = 0; index < nodes.Length; index++)
                nodes[index] = MiscAddressFormat.Read(ref reader);
            for (var index = 2; index < count; index++)
                reader.Skip();
            return new RemoteRouterConfig(pool, nodes);
        }

        public int SizeOf(RemoteRouterConfig value)
        {
            var poolSize = codec.SizeOfEnvelopePayload(value.Local);
            if (poolSize < 0)
                return SerializerV2.UnknownSize;
            var size = checked(MessagePackSizes.SizeOfArrayHeader(2) + poolSize +
                MessagePackSizes.SizeOfArrayHeader(value.Nodes.Count));
            foreach (var node in value.Nodes)
                size = checked(size + MiscAddressFormat.Formatter.SizeOf(node));
            return size;
        }
    }
}
