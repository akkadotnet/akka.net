// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using Akka.Cluster;
using Akka.Cluster.Serialization;
using Akka.DistributedData.Internal;
using Akka.Serialization;
using Akka.Serialization.V2;
using MessagePack;

namespace Akka.DistributedData.Serialization;

internal interface IReplicatedDataWireMessage
{
}

[AkkaSerializer<IReplicatedDataWireMessage>("akka-replicated-data-v2", ReplicatedDataMessagePackSerializer.SerializerIdentifier)]
[AkkaSerializerIncludes<DeletedData>(Manifest = "A")]
[AkkaSerializerIncludes<CrdtGSetWire>(Manifest = "B")]
[AkkaSerializerIncludes<CrdtORSetWire>(Manifest = "C")]
[AkkaSerializerIncludes<CrdtORSetGroupWire>(Manifest = "Cg")]
[AkkaSerializerIncludes<Flag>(Manifest = "D")]
[AkkaSerializerIncludes<GCounter>(Manifest = "F")]
[AkkaSerializerIncludes<PNCounter>(Manifest = "G")]
[AkkaSerializerIncludes<VersionVector>(Manifest = "L")]
[AkkaSerializerFormatter<CrdtTypeWire, CrdtTypeFormatter>]
[AkkaSerializerFormatter<CrdtElementsWire, CrdtElementsFormatter>]
[AkkaSerializerFormatter<CrdtElementWire, CrdtElementFormatter>]
[AkkaSerializerFormatter<CrdtGSetWire, CrdtGSetFormatter>]
[AkkaSerializerFormatter<CrdtORSetWire, CrdtORSetFormatter>]
[AkkaSerializerFormatter<CrdtORSetGroupWire, CrdtORSetGroupFormatter>]
[AkkaSerializerFormatter<DeletedData, DeletedDataFormatter>]
[AkkaSerializerFormatter<Flag, FlagFormatter>]
[AkkaSerializerFormatter<GCounter, GCounterFormatter>]
[AkkaSerializerFormatter<PNCounter, PNCounterFormatter>]
[AkkaSerializerFormatter<UniqueAddress, UniqueAddressFormatter>]
[AkkaSerializerFormatter<VersionVector, VersionVectorFormatter>]
internal sealed partial class ReplicatedDataMessagePackCodec : AkkaSerializer
{
    internal void WriteInlineDocument(ref MessagePackWriter writer, object value) => SerializeMessagePack(value, ref writer);

    internal void WriteGossipPayload(ref MessagePackWriter writer, IReplicatedData value) => WriteEnvelopePayload(ref writer, value);
    internal object? ReadGossipPayload(ref MessagePackReader reader) => ReadEnvelopePayload(ref reader);

    internal static void WriteScalarDecimal(ref MessagePackWriter writer, decimal value) => WriteDecimal(ref writer, value);
    internal static decimal ReadScalarDecimal(ref MessagePackReader reader) => ReadDecimal(ref reader);

    internal static void WriteScalarGuid(ref MessagePackWriter writer, Guid value) => WriteGuid(ref writer, value);
    internal static Guid ReadScalarGuid(ref MessagePackReader reader) => ReadGuid(ref reader);

    internal static void WriteScalarDateTime(ref MessagePackWriter writer, DateTime value) => WriteDateTime(ref writer, value);
    internal static DateTime ReadScalarDateTime(ref MessagePackReader reader) => ReadDateTime(ref reader);

    internal static void WriteScalarDateTimeOffset(ref MessagePackWriter writer, DateTimeOffset value) => WriteDateTimeOffset(ref writer, value);
    internal static DateTimeOffset ReadScalarDateTimeOffset(ref MessagePackReader reader) => ReadDateTimeOffset(ref reader);
}

internal sealed record CrdtGSetWire(CrdtElementsWire Elements);

internal sealed record CrdtORSetWire(CrdtElementsWire Elements, VersionVector Vector, VersionVector[] Dots);

[AkkaSerializable(Manifest = "E")]
internal sealed record CrdtRegisterWire(
    [property: AkkaField(1)] CrdtTypeWire Type,
    [property: AkkaField(2)] CrdtElementWire? Value,
    [property: AkkaField(3)] UniqueAddress UpdatedBy,
    [property: AkkaField(4)] long Timestamp) : IReplicatedDataWireMessage;

[AkkaSerializable(Manifest = "H")]
internal sealed record CrdtDictionaryWire(
    [property: AkkaField(1)] CrdtORSetWire KeySet,
    [property: AkkaField(2)] CrdtElementsWire EntryKeys,
    [property: AkkaField(3)] CrdtTypeWire ValueType,
    [property: AkkaField(4)] CrdtElementWire[] Values) : IReplicatedDataWireMessage;

