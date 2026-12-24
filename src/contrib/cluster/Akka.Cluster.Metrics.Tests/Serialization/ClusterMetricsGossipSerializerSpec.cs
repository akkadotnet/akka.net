//-----------------------------------------------------------------------
// <copyright file="ClusterMetricsGossipSerializerSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Cluster.Metrics.Helpers;
using Akka.Cluster.Metrics.Serialization;
using Akka.Configuration;
using Akka.Serialization.V2;
using Akka.TestKit;
using Akka.Util;
using FluentAssertions;
using MessagePack;
using SerializerFoundation;
using Xunit;
using Address = Akka.Actor.Address;
using EWMA = Akka.Cluster.Metrics.Serialization.NodeMetrics.Types.EWMA;
using Metric = Akka.Cluster.Metrics.Serialization.NodeMetrics.Types.Metric;

namespace Akka.Cluster.Metrics.Tests
{
    /// <summary>
    /// Checks the V2 serializer's gossip path: the generated envelope and the hand-written
    /// <see cref="MetricsGossipFormatter"/>, against the layout the formatter documents.
    /// </summary>
    public class ClusterMetricsGossipSerializerSpec : AkkaSpec
    {
        private delegate void Emit(ref BufferWriterWriteBuffer writer);

        private readonly ClusterMetricsMessagePackSerializer _serializer;
        private readonly ClusterMetricsMessageSerializer _legacy;
        private readonly MetricsGossipFormatter _formatter = new();

        public ClusterMetricsGossipSerializerSpec(ITestOutputHelper output)
            : base(ConfigurationFactory.ParseString("akka.actor.provider = cluster").WithFallback(ClusterMetrics.DefaultConfig()), output)
        {
            _legacy = new ClusterMetricsMessageSerializer((ExtendedActorSystem)Sys);
            _serializer = new ClusterMetricsMessagePackSerializer((ExtendedActorSystem)Sys, _legacy);
        }

        private static readonly Address From = new("a", "s", "h", 1);

        private static Metric M(string name, AnyNumber value, EWMA? average = null) =>
            new(name, value, average is null ? Option<EWMA>.None : average);

        private static NodeMetrics Node(Address address, long timestamp, params Metric[] metrics) => new(address, timestamp, metrics);

        private static MetricsGossipEnvelope Envelope(params NodeMetrics[] nodes) =>
            new(From, new MetricsGossip(ImmutableHashSet.CreateRange(nodes)), true);

        private byte[] Write(MetricsGossipEnvelope message)
        {
            var bytes = _serializer.ToBinary(message);
            _serializer.Manifest(message).Should().Be("a");
            return bytes;
        }

        private MetricsGossipEnvelope RoundTrip(MetricsGossipEnvelope message) =>
            (MetricsGossipEnvelope)_serializer.FromBinary(Write(message), "a");

        private static byte[] Bytes(Emit emit)
        {
            var buffer = new ArrayBufferWriter<byte>();
            var writer = new BufferWriterWriteBuffer(buffer);
            emit(ref writer);
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }

        private byte[] GossipBytes(MetricsGossip gossip) => Bytes((ref BufferWriterWriteBuffer w) => _formatter.Write(ref w, gossip));

        private MetricsGossip ReadGossip(byte[] bytes)
        {
            var reader = new MessagePackReader((ReadOnlyMemory<byte>)bytes);
            try
            {
                return _formatter.Read(ref reader);
            }
            finally
            {
                reader.Dispose();
            }
        }

        // Hand-built wire pieces for the malformed and unknown-key cases (the layout is in the formatter's remarks).
        private static void PutAddress(ref BufferWriterWriteBuffer w) => new AddressFormatter().Write(ref w, new Address("a", "s", "h", 1));

        private static void PutGossip(ref BufferWriterWriteBuffer w, string[] names, params Emit[] nodes)
        {
            w.WriteMapHeader(2);
            w.WriteInt32(1);
            w.WriteArrayHeader(names.Length);
            foreach (var name in names)
                w.WriteString(name);

            w.WriteInt32(2);
            w.WriteArrayHeader(nodes.Length);
            foreach (var node in nodes)
                node(ref w);
        }

