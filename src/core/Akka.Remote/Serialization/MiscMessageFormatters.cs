//-----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
//-----------------------------------------------------------------------

#nullable enable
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

    public void Write(ref BufferWriterWriteBuffer writer, IActorRef value) =>
        writer.WriteString(value is Nobody ? NobodyPath : AkkaSerialization.SerializedActorPath(value));

    public IActorRef Read(ref MessagePackReader reader)
    {
        var path = reader.ReadString() ?? throw new SerializationException("Missing actor reference path.");
        return path switch
        {
            // An actor selection that matched nothing answers with a null subject, written as an empty path.
            "" => ActorRefs.NoSender!,
            NobodyPath => ActorRefs.Nobody,
            _ => system.Provider.ResolveActorRef(path)
        };
    }

    public int SizeOf(IActorRef value) =>
        value is Nobody ? MessagePackSizes.SizeOfString(NobodyPath) : MessagePackSizes.SizeOfActorRef(value);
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

internal static class MiscExactType
{
    // The generator checks this for the types it writes itself, but not for a type with a formatter.
    internal static void Require<T>(T value) where T : class
    {
        if (value.GetType() != typeof(T))
            throw new SerializationException(
                $"Runtime type [{value.GetType()}] cannot be written as [{typeof(T)}]. Bind the subclass to its own serializer.");
    }
}

internal sealed class MiscDefaultResizerFormatter : IAkkaMessagePackFormatter<DefaultResizer>
{
    private const int FieldCount = 7;

    public void Write(ref BufferWriterWriteBuffer writer, DefaultResizer value)
    {
        MiscExactType.Require(value);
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

internal sealed partial class MiscMessageMessagePackSerializer
{
    internal sealed class StatusFailureFormatter(MiscMessageMessagePackSerializer serializer) : IAkkaMessagePackFormatter<Status.Failure>
    {
        private readonly ExceptionMessagePackFormatter _exception = new();

        public void Write(ref BufferWriterWriteBuffer writer, Status.Failure value)
        {
            writer.WriteArrayHeader(2);
            if (value.Cause is { } cause)
                _exception.Write(ref writer, cause);
            else
                writer.WriteNil();
            serializer.WriteEnvelopePayload(ref writer, value.State);
        }

        public Status.Failure Read(ref MessagePackReader reader) => Read(ref reader, default);

        public Status.Failure Read(ref MessagePackReader reader, in ReadOnlySequence<byte> source)
        {
            var count = reader.ReadArrayHeader();
            if (count < 2)
                throw new SerializationException("Incomplete failure status.");
            var cause = reader.TryReadNil() ? null : _exception.Read(ref reader);
            var state = serializer.ReadEnvelopePayload(ref reader, in source);
            for (var index = 2; index < count; index++)
                reader.Skip();
            return new Status.Failure(cause, state);
        }

        public int SizeOf(Status.Failure value)
        {
            if (value.Cause is not null)
                return SerializerV2.UnknownSize;
            var stateSize = serializer.SizeOfEnvelopePayload(value.State);
            return stateSize < 0
                ? SerializerV2.UnknownSize
                : checked(MessagePackSizes.SizeOfArrayHeader(2) + MessagePackSizes.SizeOfNil() + stateSize);
        }
    }

    internal sealed class ResizerPayloadFormatter(MiscMessageMessagePackSerializer serializer) : IAkkaMessagePackFormatter<Resizer>
    {
        public void Write(ref BufferWriterWriteBuffer writer, Resizer value) => serializer.WriteEnvelopePayload(ref writer, value);

        public Resizer Read(ref MessagePackReader reader) => Read(ref reader, default);

        public Resizer Read(ref MessagePackReader reader, in ReadOnlySequence<byte> source) =>
            serializer.ReadEnvelopePayload<Resizer>(ref reader, in source);

        public int SizeOf(Resizer value) => serializer.SizeOfEnvelopePayload(value);
    }

    internal sealed class FromConfigFormatter(MiscMessageMessagePackSerializer serializer) : IAkkaMessagePackFormatter<FromConfig>
    {
        public void Write(ref BufferWriterWriteBuffer writer, FromConfig value)
        {
            MiscExactType.Require(value);
            if (UsesSingleton(value))
            {
                writer.WriteNil();
                return;
            }

            writer.WriteArrayHeader(2);
            serializer.WriteEnvelopePayload(ref writer, value.Resizer);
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
            var resizer = (Resizer?)serializer.ReadEnvelopePayload(ref reader, in source);
            var dispatcher = Pool.NormalizeRouterDispatcher(reader.ReadString()!);
            for (var index = 2; index < count; index++)
                reader.Skip();
            return new FromConfig(resizer, Pool.DefaultSupervisorStrategy, dispatcher);
        }

        public int SizeOf(FromConfig value)
        {
            if (UsesSingleton(value))
                return MessagePackSizes.SizeOfNil();
            var resizerSize = serializer.SizeOfEnvelopePayload(value.Resizer);
            return resizerSize < 0
                ? SerializerV2.UnknownSize
                : checked(MessagePackSizes.SizeOfArrayHeader(2) + resizerSize + MessagePackSizes.SizeOfString(value.RouterDispatcher));
        }

        private static bool UsesSingleton(FromConfig value) =>
            ReferenceEquals(value, FromConfig.Instance) ||
            (value.Resizer is null && string.IsNullOrEmpty(value.RouterDispatcher));
    }

    internal sealed class RemoteRouterConfigFormatter(MiscMessageMessagePackSerializer serializer) : IAkkaMessagePackFormatter<RemoteRouterConfig>
    {
        private static readonly AddressFormatter Address = new();

        public void Write(ref BufferWriterWriteBuffer writer, RemoteRouterConfig value)
        {
            writer.WriteArrayHeader(2);
            serializer.WriteEnvelopePayload(ref writer, value.Local);
            writer.WriteArrayHeader(value.Nodes.Count);
            foreach (var node in value.Nodes)
                Address.Write(ref writer, node);
        }

        public RemoteRouterConfig Read(ref MessagePackReader reader) => Read(ref reader, default);

        public RemoteRouterConfig Read(ref MessagePackReader reader, in ReadOnlySequence<byte> source)
        {
            var count = reader.ReadArrayHeader();
            if (count < 2)
                throw new SerializationException("Incomplete remote router.");
            var pool = serializer.ReadEnvelopePayload<Pool>(ref reader, in source);
            var nodes = new Address[reader.ReadArrayHeader()];
            for (var index = 0; index < nodes.Length; index++)
                nodes[index] = Address.Read(ref reader);
            for (var index = 2; index < count; index++)
                reader.Skip();
            return new RemoteRouterConfig(pool, nodes);
        }

        public int SizeOf(RemoteRouterConfig value)
        {
            var poolSize = serializer.SizeOfEnvelopePayload(value.Local);
            if (poolSize < 0)
                return SerializerV2.UnknownSize;
            var size = checked(MessagePackSizes.SizeOfArrayHeader(2) + poolSize +
                MessagePackSizes.SizeOfArrayHeader(value.Nodes.Count));
            foreach (var node in value.Nodes)
                size = checked(size + Address.SizeOf(node));
            return size;
        }
    }
}
