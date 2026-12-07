// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Serialization.V2;
using MessagePack;

namespace Akka.DistributedData.Serialization;

internal sealed partial class ReplicatedDataMessagePackSerializer
{
    private enum MapKind { Dictionary, Lww, Pn, Multi }

    private readonly ConcurrentDictionary<Type, (CrdtTypeWire Key, CrdtTypeWire Value)> _mapTypes = new();

    private (CrdtTypeWire Key, CrdtTypeWire Value) DescribeMap(MapKind kind, object value, Type keyType, Type? valueType)
    {
        var type = value.GetType();
        if (_mapTypes.TryGetValue(type, out var descriptor))
            return descriptor;

        var key = DescribeLeaf(keyType);
        CrdtTypeWire element = kind switch
        {
            MapKind.Pn => new(CrdtTypeKind.PNCounter),
            MapKind.Lww => new(CrdtTypeKind.LWWRegister, Element: DescribeLeaf(valueType!)),
            MapKind.Multi => new(CrdtTypeKind.ORSet, Element: DescribeLeaf(valueType!)),
            _ => DescribeMapValue(valueType!)
        };
        return _mapTypes.GetOrAdd(type, (key, element));
    }

    private CrdtTypeWire DescribeMapValue(Type type)
    {
        if (type == typeof(GCounter)) return new(CrdtTypeKind.GCounter);
        if (type == typeof(PNCounter)) return new(CrdtTypeKind.PNCounter);
        if (type == typeof(Flag)) return new(CrdtTypeKind.Flag);
        if (type == typeof(VersionVector)) return new(CrdtTypeKind.VersionVector);

        // Match against compiled closed shapes even for empty maps and keys. Type identity
        // checks here avoid examining the runtime structure of a closed generic type.
        var matcher = new MapValueMatcher(type);
        if (matcher.Visit<int>() || matcher.Visit<long>() || matcher.Visit<ulong>() || matcher.Visit<string>()
            || matcher.Visit<IActorRef>() || matcher.Visit<GCounter>() || matcher.Visit<PNCounter>()
            || matcher.Visit<Flag>() || matcher.Visit<VersionVector>()
            || system.Serialization.RegisteredSerializers.OfType<AkkaSerializer>()
                .Any(serializer => serializer.TryMatchTypeManifest(matcher, out _)))
            return new(matcher.Kind, Element: DescribeLeaf(matcher.ElementType!));

        throw new SerializationException($"Unsupported CRDT dictionary value type [{type}].");
    }

    private sealed class MapValueMatcher(Type type) : ITypeVisitor<bool>
    {
        public Type? ElementType { get; private set; }
        public CrdtTypeKind Kind { get; private set; }

        public bool Visit<T>() where T : notnull
        {
            if (type == typeof(ORSet<T>))
                Kind = CrdtTypeKind.ORSet;
            else if (type == typeof(GSet<T>))
                Kind = CrdtTypeKind.GSet;
            else if (type == typeof(LWWRegister<T>))
                Kind = CrdtTypeKind.LWWRegister;
            else
                return false;

            ElementType = typeof(T);
            return true;
        }
    }

    private object WriteMap(MapKind kind, object message, Type key, Type? value, ElementBuffer? buffer = null)
    {
        var descriptor = DescribeMap(kind, message, key, value);
        return VisitMapValue(kind, message, descriptor.Key, descriptor.Value, buffer);
    }

    private object VisitMapValue(MapKind kind, object message, CrdtTypeWire keyType, CrdtTypeWire valueType, ElementBuffer? buffer = null)
    {
        var valid = kind switch
        {
            MapKind.Lww => valueType.Kind == CrdtTypeKind.LWWRegister,
            MapKind.Pn => valueType.Kind == CrdtTypeKind.PNCounter,
            MapKind.Multi => valueType.Kind == CrdtTypeKind.ORSet,
            _ => valueType.Kind is CrdtTypeKind.ORSet or CrdtTypeKind.GSet or CrdtTypeKind.LWWRegister
                or CrdtTypeKind.GCounter or CrdtTypeKind.PNCounter or CrdtTypeKind.Flag or CrdtTypeKind.VersionVector
        };
        if (!valid)
            throw new SerializationException($"Invalid CRDT value descriptor [{valueType.Kind}] for dictionary [{kind}].");

        return VisitLeaf(keyType, new MapKeyVisitor(this, kind, message, keyType, valueType, buffer));
    }

