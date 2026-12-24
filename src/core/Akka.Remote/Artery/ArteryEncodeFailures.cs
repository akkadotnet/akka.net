//-----------------------------------------------------------------------
// <copyright file="ArteryEncodeFailures.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Text;
using Akka.Actor;
using Akka.Event;
using Akka.IO;
using Akka.Serialization;

namespace Akka.Remote.Artery
{
    /// <summary>
    /// INTERNAL API.
    ///
    /// What the encode stages do when one message cannot be encoded. Pekko's <c>Encoder</c> does the same:
    /// the failure costs that message only. It is logged, and the stream carries on. A frame over the
    /// stream's <c>maximum-frame-size</c> is also published as <see cref="Dropped"/>; the encode stages refuse
    /// it on the sender, because the receiver fails the whole connection on such a frame. A system message
    /// is the exception: its failure still fails the stream, because the stream restart is what keeps system
    /// message delivery reliable. So does a fatal exception, which is not worth carrying on after.
    /// </summary>
    internal static class ArteryEncodeFailures
    {
        /// <summary>
        /// Whether <paramref name="exception"/> from encoding <paramref name="envelope"/> costs only that message.
        /// A fatal exception, or any failure to encode a system message, is not droppable and fails the stream.
        /// </summary>
        public static bool IsDroppable(IOutboundEnvelope envelope, Exception exception) =>
            !TlsCertificateSource.IsFatal(exception) && envelope.Message is not SystemMessageEnvelope;

        /// <summary>
        /// Logs one dropped message at error level and, for an oversized payload, publishes <see cref="Dropped"/>.
        /// </summary>
        public static void Report(ILoggingAdapter log, ActorSystem system, IOutboundEnvelope envelope, Exception exception)
        {
            var messageType = envelope.Message.GetType().FullName;
            var recipient = envelope.RecipientPath
                ?? (envelope.RecipientPathUtf8 is { } utf8 ? Encoding.UTF8.GetString(utf8) : "[no recipient]");

            if (exception is PayloadSizeExceededException oversized)
            {
                var reason = $"Discarding oversized payload sent to {recipient}: {exception.Message} Message type [{messageType}].";
                log.Error(exception, "Failed to serialize oversized message [{0}] to [{1}]: {2} byte(s), maximum {3}.",
                    messageType, recipient, oversized.AttemptedSize, oversized.MaxCapacity);
                system.EventStream.Publish(new Dropped(envelope.Message, reason, ActorRefs.NoSender, system.DeadLetters));
                return;
            }

            log.Error(exception, "Failed to serialize message [{0}] to [{1}].", messageType, recipient);
        }
    }
}
