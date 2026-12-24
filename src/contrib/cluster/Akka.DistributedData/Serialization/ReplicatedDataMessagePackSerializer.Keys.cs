// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Runtime.Serialization;
using Akka.Serialization.V2;

namespace Akka.DistributedData.Serialization;

internal sealed partial class ReplicatedDataMessagePackSerializer
{
    private object ToKey(IKey key) => key switch
    {
        GCounterKey => new CrdtCounterKeyWire(key.Id),
        PNCounterKey => new CrdtPNCounterKeyWire(key.Id),
        FlagKey => new CrdtFlagKeyWire(key.Id),
        IGSetKey typed => new CrdtGSetKeyWire(key.Id, DescribeSet(key, typed.SetType)),
        IORSetKey typed => new CrdtORSetKeyWire(key.Id, DescribeSet(key, typed.SetType)),
        ILWWRegisterKey typed => new CrdtRegisterKeyWire(key.Id, DescribeSet(key, typed.RegisterType)),
        IPNCounterDictionaryKey typed => new CrdtPNDictionaryKeyWire(key.Id, DescribeSet(key, typed.KeyType)),
        IORDictionaryKey typed => WriteMapKey(MapKind.Dictionary, key, typed.KeyType, typed.ValueType),
        ILWWDictionaryKey typed => WriteMapKey(MapKind.Lww, key, typed.KeyType, typed.ValueType),
        IORMultiValueDictionaryKey typed => WriteMapKey(MapKind.Multi, key, typed.KeyType, typed.ValueType),
        _ => throw new SerializationException($"Unsupported replicated-data key [{key.GetType()}].")
    };

    private object WriteMapKey(MapKind kind, IKey key, Type keyType, Type valueType)
    {
        var descriptor = DescribeMap(kind, key, keyType, valueType);
        return kind switch
        {
            MapKind.Dictionary => new CrdtDictionaryKeyWire(key.Id, descriptor.Key, descriptor.Value),
            MapKind.Lww => new CrdtLWWDictionaryKeyWire(key.Id, descriptor.Key, descriptor.Value),
            MapKind.Multi => new CrdtMultiDictionaryKeyWire(key.Id, descriptor.Key, descriptor.Value),
            _ => throw new SerializationException("Unsupported CRDT dictionary key.")
        };
    }

    private object FromKey(object key) => key switch
    {
        CrdtGSetKeyWire typed => VisitLeaf(typed.Type, new KeyVisitor("b", typed.Id)),
        CrdtORSetKeyWire typed => VisitLeaf(typed.Type, new KeyVisitor("c", typed.Id)),
        CrdtRegisterKeyWire typed => VisitLeaf(typed.Type, new KeyVisitor("e", typed.Id)),
        CrdtPNDictionaryKeyWire typed => VisitLeaf(typed.Type, new KeyVisitor("j", typed.Id)),
        CrdtDictionaryKeyWire typed => VisitMapValue(MapKind.Dictionary, typed, typed.KeyType, typed.ValueType),
        CrdtLWWDictionaryKeyWire typed => VisitMapValue(MapKind.Lww, typed, typed.KeyType, typed.ValueType),
        CrdtMultiDictionaryKeyWire typed => VisitMapValue(MapKind.Multi, typed, typed.KeyType, typed.ValueType),
        _ => throw new SerializationException($"Unsupported replicated-data wire message [{key.GetType()}].")
    };

    // A leaf witness can also instantiate these four key types.
    private sealed class KeyVisitor(string kind, string id) : ITypeVisitor<object>
    {
        public object Visit<T>() where T : notnull => kind switch
        {
            "b" => new GSetKey<T>(id),
            "c" => new ORSetKey<T>(id),
            "e" => new LWWRegisterKey<T>(id),
            "j" => new PNCounterDictionaryKey<T>(id),
            _ => throw new SerializationException("Unknown replicated-data key kind.")
        };
    }
}