    // A map can close ORDictionary<TKey,TValue>, its key, and Put, Remove, RemoveKey,
    // Update and Group deltas. TKey is a leaf. TValue is GCounter, PNCounter, Flag,
    // VersionVector, ORSet<T>, GSet<T> or LWWRegister<T>, with T also a leaf.
    // Wrapper manifests can additionally close PNCounterDictionary<TKey>,
    // LWWDictionary<TKey,T>, and ORMultiValueDictionary<TKey,T>, their keys, and
    // their delta wrappers, with the same underlying map types. Map values never
    // trigger a nested map or an arbitrary generated serializer's CRDT constructor.
    private sealed class MapKeyVisitor(ReplicatedDataMessagePackSerializer codec, MapKind kind, object message,
        CrdtTypeWire keyType, CrdtTypeWire valueType, ElementBuffer? buffer) : ITypeVisitor<object>
    {
        public object Visit<TKey>() where TKey : notnull => valueType.Kind switch
        {
            CrdtTypeKind.GCounter => codec.Dictionary<TKey, GCounter>(message, keyType, valueType, buffer),
            CrdtTypeKind.PNCounter when kind == MapKind.Pn => codec.PnDictionary<TKey>(message, keyType, valueType, buffer),
            CrdtTypeKind.PNCounter => codec.Dictionary<TKey, PNCounter>(message, keyType, valueType, buffer),
            CrdtTypeKind.Flag => codec.Dictionary<TKey, Flag>(message, keyType, valueType, buffer),
            CrdtTypeKind.VersionVector => codec.Dictionary<TKey, VersionVector>(message, keyType, valueType, buffer),
            _ => codec.VisitLeaf(valueType.Element!, new MapElementVisitor<TKey>(codec, kind, message, keyType, valueType, buffer))
        };
    }

    private sealed class MapElementVisitor<TKey>(ReplicatedDataMessagePackSerializer codec, MapKind kind, object message,
        CrdtTypeWire keyType, CrdtTypeWire valueType, ElementBuffer? buffer) : ITypeVisitor<object> where TKey : notnull
    {
        public object Visit<T>() where T : notnull => (kind, valueType.Kind) switch
        {
            (MapKind.Lww, _) => codec.LwwDictionary<TKey, T>(message, keyType, valueType, buffer),
            (MapKind.Multi, _) => codec.MultiDictionary<TKey, T>(message, keyType, valueType, buffer),
            (_, CrdtTypeKind.ORSet) => codec.Dictionary<TKey, ORSet<T>>(message, keyType, valueType, buffer),
            (_, CrdtTypeKind.GSet) => codec.Dictionary<TKey, GSet<T>>(message, keyType, valueType, buffer),
            (_, CrdtTypeKind.LWWRegister) => codec.Dictionary<TKey, LWWRegister<T>>(message, keyType, valueType, buffer),
            _ => throw new SerializationException("Invalid CRDT dictionary value descriptor.")
        };
    }

    private object Dictionary<TKey, TValue>(object message, CrdtTypeWire keyType, CrdtTypeWire valueType, ElementBuffer? buffer)
        where TKey : notnull where TValue : IReplicatedData<TValue>
    {
        switch (message)
        {
            case ORDictionary<TKey, TValue> map:
                var (keys, entries) = EncodeElements(map.ValueMap.Keys, keyType, buffer!);
                // For dictionaries with many observed sets, nested compression keeps the outer
                // compressor's window focused on compact values and the shared key prefixes.
                var compressSets = valueType.Kind == CrdtTypeKind.ORSet && keys.Length >= 32;
                return new CrdtDictionaryWire(WriteORSet(map.KeySet, keyType, buffer!), entries, valueType,
                    keys.Select(key => WriteMapValue(map.ValueMap[key], valueType, false, buffer!, compressSets)).ToArray());
            case CrdtDictionaryWire map:
                return new ORDictionary<TKey, TValue>(ReadORSet<TKey>(map.KeySet, keyType),
                    Pairs<TKey, TValue, CrdtElementWire>(map.EntryKeys, keyType, map.Values,
                        value => ReadMapState<TValue>(value, valueType)));
            case CrdtDictionaryKeyWire key:
                return new ORDictionaryKey<TKey, TValue>(key.Id);
            case MapDeltaRead delta:
                return ReadMapDelta<TKey, TValue>(delta, keyType, valueType);
            case ORDictionary<TKey, TValue>.IDeltaOperation delta:
                return WriteMapOperations(delta, keyType, valueType, buffer!);
            default:
                throw new SerializationException("CRDT dictionary does not match its type descriptor.");
        }
    }

