// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.Serialization;
using Akka.Cluster.Serialization;
using MessagePack;

namespace Akka.Cluster.Sharding.Serialization;

internal sealed class ShardRegionStatsMapFormatter : ScopedAddressMapFormatter<ShardRegionStats>
{
    // Values retain the ShardRegionStats map with field 1 for counts and field 2 for failed shards.
    protected override void WriteValue(ref MessagePackWriter writer, ShardRegionStats value)
    {
        writer.WriteMapHeader(2);
        writer.Write(1);
        writer.WriteMapHeader(value.Stats.Count);
        foreach (var entry in value.Stats.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            writer.Write(entry.Key);
            writer.Write(entry.Value);
        }

        writer.Write(2);
        writer.WriteArrayHeader(value.Failed.Count);
        foreach (var shard in value.Failed.Order(StringComparer.Ordinal))
            writer.Write(shard);
    }

    protected override ShardRegionStats ReadValue(ref MessagePackReader reader)
    {
        var stats = ImmutableDictionary.CreateBuilder<string, int>();
        var failed = ImmutableHashSet.CreateBuilder<string>();
        for (var fields = reader.ReadMapHeader(); fields > 0; fields--)
        {
            switch (reader.ReadInt32())
            {
                case 1:
                    for (var entries = reader.ReadMapHeader(); entries > 0; entries--)
                        stats[ReadShard(ref reader)] = reader.ReadInt32();
                    break;
                case 2:
                    for (var entries = reader.ReadArrayHeader(); entries > 0; entries--)
                        failed.Add(ReadShard(ref reader));
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        return new ShardRegionStats(stats.ToImmutable(), failed.ToImmutable());
    }

    private static string ReadShard(ref MessagePackReader reader) =>
        reader.ReadString() ?? throw new SerializationException("Missing shard id in region statistics.");
}
