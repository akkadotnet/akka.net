// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Serialization;
using Akka.Util;

namespace Akka.DistributedData.Serialization;

internal sealed partial class ReplicatedDataMessagePackSerializer
{
    private readonly ConcurrentDictionary<(string Operation, Type First, Type? Second), Func<object, object>> _genericFactories = new();
    private readonly ConcurrentDictionary<string, Type> _resolvedTypes = new(StringComparer.Ordinal);

    // Always test the switch before consulting a warm cache. Cached delegates are still dynamic
    // factories and must not become a way around the native boundary after bootstrapping.
    private object Dynamic(string operation, object value, Type first, Type? second = null)
    {
        if (AkkaFeatures.IsDynamicTypeLoadingSupported)
            return InvokeDynamic(operation, value, first, second);
        throw DynamicError();
    }

    [RequiresDynamicCode("Arbitrary closed CRDT shapes require runtime generic instantiation.")]
    [RequiresUnreferencedCode("Arbitrary CRDT generic factories and payload types require reflection metadata.")]
    private object InvokeDynamic(string operation, object value, Type first, Type? second)
        => _genericFactories.GetOrAdd((operation, first, second), key =>
        {
            var method = typeof(ReplicatedDataMessagePackSerializer).GetMethod(key.Operation, BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new SerializationException($"Missing CRDT factory [{key.Operation}].");
            var closed = method.MakeGenericMethod(key.Second is null ? [key.First] : [key.First, key.Second]);
            return (Func<object, object>)closed.CreateDelegate(typeof(Func<object, object>), this);
        })(value);

    private static SerializationException DynamicError() => new(
        "This generic replicated-data shape requires Akka.DynamicTypeLoading. No static native factory is available for it.");

    private static CrdtTypeWire Describe(Type type)
    {
        if (type == typeof(int)) return new CrdtTypeWire(CrdtTypeKind.Int32, null);
        if (type == typeof(long)) return new CrdtTypeWire(CrdtTypeKind.Int64, null);
        if (type == typeof(string)) return new CrdtTypeWire(CrdtTypeKind.String, null);
        if (type == typeof(IActorRef)) return new CrdtTypeWire(CrdtTypeKind.ActorRef, null);
        if (AkkaFeatures.IsDynamicTypeLoadingSupported)
            return new CrdtTypeWire(CrdtTypeKind.Other, type.TypeQualifiedName());
        throw DynamicError();
    }

    private Type Resolve(CrdtTypeWire type) => type.Kind switch
    {
        CrdtTypeKind.Int32 => typeof(int), CrdtTypeKind.Int64 => typeof(long), CrdtTypeKind.String => typeof(string), CrdtTypeKind.ActorRef => typeof(IActorRef),
        CrdtTypeKind.Other => ResolveOther(type.Name),
        _ => throw new SerializationException($"Unknown replicated-data type kind [{type.Kind}].")
    };

    private Type ResolveOther(string? name)
    {
        if (AkkaFeatures.IsDynamicTypeLoadingSupported)
            return ResolveDynamicType(name);
        throw DynamicError();
    }

    [RequiresUnreferencedCode("Arbitrary CRDT payload types require reflection metadata.")]
    private Type ResolveDynamicType(string? name)
    {
        if (string.IsNullOrEmpty(name))
            throw new SerializationException("A replicated-data type name is required.");
        // Retain the legacy Sharding state alias without a dependency back to Sharding.
        if (name == "Akka.Cluster.Sharding.PersistentShardCoordinator+State, Akka.Cluster.Sharding")
            name = "Akka.Cluster.Sharding.ShardCoordinator+CoordinatorState, Akka.Cluster.Sharding";
        return _resolvedTypes.GetOrAdd(name, value => Type.GetType(value)
            ?? throw new SerializationException($"Cannot resolve replicated-data type [{value}]."));
    }

    private T[] Ordered<T>(IEnumerable<T> source)
    {
        if (typeof(T) == typeof(int)) return (T[])(object)((IEnumerable<int>)(object)source).OrderBy(value => value).ToArray();
        if (typeof(T) == typeof(long)) return (T[])(object)((IEnumerable<long>)(object)source).OrderBy(value => value).ToArray();
        if (typeof(T) == typeof(string)) return (T[])(object)((IEnumerable<string>)(object)source).OrderBy(value => value, StringComparer.Ordinal).ToArray();
        if (typeof(T) == typeof(IActorRef)) return (T[])(object)((IEnumerable<IActorRef>)(object)source)
            .OrderBy(Akka.Serialization.Serialization.SerializedActorPath, StringComparer.Ordinal).ToArray();
        throw new InvalidOperationException("Custom payloads are ordered by the encoded element representation.");
    }

    private CrdtOpaqueValue? Capture(object? value)
    {
        if (value is null)
            return null;
        var serializer = system.Serialization.FindSerializerFor(value);
        return new CrdtOpaqueValue(serializer.Identifier,
            Akka.Serialization.Serialization.ManifestFor(serializer, value), serializer.ToBinary(value));
    }

    private object? Restore(CrdtOpaqueValue? payload)
    {
        return payload is null ? null : system.Serialization.Deserialize(payload.Bytes, payload.SerializerId, payload.Manifest);
    }

    private static int ComparePayload(CrdtOpaqueValue? left, CrdtOpaqueValue? right)
    {
        if (left is null)
            return right is null ? 0 : -1;
        if (right is null)
            return 1;
        var compare = left.SerializerId.CompareTo(right.SerializerId);
        if (compare != 0)
            return compare;
        compare = StringComparer.Ordinal.Compare(left.Manifest, right.Manifest);
        return compare != 0 ? compare : left.Bytes.AsSpan().SequenceCompareTo(right.Bytes);
    }

    private (T[] Values, CrdtElementsWire Wire) EncodeElements<T>(IEnumerable<T> values)
    {
        var type = Describe(typeof(T));
        if (type.Kind == CrdtTypeKind.Other)
        {
            // Use the bytes actually written for sorting and emission. A custom serializer is
            // called once per key, and its own id and manifest remain part of the value.
            var encoded = values.Select(value => (Value: value, Payload: Capture(value))).ToArray();
            Array.Sort(encoded, static (left, right) => ComparePayload(left.Payload, right.Payload));
            return (encoded.Select(entry => entry.Value).ToArray(),
                new CrdtElementsWire(type, [], [], [], [], encoded.Select(entry => entry.Payload).ToArray()));
        }

        var ordered = Ordered(values);
        return (ordered, type.Kind switch
        {
            CrdtTypeKind.Int32 => new CrdtElementsWire(type, (int[])(object)ordered, [], [], [], []),
            CrdtTypeKind.Int64 => new CrdtElementsWire(type, [], (long[])(object)ordered, [], [], []),
            CrdtTypeKind.String => new CrdtElementsWire(type, [], [], (string[])(object)ordered, [], []),
            CrdtTypeKind.ActorRef => new CrdtElementsWire(type, [], [], [], (IActorRef?[])(object)ordered, []),
            _ => throw new SerializationException($"Unknown replicated-data type kind [{type.Kind}].")
        });
    }

    private CrdtElementsWire Elements<T>(IEnumerable<T> values) => EncodeElements(values).Wire;

    private T[] Values<T>(CrdtElementsWire values)
    {
        if (Resolve(values.Type) != typeof(T))
            throw new SerializationException("Replicated-data element type does not match its containing type.");
        return values.Type.Kind switch
        {
            CrdtTypeKind.Int32 => (T[])(object)values.Ints,
            CrdtTypeKind.Int64 => (T[])(object)values.Longs,
            CrdtTypeKind.String => (T[])(object)values.Strings,
            CrdtTypeKind.ActorRef => (T[])(object)values.Refs.Select(Reference).ToArray(),
            _ => values.Others.Select(value => (T)Restore(value)!).ToArray()
        };
    }

    private object WriteGSet<T>(object value) => new CrdtGSetWire(Elements(((GSet<T>)value).Elements));
    private object ReadGSet<T>(object value) => new GSet<T>(Values<T>(((CrdtGSetWire)value).Elements).ToImmutableHashSet());

    private object WriteORSet<T>(object value) where T : notnull
    {
        var set = (ORSet<T>)value;
        var (keys, wire) = EncodeElements(set.ElementsMap.Keys);
        return new CrdtORSetWire(wire, set.VersionVector, keys.Select(key => set.ElementsMap[key]).ToArray());
    }

    private object ReadORSet<T>(object value) where T : notnull
    {
        var set = (CrdtORSetWire)value;
        var keys = Values<T>(set.Elements);
        if (keys.Length != set.Dots.Length)
            throw new SerializationException("Replicated-data elements and causal dots must have equal counts.");
        return new ORSet<T>(keys.Select((key, index) => (key, vector: set.Dots[index]))
            .ToImmutableDictionary(entry => entry.key, entry => entry.vector), set.Vector);
    }

    private object WriteRegister<T>(object value)
    {
        var register = (LWWRegister<T>)value;
        return new CrdtRegisterWire(Describe(typeof(T)), Capture(register.Value), register.UpdatedBy, register.Timestamp);
    }
    private object ReadRegister<T>(object value)
    {
        var register = (CrdtRegisterWire)value;
        return new LWWRegister<T>(register.UpdatedBy, (T)Restore(register.Value)!, register.Timestamp);
    }

    private object ReadSetAdd<T>(object value) where T : notnull => new ORSet<T>.AddDeltaOperation((ORSet<T>)ReadORSet<T>(value));
    private object ReadSetRemove<T>(object value) where T : notnull => new ORSet<T>.RemoveDeltaOperation((ORSet<T>)ReadORSet<T>(value));
    private object ReadSetFull<T>(object value) where T : notnull => new ORSet<T>.FullStateDeltaOperation((ORSet<T>)ReadORSet<T>(value));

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
    private object ReadSetGroup<T>(object value) where T : notnull
    {
        var group = (CrdtORSetGroupWire)value;
        return new ORSet<T>.DeltaGroup(group.Operations.Select(operation => operation.Operation switch
        {
            0 => (IReplicatedData)ReadSetAdd<T>(operation.State),
            1 => (IReplicatedData)ReadSetRemove<T>(operation.State),
            2 => (IReplicatedData)ReadSetFull<T>(operation.State),
            _ => throw new SerializationException($"Unknown ORSet delta operation [{operation.Operation}].")
        }).ToImmutableArray());
    }
}
