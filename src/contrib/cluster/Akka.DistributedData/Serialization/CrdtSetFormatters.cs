// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Cluster;
using Akka.Serialization;
using Akka.Serialization.V2;
using MessagePack;

namespace Akka.DistributedData.Serialization;

internal sealed class CrdtGSetFormatter : IAkkaMessagePackFormatter<CrdtGSetWire>
{
    private static readonly CrdtElementsFormatter Elements = new();

    public void Write(ref MessagePackWriter writer, CrdtGSetWire value) => Elements.Write(ref writer, value.Elements);

    public CrdtGSetWire Read(ref MessagePackReader reader) => new(Elements.Read(ref reader));

    public int SizeOf(CrdtGSetWire value) => SerializerV2.UnknownSize;
}

internal sealed class CrdtORSetFormatter : IAkkaMessagePackFormatter<CrdtORSetWire>
{
    private static readonly CrdtTypeFormatter Types = new();

    public void Write(ref MessagePackWriter writer, CrdtORSetWire value)
    {
        writer.WriteArrayHeader(5);
        Types.Write(ref writer, value.Elements.Type);
        var nodes = WriteNodeTable(ref writer, [value]);
        WriteState(ref writer, value, nodes);
    }

    public CrdtORSetWire Read(ref MessagePackReader reader)
    {
        if (reader.ReadArrayHeader() != 5)
            throw new SerializationException("An ORSet requires a descriptor, node table, vector, elements and dots.");

        var type = Types.Read(ref reader);
        var nodes = ReadNodeTable(ref reader);
        return ReadState(ref reader, type, nodes);
    }

    public int SizeOf(CrdtORSetWire value) => SerializerV2.UnknownSize;

    internal static void WriteState(ref MessagePackWriter writer, CrdtORSetWire state, Dictionary<UniqueAddress, int> nodes)
    {
        WriteVector(ref writer, state.Vector, nodes);
        // Separate element and dot arrays let compression reuse runs of similar keys and
        // similarly shaped causal metadata without those two streams interleaving.
        CrdtElementsFormatter.WriteElements(ref writer, state.Elements);
        writer.WriteArrayHeader(state.Dots.Length);
        foreach (var dot in state.Dots)
            WriteVector(ref writer, dot, nodes);
    }

    internal static CrdtORSetWire ReadState(ref MessagePackReader reader, CrdtTypeWire type, UniqueAddress[] nodes)
    {
        var vector = ReadVector(ref reader, nodes);
        var elements = CrdtElementsFormatter.ReadElements(ref reader);
        var count = reader.ReadArrayHeader();
        if (count != elements.Length)
            throw new SerializationException("Replicated-data elements and causal dots must have equal counts.");
        RequireAvailable(ref reader, count, 1);
        var dots = new VersionVector[count];
        for (var index = 0; index < count; index++)
            dots[index] = ReadVector(ref reader, nodes);

        return new CrdtORSetWire(new CrdtElementsWire(type, elements), vector, dots);
    }

