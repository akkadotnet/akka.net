// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.DistributedData.Internal;
using Akka.Serialization;
using Akka.Util;

namespace Akka.DistributedData.Serialization;

/// <summary>
/// Generated MessagePack CRDT protocol at id 51. Primitive closed forms have static factories;
/// other generic shapes require dynamic loading. Canonical legacy protobuf remains a separate path.
/// </summary>
internal sealed partial class ReplicatedDataMessagePackSerializer : SerializerV2
{
    internal const int SerializerIdentifier = 51;
    private readonly ReplicatedDataMessagePackCodec _codec;

    public ReplicatedDataMessagePackSerializer(ExtendedActorSystem system) : base(system)
    {
        _codec = new ReplicatedDataMessagePackCodec(system);
    }

    public override int Identifier => SerializerIdentifier;

    public override string Manifest(object obj) => obj switch
    {
        DeletedData => "A",
        IGSet => "B",
        IORSet => "C",
        Flag => "D",
        ILWWRegister => "E",
        GCounter => "F",
        PNCounter => "G",
        IORDictionary => "H",
        ILWWDictionary => "I",
        IPNCounterDictionary => "J",
        IORMultiValueDictionary => "K",
        VersionVector => "L",
        IGSetKey => "b",
        IORSetKey => "c",
        FlagKey => "d",
        ILWWRegisterKey => "e",
        GCounterKey => "f",
        PNCounterKey => "g",
        IORDictionaryKey => "h",
        ILWWDictionaryKey => "i",
        IPNCounterDictionaryKey => "j",
        IORMultiValueDictionaryKey => "k",
        ORSet.IAddDeltaOperation => "Ca",
        ORSet.IRemoveDeltaOperation => "Cr",
        ORSet.IFullStateDeltaOperation => "Cf",
        ORSet.IDeltaGroupOperation => "Cg",
        ORDictionary.IPutDeltaOp => "Ha",
        ORDictionary.IRemoveDeltaOp => "Hr",
        ORDictionary.IRemoveKeyDeltaOp => "Hk",
        ORDictionary.IUpdateDeltaOp => "Hu",
        ORDictionary.IDeltaGroupOp => "Hg",
        ILWWDictionaryDeltaOperation => "Ig",
        IPNCounterDictionaryDeltaOperation => "Jo",
        IORMultiValueDictionaryDeltaOperation => "Ko",
        _ => throw new ArgumentException($"Unsupported replicated data [{obj.GetType()}].", nameof(obj))
    };

    public override int SizeHint(object obj) => obj is DeletedData or Flag or GCounter or PNCounter or VersionVector
        ? _codec.SizeHint(obj)
        : UnknownSize;

    public override int Serialize(object obj, IBufferWriter<byte> writer)
        => Akka.Serialization.Serialization.CurrentTransportInformation is not null
            ? Write(obj, writer)
            : Akka.Serialization.Serialization.WithTransport(system, (Serializer: this, Value: obj, Writer: writer),
                static state => state.Serializer.Write(state.Value, state.Writer));

    private int Write(object obj, IBufferWriter<byte> writer)
    {
        var wire = ToWire(obj);
        return wire is CrdtORSetWire or CrdtDictionaryWire or CrdtLWWDictionaryWire or CrdtPNDictionaryWire or CrdtMultiDictionaryWire
            ? DDataMessagePackCompression.Serialize(_codec, wire, writer)
            : _codec.Serialize(wire, writer);
    }