        private static Emit PutNode(Emit[] metrics, double? alpha = null, bool timestamp = true, string host = "h") => (ref BufferWriterWriteBuffer w) =>
        {
            w.WriteMapHeader(2 + (timestamp ? 1 : 0) + (alpha.HasValue ? 1 : 0));
            w.WriteInt32(1);
            new AddressFormatter().Write(ref w, new Address("a", "s", host, 1));
            if (timestamp)
            {
                w.WriteInt32(2);
                w.WriteInt64(1L);
            }

            if (alpha.HasValue)
            {
                w.WriteInt32(3);
                w.WriteDouble(alpha.Value);
            }

            w.WriteInt32(4);
            w.WriteArrayHeader(metrics.Length);
            foreach (var metric in metrics)
                metric(ref w);
        };

        private static Emit PutMetric(int index, Emit? value, double? average = null, double? alpha = null) => (ref BufferWriterWriteBuffer w) =>
        {
            w.WriteMapHeader(1 + (value is null ? 0 : 1) + (average.HasValue ? 1 : 0) + (alpha.HasValue ? 1 : 0));
            w.WriteInt32(1);
            w.WriteInt32(index);
            if (value is not null)
            {
                w.WriteInt32(2);
                value(ref w);
            }

            if (average.HasValue)
            {
                w.WriteInt32(3);
                w.WriteDouble(average.Value);
            }

            if (alpha.HasValue)
            {
                w.WriteInt32(4);
                w.WriteDouble(alpha.Value);
            }
        };

        private static void One(ref BufferWriterWriteBuffer w) => w.WriteInt32(1);

        [Fact(DisplayName = "Should_WriteTheDocumentedBytes_When_GossipHasEveryShape")]
        public void Should_WriteTheDocumentedBytes_When_GossipHasEveryShape()
        {
            // node "h:2" carries seven metrics whose names sort "Cpu" < "cpu" ordinally; the node without a host and port sorts first
            var envelope = Envelope(
                Node(new Address("a", "s", "h", 2), 5,
                    M("up", 300), M("zeta", 0.0), M("procs", 16), M("load", 1.5f), M("mem", 3L, new EWMA(2.0, 0.5)),
                    M("cpu", 10L), M("Cpu", 0.25, new EWMA(0.5, 0.5))),
                Node(new Address("a", "s", null, null), 7));

            var expected = new byte[]
            {
                0x83, // envelope map(3)
                0x01, 0x94, 0xa1, 0x61, 0xa1, 0x73, 0xa1, 0x68, 0x01, //  1 FromAddress: [ "a", "s", "h", 1 ]
                0x02, //  2 Gossip
                0x82, //    gossip map(2)
                0x01, 0x97, 0xa3, 0x43, 0x70, 0x75, 0xa3, 0x63, 0x70, 0x75, 0xa4, 0x6c, 0x6f, 0x61, 0x64, //  1 names: "Cpu", "cpu", "load",
                0xa3, 0x6d, 0x65, 0x6d, 0xa5, 0x70, 0x72, 0x6f, 0x63, 0x73, 0xa2, 0x75, 0x70, 0xa4, 0x7a, 0x65, 0x74, 0x61, //    "mem", "procs", "up", "zeta"
                0x02, 0x92, //  2 nodes: array(2)
                0x83, //    node map(3): no host or port sorts first, and no alpha without averages
                0x01, 0x94, 0xa1, 0x61, 0xa1, 0x73, 0xc0, 0xc0, //    1 address [ "a", "s", nil, nil ]
                0x02, 0x07, //    2 timestamp 7
                0x04, 0x90, //    4 metrics: array(0)
                0x84, //    node map(4)
                0x01, 0x94, 0xa1, 0x61, 0xa1, 0x73, 0xa1, 0x68, 0x02, //    1 address [ "a", "s", "h", 2 ]
                0x02, 0x05, //    2 timestamp 5
                0x03, 0xcb, 0x3f, 0xe0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, //    3 alpha 0.5 as float64, once per node
                0x04, 0x97, //    4 metrics: array(7), in name order
                0x83, 0x01, 0x00, 0x02, 0xcb, 0x3f, 0xd0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, //    "Cpu": double 0.25 ...
                0x03, 0xcb, 0x3f, 0xe0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, //      ... with average 0.5 (value only)
                0x82, 0x01, 0x01, 0x02, 0xd3, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x0a, //    "cpu": long 10, always 0xd3
                0x82, 0x01, 0x02, 0x02, 0xca, 0x3f, 0xc0, 0x00, 0x00, //    "load": float32 1.5
                0x83, 0x01, 0x03, 0x02, 0xd3, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x03, //    "mem": long 3 ...
                0x03, 0xcb, 0x40, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, //      ... with average 2.0
                0x82, 0x01, 0x04, 0x02, 0x10, //    "procs": int 16 as a positive fixint
                0x82, 0x01, 0x05, 0x02, 0xcd, 0x01, 0x2c, //    "up": int 300 as uint16
                0x82, 0x01, 0x06, 0x02, 0xcb, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, //    "zeta": double 0.0
                0x03, 0xc3 //  3 Reply true
            };

            Write(envelope).Should().Equal(expected);
        }

