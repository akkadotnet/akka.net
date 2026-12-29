//-----------------------------------------------------------------------
// <copyright file="WrappedPayloadSupport.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System.Runtime.Serialization;
using Akka.Actor;
using Google.Protobuf;

namespace Akka.Remote.Serialization
{
    internal sealed class WrappedPayloadSupport
    {
        private readonly ExtendedActorSystem _system;

        public WrappedPayloadSupport(ExtendedActorSystem system)
        {
            _system = system;
        }

        public Proto.Msg.Payload PayloadToProto(object payload, bool allowUnregistered = false)
        {
            if (payload == null) // TODO: handle null messages
                return new Proto.Msg.Payload();

            var payloadProto = new Proto.Msg.Payload();
            var serializer = allowUnregistered
                ? _system.Serialization.FindSerializerAllowingUnregistered(payload)
                : _system.Serialization.FindSerializerFor(payload);

            payloadProto.Message = UnsafeByteOperations.UnsafeWrap(serializer.ToBinary(payload) ?? throw new SerializationException($"Serializer {serializer.GetType()} returned null for {payload?.GetType()}"));
            payloadProto.SerializerId = serializer.Identifier;

            // get manifest
            var manifest = Akka.Serialization.Serialization.ManifestFor(serializer, payload);
            if (!string.IsNullOrEmpty(manifest))
            {
                payloadProto.MessageManifest = ByteString.CopyFromUtf8(manifest);
            }

            return payloadProto;
        }

        public object PayloadFrom(Proto.Msg.Payload payload)
        {
            var manifest = !payload.MessageManifest.IsEmpty
                ? payload.MessageManifest.ToStringUtf8()
                : string.Empty;

            return _system.Serialization.Deserialize(
                payload.Message.ToByteArray(),
                payload.SerializerId,
                manifest);
        }
    }
}
