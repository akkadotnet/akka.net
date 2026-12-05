//-----------------------------------------------------------------------
// <copyright file="ReliableDeliverySerializer.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection;
using Akka.Actor;
using Akka.Cluster.Serialization.Proto.Msg;
using Akka.Delivery;
using Akka.Delivery.Internal;
using Akka.Remote.Serialization;
using Akka.Remote.Serialization.Proto.Msg;
using Akka.Serialization;
using Akka.Util;
using Google.Protobuf;

namespace Akka.Cluster.Serialization;

/// <summary>
/// INTERNAL API
/// </summary>
internal sealed class ReliableDeliverySerializer : SerializerWithStringManifest
{
    private readonly WrappedPayloadSupport _payloadSupport;
    private const string SequencedMessageManifest = "a";
    private const string AckManifest = "b";
    private const string RequestManifest = "c";
    private const string ResendManifest = "d";
    private const string RegisterConsumerManifest = "e";

    // durable queue manifests
    private const string DurableQueueMessageSentManifest = "f";
    private const string DurableQueueConfirmedManifest = "g";
    private const string DurableQueueStateManifest = "h";
    private const string DurableQueueCleanupManifest = "i";

    public ReliableDeliverySerializer(ExtendedActorSystem system) : base(system)
    {
        _payloadSupport = new WrappedPayloadSupport(system);
    }

    /// <inheritdoc />
    public override int Identifier => 36;

    public override byte[] ToBinary(object obj)
    {
        switch (obj)
        {
            case ConsumerController.ISequencedMessage sequencedMessage:
                return SequencedMessageToProto(sequencedMessage).ToByteArray();
            case ProducerController.Ack ack:
                return AckToProto(ack).ToByteArray();
            case ProducerController.Request request:
                return RequestToProto(request).ToByteArray();
            case ProducerController.Resend resend:
                return ResendToProto(resend).ToByteArray();
            case ProducerController.IRegisterConsumer registerConsumer:
                return RegisterConsumerToProto(registerConsumer).ToByteArray();
            case DurableProducerQueue.IMessageSent messageSent:
                return DurableQueueMessageSentToProto(messageSent).ToByteArray();
            case DurableProducerQueue.Confirmed confirmed:
                return DurableQueueConfirmedToProto(confirmed).ToByteArray();
            case DurableProducerQueue.IState state:
                return DurableQueueStateToProto(state).ToByteArray();
            case DurableProducerQueue.Cleanup cleanup:
                return DurableQueueCleanupToProto(cleanup).ToByteArray();
            default:
                throw new ArgumentException($"Unimplemented serialization of message [{obj.GetType()}] in [{GetType()}]");
        }
    }

    public override object FromBinary(byte[] bytes, string manifest)
    {
        switch (manifest)
        {
            case SequencedMessageManifest:
                return SequencedMessageFromBinary(bytes);
            case AckManifest:
                return AckFromProto(Ack.Parser.ParseFrom(bytes));
            case RequestManifest:
                return RequestFromProto(Request.Parser.ParseFrom(bytes));
            case ResendManifest:
                return ResendFromProto(Resend.Parser.ParseFrom(bytes));
            case RegisterConsumerManifest:
                return RegisterConsumerFromProto(RegisterConsumer.Parser.ParseFrom(bytes));
            case DurableQueueMessageSentManifest:
                return DurableQueueMessageSentFromProto(MessageSent.Parser.ParseFrom(bytes));
            case DurableQueueConfirmedManifest:
                return DurableQueueConfirmedFromProto(Confirmed.Parser.ParseFrom(bytes));
            case DurableQueueStateManifest:
                return DurableQueueStateFromProto(State.Parser.ParseFrom(bytes));
            case DurableQueueCleanupManifest:
                return DurableQueueCleanupFromProto(Cleanup.Parser.ParseFrom(bytes));
            default:
                throw new ArgumentException($"Unimplemented deserialization of message with manifest [{manifest}] in [{GetType()}]");
        }
    }