        [Fact(DisplayName = "Should_RoundTripBitExactly_When_GossipHoldsEveryNumberTypeAndAverage")]
        public void Should_RoundTripBitExactly_When_GossipHoldsEveryNumberTypeAndAverage()
        {
            var envelope = Envelope(
                Node(new Address("akka.tcp", "sys", "host-a", 2551), 1000,
                    M("int-zero", 0), M("int-max", int.MaxValue), M("long-five", 5L), M("long-over-uint", uint.MaxValue + 1L),
                    M("long-max", long.MaxValue), M("float-max", float.MaxValue), M("float-tiny", float.Epsilon),
                    M("double-neg-zero", -0.0), M("double-max", double.MaxValue), M("double-tiny", double.Epsilon),
                    M("double-inf", double.PositiveInfinity)),
                Node(new Address("akka.tcp", "sys", "host-b", 2552), 2000,
                    M("int-five", 5, new EWMA(5, 0.0)), M("long-max", long.MaxValue, new EWMA(9.2e18, 0.0)), M("long-five", 5L)),
                Node(new Address("akka.tcp", "sys", "host-c", 2553), 3000, M("double-frac", 0.25, new EWMA(1e300, 1.0))),
                Node(new Address("akka", "sys", null, null), long.MaxValue),
                Node(new Address("akka", "sys", null, 2553), 0, M("lonely", 2)));

            var restored = RoundTrip(envelope);

            restored.Should().BeEquivalentTo(envelope);
            Write(restored).Should().Equal(Write(envelope)); // int vs long, -0.0 and every double bit survive

            // the node alpha is the first averaged metric's; only metrics that differ from it carry their own, and -0.0 differs from 0.0
            var mixed = Envelope(Node(From, 1, M("a", 1, new EWMA(1, 0.1)), M("b", 1, new EWMA(2, 0.2)), M("c", 1, new EWMA(3, 0.1)), M("d", 1, new EWMA(4, -0.0)), M("e", 1)));
            var restoredMixed = RoundTrip(mixed);
            restoredMixed.Should().BeEquivalentTo(mixed);
            Write(restoredMixed).Should().Equal(Write(mixed));
            double.IsNegative(restoredMixed.Gossip.Nodes.Single().Metrics.Single(m => m.Name == "d").Average.Value.Alpha).Should().BeTrue();

            // an alpha equal to the node's is not repeated: the bytes are the node alpha once and no key 4
            var uniform = Node(new Address("a", "s", "h", 1), 1, M("a", 1, new EWMA(1, 0.1)), M("b", 1, new EWMA(2, 0.1)));
            GossipBytes(Envelope(uniform).Gossip).Should().Equal(Bytes((ref BufferWriterWriteBuffer w) =>
                PutGossip(ref w, new[] { "a", "b" }, PutNode(new[] { PutMetric(0, One, 1.0), PutMetric(1, One, 2.0) }, alpha: 0.1))));

            // a node without an alpha still reads when every average brings its own
            var onlyOverrides = ReadGossip(Bytes((ref BufferWriterWriteBuffer w) => PutGossip(ref w, new[] { "cpu" }, PutNode(new[] { PutMetric(0, One, 1.0, 0.3) }))));
            onlyOverrides.Nodes.Single().Metrics.Single().Average.Value.Alpha.Should().Be(0.3);
        }

