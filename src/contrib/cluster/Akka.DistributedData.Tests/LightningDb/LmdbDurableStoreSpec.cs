//-----------------------------------------------------------------------
// <copyright file="LmdbDurableStoreSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.DistributedData.Durable;
using Akka.DistributedData.LightningDB;
using Akka.DistributedData.Serialization;
using Akka.Event;
using Akka.Serialization;
using LightningDB;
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

        [Theory(DisplayName = "Should_WriteFramedRecords_When_TheSerializerWritesDirectlyToTheBuffer")]
        [InlineData("off")]
        [InlineData("10ms")]
        public async Task Should_WriteFramedRecords_When_TheSerializerWritesDirectlyToTheBuffer(string writeBehind)
        {
            var directory = Directory.CreateTempSubdirectory("akka-lmdb-direct-writer-");
            var timeout = TimeSpan.FromSeconds(10);
            var config = ConfigurationFactory.ParseString($$"""
                akka.actor.serialization-v2 = on
                akka.actor.serializers.lmdb-test = "{{typeof(DirectWriterSerializer).AssemblyQualifiedName}}"
                akka.actor.serialization-bindings {
                    "{{typeof(DurableDataEnvelope).AssemblyQualifiedName}}" = lmdb-test
                }
                akka.cluster.distributed-data.durable.lmdb {
                    dir = "{{directory.FullName.Replace('\\', '/')}}"
                    write-behind-interval = {{writeBehind}}
                }
                """).WithFallback(BaseConfig);

            try
            {
                await using var kit = new TestKit.Xunit.TestKit(config, output: _output);
                var store = kit.Sys.ActorOf(LmdbDurableStore.Props(
                    config.GetConfig("akka.cluster.distributed-data.durable")));
                var probe = kit.CreateTestProbe();
                store.Tell(LoadAll.Instance, probe.Ref);
                await probe.ExpectMsgAsync<LoadAllCompleted>(timeout);

                var node = Akka.Cluster.Cluster.Get(kit.Sys).SelfUniqueAddress;
                var large = new DurableDataEnvelope(new LWWRegister<string>(node, new string('a', 1024), 1));
                var small = new DurableDataEnvelope(GCounter.Empty);
                var legacy = new ReplicatorMessageSerializer((ExtendedActorSystem)kit.Sys);
                var largePayload = legacy.ToBinary(large);
                var smallPayload = legacy.ToBinary(small);
                var reply = new StoreReply("stored", "failed", probe.Ref);
                store.Tell(new Store("large-雪", large, reply));
                Assert.Equal("stored", await probe.ExpectMsgAsync<string>(timeout));
                store.Tell(new Store("small-雪", small, reply));
                Assert.Equal("stored", await probe.ExpectMsgAsync<string>(timeout));
                await kit.ShutdownAsync(timeout, verifySystemShutdown: true);

                using var environment = new LightningEnvironment(directory.FullName) { MaxDatabases = 1 };
                environment.Open(EnvironmentOpenFlags.NoLock);
                using var transaction = environment.BeginTransaction(TransactionBeginFlags.ReadOnly);
                using var database = transaction.OpenDatabase(LmdbDurableStore.DatabaseName);
                AssertRecord(transaction, database, "large-雪", largePayload);
                AssertRecord(transaction, database, "small-雪", smallPayload);
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }

        [Fact(DisplayName = "Should_FlushSingleStore_When_WriteBehindIntervalElapses")]
        public async Task Should_FlushSingleStore_When_WriteBehindIntervalElapses()
        {
            var directory = Directory.CreateTempSubdirectory("akka-lmdb-write-behind-single-");
            var timeout = TimeSpan.FromSeconds(10);
            var config = WriteBehindConfig(directory, "200ms");

            try
            {
                await using var kit = new TestKit.Xunit.TestKit(config, output: _output);
                var store = await StartStoreAsync(kit, config, timeout);
                var flushes = SubscribeToDebugLog(kit);
                var probe = kit.CreateTestProbe();

                store.Tell(new Store("single-key", new DurableDataEnvelope(GCounter.Empty),
                    new StoreReply("stored", "failed", probe.Ref)));
                Assert.Equal("stored", await probe.ExpectMsgAsync<string>(timeout));

                // No second Store and no stop: the interval alone must flush the pending write.
                await ExpectFlushAsync(flushes, TimeSpan.FromSeconds(5));

                using var environment = new LightningEnvironment(directory.FullName) { MaxDatabases = 1 };
                environment.Open(EnvironmentOpenFlags.NoLock | EnvironmentOpenFlags.ReadOnly);
                using var transaction = environment.BeginTransaction(TransactionBeginFlags.ReadOnly);
                using var database = transaction.OpenDatabase(LmdbDurableStore.DatabaseName);
                var (result, _, _) = transaction.Get(database, Encoding.UTF8.GetBytes("single-key"));
                Assert.Equal(MDBResultCode.Success, result);
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }

        [Fact(DisplayName = "Should_FlushPendingStores_When_StoresKeepArrivingWithinTheInterval")]
        public async Task Should_FlushPendingStores_When_StoresKeepArrivingWithinTheInterval()
        {
            var directory = Directory.CreateTempSubdirectory("akka-lmdb-write-behind-busy-");
            var timeout = TimeSpan.FromSeconds(10);
            var config = WriteBehindConfig(directory, "300ms");

            try
            {
                await using var kit = new TestKit.Xunit.TestKit(config, output: _output);
                var store = await StartStoreAsync(kit, config, timeout);
                var flushes = SubscribeToDebugLog(kit);

                using var stopWriting = new CancellationTokenSource();
                var envelope = new DurableDataEnvelope(GCounter.Empty);
                var writer = Task.Run(async () =>
                {
                    for (var i = 0; !stopWriting.IsCancellationRequested; i++)
                    {
                        store.Tell(new Store($"key-{i}", envelope, null));
                        await Task.Delay(TimeSpan.FromMilliseconds(50));
                    }
                });

                try
                {
                    // A Store every 50ms must not keep pushing the 300ms flush back.
                    await ExpectFlushAsync(flushes, TimeSpan.FromSeconds(3));
                }
                finally
                {
                    stopWriting.Cancel();
                    await writer;
                }
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }

        private static Config WriteBehindConfig(DirectoryInfo directory, string writeBehindInterval) =>
            ConfigurationFactory.ParseString($$"""
                akka.loglevel = DEBUG
                akka.cluster.distributed-data.durable.lmdb {
                    dir = "{{directory.FullName.Replace('\\', '/')}}"
                    write-behind-interval = {{writeBehindInterval}}
                }
                """).WithFallback(BaseConfig);

        private static async Task<IActorRef> StartStoreAsync(TestKit.Xunit.TestKit kit, Config config, TimeSpan timeout)
        {
            var store = kit.Sys.ActorOf(LmdbDurableStore.Props(config.GetConfig("akka.cluster.distributed-data.durable")));
            var probe = kit.CreateTestProbe();
            store.Tell(LoadAll.Instance, probe.Ref);
            await probe.ExpectMsgAsync<LoadAllCompleted>(timeout);
            return store;
        }

        private static TestKit.TestProbe SubscribeToDebugLog(TestKit.Xunit.TestKit kit)
        {
            var probe = kit.CreateTestProbe();
            kit.Sys.EventStream.Subscribe(probe.Ref, typeof(Debug));
            return probe;
        }

        // LmdbDurableStore logs this at debug level after each write-behind commit.
        private static async Task ExpectFlushAsync(TestKit.TestProbe debugLog, TimeSpan max) =>
            await debugLog.FishForMessageAsync<Debug>(
                debug => debug.Message?.ToString()?.StartsWith("store and commit of") == true, max,
                hint: "write-behind flush");

        private static void AssertRecord(LightningTransaction transaction, LightningDatabase database, string key,
            byte[] payload)
        {
            var (result, _, value) = transaction.Get(database, Encoding.UTF8.GetBytes(key));
            Assert.Equal(MDBResultCode.Success, result);
            var record = value.CopyToNewArray();
            Assert.Equal(0, record[0]);
            Assert.Equal(1, record[1]);
            Assert.Equal(DirectWriterSerializer.Id, BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(2)));
            Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(6)));
            Assert.Equal((byte)'P', record[10]);
            Assert.Equal(payload, record[11..]);
        }

        public sealed class DirectWriterSerializer(ExtendedActorSystem system) : SerializerV2(system)
        {
            internal const int Id = 887163;
            private readonly ReplicatorMessageSerializer _legacy = new(system);

            public override int Identifier => Id;
            public override string Manifest(object obj) => "P";
            public override byte[] ToBinary(object obj) => throw new InvalidOperationException("Expected direct serialization.");

            public override int Serialize(object obj, IBufferWriter<byte> writer)
            {
                var payload = _legacy.ToBinary(obj);
                writer.Write(payload);
                return payload.Length;
            }

            public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest)
                => _legacy.FromBinary(bytes.ToArray(), manifest);
        }
    }
}
