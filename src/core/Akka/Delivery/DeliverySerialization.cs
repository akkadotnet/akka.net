//-----------------------------------------------------------------------
// <copyright file="DeliverySerialization.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;
using Akka.Actor;
using Akka.Delivery.Internal;
using Akka.Util;

namespace Akka.Delivery;

/// <summary>
/// Registers closed Reliable Delivery message types for an actor system.
/// </summary>
public static class DeliverySerialization
{
    private static readonly ConditionalWeakTable<ActorSystem, ConcurrentDictionary<string, MessageFactory>> Registrations = new();

    private static readonly string CoreLibraryName = typeof(object).Assembly.GetName().Name!;
    private static readonly Regex CoreLibraryAlias = new(
        @",\s*(?:mscorlib|System\.Private\.CoreLib)(?=\s*(?:\]|$))",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>
    /// Registers <typeparamref name="T"/> as a Reliable Delivery payload type on this actor system.
    /// </summary>
    /// <remarks>
    /// Producer and consumer controllers and event-sourced producer queues register their payload type when
    /// they start. Call this during startup when a message can arrive before the controller exists, for
    /// example when Cluster Sharding creates a consumer on demand.
    /// </remarks>
    /// <typeparam name="T">The payload type declared by the producer and consumer.</typeparam>
    /// <param name="system">The actor system that will deserialize the delivery messages.</param>
    public static void Register<T>(ActorSystem system)
    {
        if (system is null)
            throw new ArgumentNullException(nameof(system));

        Registrations.GetOrCreateValue(system).TryAdd(Factory<T>.TypeName, Factory<T>.Instance);
    }

    internal static MessageFactory Resolve(ActorSystem system, string? name)
    {
        if (name is not null && Registrations.TryGetValue(system, out var registrations))
        {
            if (registrations.TryGetValue(name, out var factory))
                return factory;

            var normalized = TypeExtensions.StripAssemblyIdentity(name);
            // Durable records can cross between .NET Framework and .NET.
            if (registrations.TryGetValue(normalized, out factory) ||
                registrations.TryGetValue(CoreLibraryAlias.Replace(normalized, ", " + CoreLibraryName), out factory))
                return factory;
        }

        throw new SerializationException(
            $"Reliable Delivery payload type [{name}] is unregistered. Register it in code with DeliverySerialization.Register<T>(system).");
    }

    internal abstract class MessageFactory
    {
        internal abstract ConsumerController.ISequencedMessage SequencedMessage(
            string producerId, long seqNr, object? payload, ChunkedMessage? chunk, bool first, bool ack,
            IActorRef producer);
        internal abstract ProducerController.IRegisterConsumer RegisterConsumer(IActorRef consumer);
        internal abstract DurableProducerQueue.IMessageSent MessageSent(
            long seqNr, object? payload, ChunkedMessage? chunk, bool ack, string qualifier, long timestamp);
        internal abstract DurableProducerQueue.IState State(long currentSeqNr, long highestConfirmedSeqNr,
            ImmutableDictionary<string, (long, long)> confirmed, IEnumerable<DurableProducerQueue.IMessageSent> unconfirmed);
    }

    private sealed class Factory<T> : MessageFactory
    {
        internal static readonly string TypeName = typeof(T).TypeQualifiedName();
        internal static readonly Factory<T> Instance = new();

        internal override ConsumerController.ISequencedMessage SequencedMessage(
            string producerId, long seqNr, object? payload, ChunkedMessage? chunk, bool first, bool ack, IActorRef producer)
            => chunk is { } value
                ? ConsumerController.SequencedMessage<T>.FromChunkedMessage(producerId, seqNr, value, first, ack, producer)
                : new ConsumerController.SequencedMessage<T>(producerId, seqNr, (T)payload!, first, ack, producer);

        internal override ProducerController.IRegisterConsumer RegisterConsumer(IActorRef consumer)
            => new ProducerController.RegisterConsumer<T>(consumer);

        internal override DurableProducerQueue.IMessageSent MessageSent(
            long seqNr, object? payload, ChunkedMessage? chunk, bool ack, string qualifier, long timestamp)
            => chunk is { } value
                ? DurableProducerQueue.MessageSent<T>.FromChunked(seqNr, value, ack, qualifier, timestamp)
                : new DurableProducerQueue.MessageSent<T>(seqNr, (T)payload!, ack, qualifier, timestamp);

        internal override DurableProducerQueue.IState State(long currentSeqNr, long highestConfirmedSeqNr,
            ImmutableDictionary<string, (long, long)> confirmed, IEnumerable<DurableProducerQueue.IMessageSent> unconfirmed)
        {
            var messages = ImmutableList.CreateBuilder<DurableProducerQueue.MessageSent<T>>();
            foreach (var message in unconfirmed)
                messages.Add((DurableProducerQueue.MessageSent<T>)message);
            return new DurableProducerQueue.State<T>(currentSeqNr, highestConfirmedSeqNr, confirmed, messages.ToImmutable());
        }
    }
}
