// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Sharding;
using Akka.Cluster.Tools.PublishSubscribe;
using Akka.Configuration;
using Akka.DistributedData.Durable;
using Akka.DistributedData.Internal;
using Akka.DistributedData.LightningDB;
using Akka.DistributedData.Serialization;
using Akka.Serialization;
using LightningDB;
using MessagePack;
using Xunit;
using ActorTestKit = Akka.TestKit.Xunit.TestKit;
using EnvelopeProto = Akka.DistributedData.Serialization.Proto.Msg.DurableDataEnvelope;

namespace Akka.DistributedData.Tests.LightningDb;

public sealed class LmdbLegacySerializationSpec
{
    private const int MapSize = 100 * 1024 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly ITestOutputHelper _output;

    public LmdbLegacySerializationSpec(ITestOutputHelper output)
    {
        _output = output;
    }

    private static string Fixture(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "lmdb-1.5.76", name);

    [Fact(DisplayName = "Should_RecoverAllApplicationValues_When_DirectPropsOmitMigrationMode")]
    public async Task Should_RecoverAllApplicationValues_When_DirectPropsOmitMigrationMode()
    {
        var directory = Directory.CreateTempSubdirectory("akka-lmdb-batches-");
        try
        {
            using (var input = new GZipStream(File.OpenRead(Fixture("large.mdb.gz")), CompressionMode.Decompress))
            using (var output = File.Create(Path.Combine(directory.FullName, "data.mdb")))
                input.CopyTo(output);

            var direct = ConfigurationFactory.ParseString($$"""
                lmdb {
                    dir = "{{directory.FullName.Replace(Path.DirectorySeparatorChar, '/')}}"
                    write-behind-interval = off
                }
                """);
            var config = StoreConfig(directory.FullName, "off", true, false).WithFallback(GoldenNoteSerializer.Binding);
            await using var kit = new ActorTestKit(config, GoldenSharding.SystemName, _output);
            var store = kit.Sys.ActorOf(LmdbDurableStore.Props(direct));
            var probe = kit.CreateTestProbe();
            store.Tell(LoadAll.Instance, probe.Ref);
            var data = (await probe.ExpectMsgAsync<LoadData>(Timeout)).Data;
            await probe.ExpectMsgAsync<LoadAllCompleted>(Timeout);
            Assert.Equal(1500, data.Count);
            for (var i = 0; i < data.Count; i++)
            {
                var key = $"tenant/雪/{i:D4}/" + new string('x', 160);
                var register = Assert.IsType<LWWRegister<GoldenNote>>(data[key].Data);
                Assert.Equal(new string('雪', i % 10 == 0 ? 5000 : 25) + i, register.Value.Text);
            }
            await kit.ShutdownAsync(Timeout, verifySystemShutdown: true);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact(DisplayName = "Should_RejectInvalidMode_When_StartingBeforeDirectoryCreation")]
    public async Task Should_RejectInvalidMode_When_StartingBeforeDirectoryCreation()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var config = ConfigurationFactory.ParseString("akka.cluster.distributed-data.durable.lmdb.migration-mode = invalid")
            .WithFallback(StoreConfig(path, "off", true, false));
        await using var kit = new ActorTestKit(config, GoldenSharding.SystemName, _output);
        await kit.EventFilter.Exception<ActorInitializationException>().ExpectOneAsync(Timeout, () =>
        {
            kit.Sys.ActorOf(LmdbDurableStore.Props(config.GetConfig("akka.cluster.distributed-data.durable")));
            return Task.CompletedTask;
        });
        Assert.False(Directory.Exists(path));
    }

