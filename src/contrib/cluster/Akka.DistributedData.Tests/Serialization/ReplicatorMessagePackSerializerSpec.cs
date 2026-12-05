// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Akka.Actor;
using Akka.Configuration;
using Akka.DistributedData.Durable;
using Akka.DistributedData.Internal;
using Akka.DistributedData.Serialization;
using Akka.Serialization;
using Akka.TestKit;
using FluentAssertions;
using Google.Protobuf;
using Xunit;
using UniqueAddress = Akka.Cluster.UniqueAddress;

namespace Akka.DistributedData.Tests.Serialization;

/// <summary>
/// All legacy manifests, including optional fields and pruning/delta metadata. The shared port
/// kit also round-trips the entire corpus with dynamic type loading disabled on the JIT.
/// Nested CRDTs remain on id 11; those JIT checks do not establish their generic Native AOT support.
/// </summary>
[Collection(DynamicTypeLoadingCollection.Name)]
public sealed class ReplicatorMessagePackSerializerSpec : V2PortSpec
{
    // Legacy protocol maps enumerate hash buckets. A deterministic fixture comparer keeps their
    // original writer bytes reproducible across processes without changing the legacy serializer.
    private static readonly IEqualityComparer<string> StableKeys = new StableKeyComparer();

    private static readonly Config PortConfig = ConfigurationFactory.ParseString("""
            akka.actor.provider = remote
            akka.remote.dot-netty.tcp.hostname = "127.0.0.1"
            akka.remote.dot-netty.tcp.port = 0
            """).WithFallback(DistributedData.DefaultConfig()).WithFallback(AkkaSpecConfig);

    public ReplicatorMessagePackSerializerSpec(ITestOutputHelper output) : base(ActorSystem.Create("replicator-port", PortConfig), output)
    {
        Cases = Corpus(Sys.Name, ((ExtendedActorSystem)Sys).Provider);
    }

    protected override Serializer CreateLegacy(ExtendedActorSystem system) => new ReplicatorMessageSerializer(system);
    protected override SerializerV2 CreateV2(ExtendedActorSystem system) => new ReplicatorMessagePackSerializer(system);
    protected override IReadOnlyList<V2PortCase> Cases { get; }
    protected override bool UseCompactGoldenSnapshots => true;

    internal static IReadOnlyList<V2PortCase> Corpus(string systemName, IActorRefProvider provider)
    {
        var first = Node(systemName, "first.example", 1L << 40);
        var second = Node(systemName, "second.example", long.MinValue + 7);
        var third = Node(systemName, "third.example", 3);
        var key = new GCounterKey("counter");
        var counter = GCounter.Empty.Increment(first, 17).Increment(second, 2);
        var envelope = new DataEnvelope(counter);
        var pruning = ImmutableDictionary<UniqueAddress, IPruningState>.Empty
            .Add(first, new PruningPerformed(new DateTime(123456)))
            .Add(third, new PruningInitialized(second, first.Address));
        var metadataEnvelope = new DataEnvelope(counter, pruning,
            VersionVector.Create(ImmutableDictionary<UniqueAddress, long>.Empty.Add(first, 4).Add(second, 2)));
        var subscriber = provider.ResolveActorRef("akka.tcp://subscriber-system@subscriber.example:2552/user/subscriber#17");
        return new V2PortCase[]
        {
            new(new Get(key, ReadLocal.Instance), "A", "get-local"),
            new(new Get(key, new ReadFrom(2, TimeSpan.FromSeconds(2)), "ctx"), "A", "get-from"),
            new(new Get(key, new ReadAll(TimeSpan.FromSeconds(2))), "A", "get-all"),
            new(new Get(key, new ReadMajority(TimeSpan.FromSeconds(2), 3)), "A", "get-majority"),
            new(new Get(key, new ReadMajorityPlus(TimeSpan.FromSeconds(2), 2, 3), "ctx"), "A", "get-majority-plus"),
            new(new GetSuccess(key, null, counter), "B", "get-success"),
            new(new GetSuccess(key, "ctx", counter), "B", "get-success-request"),
            new(new NotFound(key, "ctx"), "C", "not-found"),
            new(new GetFailure(key, null), "D", "get-failure"),
            new(new Subscribe(key, subscriber), "E", "subscribe"),
            new(new Unsubscribe(key, subscriber), "F", "unsubscribe"),
            new(new Changed(key, counter), "G", "changed"),
            new(envelope, "H", "data-envelope"),
            new(metadataEnvelope, "H", "data-envelope-metadata"),
            new(new Write("counter", envelope, first), "I", "write"),
            new(new Write("counter", envelope, null), "I", "write-no-node"),
            new(WriteAck.Instance, "J", "write-ack"),
            new(new Read("counter", first), "K", "read") { AssertEquivalent = AssertRead },
            new(new Read("counter", null), "K", "read-no-node") { AssertEquivalent = AssertRead },
            new(new ReadResult(envelope), "L", "read-result"),
            new(new ReadResult(null), "L", "read-result-empty"),
            new(new Internal.Status(ImmutableDictionary<string, ByteString>.Empty.WithComparers(StableKeys)
                .Add("a", ByteString.CopyFromUtf8("first"))
                .Add("b", ByteString.CopyFromUtf8("second")), 3, 10, 17, 19), "M", "status"),
            new(new Internal.Status(ImmutableDictionary<string, ByteString>.Empty.WithComparers(StableKeys), 0, 1, null, null), "M", "status-empty"),
            new(new Gossip(ImmutableDictionary<string, DataEnvelope>.Empty.WithComparers(StableKeys)
                .Add("a", envelope).Add("b", metadataEnvelope), true, 17, 19), "N", "gossip"),
            new(new Gossip(ImmutableDictionary<string, DataEnvelope>.Empty.WithComparers(StableKeys), false, null, 19), "N", "gossip-empty"),
            new(WriteNack.Instance, "O", "write-nack"),
            new(new DurableDataEnvelope(counter), "P", "durable-envelope"),
            new(new DeltaPropagation(first, true, ImmutableDictionary<string, Delta>.Empty.WithComparers(StableKeys)
                .Add("a", new Delta(envelope, 1, 1)).Add("b", new Delta(metadataEnvelope, 3, 5))), "Q", "delta-propagation"),
            new(DeltaNack.Instance, "R", "delta-nack")
        };
    }