        // Every element lands in one hash bucket, so a set built from these enumerates in insertion order.
        private sealed class CollidingNodeComparer : IEqualityComparer<NodeMetrics>
        {
            public bool Equals(NodeMetrics? x, NodeMetrics? y) => Equals(x?.Address, y?.Address);

            public int GetHashCode(NodeMetrics obj) => 1;
        }

        [Fact(DisplayName = "Should_WriteIdenticalBytes_When_NodesEnumerateForwardOrReversed")]
        public void Should_WriteIdenticalBytes_When_NodesEnumerateForwardOrReversed()
        {
            // addresses that differ in each part, in case, and in a missing host or port
            var addresses = new[]
            {
                new Address("Akka", "sys", "host", 1), new Address("akka", "Sys", "host", 1), new Address("akka", "sys", null, null),
                new Address("akka", "sys", null, 5), new Address("akka", "sys", "a-host", null), new Address("akka", "sys", "a-host", 1),
                new Address("akka", "sys", "a-host", 2), new Address("akka", "sys2", null, null), new Address("akka.tcp", "sys", "a-host", 1)
            };
            // twenty metric names per node make a hash-ordered write essentially never sorted
            var nodes = addresses.Select((a, i) => Node(a, i, Enumerable.Range(0, 20).Select(n => M("metric-" + (n * 7 % 20), n)).ToArray())).ToArray();

            MetricsGossipEnvelope Ordered(IEnumerable<NodeMetrics> inOrder) =>
                new(From, new MetricsGossip(ImmutableHashSet.Create(new CollidingNodeComparer(), inOrder.ToArray())), true);

            var forward = Ordered(nodes);
            var reversed = Ordered(nodes.Reverse());
            forward.Gossip.Nodes.First().Should().NotBe(reversed.Gossip.Nodes.First(), "the sets must enumerate differently");

            Write(forward).Should().Equal(Write(reversed));
        }