    public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest)
    {
        if (!AkkaFeatures.IsDynamicTypeLoadingSupported && DynamicManifest(manifest))
            throw DynamicError();
        var wire = Compressed(manifest)
            ? DDataMessagePackCompression.Deserialize(_codec, bytes, manifest)
            : _codec.Deserialize(bytes, manifest);
        return FromWire(wire);
    }

    private static bool Compressed(string manifest) => manifest is "C" or "H" or "I" or "J" or "K";

    private static bool DynamicManifest(string manifest)
        => manifest is "H" or "I" or "J" or "K" or "Ha" or "Hr" or "Hk" or "Hu" or "Hg" or "Ig" or "Jo" or "Ko" or "h" or "i" or "k";

    private object ToWire(object obj) => obj switch
    {
        DeletedData or Flag or GCounter or PNCounter or VersionVector => obj,
        IGSet set => ToGSet(set),
        IORSet set => ToORSet(set),
        ILWWRegister register => ToRegister(register),
        IORDictionary map => Dynamic(nameof(WriteDictionary), map, map.KeyType, map.ValueType),
        ILWWDictionary map => Dynamic(nameof(WriteLWWDictionary), map, map.KeyType, map.ValueType),
        IPNCounterDictionary map => Dynamic(nameof(WritePNDictionary), map, map.KeyType),
        IORMultiValueDictionary map => Dynamic(nameof(WriteMultiDictionary), map, map.KeyType, map.ValueType),
        ORSet.IAddDeltaOperation op => new CrdtORSetAddWire(ToORSet(op.UnderlyingSerialization)),
        ORSet.IRemoveDeltaOperation op => new CrdtORSetRemoveWire(ToORSet(op.UnderlyingSerialization)),
        ORSet.IFullStateDeltaOperation op => new CrdtORSetFullWire(ToORSet(op.UnderlyingSerialization)),
        ORSet.IDeltaGroupOperation group => ToSetGroup(group),
        ORDictionary.IPutDeltaOp op => new CrdtDictionaryPutWire(ToMapOperations(op)),
        ORDictionary.IRemoveDeltaOp op => new CrdtDictionaryRemoveWire(ToMapOperations(op)),
        ORDictionary.IRemoveKeyDeltaOp op => new CrdtDictionaryRemoveKeyWire(ToMapOperations(op)),
        ORDictionary.IUpdateDeltaOp op => new CrdtDictionaryUpdateWire(ToMapOperations(op)),
        ORDictionary.IDeltaGroupOp op => new CrdtDictionaryGroupWire(ToMapOperations(op)),
        ILWWDictionaryDeltaOperation op => new CrdtLWWDictionaryDeltaWire(ToMapOperations(op.Underlying)),
        IPNCounterDictionaryDeltaOperation op => new CrdtPNDictionaryDeltaWire(ToMapOperations(op.Underlying)),
        IORMultiValueDictionaryDeltaOperation op => new CrdtMultiDictionaryDeltaWire(ToMapOperations(op.Underlying), op.WithValueDeltas),
        IKey key => ToKey(key),
        _ => throw new ArgumentException($"Unsupported replicated data [{obj.GetType()}].", nameof(obj))
    };

    private object FromWire(object obj) => obj switch
    {
        DeletedData or Flag or GCounter or PNCounter or VersionVector => obj,
        CrdtGSetWire set => ReadSetKind(nameof(ReadGSet), set, set.Elements.Type),
        CrdtORSetWire set => ReadSetKind(nameof(ReadORSet), set, set.Elements.Type),
        CrdtRegisterWire register => ReadSetKind(nameof(ReadRegister), register, register.Type),
        CrdtORSetAddWire op => ReadSetKind(nameof(ReadSetAdd), op.State, op.State.Elements.Type),
        CrdtORSetRemoveWire op => ReadSetKind(nameof(ReadSetRemove), op.State, op.State.Elements.Type),
        CrdtORSetFullWire op => ReadSetKind(nameof(ReadSetFull), op.State, op.State.Elements.Type),
        CrdtORSetGroupWire group => ReadSetKind(nameof(ReadSetGroup), group, group.Type),
        CrdtDictionaryWire map => Dynamic(nameof(ReadDictionary), map, Resolve(map.KeySet.Elements.Type), Resolve(map.ValueType)),
        CrdtLWWDictionaryWire map => Dynamic(nameof(ReadLWWDictionary), map, Resolve(map.KeySet.Elements.Type), Resolve(map.ValueType)),
        CrdtPNDictionaryWire map => Dynamic(nameof(ReadPNDictionary), map, Resolve(map.KeySet.Elements.Type)),
        CrdtMultiDictionaryWire map => Dynamic(nameof(ReadMultiDictionary), map, Resolve(map.KeySet.Elements.Type), Resolve(map.ValueType)),
        CrdtDictionaryPutWire op => ReadMapOperations(op.Operations, 0),
        CrdtDictionaryRemoveWire op => ReadMapOperations(op.Operations, 1),
        CrdtDictionaryRemoveKeyWire op => ReadMapOperations(op.Operations, 2),
        CrdtDictionaryUpdateWire op => ReadMapOperations(op.Operations, 3),
        CrdtDictionaryGroupWire op => ReadMapOperations(op.Operations, 4),
        CrdtLWWDictionaryDeltaWire op => ReadMapWrapper(op.Operations, "lww", false),
        CrdtPNDictionaryDeltaWire op => ReadMapWrapper(op.Operations, "pn", false),
        CrdtMultiDictionaryDeltaWire op => ReadMapWrapper(op.Operations, "multi", op.WithValueDeltas),
        CrdtCounterKeyWire key => new GCounterKey(key.Id),
        CrdtPNCounterKeyWire key => new PNCounterKey(key.Id),
        CrdtFlagKeyWire key => new FlagKey(key.Id),
        _ => FromKey(obj)
    };

    private CrdtGSetWire ToGSet(IGSet set) => (CrdtGSetWire)(set switch
    {
        GSet<int> => WriteGSet<int>(set), GSet<long> => WriteGSet<long>(set),
        GSet<string> => WriteGSet<string>(set), GSet<IActorRef> => WriteGSet<IActorRef>(set),
        _ => Dynamic(nameof(WriteGSet), set, set.SetType)
    });

    private CrdtORSetWire ToORSet(IORSet set) => (CrdtORSetWire)(set switch
    {
        ORSet<int> => WriteORSet<int>(set), ORSet<long> => WriteORSet<long>(set),
        ORSet<string> => WriteORSet<string>(set), ORSet<IActorRef> => WriteORSet<IActorRef>(set),
        _ => Dynamic(nameof(WriteORSet), set, set.SetType)
    });

    private CrdtRegisterWire ToRegister(ILWWRegister register) => (CrdtRegisterWire)(register switch
    {
        LWWRegister<int> => WriteRegister<int>(register), LWWRegister<long> => WriteRegister<long>(register),
        LWWRegister<string> => WriteRegister<string>(register), LWWRegister<IActorRef> => WriteRegister<IActorRef>(register),
        _ => Dynamic(nameof(WriteRegister), register, register.RegisterType)
    });

    private object ReadSetKind(string operation, object wire, CrdtTypeWire type) => type.Kind switch
    {
        CrdtTypeKind.Int32 => ReadSet<int>(operation, wire),
        CrdtTypeKind.Int64 => ReadSet<long>(operation, wire),
        CrdtTypeKind.String => ReadSet<string>(operation, wire),
        CrdtTypeKind.ActorRef => ReadSet<IActorRef>(operation, wire),
        _ => Dynamic(operation, wire, Resolve(type))
    };

    private object ReadSet<T>(string operation, object wire) where T : notnull => operation switch
    {
        nameof(ReadGSet) => ReadGSet<T>(wire),
        nameof(ReadORSet) => ReadORSet<T>(wire),
        nameof(ReadRegister) => ReadRegister<T>(wire),
        nameof(ReadSetAdd) => ReadSetAdd<T>(wire),
        nameof(ReadSetRemove) => ReadSetRemove<T>(wire),
        nameof(ReadSetFull) => ReadSetFull<T>(wire),
        nameof(ReadSetGroup) => ReadSetGroup<T>(wire),
        _ => throw new SerializationException($"Unknown set operation [{operation}].")
    };

    private IActorRef Reference(IActorRef? value) => value ?? system.Provider.ResolveActorRef(string.Empty);
}
