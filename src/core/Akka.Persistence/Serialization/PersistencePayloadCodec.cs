//-----------------------------------------------------------------------
// <copyright file="PersistencePayloadCodec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Persistence.Serialization.Proto.Msg;
using Akka.Serialization;
using Google.Protobuf;
using SerializationSystem = Akka.Serialization.Serialization;

namespace Akka.Persistence.Serialization;

/// <summary>
/// One synchronous protobuf envelope. Its ByteStrings borrow the nested payloads until
/// the outer message has been copied into the serializer's final byte array.
/// </summary>
internal ref struct PersistencePayloadCodec(ExtendedActorSystem system)
{
    private PooledPayloadWriter? _first;
    private List<PooledPayloadWriter>? _additional;

    public PersistentPayload Encode(object? value)
    {
        var previous = SerializationSystem.CurrentTransportInformation;
        try
        {
            if (previous is null)
                SerializationSystem.CurrentTransportInformation = system.Provider.SerializationInformation;

            var serializer = system.Serialization.FindSerializerFor(value);
            var manifest = SerializationSystem.ManifestFor(serializer, value);
            var payload = new PersistentPayload();
            if (!string.IsNullOrEmpty(manifest))
                payload.PayloadManifest = ByteString.CopyFromUtf8(manifest);

            if (serializer is SerializerV2 v2 and not SerializerV1Adapter)
            {
                var writer = new PooledPayloadWriter();
                if (_first is null)
                    _first = writer;
                else
                    (_additional ??= new List<PooledPayloadWriter>()).Add(writer);

                v2.Serialize(value!, writer);
                payload.Payload = UnsafeByteOperations.UnsafeWrap(writer.WrittenMemory);
            }
            else
            {
                var bytes = serializer.ToBinary(value) ?? throw new SerializationException(
                    $"Serializer {serializer.GetType()} returned null for {value?.GetType()}");
                payload.Payload = UnsafeByteOperations.UnsafeWrap(bytes);
            }

            payload.SerializerId = serializer.Identifier;
            return payload;
        }
        finally
        {
            SerializationSystem.CurrentTransportInformation = previous;
        }
    }

    public static object Decode(SerializationSystem serialization, PersistentPayload payload)
    {
        var serializer = serialization.TryGetSerializerById(payload.SerializerId);
        if (serializer is not null and not SerializerV1Adapter)
            return serialization.Deserialize(new ReadOnlySequence<byte>(payload.Payload.Memory),
                payload.SerializerId, new ReadOnlySequence<byte>(payload.PayloadManifest.Memory));

        // A parsed ByteString owns an exact-size array, and the parsed message is discarded after
        // this call, so a V1 serializer can take that array without another copy.
        var bytes = MemoryMarshal.TryGetArray(payload.Payload.Memory, out var segment)
                    && segment.Offset == 0 && segment.Count == segment.Array!.Length
            ? segment.Array
            : payload.Payload.ToByteArray();
        return serialization.Deserialize(bytes, payload.SerializerId, payload.PayloadManifest.ToStringUtf8());
    }

    public void Dispose()
    {
        _first?.Dispose();
        if (_additional is not null)
            foreach (var writer in _additional)
                writer.Dispose();
    }
}
