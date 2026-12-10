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
using MessagePack;

namespace Akka.DistributedData.Serialization;

/// <summary>
/// MessagePack CRDT protocol at id 51. Generic arguments come from built-in
/// tokens or the compiled type witnesses of installed V2 serializers.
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

    internal ReplicatedDataMessagePackCodec Codec => _codec;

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
        if (obj is DeletedData or Flag or GCounter or PNCounter or VersionVector)
            return _codec.Serialize(obj, writer);

        using var lease = ElementBuffer.Rent();
        var wire = ToWire(obj, lease.Buffer);
        return wire is CrdtORSetWire or CrdtDictionaryWire or CrdtLWWDictionaryWire or CrdtPNDictionaryWire or CrdtMultiDictionaryWire
            ? DDataMessagePackCompression.Serialize(_codec, wire, writer)
            : _codec.Serialize(wire, writer);
    }

    public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest)
    {
        using var scope = DDataMessagePackCompression.BeginRead();
        try
        {
            return Compressed(manifest)
                ? DDataMessagePackCompression.Deserialize(_codec, bytes, manifest, FromWire)
                : ReadInlineState(bytes, manifest);
        }
        catch (Exception error) when (DDataMessagePackReadErrors.ShouldWrap(error))
        {
            throw new SerializationException($"Invalid replicated-data payload for manifest [{manifest}].", error);
        }
    }

    internal void WriteInlineState(ref MessagePackWriter writer, IReplicatedData data, ElementBuffer buffer)
        => _codec.WriteInlineDocument(ref writer, ToWire(data, buffer));

    internal object ReadInlineState(ReadOnlySequence<byte> bytes, string manifest)
        => FromWire(_codec.Deserialize(bytes, manifest));

    internal object ReadInlineSet(CrdtORSetWire wire) => ReadSetKind(nameof(ReadORSet), wire, wire.Elements.Type);

    private static bool Compressed(string manifest) => manifest is "C" or "H" or "I" or "J" or "K";

    // Built-in descriptors can be checked without encoding the state. With a generated
    // descriptor, the runtime elements also have to be owned by the selected serializer.
    internal bool RequiresGeneratedPayloadValidation(IReplicatedData data) => data switch
    {
        IGSet set => UsesGeneratedType(DescribeSet(set, set.SetType)),
        IORSet set => UsesGeneratedType(DescribeSet(set, set.SetType)),
        ILWWRegister register => UsesGeneratedType(DescribeSet(register, register.RegisterType)),
        IORDictionary map => ContainsGeneratedType(DescribeMap(MapKind.Dictionary, map, map.KeyType, map.ValueType)),
        ILWWDictionary map => ContainsGeneratedType(DescribeMap(MapKind.Lww, map, map.KeyType, map.ValueType)),
        IPNCounterDictionary map => ContainsGeneratedType(DescribeMap(MapKind.Pn, map, map.KeyType, null)),
        IORMultiValueDictionary map => ContainsGeneratedType(DescribeMap(MapKind.Multi, map, map.KeyType, map.ValueType)),
        _ => false
    };

    private static bool ContainsGeneratedType((CrdtTypeWire Key, CrdtTypeWire Value) map)
        => UsesGeneratedType(map.Key) || UsesGeneratedType(map.Value);

    private static bool UsesGeneratedType(CrdtTypeWire type)
        => type.Kind == CrdtTypeKind.Generated
            || type.Element is { } element && UsesGeneratedType(element)
            || type.Key is { } key && UsesGeneratedType(key);

    private object ToWire(object obj, ElementBuffer buffer) => obj switch
    {
        DeletedData or Flag or GCounter or PNCounter or VersionVector => obj,
        IGSet set => WriteGSet(set, buffer),
        IORSet set => ToORSet(set, buffer),
        ILWWRegister register => ToRegister(register, buffer),
        IORDictionary map => WriteMap(MapKind.Dictionary, map, map.KeyType, map.ValueType, buffer),
        ILWWDictionary map => WriteMap(MapKind.Lww, map, map.KeyType, map.ValueType, buffer),
        IPNCounterDictionary map => WriteMap(MapKind.Pn, map, map.KeyType, null, buffer),
        IORMultiValueDictionary map => WriteMap(MapKind.Multi, map, map.KeyType, map.ValueType, buffer),
        ORSet.IAddDeltaOperation op => new CrdtORSetAddWire(ToORSet(op.UnderlyingSerialization, buffer)),
        ORSet.IRemoveDeltaOperation op => new CrdtORSetRemoveWire(ToORSet(op.UnderlyingSerialization, buffer)),
        ORSet.IFullStateDeltaOperation op => new CrdtORSetFullWire(ToORSet(op.UnderlyingSerialization, buffer)),
        ORSet.IDeltaGroupOperation group => ToSetGroup(group, buffer),
        ORDictionary.IPutDeltaOp op => new CrdtDictionaryPutWire(ToMapOperations(op, buffer)),
        ORDictionary.IRemoveDeltaOp op => new CrdtDictionaryRemoveWire(ToMapOperations(op, buffer)),
        ORDictionary.IRemoveKeyDeltaOp op => new CrdtDictionaryRemoveKeyWire(ToMapOperations(op, buffer)),
        ORDictionary.IUpdateDeltaOp op => new CrdtDictionaryUpdateWire(ToMapOperations(op, buffer)),
        ORDictionary.IDeltaGroupOp op => new CrdtDictionaryGroupWire(ToMapOperations(op, buffer)),
        ILWWDictionaryDeltaOperation op => new CrdtLWWDictionaryDeltaWire(ToMapOperations(op.Underlying, buffer)),
        IPNCounterDictionaryDeltaOperation op => new CrdtPNDictionaryDeltaWire(ToMapOperations(op.Underlying, buffer)),
        IORMultiValueDictionaryDeltaOperation op => new CrdtMultiDictionaryDeltaWire(ToMapOperations(op.Underlying, buffer), op.WithValueDeltas),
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
        CrdtDictionaryWire map => VisitMapValue(MapKind.Dictionary, map, map.KeySet.Elements.Type, map.ValueType),
        CrdtLWWDictionaryWire map => VisitMapValue(MapKind.Lww, map, map.KeySet.Elements.Type, map.ValueType),
        CrdtPNDictionaryWire map => VisitMapValue(MapKind.Pn, map, map.KeySet.Elements.Type, new(CrdtTypeKind.PNCounter)),
        CrdtMultiDictionaryWire map => VisitMapValue(MapKind.Multi, map, map.KeySet.Elements.Type, map.ValueType),
        CrdtDictionaryPutWire op => ReadMapOperations(op.Operations, 0),
        CrdtDictionaryRemoveWire op => ReadMapOperations(op.Operations, 1),
        CrdtDictionaryRemoveKeyWire op => ReadMapOperations(op.Operations, 2),
        CrdtDictionaryUpdateWire op => ReadMapOperations(op.Operations, 3),
        CrdtDictionaryGroupWire op => ReadMapOperations(op.Operations, 4),
        CrdtLWWDictionaryDeltaWire op => ReadMapOperations(op.Operations, null, MapKind.Lww),
        CrdtPNDictionaryDeltaWire op => ReadMapOperations(op.Operations, null, MapKind.Pn),
        CrdtMultiDictionaryDeltaWire op => ReadMapOperations(op.Operations, null, MapKind.Multi, op.WithValueDeltas),
        CrdtCounterKeyWire key => new GCounterKey(key.Id),
        CrdtPNCounterKeyWire key => new PNCounterKey(key.Id),
        CrdtFlagKeyWire key => new FlagKey(key.Id),
        _ => FromKey(obj)
    };

}