    private object LwwDictionary<TKey, T>(object message, CrdtTypeWire keyType, CrdtTypeWire valueType, ElementBuffer? buffer) where TKey : notnull
    {
        switch (message)
        {
            case LWWDictionary<TKey, T> dictionary:
                var underlying = dictionary.Underlying;
                var (keys, entries) = EncodeElements(underlying.ValueMap.Keys, keyType, buffer!);
                return new CrdtLWWDictionaryWire(WriteORSet(underlying.KeySet, keyType, buffer!), entries, valueType,
                    keys.Select(key => WriteRegister(underlying.ValueMap[key], valueType.Element!)).ToArray());
            case CrdtLWWDictionaryWire map:
                return new LWWDictionary<TKey, T>(new ORDictionary<TKey, LWWRegister<T>>(ReadORSet<TKey>(map.KeySet, keyType),
                    Pairs<TKey, LWWRegister<T>, CrdtRegisterWire>(map.EntryKeys, keyType, map.Values,
                        item => ReadRegister<T>(item, valueType.Element!))));
            case CrdtLWWDictionaryKeyWire key:
                return new LWWDictionaryKey<TKey, T>(key.Id);
            case MapDeltaRead delta:
                return new LWWDictionary<TKey, T>.LWWDictionaryDelta(ReadMapDelta<TKey, LWWRegister<T>>(delta, keyType, valueType));
            default:
                throw new SerializationException("LWWDictionary does not match its type descriptor.");
        }
    }

    private object PnDictionary<TKey>(object message, CrdtTypeWire keyType, CrdtTypeWire valueType, ElementBuffer? buffer) where TKey : notnull
    {
        switch (message)
        {
            case PNCounterDictionary<TKey> dictionary:
                var underlying = dictionary.Underlying;
                var (keys, entries) = EncodeElements(underlying.ValueMap.Keys, keyType, buffer!);
                return new CrdtPNDictionaryWire(WriteORSet(underlying.KeySet, keyType, buffer!), entries,
                    keys.Select(key => underlying.ValueMap[key]).ToArray());
            case CrdtPNDictionaryWire map:
                return new PNCounterDictionary<TKey>(new ORDictionary<TKey, PNCounter>(ReadORSet<TKey>(map.KeySet, keyType),
                    Pairs<TKey, PNCounter, PNCounter>(map.EntryKeys, keyType, map.Values, static item => item)));
            case MapDeltaRead delta:
                return new PNCounterDictionary<TKey>.PNCounterDictionaryDelta(ReadMapDelta<TKey, PNCounter>(delta, keyType, valueType));
            default:
                throw new SerializationException("PNCounterDictionary does not match its type descriptor.");
        }
    }

    private object MultiDictionary<TKey, T>(object message, CrdtTypeWire keyType, CrdtTypeWire valueType, ElementBuffer? buffer)
        where TKey : notnull where T : notnull
    {
        switch (message)
        {
            case ORMultiValueDictionary<TKey, T> dictionary:
                var underlying = dictionary.Underlying;
                var (keys, entries) = EncodeElements(underlying.ValueMap.Keys, keyType, buffer!);
                return new CrdtMultiDictionaryWire(WriteORSet(underlying.KeySet, keyType, buffer!), entries, valueType,
                    keys.Select(key => WriteORSet(underlying.ValueMap[key], valueType.Element!, buffer!)).ToArray(), dictionary.DeltaValues);
            case CrdtMultiDictionaryWire map:
                return new ORMultiValueDictionary<TKey, T>(new ORDictionary<TKey, ORSet<T>>(ReadORSet<TKey>(map.KeySet, keyType),
                    Pairs<TKey, ORSet<T>, CrdtORSetWire>(map.EntryKeys, keyType, map.Values,
                        item => ReadORSet<T>(item, valueType.Element!))), map.WithValueDeltas);
            case CrdtMultiDictionaryKeyWire key:
                return new ORMultiValueDictionaryKey<TKey, T>(key.Id);
            case MapDeltaRead delta:
                return new ORMultiValueDictionary<TKey, T>.ORMultiValueDictionaryDelta(
                    ReadMapDelta<TKey, ORSet<T>>(delta, keyType, valueType), delta.WithValueDeltas);
            default:
                throw new SerializationException("ORMultiValueDictionary does not match its type descriptor.");
        }
    }

    private ImmutableDictionary<TKey, TValue> Pairs<TKey, TValue, TWire>(CrdtElementsWire entries, CrdtTypeWire keyType,
        TWire[] values, Func<TWire, TValue> read) where TKey : notnull
    {
        var keys = Values<TKey>(entries, keyType);
        if (keys.Length != values.Length)
            throw new SerializationException("Replicated-data entry keys and values must have equal counts.");

        var builder = ImmutableDictionary.CreateBuilder<TKey, TValue>();
        for (var index = 0; index < keys.Length; index++)
        {
            if (values[index] is null || builder.ContainsKey(keys[index]))
                throw new SerializationException("A CRDT dictionary cannot contain null values or duplicate keys.");
            builder.Add(keys[index], read(values[index]));
        }

        return builder.ToImmutable();
    }

