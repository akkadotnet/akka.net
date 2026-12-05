// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Akka.Serialization;

namespace Akka.DistributedData.Serialization;

/// <summary>
/// Gzip framing for the compressed DData message families.
/// </summary>
internal static class DDataMessagePackCompression
{
    internal static int Serialize(SerializerV2 codec, object value, IBufferWriter<byte> writer)
    {
        using var payload = new PooledPayloadWriter();
        codec.Serialize(value, payload);
        using var output = new BufferWriterStream(writer);
        using (var gzip = new GZipStream(output, CompressionMode.Compress, leaveOpen: true))
        {
            var bytes = GetArray(payload.WrittenMemory);
            gzip.Write(bytes.Array!, bytes.Offset, bytes.Count);
        }

        return output.WrittenCount;
    }

    internal static object Deserialize(SerializerV2 codec, ReadOnlySequence<byte> bytes, string manifest)
    {
        using Stream input = bytes.IsSingleSegment && MemoryMarshal.TryGetArray(bytes.First, out var segment)
            ? new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false)
            : new SequenceStream(bytes);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new PooledPayloadWriter(initialCapacityHint: 4096);
        while (true)
        {
#if NETSTANDARD2_0
            var space = GetArray(output.GetMemory(1));
            var read = gzip.Read(space.Array!, space.Offset, space.Count);
#else
            var read = gzip.Read(output.GetSpan(1));
#endif
            if (read == 0)
                return codec.Deserialize(new ReadOnlySequence<byte>(output.WrittenMemory), manifest);
            output.Advance(read);
        }
    }

    private static ArraySegment<byte> GetArray(ReadOnlyMemory<byte> memory)
        => MemoryMarshal.TryGetArray(memory, out var array)
            ? array
            : throw new InvalidOperationException("The pooled payload has no backing array.");

    private sealed class BufferWriterStream(IBufferWriter<byte> writer) : Stream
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
            writer.Write(bytes);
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