    [Theory(DisplayName = "Should_KeepLegacyFileAndWithholdReplies_When_RecoveryFails")]
    [InlineData("off")]
    [InlineData("auto")] // A missing nested application serializer prevents publication.
    public async Task Should_KeepLegacyFileAndWithholdReplies_When_RecoveryFails(string mode)
    {
        var directory = Directory.CreateTempSubdirectory("akka-lmdb-failed-");
        var path = Path.Combine(directory.FullName, "data.mdb");
        var original = File.ReadAllBytes(Fixture("crdts.mdb"));
        try
        {
            File.WriteAllBytes(path, original);
            var config = StoreConfig(directory.FullName, "off", true, false);
            await using var kit = new ActorTestKit(config, GoldenSharding.SystemName, _output);
            var ddata = config.GetConfig("akka.cluster.distributed-data");
            var sharding = ConfigurationFactory.ParseString($"""
                durable.keys = ["shard-*"]
                durable.lmdb.migration-mode = {mode}
                """).WithFallback(ddata);
            Assert.Equal("auto", ddata.GetString("durable.lmdb.migration-mode"));
            var store = kit.Sys.ActorOf(ReplicatorSettings.Create(sharding).DurableStoreProps);
            var probe = kit.CreateTestProbe();
            var watcher = kit.CreateTestProbe();
            watcher.Watch(store);
            await kit.EventFilter.Exception<LoadFailedException>().ExpectOneAsync(Timeout, () =>
            {
                store.Tell(LoadAll.Instance, probe.Ref);
                store.Tell(new Store("new", new DurableDataEnvelope(GCounter.Empty),
                    new StoreReply("success", "failure", probe.Ref)), probe.Ref);
                return Task.CompletedTask;
            });
            await watcher.ExpectTerminatedAsync(store, Timeout);
            await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));
            Assert.Equal(original, File.ReadAllBytes(path));
            Assert.Equal(mode == "auto", File.Exists(path + ".0.9.bak"));
            Assert.Empty(directory.GetDirectories());
            using var lease = LmdbFiles.Acquire(directory.FullName);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Theory(DisplayName = "Should_ReopenMigratedDatabase_When_UpgradingFromAkka1576")]
    [InlineData("off", true)]
    [InlineData("10ms", false)]
    public async Task Should_ReopenMigratedDatabase_When_UpgradingFromAkka1576(string writeBehind, bool v2)
    {
        var directory = Directory.CreateTempSubdirectory("akka-lmdb-upgrade-");
        var file = Path.Combine(directory.FullName, "data.mdb");
        var original = File.ReadAllBytes(Fixture("crdts.mdb"));
        var expected = GoldenRows.Data();
        var after = new DurableDataEnvelope(GCounter.Empty.Increment(GoldenRows.Node, 42));
        try
        {
            File.WriteAllBytes(file, original);
            await Recover(first: true);
            Assert.Equal(original, File.ReadAllBytes(file + ".0.9.bak"));
            var records = ReadRecords(directory.FullName); // independent LMDB 1.0 reader
            foreach (var line in File.ReadLines(Fixture(GoldenRows.FileName)))
            {
                var row = line.Split('\t');
                if (expected.ContainsKey(row[0]))
                    Assert.Equal(Convert.FromHexString(row[1]), records[row[0]]);
            }
            Assert.Equal(0, records["after"][0]);

            await Recover(first: false);
            Assert.Equal(original, File.ReadAllBytes(file + ".0.9.bak"));
        }
        finally
        {
            directory.Delete(true);
        }

        async Task Recover(bool first)
        {
            var config = StoreConfig(directory.FullName, writeBehind, first ? v2 : !v2, false)
                .WithFallback(GoldenNoteSerializer.Binding);
            await using var kit = new ActorTestKit(config, GoldenSharding.SystemName, _output);
            var store = kit.Sys.ActorOf(LmdbDurableStore.Props(config.GetConfig("akka.cluster.distributed-data.durable")));
            var probe = kit.CreateTestProbe();
            store.Tell(LoadAll.Instance, probe.Ref);
            var data = (await probe.ExpectMsgAsync<LoadData>(Timeout)).Data;
            await probe.ExpectMsgAsync<LoadAllCompleted>(Timeout);
            AssertGoldenRecords(expected, data);
            Assert.Equal(expected.Count + (first ? 0 : 1), data.Count);
            if (first)
                await Store(kit, store, "after", after);
            else
                Assert.Equal(after.DataEnvelope, data["after"].DataEnvelope);
            await kit.ShutdownAsync(Timeout, verifySystemShutdown: true);
        }
    }

    [Theory(DisplayName = "Should_RecoverLegacyAndFramedRecords_When_TheWriterBindingChanges")]
    [InlineData("off", false)]
    [InlineData("10ms", false)]
    [InlineData("off", true)]
    [InlineData("10ms", true)]
    public async Task Should_RecoverLegacyAndFramedRecords_When_TheWriterBindingChanges(
        string writeBehind, bool useConfiguredSerializer)
    {
        var directory = Directory.CreateTempSubdirectory("akka-lmdb-v2-");
        var expected = GoldenRows.Data().Concat(GoldenRows.Sharding()).ToDictionary();
        var after = new DurableDataEnvelope(
            new LWWRegister<Send>(GoldenRows.Node, new Send("/user/b", "after"), 2));
        var writerId = useConfiguredSerializer ? ConfiguredSerializer.Id : 52;
        try
        {
            var fixture = SeedLegacyRecords(directory.FullName);
            var expectedPayload = Array.Empty<byte>();

            await WithStore(true, async (kit, store, loaded) =>
            {
                var serialization = kit.Sys.Serialization;
                Assert.Equal(49, serialization.FindSerializerFor(((LWWRegister<Send>)after.Data).Value).Identifier);
                var writer = serialization.FindSerializerFor(after);
                Assert.Equal(writerId, writer.Identifier);
                Assert.Equal(51, serialization.FindSerializerFor(after.Data).Identifier);
                Assert.Equal(expected.Count, loaded.Count);
                AssertGoldenRecords(expected, loaded);
                expectedPayload = writer.ToBinary(after);
                await Store(kit, store, "after", after);
            });

            var records = ReadRecords(directory.FullName);
            Assert.Equal(fixture.Count + 1, records.Count);
            foreach (var (key, bytes) in fixture)
                Assert.Equal(bytes, records[key]);
            var record = records["after"];
            Assert.Equal(0, record[0]);
            Assert.Equal(1, record[1]);
            Assert.Equal(writerId, BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(2)));
            var manifestLength = BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(6));
            Assert.Equal(useConfiguredSerializer ? ConfiguredSerializer.RecordManifest : "P",
                Encoding.UTF8.GetString(record.AsSpan(10, manifestLength)));
            var payload = record[(10 + manifestLength)..];
            Assert.Equal(expectedPayload, payload);
            AssertRegisterSerializerIds(payload, useConfiguredSerializer);

            await WithStore(false, (kit, _, loaded) =>
            {
                Assert.IsType<ReplicatorMessageSerializer>(kit.Sys.Serialization.FindSerializerFor(after));
                Assert.Equal(expected.Count + 1, loaded.Count);
                AssertGoldenRecords(expected, loaded);
                Assert.Equal(after.DataEnvelope, loaded["after"].DataEnvelope);
                return Task.CompletedTask;
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        async Task WithStore(bool enabled, Func<ActorTestKit, IActorRef,
            ImmutableDictionary<string, DurableDataEnvelope>, Task> verify)
        {
            var config = StoreConfig(directory.FullName, writeBehind, enabled,
                bindConfiguredSerializer: enabled && useConfiguredSerializer).WithFallback(GoldenNoteSerializer.Binding);

            await using var kit = new ActorTestKit(config, GoldenSharding.SystemName, _output);
            var store = kit.Sys.ActorOf(LmdbDurableStore.Props(
                config.GetConfig("akka.cluster.distributed-data.durable")));
            var probe = kit.CreateTestProbe();
            store.Tell(LoadAll.Instance, probe.Ref);
            var loaded = await probe.ExpectMsgAsync<LoadData>(Timeout);
            await probe.ExpectMsgAsync<LoadAllCompleted>(Timeout);

            await verify(kit, store, loaded.Data);
            await kit.ShutdownAsync(Timeout, verifySystemShutdown: true);
        }
    }

    [Theory(DisplayName = "Should_RestartRememberedEntities_When_LmdbContainsLegacyShardingRecords")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Should_RestartRememberedEntities_When_LmdbContainsLegacyShardingRecords(bool serializationV2)
    {
        var directory = Directory.CreateTempSubdirectory("akka-lmdb-legacy-sharding-");
        try
        {
            File.Copy(Fixture("shards.mdb"), Path.Combine(directory.FullName, "data.mdb"));

            await Restart(serializationV2, GoldenSharding.EntityIds, startExtraEntity: serializationV2);
            if (serializationV2)
                await Restart(false, GoldenSharding.EntityIds.Append("east-3"), startExtraEntity: false);

            async Task Restart(bool v2, IEnumerable<string> existing, bool startExtraEntity)
            {
                var config = ConfigurationFactory.ParseString($"akka.actor.serialization-v2 = {(v2 ? "on" : "off")}")
                    .WithFallback(GoldenSharding.Config(directory.FullName));
                await using var kit = new ActorTestKit(config, GoldenSharding.SystemName, _output);
                Assert.Equal(v2 ? 52 : 12,
                    kit.Sys.Serialization.FindSerializerForType(typeof(DurableDataEnvelope)).Identifier);
                Assert.Equal(v2 ? 51 : 11,
                    kit.Sys.Serialization.FindSerializerForType(typeof(ORSet<string>)).Identifier);
                Assert.Equal(v2 ? 53 : 13, ((ExtendedActorSystem)kit.Sys).Serialization
                    .FindSerializerForType(typeof(ShardCoordinator.CoordinatorState)).Identifier);
                var cluster = Akka.Cluster.Cluster.Get(kit.Sys);
                using var cancellation = new CancellationTokenSource(Timeout);
                await cluster.JoinAsync(cluster.SelfAddress, cancellation.Token);

                var started = kit.CreateTestProbe();
                var region = await GoldenSharding.StartAsync(kit.Sys, started.Ref).WaitAsync(cancellation.Token);
                var remaining = existing.ToHashSet(StringComparer.Ordinal);
                for (var count = remaining.Count; count > 0; count--)
                {
                    var id = await started.ExpectMsgAsync<string>(Timeout, cancellationToken: cancellation.Token);
                    Assert.True(remaining.Remove(id), $"Unexpected or duplicate entity startup for {id}.");
                }

                if (startExtraEntity)
                {
                    region.Tell(new ShardingEnvelope("east-3", "start"));
                    await started.ExpectMsgAsync("east-3", Timeout, cancellationToken: cancellation.Token);
                }

                await kit.ShutdownAsync(Timeout, verifySystemShutdown: true);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact(DisplayName = "Should_FailLmdbRecovery_When_AFramedSerializerReturnsNull")]
    public async Task Should_FailLmdbRecovery_When_AFramedSerializerReturnsNull()
    {
        var directory = Directory.CreateTempSubdirectory("akka-lmdb-null-envelope-");
        var config = StoreConfig(directory.FullName, "off", enabled: true, bindConfiguredSerializer: true);
        var storeConfig = config.GetConfig("akka.cluster.distributed-data.durable");
        try
        {
            await using (var writer = new ActorTestKit(config, output: _output))
            {
                var store = writer.Sys.ActorOf(LmdbDurableStore.Props(storeConfig));
                var probe = writer.CreateTestProbe();
                store.Tell(LoadAll.Instance, probe.Ref);
                await probe.ExpectMsgAsync<LoadAllCompleted>(Timeout);
                await Store(writer, store, "framed", new DurableDataEnvelope(GCounter.Empty));
                await writer.ShutdownAsync(Timeout, verifySystemShutdown: true);
            }

            var readerConfig = ConfigurationFactory.ParseString("akka.lmdb-test-null-on-read = on").WithFallback(config);
            await using var reader = new ActorTestKit(readerConfig, output: _output);
            var restartedStore = reader.Sys.ActorOf(LmdbDurableStore.Props(storeConfig));
            var requester = reader.CreateTestProbe();
            await reader.EventFilter.Exception<LoadFailedException>().ExpectOneAsync(Timeout, () =>
            {
                restartedStore.Tell(LoadAll.Instance, requester.Ref);
                return Task.CompletedTask;
            });
            await requester.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(200));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static Config StoreConfig(string directory, string writeBehind, bool enabled, bool bindConfiguredSerializer)
    {
        var config = ConfigurationFactory.ParseString($$"""
            akka.actor.serialization-v2 = {{(enabled ? "on" : "off")}}
            akka.actor.serializers.lmdb-test = "{{typeof(ConfiguredSerializer).AssemblyQualifiedName}}"
            akka.actor.provider = remote
            akka.remote.dot-netty.tcp.port = 0
            akka.cluster.distributed-data.durable.lmdb {
                dir = "{{directory.Replace('\\', '/')}}"
                map-size = 100 MiB
                write-behind-interval = {{writeBehind}}
            }
            """).WithFallback(DistributedData.DefaultConfig());

        if (bindConfiguredSerializer)
        {
            config = ConfigurationFactory.ParseString($$"""
                akka.actor.serialization-bindings {
                    "{{typeof(DurableDataEnvelope).AssemblyQualifiedName}}" = lmdb-test
                }
                """).WithFallback(config);
        }
        return config;
    }

    private static void AssertRegisterSerializerIds(ReadOnlyMemory<byte> payload, bool useConfiguredSerializer)
    {
        ReadOnlyMemory<byte> register;
        if (useConfiguredSerializer)
        {
            var data = EnvelopeProto.Parser.ParseFrom(payload.Span).Data;
            Assert.Equal(51, data.SerializerId);
            register = data.EnclosedMessage.Memory;
        }
        else
        {
            using var reader = new MessagePackReader(payload);
            Assert.Equal(2, reader.ReadMapHeader());
            Assert.Equal(1, reader.ReadInt32()); // Envelope data.
            Assert.Equal(3, reader.ReadMapHeader());
            Assert.Equal(1, reader.ReadInt32()); // Payload serializer ID.
            Assert.Equal(51, reader.ReadInt32());
            Assert.Equal(2, reader.ReadInt32()); // Payload manifest.
            Assert.Equal("E", reader.ReadString());
            Assert.Equal(3, reader.ReadInt32()); // Payload bytes.
            register = reader.ReadBinary();
        }

        using var registerReader = new MessagePackReader(register);
        Assert.Equal(4, registerReader.ReadMapHeader());
        Assert.Equal(1, registerReader.ReadInt32()); // Register element descriptor.
        Assert.Equal(3, registerReader.ReadArrayHeader());
        Assert.Equal((int)CrdtTypeKind.Generated, registerReader.ReadInt32());
        Assert.Equal(49, registerReader.ReadInt32());
    }

    private static async Task Store(ActorTestKit kit, IActorRef store, string key, DurableDataEnvelope data)
    {
        var probe = kit.CreateTestProbe();
        store.Tell(new Store(key, data, new StoreReply("stored", "failed", probe.Ref)));
        Assert.Equal("stored", await probe.ExpectMsgAsync<string>(Timeout));
    }

    private static void AssertGoldenRecords(IReadOnlyDictionary<string, DataEnvelope> expected,
        IReadOnlyDictionary<string, DurableDataEnvelope> loaded)
    {
        foreach (var (key, envelope) in expected)
        {
            Assert.True(loaded.TryGetValue(key, out var actual), $"Missing durable key {key}.");
            Assert.True(envelope.Equals(actual.DataEnvelope),
                $"Durable key {key} recovered as {actual.DataEnvelope}. Expected {envelope}.");
        }
    }

    private static Dictionary<string, byte[]> SeedLegacyRecords(string directory)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "lmdb-1.5.76", GoldenRows.FileName);
        var records = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(path))
        {
            var pair = line.Split('\t');
            var key = pair[0];

            var bytes = Convert.FromHexString(pair[1]);
            Assert.NotEqual(0, bytes[0]);
            records.Add(key, bytes);
            WriteHeaderlessRecord(directory, key, bytes);
        }
        return records;
    }

    private static void WriteHeaderlessRecord(string directory, string key, byte[] bytes)
    {
        using var environment = new LightningEnvironment(directory) { MapSize = MapSize, MaxDatabases = 1 };
        environment.Open(EnvironmentOpenFlags.NoLock);
        using var transaction = environment.BeginTransaction();
        using var database = transaction.OpenDatabase(LmdbDurableStore.DatabaseName,
            new DatabaseConfiguration { Flags = DatabaseOpenFlags.Create });
        transaction.Put(database, Encoding.UTF8.GetBytes(key), bytes);
        transaction.Commit();
    }

    public sealed class ConfiguredSerializer(ExtendedActorSystem system) : SerializerWithStringManifest(system)
    {
        internal const int Id = 887162;
        internal const string RecordManifest = "envelope-雪";
        private readonly ReplicatorMessageSerializer _legacy = new(system);
        private readonly bool _nullOnRead = system.Settings.Config.GetBoolean("akka.lmdb-test-null-on-read", false);

        public override int Identifier => Id;
        public override string Manifest(object o) => RecordManifest;
        public override byte[] ToBinary(object obj) => _legacy.ToBinary(obj);

        public override object FromBinary(byte[] bytes, string manifest)
        {
            if (manifest != RecordManifest)
                throw new SerializationException($"Unexpected manifest {manifest}.");
            return _nullOnRead ? null! : _legacy.FromBinary(bytes, "P");
        }
    }

    private static IReadOnlyDictionary<string, byte[]> ReadRecords(string directory)
    {
        using var environment = new LightningEnvironment(directory) { MapSize = MapSize, MaxDatabases = 1 };
        environment.Open(EnvironmentOpenFlags.NoLock | EnvironmentOpenFlags.ReadOnly);
        using var transaction = environment.BeginTransaction(TransactionBeginFlags.ReadOnly);
        using var database = transaction.OpenDatabase(LmdbDurableStore.DatabaseName);
        using var cursor = transaction.CreateCursor(database);
        var records = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (key, value) in cursor.AsEnumerable())
            records.Add(Encoding.UTF8.GetString(key.CopyToNewArray()), value.CopyToNewArray());
        return records;
    }
}
