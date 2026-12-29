// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System.Collections.Generic;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster;
using Akka.Cluster.Sharding;
using Akka.Configuration;

namespace Akka.DistributedData.Tests.LightningDb;

internal static class GoldenSharding
{
    internal const string TypeName = "golden";
    internal const string SystemName = "lmdb-golden-sharding";
    internal const string Host = "127.0.0.1";
    internal const int WriterPort = 2552;
    internal const int WriterUid = 76;
    internal static readonly UniqueAddress WriterNode = new(new Address("akka.tcp", SystemName, Host, WriterPort), WriterUid);
    internal static IReadOnlyList<string> EntityIds { get; } = ["east-1", "west-1", "east-2"];

    internal static Config Config(string directory) => ConfigurationFactory.ParseString($$"""
        akka.actor.provider = cluster
        akka.remote.dot-netty.tcp.hostname = "{{Host}}"
        akka.remote.dot-netty.tcp.port = 0
        akka.cluster.sharding {
            state-store-mode = ddata
            remember-entities = on
            remember-entities-store = ddata
            distributed-data.durable {
                keys = ["shard-*"]
                store-actor-class = "Akka.DistributedData.LightningDB.LmdbDurableStore, Akka.DistributedData.LightningDB"
                lmdb {
                    dir = "{{directory.Replace('\\', '/')}}"
                    map-size = 100 MiB
                    write-behind-interval = off
                }
            }
        }
        """).WithFallback(ClusterSharding.DefaultConfig());

    internal static Task<IActorRef> StartAsync(ActorSystem system, IActorRef observer) =>
        ClusterSharding.Get(system).StartAsync(TypeName, Props.Create(() => new Entity(observer)),
            ClusterShardingSettings.Create(system), new Extractor());

    internal static string ShardId(string id) => id.Split('-')[0];

    private sealed class Extractor : IMessageExtractor
    {
        public string? EntityId(object message) => null;
        public object EntityMessage(object message) => message;
        public string? ShardId(object message) => null;
        public string ShardId(string entityId, object? messageHint = null) => GoldenSharding.ShardId(entityId);
    }

    private sealed class Entity(IActorRef observer) : ReceiveActor
    {
        protected override void PreStart()
        {
            base.PreStart();
            observer.Tell(Self.Path.Name);
        }
    }
}
