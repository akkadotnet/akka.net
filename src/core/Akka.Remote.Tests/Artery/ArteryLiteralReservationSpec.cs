#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Akka.Remote.Artery;
using Akka.Serialization;
using Xunit;

namespace Akka.Remote.Tests.Artery;

public sealed class ArteryLiteralReservationSpec
{
    private delegate uint CharLiteral(PooledPayloadWriter writer, int bodyStart, ReadOnlySpan<char> value, int byteCount);
    private static readonly CharLiteral WriteChars = typeof(ArteryEnvelopeCodec).GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
        .Single(method => method.Name == "WriteLiteral" && method.GetParameters().Length == 4 && method.GetParameters()[2].ParameterType == typeof(ReadOnlySpan<char>))
        .CreateDelegate<CharLiteral>();
    private static readonly Func<PooledPayloadWriter, int, byte[], uint> WriteBytes = typeof(ArteryEnvelopeCodec).GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
        .Single(method => method.Name == "WriteLiteral" && method.GetParameters().Length == 3 && method.GetParameters()[2].ParameterType == typeof(byte[]))
        .CreateDelegate<Func<PooledPayloadWriter, int, byte[], uint>>();

    [Theory]
    [InlineData("chars", 56, 128, 64, false)] // combined exact physical fit
    [InlineData("bytes", 56, 128, 64, false)]
    [InlineData("chars", 57, 128, 64, false)] // prefix fits, data grows
    [InlineData("bytes", 57, 128, 64, false)]
    [InlineData("chars", 63, 256, 64, false)] // prefix itself grows
    [InlineData("bytes", 63, 256, 64, false)]
    [InlineData("chars", 57, 64, 128, false)] // physical fit, legal rejection after prefix
    [InlineData("bytes", 57, 64, 128, false)]
    [InlineData("chars", 57, 128, 64, true)] // same rent request/failure after prefix
    [InlineData("bytes", 57, 128, 64, true)]
    [InlineData("chars-empty", 62, 64, 64, false)]
    [InlineData("bytes-empty", 62, 128, 64, false)] // old zero hint still grows
    [InlineData("bytes-empty", 62, 64, 128, false)] // old zero hint still exceeds max
    [InlineData("chars-null", 62, 64, 64, false)]
    [InlineData("chars-surrogate", 59, 128, 64, false)]
    [InlineData("chars-oversize", 0, 256, 64, false)]
    [InlineData("bytes-oversize", 0, 256, 64, false)]
    public void Should_MatchOriginalSplitBytesAndFailureOrder(string kind, int written, int maximum, int actual, bool throwRent)
    {
        var expected = Run(false, kind, written, maximum, actual, throwRent);
        var candidate = Run(true, kind, written, maximum, actual, throwRent);
        Assert.Equal(expected.Tag, candidate.Tag);
        Assert.Equal(expected.ErrorType, candidate.ErrorType);
        Assert.Equal(expected.ErrorMessage, candidate.ErrorMessage);
        Assert.Equal(expected.Written, candidate.Written);
        Assert.Equal(expected.Bytes, candidate.Bytes);
        Assert.Equal(expected.Requests, candidate.Requests);
        Assert.Equal(expected.Returns, candidate.Returns);
    }

    private sealed record Result(uint? Tag, string? ErrorType, string? ErrorMessage, int Written, byte[] Bytes, int[] Requests, int[] Returns);
    private static Result Run(bool candidate, string kind, int written, int maximum, int actual, bool throwRent)
    {
        var pool = new RecordingPool(actual, throwRent);
        var writer = new PooledPayloadWriter(64, maximum, pool);
        writer.GetSpan(written).Slice(0, written).Fill(0x42);
        writer.Advance(written);
        var text = kind switch { "chars-null" => null, "chars-empty" => "", "chars-surrogate" => "\ud800",
            "chars-oversize" => new string('x', 65536), _ => "Ω😀" };
        var bytes = kind switch { "bytes-empty" => Array.Empty<byte>(), "bytes-oversize" => new byte[65536], _ => Encoding.UTF8.GetBytes("Ω😀") };
        uint? tag = null;
        Exception? error = null;
        try
        {
            tag = kind.StartsWith("chars", StringComparison.Ordinal)
                ? candidate ? WriteChars(writer, 13, text.AsSpan(), Encoding.UTF8.GetByteCount(text.AsSpan())) : OriginalChars(writer, 13, text.AsSpan())
                : candidate ? WriteBytes(writer, 13, bytes) : OriginalBytes(writer, 13, bytes);
        }
        catch (Exception exception) { error = exception; }
        var count = writer.WrittenCount;
        var contents = writer.WrittenMemory.ToArray();
        writer.Dispose();
        return new Result(tag, error?.GetType().FullName, error?.Message, count, contents, pool.Requests.ToArray(), pool.Returns.ToArray());
    }

    // Retained pre-change split operation order is the independent oracle, including the
    // intermediate prefix Advance and the zero-length byte[] GetSpan(0).
    private static uint OriginalChars(PooledPayloadWriter writer, int bodyStart, ReadOnlySpan<char> value)
    {
        if (value.IsEmpty) return ArteryEnvelopeHeader.AbsentTag;
        var count = Encoding.UTF8.GetByteCount(value);
        Validate(count);
        var offset = writer.WrittenCount - bodyStart;
        BinaryPrimitives.WriteUInt16LittleEndian(writer.GetSpan(2), (ushort)count);
        writer.Advance(2);
        if (count > 0)
        {
            Encoding.UTF8.GetBytes(value, writer.GetSpan(count));
            writer.Advance(count);
        }
        return (uint)offset;
    }
    private static uint OriginalBytes(PooledPayloadWriter writer, int bodyStart, byte[] value)
    {
        Validate(value.Length);
        var offset = writer.WrittenCount - bodyStart;
        BinaryPrimitives.WriteUInt16LittleEndian(writer.GetSpan(2), (ushort)value.Length);
        writer.Advance(2);
        value.CopyTo(writer.GetSpan(value.Length));
        writer.Advance(value.Length);
        return (uint)offset;
    }
    private static void Validate(int count)
    {
        if (count > ArteryEnvelopeHeader.MaxLiteralByteLength)
            throw new ArteryEnvelopeException($"Literal exceeds the maximum encodable length of {ArteryEnvelopeHeader.MaxLiteralByteLength} UTF-8 bytes (was {count}).");
    }
    private sealed class RecordingPool(int initialLength, bool throwRent) : ArrayPool<byte>
    {
        internal readonly List<int> Requests = new(), Returns = new();
        public override byte[] Rent(int minimumLength)
        {
            Requests.Add(minimumLength);
            if (throwRent && Requests.Count == 2) throw new InvalidOperationException("fixture rent failure");
            return new byte[Requests.Count == 1 ? Math.Max(initialLength, minimumLength) : minimumLength];
        }
        public override void Return(byte[] array, bool clearArray = false) => Returns.Add(array.Length);
    }
}