    [Theory(DisplayName = "Should_KeepGossipCompressed_When_UsingV2")]
    [InlineData(false)]
    [InlineData(true)]
    public void Should_KeepGossipCompressed_When_UsingV2(bool large)
    {
        var serializer = CreateV2((ExtendedActorSystem)Sys);
        var fixture = (Gossip)Cases.Single(c => c.Name == "gossip").Message;
        var gossip = large
            ? new Gossip(Enumerable.Range(0, 100).ToImmutableDictionary(i => $"key-{i}", _ => fixture.UpdatedData["b"]),
                fixture.SendBack, fixture.ToSystemUid, fixture.FromSystemUid)
            : fixture;
        var bytes = serializer.ToBinary(gossip);
        Assert.Equal(0x1f, bytes[0]);
        Assert.Equal(0x8b, bytes[1]);
        using var compressed = new MemoryStream(bytes);
        using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        using var payload = new MemoryStream();
        gzip.CopyTo(payload);
        Assert.True(payload.Length > (large ? 4096 : 0));
        var first = new Segment(bytes.AsMemory(0, 1));
        var last = first.Append(bytes.AsMemory(1));
        var segmented = new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
        serializer.Deserialize(segmented, new ReadOnlySequence<byte>("N"u8.ToArray())).Should().BeEquivalentTo(gossip,
            options => options.RespectingRuntimeTypes().ComparingByMembers<Gossip>());
    }

    [Theory(DisplayName = "Should_PreserveDeltaKeysAndMetadata_When_ReadingSegmentedV2Bytes")]
    [InlineData("a", "b")]
    [InlineData("shard-😀", "shard-😃")]
    public void Should_PreserveDeltaKeysAndMetadata_When_ReadingSegmentedV2Bytes(string plainKey, string metadataKey)
    {
        var serializer = CreateV2((ExtendedActorSystem)Sys);
        var fixture = (DeltaPropagation)Cases.Single(c => c.Name == "delta-propagation").Message;
        var delta = new DeltaPropagation(fixture.FromNode, fixture.ShouldReply,
            ImmutableDictionary<string, Delta>.Empty.Add(plainKey, fixture.Deltas["a"]).Add(metadataKey, fixture.Deltas["b"]));
        var writer = new ArrayBufferWriter<byte>();
        writer.Write(new byte[] { 0xff });
        var written = serializer.Serialize(delta, writer);
        Assert.Equal(writer.WrittenCount - 1, written);
        Assert.Equal(0xff, writer.WrittenSpan[0]);

        var payload = writer.WrittenMemory[1..];
        var first = new Segment(payload[..2]);
        var last = first.Append(payload[2..]);
        var bytes = new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
        var actual = Assert.IsType<DeltaPropagation>(
            serializer.Deserialize(bytes, new ReadOnlySequence<byte>("Q"u8.ToArray())));
        Assert.Equal(delta, actual);
        Assert.Empty(actual.Deltas[plainKey].DataEnvelope.Pruning);
        Assert.True(actual.Deltas[plainKey].DataEnvelope.DeltaVersions.IsEmpty);
        var expectedMeta = delta.Deltas[metadataKey].DataEnvelope;
        var actualMeta = actual.Deltas[metadataKey].DataEnvelope;
        actualMeta.Pruning.Should().BeEquivalentTo(expectedMeta.Pruning);
        Assert.Equal(expectedMeta.DeltaVersions, actualMeta.DeltaVersions);
    }

