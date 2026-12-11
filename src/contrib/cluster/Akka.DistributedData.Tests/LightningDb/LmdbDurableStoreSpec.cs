//-----------------------------------------------------------------------
// <copyright file="LmdbDurableStoreSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.IO;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.DistributedData.Durable;
using Akka.DistributedData.LightningDB;
using Akka.TestKit.Configs;
using Xunit;

namespace Akka.DistributedData.Tests.LightningDb
{
    public class LmdbDurableStoreSpec
    {
        private const string DDataDir = "thisdir";
        private readonly ITestOutputHelper _output;
        
        private static readonly Config BaseConfig = ConfigurationFactory.ParseString($@"
            akka.actor.provider=""Akka.Cluster.ClusterActorRefProvider, Akka.Cluster""
            akka.remote.dot-netty.tcp.port = 0
            akka.cluster.distributed-data.durable.lmdb {{
                dir = {DDataDir}
                map-size = 100 MiB
                write-behind-interval = off
            }}").WithFallback(DistributedData.DefaultConfig())
            .WithFallback(TestKit.Xunit.TestKit.DefaultConfig);

        public LmdbDurableStoreSpec(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void Lmdb_should_not_throw_when_opening_existing_directory()
        {
            if(Directory.Exists(DDataDir))
            {
                var di = new DirectoryInfo(DDataDir);
                di.Delete(true);
            }
            Directory.CreateDirectory(DDataDir);
            var testKit = new TestKit.Xunit.TestKit(BaseConfig, nameof(LmdbDurableStoreSpec), _output);
            var probe = testKit.CreateTestProbe();
            var config = testKit.Sys.Settings.Config.GetConfig("akka.cluster.distributed-data.durable");
            var lmdb = testKit.Sys.ActorOf(LmdbDurableStore.Props(config));
            lmdb.Tell(LoadAll.Instance, probe.Ref);
            
            probe.ExpectMsg<LoadAllCompleted>();
        }

        [Theory(DisplayName = "LMDB flushes pending writes at the first deadline or when the store stops")]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task Should_FlushWriteBehind(bool secondWrite, bool stopStore)
        {
            var directory = Path.Combine(Path.GetTempPath(), $"akka-lmdb-{Guid.NewGuid():N}");
            var config = ConfigurationFactory.ParseString($$"""
                akka.cluster.distributed-data.durable.lmdb {
                    dir = "{{directory.Replace('\\', '/')}}"
                    write-behind-interval = 1s
                }
                """).WithFallback(TestConfigs.TestSchedulerConfig).WithFallback(BaseConfig);

            try
            {
                await using var kit = new TestKit.Xunit.TestKit(config, output: _output);
                var probe = kit.CreateTestProbe();
                var storeConfig = kit.Sys.Settings.Config.GetConfig("akka.cluster.distributed-data.durable");
                var store = kit.Sys.ActorOf(LmdbDurableStore.Props(storeConfig));
                probe.Send(store, LoadAll.Instance);
                await probe.ExpectMsgAsync<LoadAllCompleted>();

                var scheduler = (TestKit.TestScheduler)kit.Sys.Scheduler;
                var interval = TimeSpan.FromSeconds(1);
                var halfInterval = TimeSpan.FromMilliseconds(500);
                var node = Cluster.Cluster.Get(kit.Sys).SelfUniqueAddress;
                var first = new DurableDataEnvelope(GCounter.Empty.Increment(node, 1));
                var second = new DurableDataEnvelope(GCounter.Empty.Increment(node, 2));
                var reply = new StoreReply("stored", "failed", probe.Ref);
                probe.Send(store, new Store("first", first, reply));
                await probe.ExpectMsgAsync("stored");

                if (secondWrite)
                {
                    scheduler.Advance(halfInterval);
                    probe.Send(store, new Store("second", second, reply));
                    await probe.ExpectMsgAsync("stored");
                }

                if (stopStore)
                {
                    await probe.WatchAsync(store);
                    kit.Sys.Stop(store);
                    await probe.ExpectTerminatedAsync(store);
                }
                else
                {
                    scheduler.Advance(secondWrite ? halfInterval : interval);
                    probe.Send(store, new Identify("flushed"));
                    await probe.ExpectMsgAsync<ActorIdentity>(identity => identity.Subject == store);
                }

                // Load using another store while the original is still alive in the timer cases.
                // Stopping the original first would let PostStop mask a missed timer flush.
                var reader = kit.Sys.ActorOf(LmdbDurableStore.Props(storeConfig));
                probe.Send(reader, LoadAll.Instance);
                var loaded = await probe.ExpectMsgAsync<LoadData>();
                Assert.Equal(first.Data, loaded.Data["first"].Data);
                if (secondWrite)
                    Assert.Equal(second.Data, loaded.Data["second"].Data);
                await probe.ExpectMsgAsync<LoadAllCompleted>();
            }
            finally
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory, recursive: true);
            }
        }
    }
}