        [Theory(DisplayName = "Should_ThrowSerializationException_When_TheGossipIsMalformed")]
        [InlineData("nodes-before-table")]
        [InlineData("nodes-missing")]
        [InlineData("index-equals-count")]
        [InlineData("index-negative")]
        [InlineData("node-without-timestamp")]
        [InlineData("metric-without-value")]
        [InlineData("duplicate-address")]
        [InlineData("duplicate-name")]
        [InlineData("negative-int")]
        [InlineData("string-value")]
        [InlineData("uint32-above-int")]
        [InlineData("uint64-above-int")]
        [InlineData("alpha-above-one")]
        [InlineData("average-without-alpha")]
        [InlineData("override-above-one")]
        [InlineData("alpha-after-metrics")]
        public void Should_ThrowSerializationException_When_TheGossipIsMalformed(string defect)
        {
            var cpu = new[] { "cpu" };
            var bytes = defect switch
            {
                "nodes-before-table" => Bytes((ref BufferWriterWriteBuffer w) =>
                {
                    w.WriteMapHeader(2);
                    w.WriteInt32(2);
                    w.WriteArrayHeader(0);
                    w.WriteInt32(1);
                    w.WriteArrayHeader(0);
                }),
                "nodes-missing" => Bytes((ref BufferWriterWriteBuffer w) =>
                {
                    w.WriteMapHeader(1);
                    w.WriteInt32(1);
                    w.WriteArrayHeader(0);
                }),
                "index-equals-count" => Bytes((ref BufferWriterWriteBuffer w) => PutGossip(ref w, cpu, PutNode(new[] { PutMetric(1, One) }))),
                "index-negative" => Bytes((ref BufferWriterWriteBuffer w) => PutGossip(ref w, cpu, PutNode(new[] { PutMetric(-1, One) }))),
                "node-without-timestamp" => Bytes((ref BufferWriterWriteBuffer w) => PutGossip(ref w, cpu, PutNode(new Emit[0], timestamp: false))),
                "metric-without-value" => Bytes((ref BufferWriterWriteBuffer w) => PutGossip(ref w, cpu, PutNode(new[] { PutMetric(0, null) }))),
                "duplicate-address" => Bytes((ref BufferWriterWriteBuffer w) => PutGossip(ref w, cpu, PutNode(new Emit[0]), PutNode(new Emit[0]))),
                "duplicate-name" => Bytes((ref BufferWriterWriteBuffer w) =>
                    PutGossip(ref w, new[] { "cpu", "cpu" }, PutNode(new[] { PutMetric(0, One), PutMetric(1, One) }))),
                "negative-int" => Bytes((ref BufferWriterWriteBuffer w) =>
                    PutGossip(ref w, cpu, PutNode(new[] { PutMetric(0, (ref BufferWriterWriteBuffer v) => v.WriteInt32(-1)) }))),
                "string-value" => Bytes((ref BufferWriterWriteBuffer w) =>
                    PutGossip(ref w, cpu, PutNode(new[] { PutMetric(0, (ref BufferWriterWriteBuffer v) => v.WriteString("five")) }))),
                "uint32-above-int" => Bytes((ref BufferWriterWriteBuffer w) =>
                    PutGossip(ref w, cpu, PutNode(new[] { PutMetric(0, (ref BufferWriterWriteBuffer v) => v.WriteForcedUInt32(4_000_000_000u)) }))),
                "uint64-above-int" => Bytes((ref BufferWriterWriteBuffer w) =>
                    PutGossip(ref w, cpu, PutNode(new[] { PutMetric(0, (ref BufferWriterWriteBuffer v) => v.WriteForcedUInt64(ulong.MaxValue)) }))),
                "alpha-above-one" => Bytes((ref BufferWriterWriteBuffer w) => PutGossip(ref w, cpu, PutNode(new[] { PutMetric(0, One, 1.0) }, alpha: 2.0))),
                "average-without-alpha" => Bytes((ref BufferWriterWriteBuffer w) => PutGossip(ref w, cpu, PutNode(new[] { PutMetric(0, One, 1.0) }))),
                "override-above-one" => Bytes((ref BufferWriterWriteBuffer w) => PutGossip(ref w, cpu, PutNode(new[] { PutMetric(0, One, 1.0, 2.0) }, alpha: 0.5))),
                "alpha-after-metrics" => Bytes((ref BufferWriterWriteBuffer w) => PutGossip(ref w, cpu, (ref BufferWriterWriteBuffer n) =>
                {
                    n.WriteMapHeader(4);
                    n.WriteInt32(1);
                    new AddressFormatter().Write(ref n, new Address("a", "s", "h", 1));
                    n.WriteInt32(2);
                    n.WriteInt64(1L);
                    n.WriteInt32(4);
                    n.WriteArrayHeader(1);
                    PutMetric(0, One, 1.0)(ref n);
                    n.WriteInt32(3);
                    n.WriteDouble(0.5);
                })),
                _ => throw new ArgumentException(defect)
            };

            ((Action)(() => ReadGossip(bytes))).Should().ThrowExactly<SerializationException>();
        }

