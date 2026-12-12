// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Serialization;
using Akka.Serialization.V2;
using MessagePack;
using SerializerFoundation;

namespace Akka.Cluster.Serialization;

// An ordered address table whose indexes may also identify values carried by the containing message.
internal readonly record struct ScopedAddresses(Address[] Entries);

internal sealed class ScopedAddressesFormatter : IAkkaMessagePackFormatter<ScopedAddresses>
{
    public void Write(ref BufferWriterWriteBuffer writer, ScopedAddresses value) =>
        WriteEntries(ref writer, value.Entries);

    internal static void WriteEntries(ref BufferWriterWriteBuffer writer, scoped ReadOnlySpan<Address> entries)
    {
        var scope = ScopedAddress.WriteArrayHeader(ref writer, entries.Length, entries.Length == 0 ? null : entries[0]);
        foreach (var entry in entries)
            scope.WriteAddress(ref writer, entry);
    }

    public ScopedAddresses Read(ref MessagePackReader reader)
    {
        var scope = ScopedAddress.ReadArrayHeader(ref reader, out var count);
        // Each entry requires at least a tuple header and two values.
        if (count > reader.BytesRemaining / 3)
            throw new SerializationException("A scoped address collection exceeds the remaining payload.");

        var entries = new Address[count];
        for (var index = 0; index < count; index++)
            entries[index] = scope.ReadAddress(ref reader);
        return new ScopedAddresses(entries);
    }

    public int SizeOf(ScopedAddresses value) => SerializerV2.UnknownSize;
}

internal sealed class ScopedAddressSetFormatter : IAkkaMessagePackFormatter<IImmutableSet<Address>>
{
    private static readonly ScopedAddressesFormatter Addresses = new();

    public void Write(ref BufferWriterWriteBuffer writer, IImmutableSet<Address> value)
    {
        var count = value.Count;
        if (count == 0)
        {
            ScopedAddress.WriteArrayHeader(ref writer, 0, null);
            return;
        }

        var buffer = ArrayPool<Address>.Shared.Rent(count);
        try
        {
            ScopeSortBuffer.CopyTo(value, buffer);
            var entries = buffer.AsSpan(0, count);
            entries.Sort(ScopedAddress.Compare);
            ScopedAddressesFormatter.WriteEntries(ref writer, entries);
        }
        finally
        {
            ArrayPool<Address>.Shared.Return(buffer, clearArray: true);
        }
    }

    public IImmutableSet<Address> Read(ref MessagePackReader reader) =>
        Addresses.Read(ref reader).Entries.ToImmutableHashSet();

    public int SizeOf(IImmutableSet<Address> value) => SerializerV2.UnknownSize;
}

internal abstract class ScopedAddressMapFormatter<TValue> : IAkkaMessagePackFormatter<IImmutableDictionary<Address, TValue>>
{
    public virtual void Write(ref BufferWriterWriteBuffer writer, IImmutableDictionary<Address, TValue> value)
    {
        var count = value.Count;
        if (count == 0)
        {
            ScopedAddress.WriteMapHeader(ref writer, 0, null);
            return;
        }

        var buffer = ArrayPool<KeyValuePair<Address, TValue>>.Shared.Rent(count);
        try
        {
            ScopeSortBuffer.CopyTo(value, buffer);
            var entries = buffer.AsSpan(0, count);
            entries.Sort(static (left, right) => ScopedAddress.Compare(left.Key, right.Key));
            var scope = ScopedAddress.WriteMapHeader(ref writer, count, entries[0].Key);
            foreach (var entry in entries)
            {
                scope.WriteAddress(ref writer, entry.Key);
                WriteValue(ref writer, entry.Value);
            }
        }
        finally
        {
            ArrayPool<KeyValuePair<Address, TValue>>.Shared.Return(buffer, clearArray: true);
        }
    }

    public IImmutableDictionary<Address, TValue> Read(ref MessagePackReader reader)
    {
        var scope = ScopedAddress.ReadMapHeader(ref reader, out var count);
        var entries = ImmutableDictionary.CreateBuilder<Address, TValue>();
        for (var index = 0; index < count; index++)
        {
            var address = scope.ReadAddress(ref reader);
            if (entries.ContainsKey(address))
                throw new SerializationException("Duplicate address in a scoped map.");
            entries.Add(address, ReadValue(ref reader));
        }

        return entries.ToImmutable();
    }

    public int SizeOf(IImmutableDictionary<Address, TValue> value) => SerializerV2.UnknownSize;

    protected abstract void WriteValue(ref BufferWriterWriteBuffer writer, TValue value);

    protected abstract TValue ReadValue(ref MessagePackReader reader);
}

internal sealed class ScopedAddressLongMapFormatter : ScopedAddressMapFormatter<long>
{
    public override void Write(ref BufferWriterWriteBuffer writer, IImmutableDictionary<Address, long> value)
    {
        // The built-in immutable maps have struct enumerators. Keep their enumeration order
        // without boxing, and use the interface enumerator for other implementations.
        if (value is ImmutableDictionary<Address, long> hashMap)
            WriteInEnumerationOrder(ref writer, hashMap.Count, hashMap.GetEnumerator());
        else if (value is ImmutableSortedDictionary<Address, long> sortedMap)
            WriteInEnumerationOrder(ref writer, sortedMap.Count, sortedMap.GetEnumerator());
        else
            WriteInEnumerationOrder(ref writer, value.Count, value.GetEnumerator());
    }

    private static void WriteInEnumerationOrder<TEnumerator>(ref BufferWriterWriteBuffer writer, int count, TEnumerator entries)
        where TEnumerator : IEnumerator<KeyValuePair<Address, long>>
    {
        try
        {
            if (!entries.MoveNext())
            {
                ScopedAddress.WriteMapHeader(ref writer, 0, null);
                return;
            }

            var scope = ScopedAddress.WriteMapHeader(ref writer, count, entries.Current.Key);
            do
            {
                var entry = entries.Current;
                scope.WriteAddress(ref writer, entry.Key);
                writer.WriteInt64(entry.Value);
            } while (entries.MoveNext());
        }
        finally
        {
            entries.Dispose();
        }
    }

    protected override void WriteValue(ref BufferWriterWriteBuffer writer, long value) => writer.WriteInt64(value);

    protected override long ReadValue(ref MessagePackReader reader) => reader.ReadInt64();
}

file static class ScopeSortBuffer
{
    internal static void CopyTo<T>(IEnumerable<T> source, T[] buffer)
    {
        if (source is ICollection<T> collection)
        {
            collection.CopyTo(buffer, 0);
            return;
        }

        var index = 0;
        foreach (var item in source)
            buffer[index++] = item;
    }
}
