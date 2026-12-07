// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using Akka.Serialization;

namespace Akka.DistributedData.Serialization;

/// <summary>
/// Gzip framing for the compressed DData message families.
/// </summary>
internal static class DDataMessagePackCompression
{
    // Match the order of magnitude of Artery's ~16 MiB hard frame limit. This leaves
    // ample headroom over the default remote frame sizes while bounding expansion.
    internal const int MaxInflatedBytes = 16 * 1024 * 1024;

    // Deserialization is synchronous. Inline CRDTs and nested serializer calls share
    // the budget of the outermost serializer invocation on this thread.
    [ThreadStatic] private static bool _reading;
    [ThreadStatic] private static int _remaining;

    internal static ReadScope BeginRead()
    {
        if (_reading)
            return default;

        _reading = true;
        _remaining = MaxInflatedBytes;
        return new ReadScope(true);
    }

    internal readonly struct ReadScope(bool ownsBudget) : IDisposable
    {
        public void Dispose()
        {
            if (ownsBudget)
                _reading = false;
        }
    }

    internal static int Serialize(SerializerV2 codec, object value, IBufferWriter<byte> writer)
    {
        using var payload = new PooledPayloadWriter();
        codec.Serialize(value, payload);
        // A gzip header and trailer alone use 18 bytes. Small empty CRDT documents
        // can be emitted as MessagePack directly.
        if (payload.WrittenCount <= 24)
        {
            writer.Write(payload.WrittenMemory.Span);
            return payload.WrittenCount;
        }

        using var output = new BufferWriterStream(writer, normalizeGzipHeader: true);
        using (var gzip = new GZipStream(output, CompressionMode.Compress, leaveOpen: true))
            Write(gzip, payload.WrittenMemory);
        return output.WrittenCount;
    }

    internal static object Deserialize(SerializerV2 codec, ReadOnlySequence<byte> bytes, string manifest)
        => Deserialize(codec, bytes, manifest, static value => value);

    // Complete the conversion before returning the inflate buffer. CRDT wire types borrow
    // MessagePack slices from that buffer until the typed state has been reconstructed.
    internal static T Deserialize<T>(SerializerV2 codec, ReadOnlySequence<byte> bytes, string manifest, Func<object, T> materialize)
    {
        var prefix = new SequenceReader<byte>(bytes);
        // All compressed families start with a MessagePack map or array in their raw form.
        if (!prefix.TryPeek(out var first) || first != 0x1f)
            return materialize(codec.Deserialize(bytes, manifest));

        using var input = Open(bytes);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        return DeserializeCompressed(codec, manifest, gzip, materialize);
    }

    internal static void WriteDeflate(ReadOnlyMemory<byte> payload, IBufferWriter<byte> writer)
    {
        using var output = new BufferWriterStream(writer);
        using var deflate = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true);
        Write(deflate, payload);
    }

    internal static T DeserializeDeflate<T>(SerializerV2 codec, ReadOnlySequence<byte> bytes, string manifest, Func<object, T> materialize)
    {
        using var input = Open(bytes);
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        return DeserializeCompressed(codec, manifest, deflate, materialize);
    }

    private static void Write(Stream stream, ReadOnlyMemory<byte> payload)
    {
        var bytes = GetArray(payload);
        stream.Write(bytes.Array!, bytes.Offset, bytes.Count);
    }

    private static Stream Open(ReadOnlySequence<byte> bytes)
        => bytes.IsSingleSegment && MemoryMarshal.TryGetArray(bytes.First, out var segment)
            ? new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false)
            : new SequenceStream(bytes);

    private static T DeserializeCompressed<T>(SerializerV2 codec, string manifest, Stream compressed, Func<object, T> materialize)
    {
        using var output = new PooledPayloadWriter(initialCapacityHint: 4096, maxCapacity: Math.Max(1, _remaining));
        while (_remaining > 0)
        {
#if NETSTANDARD2_0
            var space = GetArray(output.GetMemory(1));
            var read = compressed.Read(space.Array!, space.Offset, Math.Min(space.Count, _remaining));
#else
            var space = output.GetSpan(1);
            var read = compressed.Read(space.Slice(0, Math.Min(space.Length, _remaining)));
#endif
            if (read == 0)
                break;
            output.Advance(read);
            _remaining -= read;
        }

        if (_remaining == 0 && compressed.ReadByte() != -1)
            throw new SerializationException($"DistributedData decompression exceeded the {MaxInflatedBytes}-byte limit.");

        return materialize(codec.Deserialize(new ReadOnlySequence<byte>(output.WrittenMemory), manifest));
    }

    private static ArraySegment<byte> GetArray(ReadOnlyMemory<byte> memory)
        => MemoryMarshal.TryGetArray(memory, out var array)
            ? array
            : throw new InvalidOperationException("The pooled payload has no backing array.");

    private sealed class BufferWriterStream(IBufferWriter<byte> writer, bool normalizeGzipHeader = false) : Stream
    {
        public int WrittenCount { get; private set; }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => WriteToBuffer(buffer.AsSpan(offset, count));

#if !NETSTANDARD2_0
        public override void Write(ReadOnlySpan<byte> buffer) => WriteToBuffer(buffer);
#endif

        private void WriteToBuffer(ReadOnlySpan<byte> bytes)
        {
            // RFC 1952 puts the OS at byte 9. Write "unknown" so digests agree across platforms.
            var osIndex = 9 - WrittenCount;
            if (normalizeGzipHeader && (uint)osIndex < (uint)bytes.Length)
            {
                var destination = writer.GetSpan(bytes.Length);
                bytes.CopyTo(destination);
                destination[osIndex] = 0xff;
                writer.Advance(bytes.Length);
            }
            else
            {
                writer.Write(bytes);
            }

            WrittenCount = checked(WrittenCount + bytes.Length);
        }
    }

    private sealed class SequenceStream(ReadOnlySequence<byte> bytes) : Stream
    {
        private ReadOnlySequence<byte> _remaining = bytes;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => ReadFromSequence(buffer.AsSpan(offset, count));

#if !NETSTANDARD2_0
        public override int Read(Span<byte> buffer) => ReadFromSequence(buffer);
#endif

        private int ReadFromSequence(Span<byte> destination)
        {
            var count = (int)Math.Min(destination.Length, _remaining.Length);
            if (count == 0)
                return 0;

            var end = _remaining.GetPosition(count);
            _remaining.Slice(0, end).CopyTo(destination);
            _remaining = _remaining.Slice(end);
            return count;
        }
    }
}