        [Fact(DisplayName = "Should_DecodeTheKnownFields_When_UnknownKeysAreAddedAtEveryLevel")]
        public void Should_DecodeTheKnownFields_When_UnknownKeysAreAddedAtEveryLevel()
        {
            var bytes = Bytes((ref BufferWriterWriteBuffer w) =>
            {
                w.WriteMapHeader(4);
                w.WriteInt32(40); // before the table
                w.WriteMapHeader(1);
                w.WriteString("k");
                w.WriteArrayHeader(2);
                w.WriteInt32(1);
                w.WriteInt32(2);
                w.WriteInt32(1);
                w.WriteArrayHeader(2);
                w.WriteString("cpu");
                w.WriteString("procs");
                w.WriteInt32(2);
                w.WriteArrayHeader(1);
                w.WriteMapHeader(5);
                w.WriteInt32(1);
                PutAddress(ref w);
                w.WriteInt32(77); // in the node
                w.WriteString("ignored");
                w.WriteInt32(2);
                w.WriteInt64(1234L);
                w.WriteInt32(3);
                w.WriteDouble(0.1);
                w.WriteInt32(4);
                w.WriteArrayHeader(2);
                w.WriteMapHeader(4);
                w.WriteInt32(1);
                w.WriteInt32(0);
                w.WriteInt32(88); // in a metric
                w.WriteNil();
                w.WriteInt32(2);
                w.WriteDouble(0.5);
                w.WriteInt32(3);
                w.WriteDouble(0.25);
                w.WriteMapHeader(2);
                w.WriteInt32(1);
                w.WriteInt32(1);
                w.WriteInt32(2);
                w.WriteInt32(16);
                w.WriteInt32(41); // after the nodes
                w.WriteBoolean(true);
            });

            var node = ReadGossip(bytes).Nodes.Single();
            node.Timestamp.Should().Be(1234L);
            var cpu = node.Metrics.Single(m => m.Name == "cpu");
            cpu.Value.DoubleValue.Should().Be(0.5);
            cpu.Average.Value.Value.Should().Be(0.25);
            cpu.Average.Value.Alpha.Should().Be(0.1);
            var procs = node.Metrics.Single(m => m.Name == "procs");
            procs.Value.LongValue.Should().Be(16);
            procs.Average.HasValue.Should().BeFalse();
        }

        [Fact(DisplayName = "Should_ThrowOnlyReaderExceptions_When_GossipIsTruncatedOrBitFlipped")]
        public void Should_ThrowOnlyReaderExceptions_When_GossipIsTruncatedOrBitFlipped()
        {
            var bytes = GossipBytes(Envelope(
                Node(new Address("akka.tcp", "sys", "10.0.0.2", 2552), 1796164413752L,
                    M("CpuProcessUsage", 0.037, new EWMA(0.04, 0.18)), M("MaxMemoryRecommended", long.MaxValue), M("Processors", 16)),
                Node(new Address("akka.tcp", "sys", null, null), 7)).Gossip);

            // the headers reject counts the bytes cannot hold, so every strict prefix throws, and only a reader exception
            for (var length = 0; length < bytes.Length; length++)
                Thrown(bytes.AsSpan(0, length).ToArray()).Should().NotBeNull($"prefix {length} must not decode");

            for (var bit = 0; bit < bytes.Length * 8; bit++)
            {
                var flipped = (byte[])bytes.Clone();
                flipped[bit / 8] ^= (byte)(1 << (bit % 8));
                Thrown(flipped); // decodes or throws a reader exception; anything else fails inside Thrown
            }

            Exception? Thrown(byte[] input)
            {
                try
                {
                    ReadGossip(input);
                    return null;
                }
                catch (Exception ex) when (ex is SerializationException or MessagePackSerializationException or EndOfStreamException)
                {
                    return ex;
                }
            }
        }

        [Theory(DisplayName = "Should_NotExceedLegacySize_When_GossipIsProductionShaped")]
        [InlineData(false)]
        [InlineData(true)]
        public void Should_NotExceedLegacySize_When_GossipIsProductionShaped(bool averages)
        {
            var nodes = Enumerable.Range(0, 10).Select(i => Node(new Address("akka.tcp", "my-cluster", $"10.0.0.{i + 1}", 2552), 1796164413752L,
                M("CpuProcessUsage", 0.0371, averages ? new EWMA(0.0371, 0.18) : null), M("CpuTotalUsage", 0.0824, averages ? new EWMA(0.0824, 0.18) : null),
                M("MaxMemoryRecommended", long.MaxValue, averages ? new EWMA(9.2e18, 0.18) : null), M("MemoryAvailable", 134978019328L),
                M("MemoryUsed", 1456104L), M("Processors", 16)));
            var envelope = Envelope(nodes.ToArray());

            Write(envelope).Length.Should().BeLessThan(_legacy.ToBinary(envelope).Length);
        }
    }
}
