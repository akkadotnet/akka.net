// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Serialization.V2;
using MessagePack;

namespace Akka.DistributedData.Serialization;

internal sealed partial class ReplicatedDataMessagePackSerializer
{
    private CrdtTypeWire DescribeLeaf(Type type)
    {
        if (type == typeof(int)) return new(CrdtTypeKind.Int32);
        if (type == typeof(long)) return new(CrdtTypeKind.Int64);
        if (type == typeof(ulong)) return new(CrdtTypeKind.UInt64);
        if (type == typeof(string)) return new(CrdtTypeKind.String);
        if (type == typeof(IActorRef)) return new(CrdtTypeKind.ActorRef);
        if (type == typeof(GCounter)) return new(CrdtTypeKind.GCounter);
        if (type == typeof(PNCounter)) return new(CrdtTypeKind.PNCounter);
        if (type == typeof(Flag)) return new(CrdtTypeKind.Flag);
        if (type == typeof(VersionVector)) return new(CrdtTypeKind.VersionVector);

        RequireGeneratedLeaf(type);
        if (system.Serialization.FindSerializerV2ForType(type) is AkkaSerializer serializer &&
            serializer.TryGetTypeManifest(type, out var manifest))
            return new(CrdtTypeKind.Generated, serializer.Identifier, manifest);

        throw new SerializationException($"CRDT element type [{type}] requires an exact generated V2 serializer binding.");
    }

    private AkkaSerializer ElementSerializer(CrdtTypeWire type)
    {
        var serializer = system.Serialization.TryGetSerializerById(type.SerializerId);
        if (serializer is null)
            throw new SerializationException($"Unknown CRDT element serializer ID [{type.SerializerId}].");
        return serializer as AkkaSerializer
            ?? throw new SerializationException($"CRDT element serializer ID [{type.SerializerId}] has no generated V2 type witnesses.");
    }

    // Only these built-in types and the exact compile-time types in an installed
    // generated serializer's dispatch switch can reach a DData visitor.
    private object VisitLeaf(CrdtTypeWire type, ITypeVisitor<object> visitor)
    {
        switch (type.Kind)
        {
            case CrdtTypeKind.Int32: return visitor.Visit<int>();
            case CrdtTypeKind.Int64: return visitor.Visit<long>();
            case CrdtTypeKind.UInt64: return visitor.Visit<ulong>();
            case CrdtTypeKind.String: return visitor.Visit<string>();
            case CrdtTypeKind.ActorRef: return visitor.Visit<IActorRef>();
            case CrdtTypeKind.GCounter: return visitor.Visit<GCounter>();
            case CrdtTypeKind.PNCounter: return visitor.Visit<PNCounter>();
            case CrdtTypeKind.Flag: return visitor.Visit<Flag>();
            case CrdtTypeKind.VersionVector: return visitor.Visit<VersionVector>();
            case CrdtTypeKind.Generated:
                if (ElementSerializer(type).TryVisitType(type.Manifest!, new GeneratedLeafVisitor(visitor), out var result))
                    return result;
                throw new SerializationException($"Unknown CRDT element manifest [{type.Manifest}] for serializer ID [{type.SerializerId}].");
            default:
                throw new SerializationException($"CRDT element descriptor must be a leaf. Found [{type.Kind}].");
        }
    }

    private static void RequireGeneratedLeaf(Type type)
    {
        if (typeof(IReplicatedData).IsAssignableFrom(type))
            throw new SerializationException("A generated CRDT element descriptor must name a leaf type.");
    }

    private sealed class GeneratedLeafVisitor(ITypeVisitor<object> next) : ITypeVisitor<object>
    {
        public object Visit<T>() where T : notnull
        {
            RequireGeneratedLeaf(typeof(T));
            return next.Visit<T>();
        }
    }

    private static void RequireType(CrdtTypeWire actual, CrdtTypeWire expected)
    {
        if (actual != expected)
            throw new SerializationException("CRDT type descriptor does not match its containing type.");
    }

