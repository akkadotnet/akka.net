// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Akka.Actor;
using Akka.Cluster;
using Akka.Cluster.Tools.PublishSubscribe;
using Akka.DistributedData.Internal;

namespace Akka.DistributedData.Tests.LightningDb;

internal static class GoldenRows
{
    internal const string FileName = "records.tsv";
    internal const string JsonKey = "legacy-json";
    internal const string PubSubKey = "legacy-pubsub";

    // Legacy addresses take their system name from the reader.
    internal static readonly UniqueAddress Node = new(new Address("akka.tcp", GoldenSharding.SystemName, "counter.example", 2552), 17);
    private static readonly UniqueAddress Removed = new(Node.Address.WithHost("removed.example"), 23);
    private static readonly DateTime PruningExpiry = new(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    internal static Dictionary<string, DataEnvelope> Data() => new(StringComparer.Ordinal)
    {
        ["gcounter"] = new(GCounter.Empty.Increment(Node, 11).Increment(Removed, 7)),
        ["pncounter"] = new(PNCounter.Empty.Increment(Node, 12).Decrement(Removed, 3)),
        ["flag"] = new(Flag.False.SwitchOn()),
        ["lww-int"] = new(new LWWRegister<int>(Node, 42, 11)),
        ["lww-note"] = new(new LWWRegister<GoldenNote>(Node, new GoldenNote("remember"), 13)),
        [JsonKey] = new(new LWWRegister<Send>(Node, new Send("/user/a", "before"), 11)),
        [PubSubKey] = new(new LWWRegister<Send>(Node, new Send("/user/a", "before"), 11)),
        ["gset"] = new(GSet.Create("apple", "pear")),
        ["orset"] = new(Set(Node, ("blue", 2), ("green", 3))),
        ["ordictionary"] = new(Dictionary("visits", GCounter.Empty.Increment(Node, 2))),
        ["lwwdictionary"] = new(new LWWDictionary<string, int>(Dictionary("answer", new LWWRegister<int>(Node, 42, 12)))),
        ["pncounterdictionary"] = new(new PNCounterDictionary<string>(Dictionary("balance", PNCounter.Empty.Increment(Node, 9).Decrement(Removed, 4)))),
        ["ormultivaluedictionary"] = new(new ORMultiValueDictionary<string, string>(
            Dictionary("colors", Set(Node, ("red", 4), ("yellow", 5))), withValueDeltas: false)),
        ["pruned"] = new DataEnvelope(GCounter.Empty.Increment(Node, 3).Increment(Removed, 7))
            .InitRemovedNodePruning(Removed, Node)
            .Prune(Removed, new PruningPerformed(PruningExpiry))
    };

    internal static Dictionary<string, DataEnvelope> Sharding() => new(StringComparer.Ordinal)
    {
        ["shard-golden-all"] = new(GSet.Create("east", "west")),
        ["shard-golden-east-2"] = new(Set(GoldenSharding.WriterNode, ("east-1", 1))),
        ["shard-golden-west-4"] = new(Set(GoldenSharding.WriterNode, ("west-1", 2))),
        ["shard-golden-east-4"] = new(Set(GoldenSharding.WriterNode, ("east-2", 3)))
    };

    private static ORDictionary<string, T> Dictionary<T>(string key, T value) where T : IReplicatedData<T> =>
        new(Set(Node, (key, 6)), ImmutableDictionary<string, T>.Empty.Add(key, value));

    // Build fixed dots independently of the process-wide version counter.
    private static ORSet<string> Set(UniqueAddress node, params (string Id, long Version)[] entries) =>
        new(entries.ToImmutableDictionary(entry => entry.Id, entry => VersionVector.Create(node, entry.Version)),
            VersionVector.Create(node, entries.Max(entry => entry.Version)));
}