    private CrdtElementWire WriteMapValue(IReplicatedData value, CrdtTypeWire type, bool allowDelta, ElementBuffer buffer, bool compressSet = false)
    {
        var manifest = Manifest(value);
        RequireMapValueManifest(type, manifest, allowDelta);
        var wire = ToWire(value, buffer);
        return compressSet && wire is CrdtORSetWire set
            ? new CrdtElementWire.DeflatedSet(_codec, set, buffer.NestedSets)
            : new CrdtElementWire.Inline(_codec, manifest, wire);
    }

    private IReplicatedData ReadMapValue(CrdtElementWire value, CrdtTypeWire type, bool allowDelta)
    {
        var reader = new MessagePackReader(((CrdtElementWire.Encoded)value).Bytes);
        if (reader.NextMessagePackType == MessagePackType.Binary)
        {
            if (allowDelta || type.Kind != CrdtTypeKind.ORSet || reader.ReadBytes() is not { } compressed)
                throw new SerializationException("Only full ORSet dictionary values can use nested compression.");

            return DDataMessagePackCompression.DeserializeDeflate(_codec, compressed, "C", wire => ReadMapValue(wire, type));
        }

        if (reader.ReadArrayHeader() != 2)
            throw new SerializationException("Invalid inline CRDT dictionary value.");
        var manifest = reader.ReadString();
        RequireMapValueManifest(type, manifest, allowDelta);
        var inline = _codec.Deserialize(reader.ReadRaw(), manifest!);
        if (!reader.End)
            throw new SerializationException("Unexpected data after inline CRDT dictionary value.");
        return ReadMapValue(inline, type);
    }

    private IReplicatedData ReadMapValue(object wire, CrdtTypeWire type)
    {
        switch (wire)
        {
            case CrdtGSetWire set: RequireType(set.Elements.Type, type.Element!); break;
            case CrdtORSetWire set: RequireType(set.Elements.Type, type.Element!); break;
            case CrdtRegisterWire register: RequireType(register.Type, type.Element!); break;
            case CrdtORSetAddWire add: RequireType(add.State.Elements.Type, type.Element!); break;
            case CrdtORSetRemoveWire remove: RequireType(remove.State.Elements.Type, type.Element!); break;
            case CrdtORSetFullWire full: RequireType(full.State.Elements.Type, type.Element!); break;
            case CrdtORSetGroupWire group: RequireType(group.Type, type.Element!); break;
        }

        return (IReplicatedData)FromWire(wire);
    }

    private TValue ReadMapState<TValue>(CrdtElementWire value, CrdtTypeWire type)
        => ReadMapValue(value, type, false) is TValue result
            ? result
            : throw new SerializationException("Decoded CRDT dictionary value does not match its descriptor.");

    private static void RequireMapValueManifest(CrdtTypeWire type, string? manifest, bool allowDelta)
    {
        var valid = type.Kind switch
        {
            CrdtTypeKind.Flag => manifest == "D",
            CrdtTypeKind.GCounter => manifest == "F",
            CrdtTypeKind.PNCounter => manifest == "G",
            CrdtTypeKind.VersionVector => manifest == "L",
            CrdtTypeKind.GSet => manifest == "B",
            CrdtTypeKind.LWWRegister => manifest == "E",
            CrdtTypeKind.ORSet => manifest == "C" || allowDelta && manifest is "Ca" or "Cr" or "Cf" or "Cg",
            _ => false
        };
        if (!valid)
            throw new SerializationException($"CRDT dictionary value manifest [{manifest}] is invalid for [{type.Kind}].");
    }

    private CrdtMapOperationsWire ToMapOperations(ORDictionary.IDeltaOperation operation, ElementBuffer buffer)
        => (CrdtMapOperationsWire)WriteMap(MapKind.Dictionary, operation, operation.KeyType, operation.ValueType, buffer);

