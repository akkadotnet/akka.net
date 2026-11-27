#nullable enable
using System;
using System.Buffers;
using Akka.Serialization;
using Xunit;

namespace Akka.Tests.Serialization;

public sealed class PooledPayloadWriterReservedSpanSpec
{
    [Theory]
    [InlineData(64, 128, 56, true)]
    [InlineData(64, 128, 57, false)]
    [InlineData(128, 64, 57, false)]
    public void Should_ReserveWithoutMutationOrRent_OnlyWithinPhysicalAndLegalCapacity(int maximum, int actual, int written, bool fits)
    {
        var pool = new FixedPool(actual);
        using var writer = new PooledPayloadWriter(64, maximum, pool);
        writer.GetSpan(written).Slice(0, written).Fill(0x42);
        writer.Advance(written);
        Assert.Equal(fits, writer.TryGetReservedSpan(8, out var span));
        Assert.Equal(fits ? 8 : 0, span.Length);
        Assert.Equal(written, writer.WrittenCount);
        Assert.Equal(1, pool.Rents);
        Assert.All(writer.WrittenMemory.ToArray(), value => Assert.Equal(0x42, value));
        if (fits)
        {
            span.Fill(0x24);
            writer.Advance(8);
            Assert.Equal(written + 8, writer.WrittenCount);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Should_ReturnFalseWithoutRentOrExposure_WhenWriterIsSpent(bool detach)
    {
        var pool = new FixedPool(64);
        var writer = new PooledPayloadWriter(pool: pool);
        // The pool must honor the constructor's default hint.
        if (detach)
        {
            using var owner = writer.Detach();
            Assert.False(writer.TryGetReservedSpan(1, out var span));
            Assert.True(span.IsEmpty);
        }
        else
        {
            writer.Dispose();
            Assert.False(writer.TryGetReservedSpan(1, out var span));
            Assert.True(span.IsEmpty);
        }
        Assert.Equal(1, pool.Rents);
        writer.Dispose();
    }

    private sealed class FixedPool(int length) : ArrayPool<byte>
    {
        internal int Rents, Returns;
        public override byte[] Rent(int minimumLength)
        {
            Rents++;
            return new byte[Math.Max(length, minimumLength)];
        }
        public override void Return(byte[] array, bool clearArray = false) => Returns++;
    }
}
