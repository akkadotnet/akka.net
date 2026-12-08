//-----------------------------------------------------------------------
// <copyright file="ShardRegionSmallBufferSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Tools.Singleton;
using Akka.Configuration;
using Akka.TestKit;
using Xunit;

namespace Akka.Cluster.Sharding.Tests
{
    /// <summary>
    /// The <see cref="ShardRegion"/> logs its buffer usage every 10% of <c>buffer-size</c>; with a
    /// <c>buffer-size</c> below 10 that step used to be 0 and buffering a message threw
    /// <see cref="DivideByZeroException"/>, restarting the region and losing its buffer.
    /// </summary>
    public class ShardRegionSmallBufferSpec : AkkaSpec
    {
        private static readonly TimeSpan ExpectTimeout = TimeSpan.FromSeconds(10);

        private static Config SpecConfig =>
            ConfigurationFactory.ParseString(@"
                akka.loglevel = DEBUG
                akka.actor.provider = cluster
                akka.remote.dot-netty.tcp.port = 0
                akka.cluster.sharding.state-store-mode = ddata
                akka.cluster.sharding.distributed-data.durable.keys = []
                akka.cluster.sharding.buffer-size = 5")
                .WithFallback(ClusterSingleton.DefaultConfig())
                .WithFallback(ClusterSharding.DefaultConfig());

        private sealed class EchoActor : ReceiveActor
        {
            public EchoActor() => ReceiveAny(m => Sender.Tell(m));
        }

        private sealed class Extractor : IMessageExtractor
        {
            public string? EntityId(object message) => message is int i ? i.ToString() : null;
            public object EntityMessage(object message) => message;
            public string? ShardId(object message) => message is int i ? (i % 10).ToString() : null;
            public string ShardId(string entityId, object? messageHint = null) => (int.Parse(entityId) % 10).ToString();
        }

        public ShardRegionSmallBufferSpec(ITestOutputHelper output) : base(SpecConfig, output)
        {
        }

        [Fact(DisplayName = "Should_DeliverBufferedMessages_When_BufferSizeIsLessThanTen")]
        public async Task Should_DeliverBufferedMessages_When_BufferSizeIsLessThanTen()
        {
            var cluster = Cluster.Get(Sys);
            await cluster.JoinAsync(cluster.SelfAddress).WaitAsync(ExpectTimeout);

            var region = await ClusterSharding.Get(Sys).StartAsync(
                "Entity", Props.Create<EchoActor>(), ClusterShardingSettings.Create(Sys), new Extractor());

            // the first message to each shard is buffered while the region locates the shard
            await EventFilter.Exception<DivideByZeroException>().ExpectAsync(0, async () =>
            {
                region.Tell(1);
                region.Tell(2);
                region.Tell(3);
                await foreach (var _ in ExpectMsgAllOfAsync(ExpectTimeout, new[] { 1, 2, 3 }))
                {
                }
            });
        }
    }
}