    private CrdtElementWire? WriteElement(object? value, CrdtTypeWire type)
    {
        if (value is null)
            return null;

        if (type.Kind == CrdtTypeKind.Generated)
        {
            var serializer = ElementSerializer(type);
            if (!serializer.TryGetTypeManifest(value.GetType(), out var manifest))
                throw new SerializationException($"CRDT element [{value.GetType()}] is not owned by serializer ID [{type.SerializerId}].");
            return new CrdtElementWire(manifest == type.Manifest ? null : manifest, serializer.ToBinary(value));
        }

        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        switch (value)
        {
            case int number: writer.Write(number); break;
            case long number: writer.Write(number); break;
            case ulong number: writer.Write(number); break;
            case string text: writer.Write(text); break;
            case IActorRef actor: writer.Write(Akka.Serialization.Serialization.SerializedActorPath(actor)); break;
            case GCounter counter: new GCounterFormatter().Write(ref writer, counter); break;
            case PNCounter counter: new PNCounterFormatter().Write(ref writer, counter); break;
            case Flag flag: new FlagFormatter().Write(ref writer, flag); break;
            case VersionVector vector: new VersionVectorFormatter().Write(ref writer, vector); break;
            default: throw new SerializationException($"Unsupported CRDT scalar [{type.Kind}].");
        }
        writer.Flush();
        return new CrdtElementWire(null, buffer.WrittenSpan.ToArray());
    }

    private T ReadElement<T>(CrdtElementWire? payload, CrdtTypeWire type, bool allowNull)
    {
        if (payload is null && allowNull && default(T) is null)
            return default!;

        if (payload is not null)
        {
            var bytes = new ReadOnlySequence<byte>(payload.Bytes);
            if (type.Kind == CrdtTypeKind.Generated)
            {
                var serializer = ElementSerializer(type);
                if (serializer.Deserialize(bytes, payload.Manifest ?? type.Manifest!) is T element)
                    return element;
            }
            else if (payload.Manifest is null)
            {
                var reader = new MessagePackReader(bytes);
                object? value = type.Kind switch
                {
                    CrdtTypeKind.Int32 => reader.ReadInt32(),
                    CrdtTypeKind.Int64 => reader.ReadInt64(),
                    CrdtTypeKind.UInt64 => reader.ReadUInt64(),
                    CrdtTypeKind.String => reader.ReadString(),
                    CrdtTypeKind.ActorRef => reader.ReadString() is { } path ? system.Provider.ResolveActorRef(path) : null,
                    CrdtTypeKind.GCounter => new GCounterFormatter().Read(ref reader),
                    CrdtTypeKind.PNCounter => new PNCounterFormatter().Read(ref reader),
                    CrdtTypeKind.Flag => new FlagFormatter().Read(ref reader),
                    CrdtTypeKind.VersionVector => new VersionVectorFormatter().Read(ref reader),
                    _ => throw new SerializationException($"Unsupported CRDT scalar [{type.Kind}].")
                };
                if (value is T scalar && reader.End)
                    return scalar;
            }
        }

        throw new SerializationException($"Decoded CRDT element does not match its descriptor [{type.Manifest ?? type.Kind.ToString()}].");
    }

    private (T[] Values, CrdtElementsWire Wire) EncodeElements<T>(IEnumerable<T> source, CrdtTypeWire type)
    {
        switch (type.Kind)
        {
            case CrdtTypeKind.Int32:
                var ints = ((IEnumerable<int>)(object)source).OrderBy(value => value).ToArray();
                return ((T[])(object)ints, new(type, ints, [], [], [], [], []));
            case CrdtTypeKind.Int64:
                var longs = ((IEnumerable<long>)(object)source).OrderBy(value => value).ToArray();
                return ((T[])(object)longs, new(type, [], longs, [], [], [], []));
            case CrdtTypeKind.UInt64:
                var unsigned = ((IEnumerable<ulong>)(object)source).OrderBy(value => value).ToArray();
                return ((T[])(object)unsigned, new(type, [], [], [], [], [], unsigned));
            case CrdtTypeKind.String:
                var strings = ((IEnumerable<string>)(object)source).OrderBy(value => value, StringComparer.Ordinal).ToArray();
                return ((T[])(object)strings, new(type, [], [], strings, [], [], []));
            case CrdtTypeKind.ActorRef:
                var refs = ((IEnumerable<IActorRef?>)(object)source).OrderBy(
                    actor => actor is null ? null : Akka.Serialization.Serialization.SerializedActorPath(actor), StringComparer.Ordinal).ToArray();
                return ((T[])(object)refs, new(type, [], [], [], refs, [], []));
            default:
                var encoded = source.Select(value => (Value: value, Payload: WriteElement(value, type))).ToArray();
                Array.Sort(encoded, static (left, right) => CompareElements(left.Payload, right.Payload));
                return (encoded.Select(entry => entry.Value).ToArray(),
                    new(type, [], [], [], [], encoded.Select(entry => entry.Payload).ToArray(), []));
        }
    }