    // The node table contains both the state vector's nodes and the nodes in element dots.
    // An ORSet delta may carry a dot from a node absent from its state vector.
    internal static Dictionary<UniqueAddress, int> WriteNodeTable(ref MessagePackWriter writer, IEnumerable<CrdtORSetWire> states)
    {
        var seen = new HashSet<UniqueAddress>();
        foreach (var state in states)
        {
            Collect(state.Vector);
            foreach (var dot in state.Dots)
                Collect(dot);
        }

        var nodes = seen.ToArray();
        Array.Sort(nodes, UniqueAddressOrder.Compare);
        DDataNodeMap.NodeScope? scope = nodes.Length > 1 ? new DDataNodeMap.NodeScope(nodes[0].Address) : null;
        if (scope is { } candidate && Array.Exists(nodes, node => !candidate.Matches(node.Address)))
            scope = null;

        var sharedPort = scope.HasValue && Array.TrueForAll(nodes, node => node.Address.Port == nodes[0].Address.Port);
        writer.WriteArrayHeader(sharedPort ? 4 : scope.HasValue ? 3 : 1);
        if (scope is { } prefix)
        {
            DDataAddressFormatter.WriteProtocol(ref writer, prefix.Protocol);
            writer.Write(prefix.System);
            if (sharedPort)
                WritePort(ref writer, nodes[0].Address.Port);
        }

        // A scoped table has homogeneous entries and can encode them without per-node headers.
        var stride = sharedPort ? 2 : scope.HasValue ? 3 : 1;
        writer.WriteArrayHeader(checked(nodes.Length * stride));
        var indices = new Dictionary<UniqueAddress, int>(nodes.Length);
        for (var index = 0; index < nodes.Length; index++)
        {
            var node = nodes[index];
            if (sharedPort)
            {
                writer.Write(node.Address.Host);
                writer.Write(node.Uid);
            }
            else if (scope.HasValue)
            {
                DDataAddressFormatter.WriteEndpoint(ref writer, node.Address);
                writer.Write(node.Uid);
            }
            else
                DDataNodeMap.WriteNode(ref writer, node, scope: null);

            indices.Add(node, index);
        }

        return indices;

        void Collect(VersionVector vector)
        {
            if (vector is SingleVersionVector single)
            {
                seen.Add(single.Node);
                return;
            }

            using var versions = vector.VersionEnumerator;
            while (versions.MoveNext())
                seen.Add(versions.Current.Key);
        }
    }

    internal static UniqueAddress[] ReadNodeTable(ref MessagePackReader reader)
    {
        var fields = reader.ReadArrayHeader();
        DDataNodeMap.NodeScope? scope = fields switch
        {
            1 => null,
            3 or 4 => new DDataNodeMap.NodeScope(DDataAddressFormatter.ReadProtocol(ref reader),
                DDataAddressFormatter.ReadRequiredString(ref reader, "actor system")),
            _ => throw new SerializationException("Invalid ORSet node table.")
        };
        var sharedPort = fields == 4;
        var port = sharedPort && !reader.TryReadNil() ? reader.ReadInt32() : (int?)null;
        var slots = reader.ReadArrayHeader();
        RequireAvailable(ref reader, slots, 1);
        var stride = sharedPort ? 2 : scope.HasValue ? 3 : 1;
        if (slots % stride != 0)
            throw new SerializationException("Incomplete address in ORSet node table.");

        var nodes = new UniqueAddress[slots / stride];
        var seen = new HashSet<UniqueAddress>();
        for (var index = 0; index < nodes.Length; index++)
        {
            if (scope is { } prefix)
            {
                var address = sharedPort
                    ? new Address(prefix.Protocol, prefix.System, reader.ReadString(), port)
                    : DDataAddressFormatter.ReadEndpoint(ref reader, prefix.Protocol, prefix.System);
                nodes[index] = new UniqueAddress(address, reader.ReadInt64());
            }
            else
                nodes[index] = DDataNodeMap.ReadNode(ref reader, scope: null);

            if (!seen.Add(nodes[index]))
                throw new SerializationException("Duplicate address in ORSet node table.");
        }

        return nodes;
    }

    private static void WritePort(ref MessagePackWriter writer, int? port)
    {
        if (port is { } number)
            writer.Write(number);
        else
            writer.WriteNil();
    }

    private static void WriteVector(ref MessagePackWriter writer, VersionVector vector, Dictionary<UniqueAddress, int> nodes)
    {
        // Dense vectors need only versions. Sparse vectors also identify which nodes they cover.
        var dense = vector.Count == nodes.Count;
        if (dense)
            writer.WriteArrayHeader(vector.Count);
        else
            writer.WriteMapHeader(vector.Count);

        if (vector is SingleVersionVector single)
        {
            if (!dense)
                writer.Write(nodes[single.Node]);
            writer.Write(single.Version);
            return;
        }

        if (vector.IsEmpty)
            return;

        var entries = new KeyValuePair<int, long>[vector.Count];
        using var versions = vector.VersionEnumerator;
        for (var index = 0; versions.MoveNext(); index++)
        {
            var entry = versions.Current;
            entries[index] = new KeyValuePair<int, long>(nodes[entry.Key], entry.Value);
        }

        Array.Sort(entries, static (left, right) => left.Key.CompareTo(right.Key));
        foreach (var entry in entries)
        {
            if (!dense)
                writer.Write(entry.Key);
            writer.Write(entry.Value);
        }
    }

