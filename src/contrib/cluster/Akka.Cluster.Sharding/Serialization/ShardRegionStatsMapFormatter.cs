// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System.Buffers;
using System.Text;
using Akka.Cluster.Serialization;
using MessagePack;
using SerializerFoundation;

namespace Akka.Cluster.Sharding.Serialization;

internal sealed partial class ClusterShardingMessagePackSerializer
{
    // The scoped map's original format orders shard IDs ordinally.
    private partial void WriteWithOrdinalStringCollections(ref BufferWriterWriteBuffer writer, ShardRegionStats message);

    internal sealed class ShardRegionStatsMapFormatter(ClusterShardingMessagePackSerializer serializer)
        : ScopedAddressMapFormatter<ShardRegionStats>
    {
        private static readonly ReadOnlySequence<byte> StatsManifest =
            new(Encoding.UTF8.GetBytes(ClusterShardingMessageSerializer.ShardRegionStatsManifest));

        protected override void WriteValue(ref BufferWriterWriteBuffer writer, ShardRegionStats value) =>
            serializer.WriteWithOrdinalStringCollections(ref writer, value);

        protected override ShardRegionStats ReadValue(ref MessagePackReader reader) =>
            (ShardRegionStats)serializer.DeserializeMessagePack(ref reader, StatsManifest, default);
    }
}
