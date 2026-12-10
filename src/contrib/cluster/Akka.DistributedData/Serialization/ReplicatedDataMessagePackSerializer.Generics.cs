// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Concurrent;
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

internal sealed partial class ReplicatedDataMessagePackSerializer
{
    private readonly ConcurrentDictionary<Type, CrdtTypeWire?> _leafTypes = new();
    private readonly ConcurrentDictionary<Type, CrdtTypeWire> _setTypes = new();
    private readonly ConcurrentDictionary<(AkkaSerializer Serializer, Type Type), string?> _valueManifests = new();

    private CrdtTypeWire DescribeSet(object value, Type leafType)
    {
        var type = value.GetType();
        return _setTypes.TryGetValue(type, out var descriptor)
            ? descriptor
            : _setTypes.GetOrAdd(type, DescribeLeaf(leafType));
    }

    private CrdtTypeWire DescribeLeaf(Type type) => _leafTypes.GetOrAdd(type, DescribeLeafUncached)
        ?? throw new SerializationException($"CRDT element type [{type}] requires an unambiguous generated V2 serializer.");

    private static readonly Dictionary<Type, CrdtTypeWire> BuiltInTypes = new()
    {
        [typeof(int)] = new(CrdtTypeKind.Int32),
        [typeof(long)] = new(CrdtTypeKind.Int64),
        [typeof(ulong)] = new(CrdtTypeKind.UInt64),
        [typeof(string)] = new(CrdtTypeKind.String),
        [typeof(IActorRef)] = new(CrdtTypeKind.ActorRef),
        [typeof(GCounter)] = new(CrdtTypeKind.GCounter),
        [typeof(PNCounter)] = new(CrdtTypeKind.PNCounter),
        [typeof(Flag)] = new(CrdtTypeKind.Flag),
        [typeof(VersionVector)] = new(CrdtTypeKind.VersionVector),
        [typeof(bool)] = new(CrdtTypeKind.Boolean),
        [typeof(byte)] = new(CrdtTypeKind.Byte),
        [typeof(sbyte)] = new(CrdtTypeKind.SByte),
        [typeof(short)] = new(CrdtTypeKind.Int16),
        [typeof(ushort)] = new(CrdtTypeKind.UInt16),
        [typeof(uint)] = new(CrdtTypeKind.UInt32),
        [typeof(float)] = new(CrdtTypeKind.Single),
        [typeof(double)] = new(CrdtTypeKind.Double),
        [typeof(decimal)] = new(CrdtTypeKind.Decimal),
        [typeof(char)] = new(CrdtTypeKind.Char),
        [typeof(Guid)] = new(CrdtTypeKind.Guid),
        [typeof(DateTime)] = new(CrdtTypeKind.DateTime),
        [typeof(DateTimeOffset)] = new(CrdtTypeKind.DateTimeOffset),
        [typeof(TimeSpan)] = new(CrdtTypeKind.TimeSpan),
        [typeof(byte[])] = new(CrdtTypeKind.Bytes),
        [typeof(Address)] = new(CrdtTypeKind.Address),
        [typeof(UniqueAddress)] = new(CrdtTypeKind.UniqueAddress),
    };

    private CrdtTypeWire? DescribeLeafUncached(Type type)
    {
        if (BuiltInTypes.TryGetValue(type, out var builtIn))
            return builtIn;

        if (DescribeOwnedType(type, FindBoundGeneratedSerializer(type)) is { } bound)
            return bound;

        CrdtTypeWire? owner = null;
        foreach (var serializer in system.Serialization.RegisteredSerializers.OfType<AkkaSerializer>())
        {
            if (DescribeOwnedType(type, serializer) is not { } candidate)
                continue;
            if (owner is not null)
                return null;
            owner = candidate;
        }
        return owner;
    }

    private AkkaSerializer? FindBoundGeneratedSerializer(Type type)
    {
        try
        {
            return system.Serialization.FindSerializerV2ForType(type) as AkkaSerializer;
        }
        catch (SerializationException)
        {
            // A declared base or interface can be a generated type witness without a binding.
            return null;
        }
    }

