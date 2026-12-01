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
    /// Pins the contract of <see cref="SerializerV2.ToBinary"/>, which writes into a reusable per-thread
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
        [InlineData(100)]
        [InlineData(4096)]
        [InlineData(1_000_000)]
        public void Should_return_exactly_the_written_bytes_When_payload_size_varies(int size)
        {
            var serializer = new RawSerializer();
            var payload = Pattern(size, 7);

            var result = serializer.ToBinary(payload);

            result.Should().Equal(payload);
        }

        [Fact(DisplayName = "Should_return_empty_array_When_nothing_is_written")]
        public void Should_return_empty_array_When_nothing_is_written()
        {
            new RawSerializer().ToBinary(Array.Empty<byte>()).Should().BeEmpty();
        }

        [Fact(DisplayName = "Should_stay_correct_When_a_small_call_follows_a_large_one")]
        public void Should_stay_correct_When_a_small_call_follows_a_large_one()
        {
            var serializer = new RawSerializer();
            var large = Pattern(1_000_000, 3);
            var small = Pattern(10, 9);

            serializer.ToBinary(large).Should().Equal(large);
            serializer.ToBinary(small).Should().Equal(small);
            serializer.ToBinary(Pattern(5000, 1)).Should().Equal(Pattern(5000, 1));
        }

        [Fact(DisplayName = "Should_return_independent_arrays_When_called_consecutively")]
        public void Should_return_independent_arrays_When_called_consecutively()
        {
            var serializer = new RawSerializer();
            var firstPayload = Pattern(64, 1);
            var secondPayload = Pattern(64, 2);

            var first = serializer.ToBinary(firstPayload);
            var second = serializer.ToBinary(secondPayload);

            first.Should().NotBeSameAs(second);
            Array.Clear(first, 0, first.Length);
            second.Should().Equal(secondPayload);
        }

        [Fact(DisplayName = "Should_keep_outer_and_inner_bytes_correct_When_serializer_calls_another_ToBinary")]
        public void Should_keep_outer_and_inner_bytes_correct_When_serializer_calls_another_ToBinary()
        {
            var inner = new RawSerializer();
            var outer = new EmbeddingSerializer(inner);
            var prefix = Pattern(300, 5);
            var innerPayload = Pattern(2000, 11);

            var result = outer.ToBinary((prefix, innerPayload));

            result.Should().Equal(prefix.Concat(innerPayload).Concat(prefix));
            inner.ToBinary(innerPayload).Should().Equal(innerPayload);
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

        [Fact(DisplayName = "Should_not_leak_partial_bytes_When_Serialize_throws")]
        public void Should_not_leak_partial_bytes_When_Serialize_throws()
        {
            var failing = new ThrowingSerializer();
            var good = new RawSerializer();

            Action act = () => failing.ToBinary(Pattern(500, 1));
            act.Should().Throw<InvalidOperationException>();

            var payload = Pattern(20, 4);
            good.ToBinary(payload).Should().Equal(payload);
            good.ToBinary(Array.Empty<byte>()).Should().BeEmpty();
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

        [Fact(DisplayName = "Should_surface_original_exception_When_Serialize_disposes_the_writer_then_throws")]
        public void Should_surface_original_exception_When_Serialize_disposes_the_writer_then_throws()
        {
            var good = new RawSerializer();

            Action act = () => new DisposingThrowingSerializer().ToBinary(Pattern(50, 1));
            act.Should().Throw<InvalidOperationException>();

            var payload = Pattern(30, 6);
            good.ToBinary(payload).Should().Equal(payload);
        }

        [Fact(DisplayName = "Should_throw_ObjectDisposedException_When_Serialize_detaches_the_writer")]
        public void Should_throw_ObjectDisposedException_When_Serialize_detaches_the_writer()
        {
            var good = new RawSerializer();

            Action act = () => new DetachingSerializer().ToBinary(Pattern(50, 1));
            act.Should().Throw<ObjectDisposedException>();

            var payload = Pattern(30, 8);
            good.ToBinary(payload).Should().Equal(payload);
            good.ToBinary(Pattern(2000, 2)).Should().Equal(Pattern(2000, 2));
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

        private sealed class EmbeddingSerializer : TestSerializer
        {
            private readonly SerializerV2 _inner;
            public EmbeddingSerializer(SerializerV2 inner) => _inner = inner;

            public override int Serialize(object obj, IBufferWriter<byte> writer)
            {
                var (prefix, payload) = ((byte[], byte[]))obj;
                writer.Write(prefix);
                var embedded = _inner.ToBinary(payload);
                writer.Write(embedded);
                writer.Write(prefix);
                return prefix.Length * 2 + embedded.Length;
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

        private sealed class DisposingThrowingSerializer : TestSerializer
        {
            public override int Serialize(object obj, IBufferWriter<byte> writer)
            {
                writer.Write((byte[])obj);
                ((PooledPayloadWriter)writer).Dispose();
                throw new InvalidOperationException("boom");
            }
        }

        private sealed class DetachingSerializer : TestSerializer
        {
            public override int Serialize(object obj, IBufferWriter<byte> writer)
            {
                var bytes = (byte[])obj;
                writer.Write(bytes);
                ((PooledPayloadWriter)writer).Detach().Dispose();
                return bytes.Length;
            }
        }

        private sealed class ThrowingSerializer : TestSerializer
        {
            public override int Serialize(object obj, IBufferWriter<byte> writer)
            {
                writer.Write((byte[])obj);
                throw new InvalidOperationException("boom");
            }
        }
    }
}
