//-----------------------------------------------------------------------
// <copyright file="ClusterShardingReplicatorBackoffSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.DistributedData.Durable;
using Akka.TestKit;
using FluentAssertions;
using FluentAssertions.Extensions;
using Xunit;

namespace Akka.Cluster.Sharding.Tests;

/// <summary>
/// The durable store of sharding's private replicator can't be opened, for instance because its directory is not
/// writable. Every replacement replicator then stops as soon as it starts.
/// </summary>
public class ClusterShardingReplicatorBackoffSpec : AkkaSpec
{
    /// <summary>
    /// Fails to load for as long as <see cref="Broken"/> is set, which stops the replicator that owns it.
    /// </summary>
    public sealed class BreakableDurableStore : ReceiveActor
    {
        public static volatile bool Broken;
        public static int LoadAttempts;

        public BreakableDurableStore(Config _)
        {
            Receive<LoadAll>(_ =>
            {
                Interlocked.Increment(ref LoadAttempts);
                if (Broken)
                    throw new LoadFailedException("durable store can't be opened");
                Sender.Tell(LoadAllCompleted.Instance);
            });
            Receive<Store>(store => store.Reply?.ReplyTo.Tell(store.Reply.SuccessMessage));
        }
    }

    private sealed class EntityActor : ReceiveActor
    {
        public EntityActor()
        {
            Receive<string>(message => Sender.Tell(message));
        }
    }

    private static readonly HashCodeMessageExtractor MessageExtractor =
        HashCodeMessageExtractor.Create(10, message => message as string, message => message);

    private static Config SpecConfig =>
        ConfigurationFactory.ParseString($@"
            akka.loglevel = INFO
            akka.actor.provider = cluster
            akka.remote.dot-netty.tcp.port = 0
            akka.cluster.sharding.state-store-mode = ddata
            akka.cluster.sharding.remember-entities = on
            akka.cluster.sharding.remember-entities-store = ddata
            akka.cluster.sharding.coordinator-failure-backoff = 200ms
            akka.cluster.sharding.distributed-data.majority-min-cap = 1
            akka.cluster.sharding.distributed-data.durable.keys = [""shard-*""]
            akka.cluster.sharding.distributed-data.durable.store-actor-class = ""{typeof(BreakableDurableStore).AssemblyQualifiedName}""")
            .WithFallback(ClusterSharding.DefaultConfig());

    public ClusterShardingReplicatorBackoffSpec(ITestOutputHelper output) : base(SpecConfig, output)
    {
    }

    protected override void AtStartup()
    {
        BreakableDurableStore.Broken = true;
        BreakableDurableStore.LoadAttempts = 0;
    }

    [Fact(DisplayName = "Should_BackOffAndThenRecover_When_ReplicatorKeepsStopping")]
    public async Task Should_BackOffAndThenRecover_When_ReplicatorKeepsStopping()
    {
        var cluster = Cluster.Get(Sys);
        await cluster.JoinAsync(cluster.SelfAddress);

        var region = await ClusterSharding.Get(Sys).StartAsync(
            "replicator-backoff",
            Props.Create<EntityActor>(),
            ClusterShardingSettings.Create(Sys),
            MessageExtractor);
        region.Tell("entity-1");

        // Delays are at least 0, 200, 400, 800 and then 1000 ms, so 3 s allows 6 attempts
        // (it was thousands without a back-off).
        await ExpectNoMsgAsync(3.Seconds());
        Volatile.Read(ref BreakableDurableStore.LoadAttempts).Should().BeInRange(3, 6);

        // The coordinator's first requests were lost, and nothing but the guardian's announcement makes it ask again.
        BreakableDurableStore.Broken = false;
        await ExpectMsgAsync("entity-1", 10.Seconds());
    }
}