[AkkaSerializable(Manifest = "I")]
internal sealed record CrdtLWWDictionaryWire(
    [property: AkkaField(1)] CrdtORSetWire KeySet,
    [property: AkkaField(2)] CrdtElementsWire EntryKeys,
    [property: AkkaField(3)] CrdtTypeWire ValueType,
    [property: AkkaField(4)] CrdtRegisterWire[] Values) : IReplicatedDataWireMessage;

[AkkaSerializable(Manifest = "J")]
internal sealed record CrdtPNDictionaryWire(
    [property: AkkaField(1)] CrdtORSetWire KeySet,
    [property: AkkaField(2)] CrdtElementsWire EntryKeys,
    [property: AkkaField(3)] PNCounter[] Values) : IReplicatedDataWireMessage;

[AkkaSerializable(Manifest = "K")]
internal sealed record CrdtMultiDictionaryWire(
    [property: AkkaField(1)] CrdtORSetWire KeySet,
    [property: AkkaField(2)] CrdtElementsWire EntryKeys,
    [property: AkkaField(3)] CrdtTypeWire ValueType,
    [property: AkkaField(4)] CrdtORSetWire[] Values,
    [property: AkkaField(5)] bool WithValueDeltas) : IReplicatedDataWireMessage;

[AkkaSerializable(Manifest = "Ca")]
internal sealed record CrdtORSetAddWire([property: AkkaField(1)] CrdtORSetWire State) : IReplicatedDataWireMessage;
[AkkaSerializable(Manifest = "Cr")]
internal sealed record CrdtORSetRemoveWire([property: AkkaField(1)] CrdtORSetWire State) : IReplicatedDataWireMessage;
[AkkaSerializable(Manifest = "Cf")]
internal sealed record CrdtORSetFullWire([property: AkkaField(1)] CrdtORSetWire State) : IReplicatedDataWireMessage;
internal sealed record CrdtORSetGroupWire(CrdtTypeWire Type, CrdtORSetOperationWire[] Operations);

[AkkaSerializable(Manifest = "Ha")]
internal sealed record CrdtDictionaryPutWire([property: AkkaField(1)] CrdtMapOperationsWire Operations) : IReplicatedDataWireMessage;
[AkkaSerializable(Manifest = "Hr")]
internal sealed record CrdtDictionaryRemoveWire([property: AkkaField(1)] CrdtMapOperationsWire Operations) : IReplicatedDataWireMessage;
[AkkaSerializable(Manifest = "Hk")]
internal sealed record CrdtDictionaryRemoveKeyWire([property: AkkaField(1)] CrdtMapOperationsWire Operations) : IReplicatedDataWireMessage;
[AkkaSerializable(Manifest = "Hu")]
internal sealed record CrdtDictionaryUpdateWire([property: AkkaField(1)] CrdtMapOperationsWire Operations) : IReplicatedDataWireMessage;
[AkkaSerializable(Manifest = "Hg")]
internal sealed record CrdtDictionaryGroupWire([property: AkkaField(1)] CrdtMapOperationsWire Operations) : IReplicatedDataWireMessage;
[AkkaSerializable(Manifest = "Ig")]
internal sealed record CrdtLWWDictionaryDeltaWire([property: AkkaField(1)] CrdtMapOperationsWire Operations) : IReplicatedDataWireMessage;
[AkkaSerializable(Manifest = "Jo")]
internal sealed record CrdtPNDictionaryDeltaWire([property: AkkaField(1)] CrdtMapOperationsWire Operations) : IReplicatedDataWireMessage;
[AkkaSerializable(Manifest = "Ko")]
internal sealed record CrdtMultiDictionaryDeltaWire(
    [property: AkkaField(1)] CrdtMapOperationsWire Operations,
    [property: AkkaField(2)] bool WithValueDeltas) : IReplicatedDataWireMessage;

[AkkaSerializable(Manifest = "b")]
internal sealed record CrdtGSetKeyWire([property: AkkaField(1)] string Id, [property: AkkaField(2)] CrdtTypeWire Type) : IReplicatedDataWireMessage;
[AkkaSerializable(Manifest = "c")]
internal sealed record CrdtORSetKeyWire([property: AkkaField(1)] string Id, [property: AkkaField(2)] CrdtTypeWire Type) : IReplicatedDataWireMessage;
[AkkaSerializable(Manifest = "d")]
internal sealed record CrdtFlagKeyWire([property: AkkaField(1)] string Id) : IReplicatedDataWireMessage;
[AkkaSerializable(Manifest = "e")]
internal sealed record CrdtRegisterKeyWire([property: AkkaField(1)] string Id, [property: AkkaField(2)] CrdtTypeWire Type) : IReplicatedDataWireMessage;
[AkkaSerializable(Manifest = "f")]
internal sealed record CrdtCounterKeyWire([property: AkkaField(1)] string Id) : IReplicatedDataWireMessage;
[AkkaSerializable(Manifest = "g")]
internal sealed record CrdtPNCounterKeyWire([property: AkkaField(1)] string Id) : IReplicatedDataWireMessage;
[AkkaSerializable(Manifest = "h")]
internal sealed record CrdtDictionaryKeyWire(
    [property: AkkaField(1)] string Id, [property: AkkaField(2)] CrdtTypeWire KeyType,
    [property: AkkaField(3)] CrdtTypeWire ValueType) : IReplicatedDataWireMessage;
