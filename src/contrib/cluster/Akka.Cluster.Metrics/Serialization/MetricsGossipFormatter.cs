//-----------------------------------------------------------------------
// <copyright file="MetricsGossipFormatter.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Serialization;
using Akka.Cluster.Metrics.Helpers;
using Akka.Serialization.V2;
using Akka.Util;
using MessagePack;
using SerializerFoundation;
using EWMA = Akka.Cluster.Metrics.Serialization.NodeMetrics.Types.EWMA;
using Metric = Akka.Cluster.Metrics.Serialization.NodeMetrics.Types.Metric;

namespace Akka.Cluster.Metrics.Serialization
{
    /// <summary>
    /// INTERNAL API. Writes and reads a <see cref="MetricsGossip"/> directly, with no intermediate objects.
    /// </summary>
    /// <remarks>
    /// <para>Layout (every map key is a small integer; readers skip keys they do not know):</para>
    /// <code>
    /// gossip = map{1: [names...], 2: [node...]}
    /// node   = map{1: address (AddressFormatter), 2: timestamp, 3: alpha, 4: [metric...]}
    /// metric = map{1: name index, 2: number, 3: average, 4: alpha override}
    /// number = one plain MessagePack number
    ///          int    -> Write(int)       never code 0xd3
    ///          long   -> WriteInt64       always code 0xd3
    ///          float  -> Write(float)     code 0xca
    ///          double -> Write(double)    code 0xcb
    /// </code>
    /// <para>
    /// The average (key 3 of a metric) is the EWMA value as a double. The node writes a default decay factor once as
    /// <c>alpha</c> (key 3 of the node, a double) ahead of its metrics: the alpha of its first averaged metric in name order.
    /// A metric whose alpha differs bit for bit from that default writes its own alpha as key 4; every other metric omits it.
    /// A reader takes a metric's alpha from key 4 when present, otherwise from the node. Both alphas are omitted when no
    /// metric of the node has an average; a reader rejects an average with neither a node alpha nor a metric alpha.
    /// </para>
    /// <para>
    /// The output is canonical: names are distinct and sorted ordinally, metrics are written in name-index order,
    /// and nodes are ordered by address (protocol, system, host with null first, port with null first, all ordinal).
    /// The same content therefore always produces the same bytes, whatever order the sets enumerate in.
    /// </para>
    /// <para>
    /// The name table (key 1) must come before the nodes (key 2), and alpha before the metrics. A metric index
    /// outside the table is rejected. Every malformed input surfaces as <see cref="SerializationException"/>, or as a
    /// MessagePack reader exception for truncated or mistyped input.
    /// </para>
    /// </remarks>
    internal sealed class MetricsGossipFormatter : IAkkaMessagePackFormatter<MetricsGossip>
    {
        private static readonly AddressFormatter AddressFormat = new();

        /// <inheritdoc />
        public void Write(ref BufferWriterWriteBuffer writer, MetricsGossip value)
        {
            var nodes = value.Nodes.ToArray();
            Array.Sort(nodes, (x, y) => CompareAddresses(x.Address, y.Address));

            var nameSet = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var node in nodes)
            {
                foreach (var metric in node.Metrics)
                    nameSet.Add(metric.Name);
            }

            var names = nameSet.ToArray();
            writer.WriteMapHeader(2);
            writer.WriteInt32(1);
            writer.WriteArrayHeader(names.Length);
            foreach (var name in names)
                writer.WriteString(name);

            writer.WriteInt32(2);
            writer.WriteArrayHeader(nodes.Length);
            foreach (var node in nodes)
                WriteNode(ref writer, node, names);
        }

        /// <inheritdoc />
        public MetricsGossip Read(ref MessagePackReader reader)
        {
            try
            {
                return ReadGossip(ref reader);
            }
            catch (OverflowException ex)
            {
                throw new SerializationException("A metrics gossip number is out of range.", ex);
            }
        }

        /// <inheritdoc />
        public int SizeOf(MetricsGossip value) => SerializerV2.UnknownSize;

        private static void WriteNode(ref BufferWriterWriteBuffer writer, NodeMetrics node, string[] names)
        {
            var metrics = node.Metrics.ToArray();
            Array.Sort(metrics, (x, y) => string.CompareOrdinal(x.Name, y.Name));

            var alpha = metrics.FirstOrDefault(m => m.Average.HasValue)?.Average.Value.Alpha;

            writer.WriteMapHeader(alpha.HasValue ? 4 : 3);
            writer.WriteInt32(1);
            AddressFormat.Write(ref writer, node.Address);
            writer.WriteInt32(2);
            writer.WriteInt64(node.Timestamp);
            if (alpha.HasValue)
            {
                writer.WriteInt32(3);
                writer.WriteDouble(alpha.Value);
            }

            writer.WriteInt32(4);
            writer.WriteArrayHeader(metrics.Length);
            foreach (var metric in metrics)
            {
                var overrides = metric.Average.HasValue && !SameBits(metric.Average.Value.Alpha, alpha!.Value);
                writer.WriteMapHeader(2 + (metric.Average.HasValue ? 1 : 0) + (overrides ? 1 : 0));
                writer.WriteInt32(1);
                writer.WriteInt32(Array.BinarySearch(names, metric.Name, StringComparer.Ordinal));
                writer.WriteInt32(2);
                WriteNumber(ref writer, metric.Value);
                if (metric.Average.HasValue)
                {
                    writer.WriteInt32(3);
                    writer.WriteDouble(metric.Average.Value.Value);
                }

                if (overrides)
                {
                    writer.WriteInt32(4);
                    writer.WriteDouble(metric.Average.Value.Alpha);
                }
            }
        }

