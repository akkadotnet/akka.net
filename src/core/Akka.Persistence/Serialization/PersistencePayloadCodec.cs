//-----------------------------------------------------------------------
// <copyright file="PersistencePayloadCodec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Persistence.Serialization.Proto.Msg;
using Akka.Serialization;
using Google.Protobuf;
using SerializationSystem = Akka.Serialization.Serialization;

namespace Akka.Persistence.Serialization;

/// <summary>
/// One synchronous protobuf envelope. Its ByteStrings borrow the nested payloads until
/// the outer message has been copied into the plugin's owned byte array.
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

            if (serializer is SerializerV2 v2 && Bridges.For(v2).Write)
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
        if (serializer is not null and not SerializerV1Adapter && Bridges.For(serializer).Read)
            return serialization.Deserialize(new ReadOnlySequence<byte>(payload.Payload.Memory),
                payload.SerializerId, new ReadOnlySequence<byte>(payload.PayloadManifest.Memory));

        return serialization.Deserialize(payload.Payload.ToByteArray(), payload.SerializerId,
            payload.PayloadManifest.ToStringUtf8());
    }

    public void Dispose()
    {
        _first?.Dispose();
        if (_additional is not null)
            foreach (var writer in _additional)
                writer.Dispose();
    }

    // A custom array override can define the stored format. Only bypass the default
    // SerializerV2 bridges, independently for reads and writes. Inspect each instance once.
    private sealed class Bridges
    {
        private static readonly ConditionalWeakTable<SerializerV2, Bridges> Cache = new();
        public static Bridges For(SerializerV2 serializer) => Cache.GetValue(serializer, static s => new Bridges(s));

        public readonly bool Write;
        public readonly bool Read;

        private Bridges(SerializerV2 serializer)
        {
            Write = new Func<object, byte[]>(serializer.ToBinary).Method.DeclaringType == typeof(SerializerV2);
            Read = new Func<byte[], string, object>(serializer.FromBinary).Method.DeclaringType == typeof(SerializerV2);
        }
    }
}