    private static int CompareElements(CrdtElementWire? left, CrdtElementWire? right)
    {
        if (left is null) return right is null ? 0 : -1;
        if (right is null) return 1;
        var compare = StringComparer.Ordinal.Compare(left.Manifest, right.Manifest);
        return compare != 0 ? compare : left.Bytes.AsSpan().SequenceCompareTo(right.Bytes);
    }

    private T[] Values<T>(CrdtElementsWire values, CrdtTypeWire type, bool allowNull = false)
    {
        RequireType(values.Type, type);
        if (values.Ints.Length != 0 && type.Kind != CrdtTypeKind.Int32 ||
            values.Longs.Length != 0 && type.Kind != CrdtTypeKind.Int64 ||
            values.ULongs.Length != 0 && type.Kind != CrdtTypeKind.UInt64 ||
            values.Strings.Length != 0 && type.Kind != CrdtTypeKind.String ||
            values.Refs.Length != 0 && type.Kind != CrdtTypeKind.ActorRef ||
            values.Others.Length != 0 && type.Kind is CrdtTypeKind.Int32 or CrdtTypeKind.Int64
                or CrdtTypeKind.UInt64 or CrdtTypeKind.String or CrdtTypeKind.ActorRef)
            throw new SerializationException("CRDT elements are encoded in a field that does not match their descriptor.");

        var elements = type.Kind switch
        {
            CrdtTypeKind.Int32 => (T[])(object)values.Ints,
            CrdtTypeKind.Int64 => (T[])(object)values.Longs,
            CrdtTypeKind.UInt64 => (T[])(object)values.ULongs,
            CrdtTypeKind.String => (T[])(object)values.Strings,
            CrdtTypeKind.ActorRef => (T[])(object)values.Refs,
            _ => values.Others.Select(payload => ReadElement<T>(payload, type, allowNull)).ToArray()
        };
        if (!allowNull && Array.Exists(elements, static element => element is null))
            throw new SerializationException("A CRDT set element or dictionary key cannot be null.");
        return elements;
    }

    // An incoming leaf witness can instantiate GSet<T>, ORSet<T> and its four
    // delta operations, or LWWRegister<T>. The operation is selected by manifest.
    private sealed class SetVisitor(ReplicatedDataMessagePackSerializer codec, CrdtTypeWire type, string operation, object value)
        : ITypeVisitor<object>
    {
        public object Visit<T>() where T : notnull => operation switch
        {
            nameof(WriteGSet) => new CrdtGSetWire(codec.EncodeElements(((GSet<T>)value).Elements, type).Wire),
            nameof(WriteORSet) => codec.WriteORSet((ORSet<T>)value, type),
            nameof(WriteRegister) => codec.WriteRegister((LWWRegister<T>)value, type),
            nameof(ReadGSet) => codec.ReadGSet<T>((CrdtGSetWire)value, type),
            nameof(ReadORSet) => codec.ReadORSet<T>((CrdtORSetWire)value, type),
            nameof(ReadRegister) => codec.ReadRegister<T>((CrdtRegisterWire)value, type),
            nameof(ReadSetAdd) => codec.ReadSetAdd<T>((CrdtORSetWire)value, type),
            nameof(ReadSetRemove) => codec.ReadSetRemove<T>((CrdtORSetWire)value, type),
            nameof(ReadSetFull) => codec.ReadSetFull<T>((CrdtORSetWire)value, type),
            nameof(ReadSetGroup) => codec.ReadSetGroup<T>((CrdtORSetGroupWire)value, type),
            _ => throw new SerializationException($"Unknown set or register operation [{operation}].")
        };
    }

    private object ReadSetKind(string operation, object wire, CrdtTypeWire type)
        => VisitLeaf(type, new SetVisitor(this, type, operation, wire));

    private object WriteSetKind(string operation, object value, Type elementType)
    {
        var type = DescribeLeaf(elementType);
        return VisitLeaf(type, new SetVisitor(this, type, operation, value));
    }

