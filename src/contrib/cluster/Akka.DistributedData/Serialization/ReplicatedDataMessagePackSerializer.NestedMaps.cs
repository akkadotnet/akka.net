// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Linq;
using System.Runtime.Serialization;
using Akka.Serialization.V2;

namespace Akka.DistributedData.Serialization;

internal sealed partial class ReplicatedDataMessagePackSerializer
{
    private static bool IsNestedMap(CrdtTypeKind kind)
        => kind is >= CrdtTypeKind.ORDictionary and <= CrdtTypeKind.ORMultiValueDictionary;

    private CrdtTypeWire? DescribeNestedMap(Type type)
    {
        var matcher = new NestedMapMatcher(this, type);
        return MatchLeaf(matcher) ? matcher.Descriptor : null;
    }

    private bool MatchDictionaryValue(IReplicatedDataTypeVisitor<bool> matcher)
        => matcher.Visit<GCounter>() || matcher.Visit<PNCounter>() || matcher.Visit<Flag>() || matcher.Visit<VersionVector>()
            || MatchLeaf(new SetValueMatcher(matcher))
            || system.Serialization.RegisteredSerializers.OfType<IReplicatedDataTypeWitness>()
                .Any(serializer => serializer.MatchesReplicatedDataType(matcher));

    private sealed class SetValueMatcher(IReplicatedDataTypeVisitor<bool> matcher) : ITypeVisitor<bool>
    {
        public bool Visit<T>() where T : notnull
            => matcher.Visit<ORSet<T>>() || matcher.Visit<GSet<T>>() || matcher.Visit<LWWRegister<T>>();
    }

    // These matchers recover the type arguments even for empty values and standalone
    // dictionary keys. Only one nested map level can be matched underneath the root.
    private sealed class NestedMapMatcher(ReplicatedDataMessagePackSerializer codec, Type type) : ITypeVisitor<bool>
    {
        internal CrdtTypeWire? Descriptor { get; private set; }

        public bool Visit<TKey>() where TKey : notnull
        {
            if (type == typeof(PNCounterDictionary<TKey>))
            {
                Descriptor = new(CrdtTypeKind.PNCounterDictionary, Element: new(CrdtTypeKind.PNCounter),
                    Key: codec.DescribeLeaf(typeof(TKey)));
                return true;
            }

            var wrapper = new NestedMapWrapperMatcher<TKey>(type);
            if (codec.MatchLeaf(wrapper))
            {
                Descriptor = new(wrapper.Kind, Element: new(wrapper.ElementKind, Element: codec.DescribeLeaf(wrapper.Element!)),
                    Key: codec.DescribeLeaf(typeof(TKey)));
                return true;
            }

            var value = new NestedMapValueMatcher<TKey>(type);
            if (!codec.MatchDictionaryValue(value))
                return false;

            var valueType = codec.DescribeSimpleMapValue(value.ValueType!);
            if (valueType is null)
                return false;

            Descriptor = new(CrdtTypeKind.ORDictionary, Element: valueType, Key: codec.DescribeLeaf(typeof(TKey)));
            return true;
        }
    }

    private sealed class NestedMapWrapperMatcher<TKey>(Type type) : ITypeVisitor<bool> where TKey : notnull
    {
        internal CrdtTypeKind Kind { get; private set; }
        internal CrdtTypeKind ElementKind { get; private set; }
        internal Type? Element { get; private set; }

        public bool Visit<T>() where T : notnull
        {
            if (type == typeof(LWWDictionary<TKey, T>))
                (Kind, ElementKind) = (CrdtTypeKind.LWWDictionary, CrdtTypeKind.LWWRegister);
            else if (type == typeof(ORMultiValueDictionary<TKey, T>))
                (Kind, ElementKind) = (CrdtTypeKind.ORMultiValueDictionary, CrdtTypeKind.ORSet);
            else
                return false;

            Element = typeof(T);
            return true;
        }
    }

    private sealed class NestedMapValueMatcher<TKey>(Type type) : IReplicatedDataTypeVisitor<bool> where TKey : notnull
    {
        internal Type? ValueType { get; private set; }

        public bool Visit<TValue>() where TValue : IReplicatedData<TValue>
        {
            if (type != typeof(ORDictionary<TKey, TValue>))
                return false;
            ValueType = typeof(TValue);
            return true;
        }
    }

    private interface INestedMapFactory
    {
        object Apply<TKey>(ReplicatedDataMessagePackSerializer codec, object message,
            CrdtTypeWire key, CrdtTypeWire value, ElementBuffer? buffer) where TKey : notnull;
    }