    [Fact(DisplayName = "Should_ReadMapEncodedDeltas_When_ReceivingBytesFromTheFirstV2Draft")]
    public void Should_ReadMapEncodedDeltas_When_ReceivingBytesFromTheFirstV2Draft()
    {
        var system = (ExtendedActorSystem)Sys;
        var delta = (DeltaPropagation)Cases.Single(c => c.Name == "delta-propagation").Message;
        // The original Q fixture from d9bef81a4. Keep it independent of today's writer.
        var bytes = Convert.FromBase64String("""
            gwGVAa9yZXBsaWNhdG9yLXBvcnStZmlyc3QuZXhhbXBsZc0J+M8AAAEAAAAAAALDA4KhYYMBgwGD
            AQsCoUYDxFcKLAogChMKDnNlY29uZC5leGFtcGxlEPgTEIeAgICAgICAgAESCAIAAAAAAAAACicK
            GwoSCg1maXJzdC5leGFtcGxlEPgTEICAgICAIBIIEQAAAAAAAAACgAOAAgEDAaFigwGDAYMBCwKh
            RgPEVwosCiAKEwoOc2Vjb25kLmV4YW1wbGUQ+BMQh4CAgICAgICAARIIAgAAAAAAAAAKJwobChIK
            DWZpcnN0LmV4YW1wbGUQ+BMQgICAgIAgEggRAAAAAAAAAAKClQGvcmVwbGljYXRvci1wb3J0rWZp
            cnN0LmV4YW1wbGXNCfjPAAABAAAAAACSAM4AAeJAlQGvcmVwbGljYXRvci1wb3J0rXRoaXJkLmV4
            YW1wbGXNCfgDkwGVAa9yZXBsaWNhdG9yLXBvcnSuc2Vjb25kLmV4YW1wbGXNCfjTgAAAAAAAAAeR
            lAGvcmVwbGljYXRvci1wb3J0rWZpcnN0LmV4YW1wbGXNCfgDkwGvcmVwbGljYXRvci1wb3J0gpOt
            Zmlyc3QuZXhhbXBsZc0J+M8AAAEAAAAAAASTrnNlY29uZC5leGFtcGxlzQn404AAAAAAAAAHAgID
            AwU=
            """);
        Assert.Equal(delta, CreateV2(system).FromBinary(bytes, "Q"));
    }

    [Fact(DisplayName = "Should_KeepOnlyPerformedPruning_When_DurableEnvelopeRoundTrips")]
    public void Should_KeepOnlyPerformedPruning_When_DurableEnvelopeRoundTrips()
    {
        var first = Node(Sys.Name, "first.example", 1);
        var second = Node(Sys.Name, "second.example", 2);
        var envelope = new DataEnvelope(GCounter.Empty.Increment(first, 7),
            ImmutableDictionary<UniqueAddress, IPruningState>.Empty
                .Add(first, new PruningPerformed(new DateTime(123456)))
                .Add(second, new PruningInitialized(first, second.Address)),
            VersionVector.Create(first, 2));
        var serializer = CreateV2((ExtendedActorSystem)Sys);
        var result = Assert.IsType<DurableDataEnvelope>(serializer.FromBinary(
            serializer.ToBinary(new DurableDataEnvelope(envelope)), "P"));
        Assert.Equal(envelope.Data, result.Data);
        Assert.Single(result.DataEnvelope.Pruning);
        Assert.IsType<PruningPerformed>(result.DataEnvelope.Pruning[first]);
        Assert.True(result.DataEnvelope.DeltaVersions.IsEmpty);
    }

    [Fact(DisplayName = "Should_PreserveFullAddress_When_OriginatingSystemDiffersFromTheReader")]
    public void Should_PreserveFullAddress_When_OriginatingSystemDiffersFromTheReader()
    {
        var sender = new UniqueAddress(new Address("akka.ssl.tcp", "other-system", "other.example", 0), -1L << 40);
        var serializer = CreateV2((ExtendedActorSystem)Sys);
        var read = Assert.IsType<Read>(serializer.FromBinary(serializer.ToBinary(new Read("counter", sender)), "K"));

        Assert.Equal(sender, read.FromNode);
        Assert.Equal(0, read.FromNode?.Address.Port);
    }

    internal static UniqueAddress Node(string systemName, string host, long uid)
        => new(new Address("akka.tcp", systemName, host, 2552), uid);

    private static void AssertRead(object expected, object actual)
    {
        var left = Assert.IsType<Read>(expected);
        var right = Assert.IsType<Read>(actual);
        Assert.Equal(left.Key, right.Key);
        Assert.Equal(left.FromNode, right.FromNode);
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory)
        {
            Memory = memory;
        }

        public Segment Append(ReadOnlyMemory<byte> memory)
        {
            var segment = new Segment(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = segment;
            return segment;
        }
    }

    private sealed class StableKeyComparer : IEqualityComparer<string>
    {
        public bool Equals(string? x, string? y) => string.Equals(x, y, StringComparison.Ordinal);

        public int GetHashCode(string value)
        {
            var hash = 17;
            foreach (var character in value)
                hash = unchecked(hash * 31 + character);
            return hash;
        }
    }
}
