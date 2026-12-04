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
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionMode.Compress, leaveOpen: true))
        {
            if (!MemoryMarshal.TryGetArray(payload.WrittenMemory, out var bytes))
                throw new InvalidOperationException("The pooled payload has no backing array.");
            gzip.Write(bytes.Array!, bytes.Offset, bytes.Count);
        }

        var length = checked((int)output.Length);
        writer.Write(output.GetBuffer().AsSpan(0, length));
        return length;
    }

    internal static object Deserialize(SerializerV2 codec, ReadOnlySequence<byte> bytes, string manifest)
    {
        using var input = bytes.IsSingleSegment && MemoryMarshal.TryGetArray(bytes.First, out var segment)
            ? new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(bytes.ToArray(), writable: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        return codec.Deserialize(new ReadOnlySequence<byte>(output.GetBuffer(), 0, checked((int)output.Length)), manifest);
    }
}