[AkkaSerializable(Manifest = "i")]
internal sealed record CrdtLWWDictionaryKeyWire(
    [property: AkkaField(1)] string Id, [property: AkkaField(2)] CrdtTypeWire KeyType,
    [property: AkkaField(3)] CrdtTypeWire ValueType) : IReplicatedDataWireMessage;
[AkkaSerializable(Manifest = "j")]
internal sealed record CrdtPNDictionaryKeyWire([property: AkkaField(1)] string Id, [property: AkkaField(2)] CrdtTypeWire Type) : IReplicatedDataWireMessage;
[AkkaSerializable(Manifest = "k")]
internal sealed record CrdtMultiDictionaryKeyWire(
    [property: AkkaField(1)] string Id, [property: AkkaField(2)] CrdtTypeWire KeyType,
    [property: AkkaField(3)] CrdtTypeWire ValueType) : IReplicatedDataWireMessage;

internal enum CrdtTypeKind
{
    Int32 = 0,
    Int64 = 1,
    String = 2,
    ActorRef = 3,
    Generated = 4,
    UInt64 = 5,
    GCounter = 6,
    PNCounter = 7,
    Flag = 8,
    VersionVector = 9,
    ORSet = 10,
    LWWRegister = 11,
    GSet = 12,
    Boolean = 13,
    Byte = 14,
    SByte = 15,
    Int16 = 16,
    UInt16 = 17,
    UInt32 = 18,
    Single = 19,
    Double = 20,
    Decimal = 21,
    Char = 22,
    Guid = 23,
    DateTime = 24,
    DateTimeOffset = 25,
    TimeSpan = 26,
    Bytes = 27,
    Address = 28,
    UniqueAddress = 29,
    ORDictionary = 30,
    LWWDictionary = 31,
    PNCounterDictionary = 32,
    ORMultiValueDictionary = 33,
}

internal sealed record CrdtTypeWire(CrdtTypeKind Kind, int SerializerId = 0, string? Manifest = null,
    CrdtTypeWire? Element = null, CrdtTypeWire? Key = null)
{
    // Writer-only information is cached with the descriptor and is outside wire equality.
    internal Type? DeclaredType { get; init; }
    internal AkkaSerializer? Serializer { get; init; }

    public bool Equals(CrdtTypeWire? other) => other is not null
        && Kind == other.Kind && SerializerId == other.SerializerId && Manifest == other.Manifest
        && Element == other.Element && Key == other.Key;

    public override int GetHashCode() => (Kind, SerializerId, Manifest, Element, Key).GetHashCode();
}

internal sealed record CrdtElementsWire(CrdtTypeWire Type, CrdtElementWire[] Elements, Array? PrimitiveValues = null)
{
    internal int Count => PrimitiveValues?.Length ?? Elements.Length;
}

internal abstract record CrdtElementWire
{
    internal sealed record Encoded(ReadOnlySequence<byte> Bytes) : CrdtElementWire;
    internal sealed record Scalar(object? Value) : CrdtElementWire;
    internal sealed record NestedState(ReplicatedDataMessagePackCodec Codec, string Manifest, object Value) : CrdtElementWire;
    internal sealed record DeflatedSet(ReplicatedDataMessagePackCodec Codec, CrdtORSetWire Set, NestedSetCompression Compression)
        : CrdtElementWire;
    internal sealed record Buffered(PooledPayloadWriter Buffer, int Offset, int Length) : CrdtElementWire
    {
        internal ReadOnlySpan<byte> Bytes => Buffer.WrittenMemory.Span.Slice(Offset, Length);
    }
}

internal sealed record CrdtORSetOperationWire(int Operation, CrdtORSetWire State);

[AkkaSerializable]
internal sealed record CrdtMapOperationsWire(
    [property: AkkaField(1)] CrdtTypeWire KeyType,
    [property: AkkaField(2)] CrdtTypeWire ValueType,
    [property: AkkaField(3)] CrdtMapOperationWire[] Entries,
    [property: AkkaField(4)] bool IsGroup);

[AkkaSerializable]
internal sealed record CrdtMapOperationWire(
    [property: AkkaField(1)] int Operation,
    [property: AkkaField(2)] CrdtORSetWire Underlying,
    [property: AkkaField(3)] CrdtElementsWire Keys,
    [property: AkkaField(4)] CrdtElementWire[] Values);