    private CrdtMapOperationsWire WriteMapOperations<TKey, TValue>(ORDictionary<TKey, TValue>.IDeltaOperation operation,
        CrdtTypeWire keyType, CrdtTypeWire valueType, ElementBuffer buffer) where TKey : notnull where TValue : IReplicatedData<TValue>
    {
        var operations = operation is ORDictionary<TKey, TValue>.DeltaGroup group ? group.Operations : [operation];
        if (operations.Length == 0)
            throw new SerializationException("A dictionary delta group requires at least one operation.");
        return new CrdtMapOperationsWire(keyType, valueType, operations.Select(Entry).ToArray(),
            operation is ORDictionary<TKey, TValue>.DeltaGroup);

        CrdtMapOperationWire Entry(ORDictionary<TKey, TValue>.IDeltaOperation op) => op switch
        {
            ORDictionary<TKey, TValue>.PutDeltaOperation put => new(0, Underlying(put.Underlying),
                EncodeElements(new[] { put.Key }, keyType, buffer).Wire, [WriteMapValue(put.Value, valueType, false, buffer)]),
            ORDictionary<TKey, TValue>.RemoveDeltaOperation remove => new(1, Underlying(remove.Underlying),
                EncodeElements(Array.Empty<TKey>(), keyType, buffer).Wire, []),
            ORDictionary<TKey, TValue>.RemoveKeyDeltaOperation remove => new(2, Underlying(remove.Underlying),
                EncodeElements(new[] { remove.Key }, keyType, buffer).Wire, []),
            ORDictionary<TKey, TValue>.UpdateDeltaOperation update => Update(update),
            _ => throw new SerializationException($"Unknown dictionary delta [{op.GetType()}].")
        };

        CrdtORSetWire Underlying(ORSet<TKey>.IDeltaOperation op)
            => WriteORSet((ORSet<TKey>)((ORSet.IDeltaOperation)op).UnderlyingSerialization, keyType, buffer);

        CrdtMapOperationWire Update(ORDictionary<TKey, TValue>.UpdateDeltaOperation update)
        {
            var (keys, wire) = EncodeElements(update.Values.Keys, keyType, buffer);
            return new CrdtMapOperationWire(3, Underlying(update.Underlying), wire,
                keys.Select(key => WriteMapValue(update.Values[key], valueType, true, buffer)).ToArray());
        }
    }

    private sealed record MapDeltaRead(CrdtMapOperationsWire Wire, int? Operation, bool WithValueDeltas);

    private object ReadMapOperations(CrdtMapOperationsWire operations, int? operation, MapKind kind = MapKind.Dictionary,
        bool withValueDeltas = false)
        => VisitMapValue(kind, new MapDeltaRead(operations, operation, withValueDeltas), operations.KeyType, operations.ValueType);

    private ORDictionary<TKey, TValue>.IDeltaOperation ReadMapDelta<TKey, TValue>(MapDeltaRead delta,
        CrdtTypeWire keyType, CrdtTypeWire valueType) where TKey : notnull where TValue : IReplicatedData<TValue>
    {
        var (wire, operation, _) = delta;
        if (wire.Entries.Length == 0 ||
            operation.HasValue && wire.IsGroup != (operation == 4) ||
            !wire.IsGroup && (wire.Entries.Length != 1 || operation.HasValue && wire.Entries[0].Operation != operation))
            throw new SerializationException("The dictionary delta operation does not match its manifest.");

        return wire.IsGroup
            ? new ORDictionary<TKey, TValue>.DeltaGroup(wire.Entries.Select(ReadEntry).ToArray())
            : ReadEntry(wire.Entries[0]);

        ORDictionary<TKey, TValue>.IDeltaOperation ReadEntry(CrdtMapOperationWire entry)
        {
            var state = ReadORSet<TKey>(entry.Underlying, keyType);
            if (entry.Operation == 3)
                return new ORDictionary<TKey, TValue>.UpdateDeltaOperation(new ORSet<TKey>.AddDeltaOperation(state),
                    Pairs<TKey, IReplicatedData, CrdtElementWire>(entry.Keys, keyType, entry.Values,
                        item => ReadMapValue(item, valueType, true)));

            var keys = Values<TKey>(entry.Keys, keyType);
            return entry.Operation switch
            {
                0 when keys.Length == 1 && entry.Values.Length == 1 =>
                    new ORDictionary<TKey, TValue>.PutDeltaOperation(new ORSet<TKey>.AddDeltaOperation(state), keys[0],
                        ReadMapState<TValue>(entry.Values[0], valueType)),
                1 when keys.Length == 0 && entry.Values.Length == 0 =>
                    new ORDictionary<TKey, TValue>.RemoveDeltaOperation(new ORSet<TKey>.RemoveDeltaOperation(state)),
                2 when keys.Length == 1 && entry.Values.Length == 0 =>
                    new ORDictionary<TKey, TValue>.RemoveKeyDeltaOperation(new ORSet<TKey>.RemoveDeltaOperation(state), keys[0]),
                _ => throw new SerializationException($"Invalid dictionary delta operation [{entry.Operation}] or entry count.")
            };
        }
    }
}