    private sealed class NestedMapFactory<TValue> : INestedMapFactory where TValue : class, IReplicatedData<TValue>
    {
        internal static readonly NestedMapFactory<TValue> Instance = new();

        public object Apply<TKey>(ReplicatedDataMessagePackSerializer codec, object message,
            CrdtTypeWire key, CrdtTypeWire value, ElementBuffer? buffer) where TKey : notnull
            => codec.Dictionary<TKey, TValue>(message, key, value, buffer);
    }

    // Resolve the nested map type independently of the outer key. Every factory
    // closes a reference type, so Native AOT can share the outer dictionary code.
    private readonly record struct NestedMapWitness(INestedMapFactory Factory);

    private sealed class NestedMapKeyVisitor(ReplicatedDataMessagePackSerializer codec, CrdtTypeWire value)
        : ITypeVisitor<NestedMapWitness>
    {
        public NestedMapWitness Visit<TKey>() where TKey : notnull => (value.Kind, value.Element!.Kind) switch
        {
            (CrdtTypeKind.ORDictionary, _) =>
                codec.VisitDictionaryValue(value.Element, new NestedMapValueVisitor<TKey>()),
            (CrdtTypeKind.PNCounterDictionary, CrdtTypeKind.PNCounter) =>
                new(NestedMapFactory<PNCounterDictionary<TKey>>.Instance),
            (CrdtTypeKind.LWWDictionary, CrdtTypeKind.LWWRegister) or (CrdtTypeKind.ORMultiValueDictionary, CrdtTypeKind.ORSet) =>
                codec.VisitLeaf(value.Element.Element!, new NestedMapWrapperVisitor<TKey>(value.Kind)),
            _ => throw new SerializationException("Invalid nested CRDT dictionary value descriptor.")
        };
    }

    private sealed class NestedMapValueVisitor<TKey> : IReplicatedDataTypeVisitor<NestedMapWitness> where TKey : notnull
    {
        public NestedMapWitness Visit<TValue>() where TValue : IReplicatedData<TValue>
            => new(NestedMapFactory<ORDictionary<TKey, TValue>>.Instance);
    }

    private sealed class NestedMapWrapperVisitor<TKey>(CrdtTypeKind kind)
        : ITypeVisitor<NestedMapWitness> where TKey : notnull
    {
        public NestedMapWitness Visit<T>() where T : notnull => kind switch
        {
            CrdtTypeKind.LWWDictionary => new(NestedMapFactory<LWWDictionary<TKey, T>>.Instance),
            CrdtTypeKind.ORMultiValueDictionary => new(NestedMapFactory<ORMultiValueDictionary<TKey, T>>.Instance),
            _ => throw new SerializationException("Invalid nested CRDT dictionary wrapper.")
        };
    }

    // Check inner descriptors before reconstructing any nested state or delta. A
    // payload cannot introduce a deeper map by declaring a different value type.
    private static void RequireNestedMapType(object wire, CrdtTypeWire type)
    {
        var (key, value) = wire switch
        {
            CrdtDictionaryWire map => (map.KeySet.Elements.Type, map.ValueType),
            CrdtLWWDictionaryWire map => (map.KeySet.Elements.Type, map.ValueType),
            CrdtPNDictionaryWire map => (map.KeySet.Elements.Type, new CrdtTypeWire(CrdtTypeKind.PNCounter)),
            CrdtMultiDictionaryWire map => (map.KeySet.Elements.Type, map.ValueType),
            CrdtDictionaryPutWire delta => Types(delta.Operations),
            CrdtDictionaryRemoveWire delta => Types(delta.Operations),
            CrdtDictionaryRemoveKeyWire delta => Types(delta.Operations),
            CrdtDictionaryUpdateWire delta => Types(delta.Operations),
            CrdtDictionaryGroupWire delta => Types(delta.Operations),
            CrdtLWWDictionaryDeltaWire delta => Types(delta.Operations),
            CrdtPNDictionaryDeltaWire delta => Types(delta.Operations),
            CrdtMultiDictionaryDeltaWire delta => Types(delta.Operations),
            _ => throw new SerializationException("Invalid nested CRDT dictionary value.")
        };
        RequireType(key, type.Key!);
        RequireType(value, type.Element!);

        static (CrdtTypeWire, CrdtTypeWire) Types(CrdtMapOperationsWire operations)
            => (operations.KeyType, operations.ValueType);
    }
}
