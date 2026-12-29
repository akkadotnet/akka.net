//-----------------------------------------------------------------------
// <copyright file="StreamRefMessagePackSerializer.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using Akka.Actor;
using Akka.Serialization;
using Akka.Serialization.V2;
using Akka.Streams.Implementation.StreamRef;

namespace Akka.Streams.Serialization
{
    /// <summary>
    /// INTERNAL API. Stream ref protocol id 70, the generated V2 companion to <see cref="StreamRefSerializer"/> (id 30), with
    /// the same manifests. Each stream element is an envelope payload written by the element's own serializer. Bare
    /// <c>SourceRefImpl</c>/<c>SinkRefImpl</c> are not part of this protocol; they stay on the legacy serializer.
    /// </summary>
    [AkkaSerializer<IStreamRefsProtocol>("akka-stream-ref-v2", SerializerId)]
    internal sealed partial class StreamRefMessagePackSerializer : AkkaSerializer
    {
        internal const int SerializerId = 70;

        public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
    }
}