    private CrdtGSetWire WriteGSet(IGSet set) => (CrdtGSetWire)WriteSetKind(nameof(WriteGSet), set, set.SetType);
    private CrdtORSetWire ToORSet(IORSet set) => (CrdtORSetWire)WriteSetKind(nameof(WriteORSet), set, set.SetType);
    private CrdtRegisterWire ToRegister(ILWWRegister register)
        => (CrdtRegisterWire)WriteSetKind(nameof(WriteRegister), register, register.RegisterType);

    private GSet<T> ReadGSet<T>(CrdtGSetWire set, CrdtTypeWire type)
        => new(Values<T>(set.Elements, type, allowNull: true).ToImmutableHashSet());

    private CrdtORSetWire WriteORSet<T>(ORSet<T> set, CrdtTypeWire type) where T : notnull
    {
        var (keys, wire) = EncodeElements(set.ElementsMap.Keys, type);
        return new CrdtORSetWire(wire, set.VersionVector, keys.Select(key => set.ElementsMap[key]).ToArray());
    }

    private ORSet<T> ReadORSet<T>(CrdtORSetWire set, CrdtTypeWire type) where T : notnull
    {
        var keys = Values<T>(set.Elements, type);
        if (keys.Length != set.Dots.Length)
            throw new SerializationException("Replicated-data elements and causal dots must have equal counts.");

        var elements = ImmutableDictionary.CreateBuilder<T, VersionVector>();
        for (var index = 0; index < keys.Length; index++)
        {
            if (elements.ContainsKey(keys[index]))
                throw new SerializationException("A CRDT ORSet cannot contain duplicate elements.");
            elements.Add(keys[index], set.Dots[index]);
        }

        return new ORSet<T>(elements.ToImmutable(), set.Vector);
    }

    private CrdtRegisterWire WriteRegister<T>(LWWRegister<T> register, CrdtTypeWire type)
        => new(type, WriteElement(register.Value, type), register.UpdatedBy, register.Timestamp);

    private LWWRegister<T> ReadRegister<T>(CrdtRegisterWire register, CrdtTypeWire type)
    {
        RequireType(register.Type, type);
        return new LWWRegister<T>(register.UpdatedBy, ReadElement<T>(register.Value, type, allowNull: true), register.Timestamp);
    }

    private ORSet<T>.AddDeltaOperation ReadSetAdd<T>(CrdtORSetWire value, CrdtTypeWire type) where T : notnull
        => new(ReadORSet<T>(value, type));
    private ORSet<T>.RemoveDeltaOperation ReadSetRemove<T>(CrdtORSetWire value, CrdtTypeWire type) where T : notnull
        => new(ReadORSet<T>(value, type));
    private ORSet<T>.FullStateDeltaOperation ReadSetFull<T>(CrdtORSetWire value, CrdtTypeWire type) where T : notnull
        => new(ReadORSet<T>(value, type));

    private CrdtORSetGroupWire ToSetGroup(ORSet.IDeltaGroupOperation group)
    {
        var operations = group.OperationsSerialization.Select(operation => operation switch
        {
            ORSet.IAddDeltaOperation add => new CrdtORSetOperationWire(0, ToORSet(add.UnderlyingSerialization)),
            ORSet.IRemoveDeltaOperation remove => new CrdtORSetOperationWire(1, ToORSet(remove.UnderlyingSerialization)),
            ORSet.IFullStateDeltaOperation full => new CrdtORSetOperationWire(2, ToORSet(full.UnderlyingSerialization)),
            _ => throw new SerializationException("Nested or unknown ORSet delta operation.")
        }).ToArray();
        if (operations.Length == 0)
            throw new SerializationException("An ORSet delta group requires at least one operation.");
        return new CrdtORSetGroupWire(operations[0].State.Elements.Type, operations);
    }

    private ORSet<T>.DeltaGroup ReadSetGroup<T>(CrdtORSetGroupWire group, CrdtTypeWire type) where T : notnull
    {
        RequireType(group.Type, type);
        if (group.Operations.Length == 0)
            throw new SerializationException("An ORSet delta group requires at least one operation.");
        return new ORSet<T>.DeltaGroup(group.Operations.Select<CrdtORSetOperationWire, IReplicatedData>(operation => operation.Operation switch
        {
            0 => ReadSetAdd<T>(operation.State, type),
            1 => ReadSetRemove<T>(operation.State, type),
            2 => ReadSetFull<T>(operation.State, type),
            _ => throw new SerializationException($"Unknown ORSet delta operation [{operation.Operation}].")
        }).ToImmutableArray());
    }
}