    private static CrdtTypeWire? DescribeOwnedType(Type type, AkkaSerializer? serializer)
    {
        if (serializer is null || !serializer.TryGetTypeManifest(type, out var manifest))
            return null;

        return serializer.TryVisitType(manifest, GeneratedElementTypeVisitor.Instance, out var visitedType) && visitedType == type
            ? new(CrdtTypeKind.Generated, serializer.Identifier, manifest) { DeclaredType = type, Serializer = serializer }
            : null;
    }

    private static SerializationException UnsupportedElementType(Type type)
        => new($"Unsupported CRDT element type [{type}].");

    private AkkaSerializer ElementSerializer(CrdtTypeWire type)
    {
        var serializer = system.Serialization.TryGetSerializerById(type.SerializerId);
        if (serializer is null)
            throw new SerializationException($"Unknown CRDT element serializer ID [{type.SerializerId}].");
        return serializer as AkkaSerializer
            ?? throw new SerializationException($"CRDT element serializer ID [{type.SerializerId}] has no generated V2 type witnesses.");
    }

    private CrdtTypeWire ResolveElementSerializer(CrdtTypeWire type)
    {
        if (type.Kind != CrdtTypeKind.Generated || type.Serializer is not null)
            return type;

        var serializer = ElementSerializer(type);
        if (!serializer.TryVisitType(type.Manifest!, GeneratedElementTypeVisitor.Instance, out _))
            throw new SerializationException($"Unknown CRDT element manifest [{type.Manifest}] for serializer ID [{type.SerializerId}].");
        return type with { Serializer = serializer };
    }

    private CrdtTypeWire ResolveDescriptorSerializers(CrdtTypeWire type)
    {
        var resolved = ResolveElementSerializer(type);
        var element = type.Element is { } child ? ResolveDescriptorSerializers(child) : null;
        var key = type.Key is { } nestedKey ? ResolveElementSerializer(nestedKey) : null;
        return ReferenceEquals(type.Element, element) && ReferenceEquals(type.Key, key)
            ? resolved
            : resolved with { Element = element, Key = key };
    }

