//-----------------------------------------------------------------------
// <copyright file="SerializerV2ToBinarySpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Linq;
using System.Threading.Tasks;
using Akka.Serialization;
using FluentAssertions;
using Xunit;

namespace Akka.Tests.Serialization
{
    /// <summary>
    /// Pins the contract of <see cref="SerializerV2.ToBinary"/>, which writes into a pooled
    /// writer: exact bytes out, no state leaking between calls, re-entrancy, failure and concurrency safety.
    /// </summary>
    public sealed class SerializerV2ToBinarySpec
    {
        private static byte[] Pattern(int length, int seed)
        {
            var bytes = new byte[length];
            for (var i = 0; i < length; i++)
                bytes[i] = (byte)(seed + i * 31);
            return bytes;
        }

        [Theory(DisplayName = "Should_return_exactly_the_written_bytes_When_payload_size_varies")]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(256)]
        [InlineData(4096)]
        [InlineData(1_000_000)]
        public void Should_return_exactly_the_written_bytes_When_payload_size_varies(int size)
        {
            var serializer = new RawSerializer();
            var firstPayload = Pattern(size, 7);
            var secondPayload = Pattern(size, 8);
            var smallPayload = Pattern(10, 9);

            var first = serializer.ToBinary(firstPayload);
            var second = serializer.ToBinary(secondPayload);
            var small = serializer.ToBinary(smallPayload);

            first.Should().Equal(firstPayload);
            second.Should().Equal(secondPayload);
            small.Should().Equal(smallPayload);
        }

        [Fact(DisplayName = "Should_keep_bytes_correct_When_serializer_calls_its_own_ToBinary_recursively")]
        public void Should_keep_bytes_correct_When_serializer_calls_its_own_ToBinary_recursively()
        {
            var serializer = new RecursiveSerializer();

            var result = serializer.ToBinary(4);

            // depth d writes [d] + toBinary(d - 1) + [d]; depth 0 writes [0]
            result.Should().Equal(new byte[] { 4, 3, 2, 1, 0, 1, 2, 3, 4 });
            serializer.ToBinary(1).Should().Equal(new byte[] { 1, 0, 1 });
        }

        [Fact(DisplayName = "Should_return_correct_bytes_When_called_concurrently_from_many_threads")]
        public async Task Should_return_correct_bytes_When_called_concurrently_from_many_threads()
        {
            var serializer = new RawSerializer();
            var tasks = Enumerable.Range(0, 16).Select(t => Task.Run(() =>
            {
                for (var i = 0; i < 200; i++)
                {
                    var payload = Pattern(1 + (t * 131 + i * 37) % 5000, t * 17 + i);
                    if (!serializer.ToBinary(payload).AsSpan().SequenceEqual(payload))
                        return false;
                }

                return true;
            })).ToArray();

            var results = await Task.WhenAll(tasks);
            results.Should().OnlyContain(ok => ok);
        }

        [Theory(DisplayName = "Should_dispose_the_writer_When_Serialize_returns_or_throws")]
        [InlineData(DisposalMode.Returns)]
        [InlineData(DisposalMode.Throws)]
        [InlineData(DisposalMode.DisposesThenThrows)]
        public void Should_dispose_the_writer_When_Serialize_returns_or_throws(DisposalMode mode)
        {
            var serializer = new DisposalSerializer(mode);
            var payload = Pattern(500, 1);

            if (mode == DisposalMode.Returns)
                serializer.ToBinary(payload).Should().Equal(payload);
            else
                new Action(() => serializer.ToBinary(payload)).Should().Throw<InvalidOperationException>();

            new Action(() => _ = serializer.Captured!.WrittenCount).Should().Throw<ObjectDisposedException>();
        }

        private abstract class TestSerializer : SerializerV2
        {
            protected TestSerializer() : base(null!)
            {
            }

            public override int Identifier => 987654;
            public override string Manifest(object obj) => "t";
            public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest) => bytes.ToArray();
        }

        private sealed class RawSerializer : TestSerializer
        {
            public override int Serialize(object obj, IBufferWriter<byte> writer)
            {
                var bytes = (byte[])obj;
                writer.Write(bytes);
                return bytes.Length;
            }
        }

        private sealed class RecursiveSerializer : TestSerializer
        {
            public override int Serialize(object obj, IBufferWriter<byte> writer)
            {
                var depth = (int)obj;
                var span = writer.GetSpan(1);
                span[0] = (byte)depth;
                writer.Advance(1);
                if (depth == 0)
                    return 1;

                var inner = ToBinary(depth - 1);
                writer.Write(inner);
                span = writer.GetSpan(1);
                span[0] = (byte)depth;
                writer.Advance(1);
                return inner.Length + 2;
            }
        }

        public enum DisposalMode
        {
            Returns,
            Throws,
            DisposesThenThrows
        }

        private sealed class DisposalSerializer : TestSerializer
        {
            private readonly DisposalMode _mode;
            public DisposalSerializer(DisposalMode mode) => _mode = mode;
            public PooledPayloadWriter? Captured { get; private set; }

            public override int Serialize(object obj, IBufferWriter<byte> writer)
            {
                var bytes = (byte[])obj;
                Captured = (PooledPayloadWriter)writer;
                writer.Write(bytes);
                if (_mode == DisposalMode.DisposesThenThrows)
                    Captured.Dispose();
                if (_mode != DisposalMode.Returns)
                    throw new InvalidOperationException("boom");
                return bytes.Length;
            }
        }
    }
}