    private static VersionVector ReadVector(ref MessagePackReader reader, UniqueAddress[] nodes)
    {
        var dense = reader.NextMessagePackType == MessagePackType.Array;
        var count = dense ? reader.ReadArrayHeader() : reader.ReadMapHeader();
        if (count > nodes.Length || dense && count != nodes.Length)
            throw new SerializationException("An ORSet vector does not match its node table.");
        if (count == 0)
            return VersionVector.Empty;
        if (count == 1)
            return VersionVector.Create(dense ? nodes[0] : ReadNode(ref reader, nodes), reader.ReadInt64());

        var entries = ImmutableDictionary.CreateBuilder<UniqueAddress, long>();
        for (var index = 0; index < count; index++)
        {
            var node = dense ? nodes[index] : ReadNode(ref reader, nodes);
            if (entries.ContainsKey(node))
                throw new SerializationException("Duplicate node in ORSet version vector.");
            entries.Add(node, reader.ReadInt64());
        }

        return VersionVector.Create(entries.ToImmutable());
    }

    private static UniqueAddress ReadNode(ref MessagePackReader reader, UniqueAddress[] nodes)
    {
        var index = reader.ReadInt32();
        if ((uint)index >= (uint)nodes.Length)
            throw new SerializationException($"Invalid ORSet node index [{index}].");
        return nodes[index];
    }

    internal static void RequireAvailable(ref MessagePackReader reader, int count, int minimumBytes)
    {
        if (count > (reader.Sequence.Length - reader.Consumed) / minimumBytes)
            throw new SerializationException("A CRDT collection exceeds the remaining payload.");
    }
}

internal sealed class CrdtORSetGroupFormatter : IAkkaMessagePackFormatter<CrdtORSetGroupWire>
{
    private static readonly CrdtTypeFormatter Types = new();

    public void Write(ref MessagePackWriter writer, CrdtORSetGroupWire value)
    {
        writer.WriteArrayHeader(3);
        Types.Write(ref writer, value.Type);
        var nodes = CrdtORSetFormatter.WriteNodeTable(ref writer, value.Operations.Select(operation => operation.State));
        writer.WriteArrayHeader(value.Operations.Length);
        foreach (var operation in value.Operations)
        {
            if (operation.State.Elements.Type != value.Type)
                throw new SerializationException("ORSet delta descriptor does not match its group.");

            writer.WriteArrayHeader(4);
            writer.Write(operation.Operation);
            CrdtORSetFormatter.WriteState(ref writer, operation.State, nodes);
        }
    }

    public CrdtORSetGroupWire Read(ref MessagePackReader reader)
    {
        if (reader.ReadArrayHeader() != 3)
            throw new SerializationException("An ORSet delta group requires a descriptor, node table and operations.");
        var type = Types.Read(ref reader);
        var nodes = CrdtORSetFormatter.ReadNodeTable(ref reader);
        var count = reader.ReadArrayHeader();
        CrdtORSetFormatter.RequireAvailable(ref reader, count, 5);
        var operations = new CrdtORSetOperationWire[count];
        for (var index = 0; index < count; index++)
        {
            if (reader.ReadArrayHeader() != 4)
                throw new SerializationException("An ORSet delta operation requires an operation code, vector, elements and dots.");
            operations[index] = new CrdtORSetOperationWire(reader.ReadInt32(), CrdtORSetFormatter.ReadState(ref reader, type, nodes));
        }

        return new CrdtORSetGroupWire(type, operations);
    }

    public int SizeOf(CrdtORSetGroupWire value) => SerializerV2.UnknownSize;
}
