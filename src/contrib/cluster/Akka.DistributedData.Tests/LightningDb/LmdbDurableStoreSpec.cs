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
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.DistributedData.Durable;
using Akka.DistributedData.LightningDB;
using Akka.DistributedData.Serialization;
using Akka.Serialization;
using Akka.TestKit.Configs;
using LightningDB;
using Xunit;

namespace Akka.DistributedData.Tests.LightningDb
{
    public class LmdbDurableStoreSpec
    {
        private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(5);
        private readonly ITestOutputHelper _output;

        private static readonly Config BaseConfig = ConfigurationFactory.ParseString(@"
            akka.actor.provider = cluster
            akka.remote.dot-netty.tcp.port = 0
            akka.cluster.distributed-data.durable.lmdb.map-size = 100 MiB")
            .WithFallback(DistributedData.DefaultConfig());

        public LmdbDurableStoreSpec(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public async Task Lmdb_should_not_throw_when_opening_existing_directory()
        {
            var directory = Directory.CreateTempSubdirectory("akka-lmdb-existing-");
            try
            {
                var config = StoreConfig(directory, "off");
                await using var kit = new TestKit.Xunit.TestKit(config, output: _output);
                var probe = kit.CreateTestProbe();
                await StartStoreAsync(kit, probe);
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }

        // The default directory name is where existing nodes keep their durable data. If it changes,
        // an upgraded node starts empty.
        [Theory(DisplayName = "Should_KeepTheDefaultDirectoryName_When_SerializationV2MovesTheReplicator")]
        [InlineData("off", "off", "/user/ddataReplicator")]
        [InlineData("off", "on", "/user/ddataReplicatorSupervisor")]
        [InlineData("on", "off", "/system/ddataReplicator")]
        [InlineData("on", "on", "/system/ddataReplicatorSupervisor")]
        public async Task Should_KeepTheDefaultDirectoryName_When_SerializationV2MovesTheReplicator(
            string serializationV2, string recreateOnFailure, string expectedPath)
        {
            var directory = Directory.CreateTempSubdirectory("akka-lmdb-default-name-");
            try
            {
                var prefix = Path.Combine(directory.FullName, "ddata");
                var config = ConfigurationFactory.ParseString($$"""
                    akka.actor.serialization-v2 = {{serializationV2}}
                    akka.cluster.distributed-data {
                        recreate-on-failure = {{recreateOnFailure}}
                        durable.keys = ["*"]
                        durable.lmdb.dir = "{{prefix.Replace('\\', '/')}}"
                    }
                    """).WithFallback(BaseConfig);
                await using var kit = new TestKit.Xunit.TestKit(config, output: _output);

                var replicator = DistributedData.Get(kit.Sys).Replicator;
                Assert.Equal(expectedPath, replicator.Path.ToStringWithoutAddress());

                var port = Cluster.Cluster.Get(kit.Sys).SelfAddress.Port;
                var expectedDirectory = $"{prefix}-{kit.Sys.Name}-ddataReplicator-{port}";
                await kit.AwaitAssertAsync(
                    () => Assert.Equal(expectedDirectory, Assert.Single(directory.GetDirectories()).FullName),
                    ReplyTimeout);
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }

        [Theory(DisplayName = "Should_WriteFramedRecords_When_TheSerializerWritesDirectlyToTheBuffer")]
        [InlineData(false, true, false)]
        [InlineData(true, false, false)]
        [InlineData(true, true, false)]
        [InlineData(true, false, true)]
        public async Task Should_WriteFramedRecords_When_TheSerializerWritesDirectlyToTheBuffer(
            bool writeBehind, bool secondWrite, bool flushOnShutdown)
        {
            var directory = Directory.CreateTempSubdirectory("akka-lmdb-direct-writer-");
            var interval = TimeSpan.FromSeconds(1);
            var midpoint = interval / 2;
            var config = ConfigurationFactory.ParseString($$"""
                akka.actor.serialization-v2 = on
                akka.actor.serializers.lmdb-test = "{{typeof(DirectWriterSerializer).AssemblyQualifiedName}}"
                akka.actor.serialization-bindings {
                    "{{typeof(DurableDataEnvelope).AssemblyQualifiedName}}" = lmdb-test
                }
                """).WithFallback(StoreConfig(directory, writeBehind ? "1s" : "off"))
                .WithFallback(TestConfigs.TestSchedulerConfig);

            try
            {
                await using var kit = new TestKit.Xunit.TestKit(config, output: _output);
                var probe = kit.CreateTestProbe();
                var store = await StartStoreAsync(kit, probe);
                var scheduler = (TestKit.TestScheduler)kit.Sys.Scheduler;
                var reply = new StoreReply("stored", "failed", probe.Ref);
                var node = Cluster.Cluster.Get(kit.Sys).SelfUniqueAddress;
                var large = new DurableDataEnvelope(new LWWRegister<string>(node, new string('a', 1024), 1));
                var small = new DurableDataEnvelope(GCounter.Empty);
                var legacy = new ReplicatorMessageSerializer((ExtendedActorSystem)kit.Sys);
                var largePayload = legacy.ToBinary(large);
                var smallPayload = legacy.ToBinary(small);

                probe.Send(store, new Store("large-雪", large, reply));
                await probe.ExpectMsgAsync("stored", ReplyTimeout);
                if (secondWrite)
                {
                    if (writeBehind)
                        scheduler.Advance(midpoint);
                    probe.Send(store, new Store("small-雪", small, reply));
                    await probe.ExpectMsgAsync("stored", ReplyTimeout);
                }

                if (flushOnShutdown)
                {
                    // Leave the virtual timer pending so only PostStop can flush this write.
                    probe.Watch(store);
                    kit.Sys.Stop(store);
                    await probe.ExpectTerminatedAsync(store, ReplyTimeout);
                }
                else if (writeBehind)
                {
                    // Advance only to the first write's deadline, then wait for the timer's mailbox turn.
                    scheduler.Advance(secondWrite ? midpoint : interval);
                    probe.Send(store, new Identify("flush"));
                    await probe.ExpectMsgAsync<ActorIdentity>(identity => identity.Subject == store, ReplyTimeout);
                }

                using var environment = new LightningEnvironment(directory.FullName) { MaxDatabases = 1 };
                environment.Open(EnvironmentOpenFlags.NoLock | EnvironmentOpenFlags.ReadOnly);
                using var transaction = environment.BeginTransaction(TransactionBeginFlags.ReadOnly);
                using var database = transaction.OpenDatabase(LmdbDurableStore.DatabaseName);
                AssertRecord(transaction, database, "large-雪", largePayload);
                if (secondWrite)
                    AssertRecord(transaction, database, "small-雪", smallPayload);
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }

        private static Config StoreConfig(DirectoryInfo directory, string writeBehind) =>
            ConfigurationFactory.ParseString($$"""
                akka.cluster.distributed-data.durable.lmdb {
                    dir = "{{directory.FullName.Replace('\\', '/')}}"
                    write-behind-interval = {{writeBehind}}
                }
                """).WithFallback(BaseConfig);

        private static async Task<IActorRef> StartStoreAsync(TestKit.Xunit.TestKit kit, TestKit.TestProbe probe)
        {
            var config = kit.Sys.Settings.Config.GetConfig("akka.cluster.distributed-data.durable");
            var store = kit.Sys.ActorOf(LmdbDurableStore.Props(config));
            probe.Send(store, LoadAll.Instance);
            await probe.ExpectMsgAsync<LoadAllCompleted>(ReplyTimeout);
            return store;
        }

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