        private static bool SameBits(double x, double y) => BitConverter.DoubleToInt64Bits(x) == BitConverter.DoubleToInt64Bits(y);

        private static void WriteNumber(ref BufferWriterWriteBuffer writer, AnyNumber number)
        {
            switch (number.Type)
            {
                case AnyNumber.NumberType.Int:
                    writer.WriteInt32((int)number.LongValue);
                    break;
                case AnyNumber.NumberType.Long:
                    writer.WriteForcedInt64(number.LongValue);
                    break;
                case AnyNumber.NumberType.Float:
                    writer.WriteSingle((float)number.DoubleValue);
                    break;
                default:
                    writer.WriteDouble(number.DoubleValue);
                    break;
            }
        }

        private static int CompareAddresses(Address x, Address y)
        {
            var order = string.CompareOrdinal(x.Protocol, y.Protocol);
            if (order != 0)
                return order;

            order = string.CompareOrdinal(x.System, y.System);
            if (order != 0)
                return order;

            order = string.CompareOrdinal(x.Host, y.Host);
            if (order != 0)
                return order;

            return Nullable.Compare(x.Port, y.Port);
        }

        private static MetricsGossip ReadGossip(ref MessagePackReader reader)
        {
            string[]? names = null;
            NodeMetrics[]? nodes = null;

            var fields = reader.ReadMapHeader();
            for (var i = 0; i < fields; i++)
            {
                switch (reader.ReadInt32())
                {
                    case 1:
                        names = new string[reader.ReadArrayHeader()];
                        for (var n = 0; n < names.Length; n++)
                            names[n] = reader.ReadString() ?? throw new SerializationException("A metric name is nil.");
                        break;
                    case 2:
                        if (names is null)
                            throw new SerializationException("The metrics gossip name table must come before the nodes.");

                        nodes = new NodeMetrics[reader.ReadArrayHeader()];
                        for (var n = 0; n < nodes.Length; n++)
                            nodes[n] = ReadNode(ref reader, names);
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            if (nodes is null)
                throw new SerializationException("The metrics gossip is missing its name table or its nodes.");

            var set = ImmutableHashSet.CreateBuilder<NodeMetrics>(NodeMetricsComparer.Instance);
            foreach (var node in nodes)
            {
                if (!set.Add(node))
                    throw new SerializationException("The metrics gossip contains two nodes with the same address.");
            }

            return new MetricsGossip(set.ToImmutable());
        }

        private static NodeMetrics ReadNode(ref MessagePackReader reader, string[] names)
        {
            Address? address = null;
            long? timestamp = null;
            double? alpha = null;
            Metric[]? metrics = null;

            var fields = reader.ReadMapHeader();
            for (var i = 0; i < fields; i++)
            {
                switch (reader.ReadInt32())
                {
                    case 1:
                        address = AddressFormat.Read(ref reader);
                        break;
                    case 2:
                        timestamp = reader.ReadInt64();
                        break;
                    case 3:
                        alpha = reader.ReadDouble();
                        break;
                    case 4:
                        metrics = new Metric[reader.ReadArrayHeader()];
                        for (var n = 0; n < metrics.Length; n++)
                            metrics[n] = ReadMetric(ref reader, names, alpha);
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            if (address is null || !timestamp.HasValue || metrics is null)
                throw new SerializationException("A node is missing its address, timestamp or metrics.");

            var node = new NodeMetrics(address, timestamp.Value, metrics);
            if (node.Metrics.Count != metrics.Length)
                throw new SerializationException("A node contains two metrics with the same name.");

            return node;
        }

        private static Metric ReadMetric(ref MessagePackReader reader, string[] names, double? alpha)
        {
            string? name = null;
            AnyNumber? number = null;
            double? average = null;
            double? ownAlpha = null;

            var fields = reader.ReadMapHeader();
            for (var i = 0; i < fields; i++)
            {
                switch (reader.ReadInt32())
                {
                    case 1:
                        var index = reader.ReadInt32();
                        if ((uint)index >= (uint)names.Length)
                            throw new SerializationException("A metric name index is outside the name table.");

                        name = names[index];
                        break;
                    case 2:
                        number = ReadNumber(ref reader);
                        break;
                    case 3:
                        average = reader.ReadDouble();
                        break;
                    case 4:
                        ownAlpha = reader.ReadDouble();
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            if (name is null || !number.HasValue)
                throw new SerializationException("A metric is missing its name index or value.");

            alpha = ownAlpha ?? alpha;
            if (average.HasValue && !alpha.HasValue)
                throw new SerializationException("A metric has an average but neither it nor its node has an alpha.");

            try
            {
                return new Metric(name, number.Value, average.HasValue ? new EWMA(average.Value, alpha!.Value) : Option<EWMA>.None);
            }
            catch (ArgumentException ex)
            {
                throw new SerializationException("A metric value or average alpha is not valid.", ex);
            }
        }

        private static AnyNumber ReadNumber(ref MessagePackReader reader)
        {
            if (!reader.TryPeek(out var code))
                throw new MessagePackSerializationException("Missing metric value.");

            switch (code)
            {
                case MessagePackCode.Int64:
                    return new AnyNumber(reader.ReadInt64());
                case MessagePackCode.UInt64:
                    return new AnyNumber(checked((int)reader.ReadUInt64()));
                case MessagePackCode.Float32:
                    return new AnyNumber(reader.ReadSingle());
                case MessagePackCode.Float64:
                    return new AnyNumber(reader.ReadDouble());
                default:
                    if (reader.NextMessagePackType == MessagePackType.Integer)
                        return new AnyNumber(checked((int)reader.ReadInt64()));

                    throw new SerializationException("A metric value is not a number.");
            }
        }
    }
}
