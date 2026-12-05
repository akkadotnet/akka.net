// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.Serialization;
using Akka.Cluster;
using Akka.DistributedData.Internal;
using Akka.Serialization;
using MessagePack;

namespace Akka.DistributedData.Serialization;

internal sealed partial class ReplicatorMessagePackCodec
{
    private static readonly DDataUniqueAddressFormatter DeltaSender = new();
    private static readonly PruningEntriesFormatter DeltaPruning = new();
    private static readonly VersionVectorFormatter DeltaVersions = new();

    internal int SerializeDelta(DeltaPropagation message, IBufferWriter<byte> writer)
    {
        switch (writer)
        {
            case PooledPayloadWriter pooled:
            {
                var before = pooled.WrittenCount;
                WriteDeltaMessage(message, pooled);
                return pooled.WrittenCount - before;
            }
            case ArrayBufferWriter<byte> array:
            {
                var before = array.WrittenCount;
                WriteDeltaMessage(message, array);
                return array.WrittenCount - before;
            }
            default:
            {
                var counted = new DeltaCountingWriter(writer);
                WriteDeltaMessage(message, counted);
                return counted.WrittenCount;
            }
        }
    }

    // [sender, shouldReply, optional key prefix, {key: [from, to, payload, optional metadata]}]
    private void WriteDeltaMessage(DeltaPropagation message, IBufferWriter<byte> target)
    {
        KeyValuePair<string, Delta>[]? sorted = null;
        var prefixLength = 0;
        if (message.Deltas.Count > 1)
        {
            sorted = message.Deltas.ToArray();
            Array.Sort(sorted, static (left, right) => StringComparer.Ordinal.Compare(left.Key, right.Key));
            prefixLength = GetKeyPrefixLength(sorted[0].Key, sorted[^1].Key);
        }

        var writer = new MessagePackWriter(target);
        writer.WriteArrayHeader(prefixLength == 0 ? 3 : 4);
        DeltaSender.Write(ref writer, message.FromNode);
        writer.Write(message.ShouldReply);
        if (prefixLength != 0)
            writer.Write(sorted![0].Key.AsSpan(0, prefixLength));
        writer.WriteMapHeader(message.Deltas.Count);
        if (sorted is null)
        {
            foreach (var entry in message.Deltas)
                WriteDeltaEntry(ref writer, entry.Key, entry.Value);
        }
        else
        {
            foreach (var entry in sorted)
                WriteDeltaEntry(ref writer, entry.Key.AsSpan(prefixLength), entry.Value);
        }

        writer.Flush();
    }

    private static int GetKeyPrefixLength(string first, string last)
    {
        // The ordinal minimum and maximum bound the common prefix of every key.
        var limit = Math.Min(first.Length, last.Length);
        var length = 0;
        while (length < limit && first[length] == last[length])
            length++;

        if (length != 0 && char.IsHighSurrogate(first[length - 1]))
            length--;

        return length >= 4 ? length : 0;
    }

    private void WriteDeltaEntry(ref MessagePackWriter writer, ReadOnlySpan<char> key, Delta delta)
    {
        var envelope = delta.DataEnvelope;
        var hasPruning = !envelope.Pruning.IsEmpty;
        var hasVersions = !envelope.DeltaVersions.IsEmpty;
        var metadataFields = (hasPruning ? 1 : 0) + (hasVersions ? 1 : 0);
        writer.Write(key);
        writer.WriteArrayHeader(metadataFields == 0 ? 3 : 4);
        writer.Write(delta.FromSeqNr);
        writer.Write(delta.ToSeqNr);
        WriteEnvelopePayload(ref writer, envelope.Data);

        if (metadataFields == 0)
            return;

        writer.WriteMapHeader(metadataFields);
        if (hasPruning)
        {
            writer.Write(1);
            DeltaPruning.Write(ref writer, new PruningEntries(envelope.Pruning));
        }
        if (hasVersions)
        {
            writer.Write(2);
            DeltaVersions.Write(ref writer, envelope.DeltaVersions);
        }
    }

    internal object DeserializeDelta(ReadOnlySequence<byte> bytes)
    {
        var reader = new MessagePackReader(bytes);
        if (reader.NextMessagePackType == MessagePackType.Map)
            return Deserialize(bytes, "Q");

        var fields = reader.ReadArrayHeader();
        if (fields < 3)
            throw new SerializationException("Delta propagation is missing its sender, reply flag, or entries.");

        var sender = DeltaSender.Read(ref reader);
        var shouldReply = reader.ReadBoolean();
        var prefix = fields >= 4 && reader.NextMessagePackType == MessagePackType.String ? reader.ReadString() : null;
        var entries = ImmutableDictionary.CreateBuilder<string, Delta>();
        for (var count = reader.ReadMapHeader(); count > 0; count--)
        {
            var key = reader.ReadString() ?? throw new SerializationException("Delta propagation contains a null key.");
            entries.Add(prefix is null ? key : string.Concat(prefix, key), ReadDeltaEntry(ref reader));
        }
        for (var field = prefix is null ? 3 : 4; field < fields; field++)
            reader.Skip();

        return new DeltaPropagation(sender, shouldReply, entries.ToImmutable());
    }

    private Delta ReadDeltaEntry(ref MessagePackReader reader)
    {
        var fields = reader.ReadArrayHeader();
        if (fields < 3)
            throw new SerializationException("Delta propagation entry is missing its sequence numbers or payload.");

        var from = reader.ReadInt64();
        var to = reader.ReadInt64();
        var data = ReadEnvelopePayload<IReplicatedData>(ref reader);
        ImmutableDictionary<UniqueAddress, IPruningState>? pruning = null;
        VersionVector? versions = null;
        if (fields >= 4)
        {
            for (var metadata = reader.ReadMapHeader(); metadata > 0; metadata--)
            {
                switch (reader.ReadInt32())
                {
                    case 1:
                        pruning = DeltaPruning.Read(ref reader).Entries;
                        break;
                    case 2:
                        versions = DeltaVersions.Read(ref reader);
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }
        }
        for (var field = 4; field < fields; field++)
            reader.Skip();

        return new Delta(new DataEnvelope(data, pruning, versions), from, to);
    }

    private sealed class DeltaCountingWriter(IBufferWriter<byte> inner) : IBufferWriter<byte>
    {
        public int WrittenCount { get; private set; }

        public void Advance(int count)
        {
            inner.Advance(count);
            WrittenCount = checked(WrittenCount + count);
        }

        public Memory<byte> GetMemory(int sizeHint = 0) => inner.GetMemory(sizeHint);
        public Span<byte> GetSpan(int sizeHint = 0) => inner.GetSpan(sizeHint);
    }
}