    // Only these built-in types and the exact compile-time types in an installed
    // generated serializer's dispatch switch can reach a DData visitor.
    private TResult VisitLeaf<TResult>(CrdtTypeWire type, ITypeVisitor<TResult> visitor)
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
            case CrdtTypeKind.Boolean: return visitor.Visit<bool>();
            case CrdtTypeKind.Byte: return visitor.Visit<byte>();
            case CrdtTypeKind.SByte: return visitor.Visit<sbyte>();
            case CrdtTypeKind.Int16: return visitor.Visit<short>();
            case CrdtTypeKind.UInt16: return visitor.Visit<ushort>();
            case CrdtTypeKind.UInt32: return visitor.Visit<uint>();
            case CrdtTypeKind.Single: return visitor.Visit<float>();
            case CrdtTypeKind.Double: return visitor.Visit<double>();
            case CrdtTypeKind.Decimal: return visitor.Visit<decimal>();
            case CrdtTypeKind.Char: return visitor.Visit<char>();
            case CrdtTypeKind.Guid: return visitor.Visit<Guid>();
            case CrdtTypeKind.DateTime: return visitor.Visit<DateTime>();
            case CrdtTypeKind.DateTimeOffset: return visitor.Visit<DateTimeOffset>();
            case CrdtTypeKind.TimeSpan: return visitor.Visit<TimeSpan>();
            case CrdtTypeKind.Bytes: return visitor.Visit<byte[]>();
            case CrdtTypeKind.Address: return visitor.Visit<Address>();
            case CrdtTypeKind.UniqueAddress: return visitor.Visit<UniqueAddress>();
            case CrdtTypeKind.Generated:
                if (ResolveElementSerializer(type).Serializer!.TryVisitType(type.Manifest!, visitor, out var result))
                    return result;
                throw new SerializationException($"Unknown CRDT element manifest [{type.Manifest}] for serializer ID [{type.SerializerId}].");
            default:
                throw new SerializationException($"CRDT element descriptor must be a leaf. Found [{type.Kind}].");
        }
    }

    private sealed class GeneratedElementTypeVisitor : ITypeVisitor<Type>
    {
        internal static readonly GeneratedElementTypeVisitor Instance = new();

        public Type Visit<T>() where T : notnull
        {
            // The default value tests structs. Array covariance tests classes and interfaces.
            if (default(T) is IReplicatedData || Array.Empty<T>() is IReplicatedData[])
                throw UnsupportedElementType(typeof(T));

            return typeof(T);
        }
    }

    private static void RequireType(CrdtTypeWire actual, CrdtTypeWire expected)
    {
        if (actual != expected)
            throw new SerializationException("CRDT type descriptor does not match its containing type.");
    }

    private CrdtElementWire WriteElement(object? value, CrdtTypeWire type, ElementBuffer buffer)
    {
        if (value is null || type.Kind != CrdtTypeKind.Generated)
            return new CrdtElementWire.Scalar(value);

        var serializer = type.Serializer!;
        var runtimeType = value.GetType();
        if (value is IReplicatedData)
            throw UnsupportedElementType(runtimeType);
        if (runtimeType == type.DeclaredType && type.Manifest![0] != '\0')
            return buffer.Add(serializer, null, value);

        var manifest = _valueManifests.GetOrAdd((serializer, runtimeType), static key =>
        {
            if (key.Serializer.TryGetTypeManifest(key.Type, out var token) && token.Length > 0)
            {
                if (token[0] != '\0')
                    return token;
                if (token.StartsWith("\0m", StringComparison.Ordinal))
                    return token.Substring(2);
            }

            return null;
        }) ?? throw new SerializationException($"CRDT element [{runtimeType}] is not owned by serializer ID [{serializer.Identifier}].");
        return buffer.Add(serializer, manifest, value);
    }

    private T ReadElement<T>(CrdtElementWire? payload, CrdtTypeWire type, bool allowNull)
    {
        if (payload is CrdtElementWire.Encoded encoded)
        {
            var reader = new MessagePackReader(encoded.Bytes);
            if (!reader.TryReadNil())
            {
                object? value;
                if (type.Kind == CrdtTypeKind.Generated)
                    value = ReadGeneratedElement(ref reader, type);
                else
                    value = CrdtElementFormatter.ReadScalar(ref reader, type.Kind, system);

                if (value is T element && reader.End)
                    return element;
            }
            else if (allowNull && default(T) is null)
                return default!;
        }
        else if (payload is null && allowNull && default(T) is null)
            return default!;

        throw new SerializationException($"Decoded CRDT element does not match its descriptor [{type.Manifest ?? type.Kind.ToString()}].");
    }

    private object ReadGeneratedElement(ref MessagePackReader reader, CrdtTypeWire type)
    {
        var count = reader.ReadArrayHeader();
        var manifest = count == 2 ? reader.ReadString() : type.Manifest;
        if (count is < 1 or > 2 || manifest is null)
            throw new SerializationException("Invalid inline CRDT element.");
        var value = (type.Serializer ?? ElementSerializer(type)).Deserialize(reader.ReadRaw(), manifest);
        if (value is IReplicatedData)
            throw UnsupportedElementType(value.GetType());
        return value;
    }

    private (T[] Values, CrdtElementsWire Wire) EncodeElements<T>(IEnumerable<T> source, CrdtTypeWire type, ElementBuffer buffer)
    {
        T[] ordered;
        switch (type.Kind)
        {
            case CrdtTypeKind.Int32:
                ordered = (T[])(object)((IEnumerable<int>)(object)source).OrderBy(value => value).ToArray();
                break;
            case CrdtTypeKind.Int64:
                ordered = (T[])(object)((IEnumerable<long>)(object)source).OrderBy(value => value).ToArray();
                break;
            case CrdtTypeKind.UInt64:
                ordered = (T[])(object)((IEnumerable<ulong>)(object)source).OrderBy(value => value).ToArray();
                break;
            case CrdtTypeKind.String:
                ordered = (T[])(object)((IEnumerable<string>)(object)source).OrderBy(value => value, StringComparer.Ordinal).ToArray();
                break;
            case CrdtTypeKind.ActorRef:
                var actors = ((IEnumerable<IActorRef?>)(object)source).Select(actor =>
                    (Actor: actor, Path: actor is null ? null : Akka.Serialization.Serialization.SerializedActorPath(actor)))
                    .OrderBy(entry => entry.Path, StringComparer.Ordinal).ToArray();
                return ((T[])(object)actors.Select(entry => entry.Actor).ToArray(),
                    new(type, [], actors.Select(entry => entry.Path).ToArray()));
            default:
                var sorted = source.Select(value => (Value: value, Encoded: buffer.Add(WriteElement(value, type, buffer)))).ToArray();
                Array.Sort(sorted, static (left, right) => left.Encoded.Bytes.SequenceCompareTo(right.Encoded.Bytes));
                for (var index = 1; index < sorted.Length; index++)
                {
                    if (sorted[index - 1].Encoded.Bytes.SequenceEqual(sorted[index].Encoded.Bytes))
                        throw new SerializationException("Distinct CRDT elements have the same encoding.");
                }

                return (sorted.Select(entry => entry.Value).ToArray(),
                    new(type, sorted.Select(entry => (CrdtElementWire)entry.Encoded).ToArray()));
        }

        return (ordered, new(type, [], ordered));
    }

    // Generated elements and other elements that need canonical ordering share one pooled buffer.
    // Deferred slices refer to offsets, so growing that buffer leaves prior entries valid.
    // Reading a slice after its lease ends is undefined.
    internal sealed class ElementBuffer
    {
        private const int MaxRetainedCapacity = 16 * 1024;
        private static readonly CrdtElementFormatter Formatter = new();
        [ThreadStatic] private static ElementBuffer? _cached;

        private PooledPayloadWriter? _payload;
        private NestedSetCompression? _nestedSets;
        private bool _leased;
        private ulong _leaseVersion;

        private ElementBuffer()
        {
        }

        internal static Lease Rent()
        {
            // A generated serializer can re-enter DData while this document still owns its slices.
            var buffer = _cached ?? new ElementBuffer();
            _cached = null;
            buffer._leased = true;
            return new Lease(buffer, ++buffer._leaseVersion);
        }

        internal readonly struct Lease(ElementBuffer buffer, ulong version) : IDisposable
        {
            internal ElementBuffer Buffer => buffer;

            public void Dispose() => buffer?.Dispose(version);
        }

        internal NestedSetCompression NestedSets => _nestedSets ??= new NestedSetCompression();

        internal CrdtElementWire.Buffered Add(CrdtElementWire element)
        {
            if (element is CrdtElementWire.Buffered buffered)
                return buffered;

            var payload = _payload ??= new PooledPayloadWriter();
            var start = payload.WrittenCount;
            var writer = new MessagePackWriter(payload);
            Formatter.Write(ref writer, element);
            writer.Flush();
            return new CrdtElementWire.Buffered(payload, start, payload.WrittenCount - start);
        }

        internal CrdtElementWire.Buffered Add(SerializerV2 serializer, string? manifest, object value)
        {
            var payload = _payload ??= new PooledPayloadWriter();
            var start = payload.WrittenCount;
            int payloadStart;
            if (manifest is null)
            {
                payload.GetSpan(1)[0] = MessagePackCode.MinFixArray | 1;
                payload.Advance(1);
                payloadStart = start + 1;
            }
            else
            {
                var writer = new MessagePackWriter(payload);
                writer.WriteArrayHeader(2);
                writer.Write(manifest);
                writer.Flush();
                payloadStart = payload.WrittenCount;
            }

            var reported = serializer.Serialize(value, payload);
            var end = payload.WrittenCount;
            if (reported != end - payloadStart)
                throw new SerializationException($"Serializer [{serializer.GetType()}] reported [{reported}] bytes but wrote [{end - payloadStart}] bytes.");

            return new CrdtElementWire.Buffered(payload, start, end - start);
        }

        private void Dispose(ulong version)
        {
            if (!_leased || version != _leaseVersion)
                return;

            _leased = false;
            _nestedSets?.Dispose();
            _nestedSets = null;

            // A nested document may already have returned a buffer to this thread.
            if (_cached is not null)
            {
                _payload?.Dispose();
                return;
            }

            if (_payload is { } payload)
            {
                payload.Reset();
                if (payload.GetSpan().Length > MaxRetainedCapacity)
                {
                    payload.Dispose();
                    _payload = null;
                }
            }

            _cached = this;
        }
    }

    private T[] Values<T>(CrdtElementsWire values, CrdtTypeWire type, bool allowNull = false)
    {
        RequireType(values.Type, type);
        if (values.PrimitiveValues is T[] primitiveValues)
            return primitiveValues;

        var elements = new T[values.Elements.Length];
        for (var index = 0; index < elements.Length; index++)
            elements[index] = ReadElement<T>(values.Elements[index], type, allowNull);
        return elements;
    }

    // An incoming leaf witness can instantiate GSet<T>, ORSet<T> and its four
    // delta operations, or LWWRegister<T>. The operation is selected by manifest.
    private sealed class SetVisitor(ReplicatedDataMessagePackSerializer codec, CrdtTypeWire type, string operation, object value, ElementBuffer? buffer = null)
        : ITypeVisitor<object>
    {
        public object Visit<T>() where T : notnull => operation switch
        {
            nameof(WriteGSet) => new CrdtGSetWire(codec.EncodeElements(((GSet<T>)value).Elements, type, buffer!).Wire),
            nameof(WriteORSet) => codec.WriteORSet((ORSet<T>)value, type, buffer!),
            nameof(WriteRegister) => codec.WriteRegister((LWWRegister<T>)value, type, buffer!),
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
    {
        var resolved = ResolveElementSerializer(type);
        return VisitLeaf(resolved, new SetVisitor(this, resolved, operation, wire));
    }

    private object WriteSetKind(string operation, object value, Type elementType, ElementBuffer buffer)
    {
        var type = DescribeSet(value, elementType);
        return VisitLeaf(type, new SetVisitor(this, type, operation, value, buffer));
    }

    private CrdtGSetWire WriteGSet(IGSet set, ElementBuffer buffer) => (CrdtGSetWire)WriteSetKind(nameof(WriteGSet), set, set.SetType, buffer);
    internal CrdtORSetWire ToORSet(IORSet set, ElementBuffer buffer) => (CrdtORSetWire)WriteSetKind(nameof(WriteORSet), set, set.SetType, buffer);
    private CrdtRegisterWire ToRegister(ILWWRegister register, ElementBuffer buffer)
        => (CrdtRegisterWire)WriteSetKind(nameof(WriteRegister), register, register.RegisterType, buffer);

    private GSet<T> ReadGSet<T>(CrdtGSetWire set, CrdtTypeWire type)
        => new(Values<T>(set.Elements, type, allowNull: true).ToImmutableHashSet());

    private CrdtORSetWire WriteORSet<T>(ORSet<T> set, CrdtTypeWire type, ElementBuffer buffer) where T : notnull
    {
        var (keys, wire) = EncodeElements(set.ElementsMap.Keys, type, buffer);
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

    private CrdtRegisterWire WriteRegister<T>(LWWRegister<T> register, CrdtTypeWire type, ElementBuffer buffer)
        => new(type, WriteElement(register.Value, type, buffer), register.UpdatedBy, register.Timestamp);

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

    private CrdtORSetGroupWire ToSetGroup(ORSet.IDeltaGroupOperation group, ElementBuffer buffer)
    {
        var operations = group.OperationsSerialization.Select(operation => operation switch
        {
            ORSet.IAddDeltaOperation add => new CrdtORSetOperationWire(0, ToORSet(add.UnderlyingSerialization, buffer)),
            ORSet.IRemoveDeltaOperation remove => new CrdtORSetOperationWire(1, ToORSet(remove.UnderlyingSerialization, buffer)),
            ORSet.IFullStateDeltaOperation full => new CrdtORSetOperationWire(2, ToORSet(full.UnderlyingSerialization, buffer)),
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