    public override string Manifest(object o)
    {
        switch (o)
        {
            case ConsumerController.ISequencedMessage _:
                return SequencedMessageManifest;
            case ProducerController.Ack _:
                return AckManifest;
            case ProducerController.Request _:
                return RequestManifest;
            case ProducerController.Resend _:
                return ResendManifest;
            case ProducerController.IRegisterConsumer _:
                return RegisterConsumerManifest;
            case DurableProducerQueue.IMessageSent _:
                return DurableQueueMessageSentManifest;
            case DurableProducerQueue.Confirmed _:
                return DurableQueueConfirmedManifest;
            case DurableProducerQueue.IState _:
                return DurableQueueStateManifest;
            case DurableProducerQueue.Cleanup _:
                return DurableQueueCleanupManifest;
            default:
                throw new ArgumentException($"Can't serialize object of type [{o.GetType()}] in [{GetType()}]");
        }
    }

    #region ToBinary

    private static TypeDescriptor GetTypeDescriptor(Type t)
    {
        var typeInfo = new TypeDescriptor();
        typeInfo.TypeName = t.TypeQualifiedName();
        return typeInfo;
    }

    private SequencedMessage SequencedMessageToProto(ConsumerController.ISequencedMessage sequencedMessage)
    {
        var msgType = sequencedMessage.PayloadType;

        MethodInfo method = typeof(ReliableDeliverySerializer).GetMethod(nameof(SequencedMessageToProtoGeneric),
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo generic = method.MakeGenericMethod(msgType);
        return (SequencedMessage)generic.Invoke(this, new object[] { sequencedMessage })!;
    }

    private SequencedMessage SequencedMessageToProtoGeneric<T>(ConsumerController.ISequencedMessage uncasted)
    {
        var sequencedMessage = (ConsumerController.SequencedMessage<T>)uncasted;
        var sequencedMessageBuilder = new SequencedMessage();
        var typeDescriptor = GetTypeDescriptor(typeof(T));
        var payload = sequencedMessage.Message.IsMessage
            ? _payloadSupport.PayloadToProto(sequencedMessage.Message.Message)
            : ChunkedMessageToProto(sequencedMessage.Message.Chunk!.Value);

        sequencedMessageBuilder.TypeInfo = typeDescriptor;
        sequencedMessageBuilder.SeqNr = sequencedMessage.SeqNr;
        sequencedMessageBuilder.Message = payload;
        sequencedMessageBuilder.Ack = sequencedMessage.Ack;
        sequencedMessageBuilder.FirstChunk = sequencedMessage.IsFirstChunk;
        sequencedMessageBuilder.LastChunk = sequencedMessage.IsLastChunk;
        sequencedMessageBuilder.ProducerId = sequencedMessage.ProducerId;
        sequencedMessageBuilder.First = sequencedMessage.First;
        sequencedMessageBuilder.ProducerControllerRef =
            Akka.Serialization.Serialization.SerializedActorPath(sequencedMessage.ProducerController);
        sequencedMessageBuilder.IsChunk = !sequencedMessage.Message.IsMessage;
        return sequencedMessageBuilder;
    }

    private static Payload ChunkedMessageToProto(ChunkedMessage message)
    {
        var builder = new Payload();
        // TODO: reduce allocations
        builder.Message = ByteString.CopyFrom(message.SerializedMessage.ToArray());
        builder.MessageManifest = ByteString.CopyFromUtf8(message.Manifest);
        builder.SerializerId = message.SerializerId;
        return builder;
    }

    // create method to convert Ack to Proto
    private static Ack AckToProto(ProducerController.Ack ack)
    {
        var builder = new Ack();
        builder.ConfirmedSeqNr = ack.ConfirmedSeqNr;
        return builder;
    }

    // create method to convert Request to Proto
    private static Request RequestToProto(ProducerController.Request request)
    {
        var builder = new Request();
        builder.RequestUpToSeqNr = request.RequestUpToSeqNr;
        builder.ConfirmedSeqNr = request.ConfirmedSeqNr;
        builder.SupportResend = request.SupportResend;
        builder.ViaTimeout = request.ViaTimeout;
        return builder;
    }

    // create method to convert Resend to Proto
    private static Resend ResendToProto(ProducerController.Resend resend)
    {
        var builder = new Resend();
        builder.FromSeqNr = resend.FromSeqNr;
        return builder;
    }

    // create method to convert RegisterConsumer to Proto
    private RegisterConsumer RegisterConsumerToProto(ProducerController.IRegisterConsumer registerConsumer)
    {
        MethodInfo method = typeof(ReliableDeliverySerializer).GetMethod(nameof(RegisterConsumerToProtoGeneric),
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo generic = method.MakeGenericMethod(registerConsumer.ConsumerType);
        return ((RegisterConsumer)generic.Invoke(this, new object[] { registerConsumer })!);
    }

    private RegisterConsumer RegisterConsumerToProtoGeneric<T>(ProducerController.IRegisterConsumer uncasted)
    {
        var registerConsumer = (ProducerController.RegisterConsumer<T>)uncasted;
        var registerConsumerBuilder = new RegisterConsumer();
        var typeDescriptor = GetTypeDescriptor(typeof(T));
        registerConsumerBuilder.TypeInfo = typeDescriptor;
        registerConsumerBuilder.ConsumerControllerRef =
            Akka.Serialization.Serialization.SerializedActorPath(registerConsumer.ConsumerController);
        return registerConsumerBuilder;
    }

    // create method to convert DurableQueueMessageSent to Proto
    private MessageSent DurableQueueMessageSentToProto(DurableProducerQueue.IMessageSent messageSent)
    {
        var type = messageSent.MessageType;
        var method = typeof(ReliableDeliverySerializer).GetMethod(nameof(DurableQueueMessageSentToProtoGeneric),
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        var generic = method.MakeGenericMethod(type);
        return ((MessageSent)generic.Invoke(this, new object[] { messageSent })!);
    }

    private MessageSent DurableQueueMessageSentToProtoGeneric<T>(DurableProducerQueue.IMessageSent uncasted)
    {
        var messageSent = (DurableProducerQueue.MessageSent<T>)uncasted;
        var messageSentBuilder = new MessageSent();
        var typeDescriptor = GetTypeDescriptor(typeof(T));

        // message or chunk handling
        messageSentBuilder.Message = messageSent.Message.IsMessage
            ? _payloadSupport.PayloadToProto(messageSent.Message.Message)
            : ChunkedMessageToProto(messageSent.Message.Chunk!.Value);

        messageSentBuilder.TypeInfo = typeDescriptor;
        messageSentBuilder.SeqNr = messageSent.SeqNr;
        messageSentBuilder.LastChunk = messageSent.IsLastChunk;
        messageSentBuilder.FirstChunk = messageSent.IsFirstChunk;
        messageSentBuilder.Qualifier = messageSent.ConfirmationQualifier;
        messageSentBuilder.Timestamp = messageSent.Timestamp;
        messageSentBuilder.Ack = messageSent.Ack;
        messageSentBuilder.IsChunk = !messageSent.Message.IsMessage;
        return messageSentBuilder;
    }

    // create method to convert DurableQueue.State to proto
    private State DurableQueueStateToProto(DurableProducerQueue.IState state)
    {
        var type = state.MessageType;
        var method = typeof(ReliableDeliverySerializer).GetMethod(nameof(DurableQueueStateToProtoGeneric),
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        var generic = method.MakeGenericMethod(type);
        return ((State)generic.Invoke(this, new object[] { state })!);
    }

    private State DurableQueueStateToProtoGeneric<T>(DurableProducerQueue.IState uncast)
    {
        var state = (DurableProducerQueue.State<T>)uncast;
        var stateBuilder = new State();
        var typeDescriptor = GetTypeDescriptor(typeof(T));
        stateBuilder.TypeInfo = typeDescriptor;
        stateBuilder.CurrentSeqNr = state.CurrentSeqNr;
        stateBuilder.HighestConfirmedSeqNr = state.HighestConfirmedSeqNr;
        stateBuilder.Confirmed.AddRange(state.ConfirmedSeqNr.Select(c =>
            new Confirmed() { Qualifier = c.Key, SeqNr = c.Value.Item1, Timestamp = c.Value.Item2 }));
        stateBuilder.Unconfirmed.AddRange(state.Unconfirmed.Select(DurableQueueMessageSentToProtoGeneric<T>));
        return stateBuilder;
    }
    
    private static DurableProducerQueue.Confirmed DurableQueueConfirmedFromProto(Confirmed parseFrom)
    {
        return new DurableProducerQueue.Confirmed(parseFrom.SeqNr, parseFrom.Qualifier, parseFrom.Timestamp);
    }
    
    private static Cleanup DurableQueueCleanupToProto(DurableProducerQueue.Cleanup cleanup)
    {
        return new Cleanup
        {
            Qualifiers = { cleanup.ConfirmationQualifiers}
        };
    }

    #endregion

    #region FromBinary

    private ConsumerController.ISequencedMessage SequencedMessageFromBinary(byte[] bytes)
    {
        var message = SequencedMessage.Parser.ParseFrom(bytes);
        var factory = DeliverySerialization.Resolve(system, message.TypeInfo?.TypeName);
        var payload = message.IsChunk ? null : _payloadSupport.PayloadFrom(message.Message);
        var chunk = message.IsChunk ? ReadChunk(message.Message, message.FirstChunk, message.LastChunk) : (ChunkedMessage?)null;
        return factory.SequencedMessage(message.ProducerId, message.SeqNr, payload, chunk,
            message.First, message.Ack, ResolveActorRef(message.ProducerControllerRef));
    }

    private static ChunkedMessage ReadChunk(Payload payload, bool first, bool last) =>
        new(payload.Message.Memory, first, last, payload.SerializerId, payload.MessageManifest.ToStringUtf8());

    private IActorRef ResolveActorRef(string path)
    {
        return system.Provider.ResolveActorRef(path);
    }

    private static ProducerController.Ack AckFromProto(Ack ack)
    {
        return new ProducerController.Ack(ack.ConfirmedSeqNr);
    }

    private static ProducerController.Request RequestFromProto(Request request)
    {
        return new ProducerController.Request(request.ConfirmedSeqNr, request.RequestUpToSeqNr, request.SupportResend,
            request.ViaTimeout);
    }

    private static ProducerController.Resend ResendFromProto(Resend resend)
    {
        return new ProducerController.Resend(resend.FromSeqNr);
    }

    private ProducerController.IRegisterConsumer RegisterConsumerFromProto(RegisterConsumer message)
    {
        var factory = DeliverySerialization.Resolve(system, message.TypeInfo?.TypeName);
        return factory.RegisterConsumer(ResolveActorRef(message.ConsumerControllerRef));
    }

    private DurableProducerQueue.IMessageSent DurableQueueMessageSentFromProto(MessageSent message)
    {
        var factory = DeliverySerialization.Resolve(system, message.TypeInfo?.TypeName);
        return ReadMessageSent(message, factory);
    }

    private DurableProducerQueue.IMessageSent ReadMessageSent(MessageSent message, DeliverySerialization.MessageFactory factory)
    {
        var payload = message.IsChunk ? null : _payloadSupport.PayloadFrom(message.Message);
        var chunk = message.IsChunk ? ReadChunk(message.Message, message.FirstChunk, message.LastChunk) : (ChunkedMessage?)null;
        return factory.MessageSent(message.SeqNr, payload, chunk, message.Ack, message.Qualifier, message.Timestamp);
    }

    private DurableProducerQueue.IState DurableQueueStateFromProto(State state)
    {
        var factory = DeliverySerialization.Resolve(system, state.TypeInfo?.TypeName);
        var confirmed = state.Confirmed.ToImmutableDictionary(c => c.Qualifier, c => (c.SeqNr, c.Timestamp));
        return factory.State(state.CurrentSeqNr, state.HighestConfirmedSeqNr, confirmed,
            state.Unconfirmed.Select(message => ReadMessageSent(message, factory)));
    }

    private static Confirmed DurableQueueConfirmedToProto(DurableProducerQueue.Confirmed confirmed)
    {
        return new Confirmed
        {
            SeqNr = confirmed.SeqNr, Qualifier = confirmed.Qualifier, Timestamp = confirmed.Timestamp
        };
    }
    
    private static DurableProducerQueue.Cleanup DurableQueueCleanupFromProto(Cleanup parseFrom)
    {
        return new DurableProducerQueue.Cleanup(parseFrom.Qualifiers.ToImmutableHashSet());
    }

    #endregion
}
