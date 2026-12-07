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
            var shardingKeys = GoldenRows.Sharding().Keys.ToHashSet(StringComparer.Ordinal);
            var fixture = SeedLegacyRecords(directory.FullName, shardingKeys);
            Assert.Equal(shardingKeys.Count, fixture.Count);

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
            var reader = new MessagePackReader(payload);
            Assert.Equal(2, reader.ReadMapHeader());
            Assert.Equal(1, reader.ReadInt32()); // Envelope data.
            Assert.Equal(3, reader.ReadMapHeader());
            Assert.Equal(1, reader.ReadInt32()); // Payload serializer ID.
            Assert.Equal(51, reader.ReadInt32());
            Assert.Equal(2, reader.ReadInt32()); // Payload manifest.
            Assert.Equal("E", reader.ReadString());
            Assert.Equal(3, reader.ReadInt32()); // Payload bytes.
            register = reader.ReadBytes()!.Value.ToArray();
        }

        var registerReader = new MessagePackReader(register);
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

    private static Dictionary<string, byte[]> SeedLegacyRecords(string directory, HashSet<string>? keys = null)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "lmdb-1.5.76", GoldenRows.FileName);
        var records = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(path))
        {
            var pair = line.Split('\t');
            var key = pair[0];
            if (keys is not null && !keys.Contains(key))
                continue;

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
        environment.Open(EnvironmentOpenFlags.NoLock);
        using var transaction = environment.BeginTransaction(TransactionBeginFlags.ReadOnly);
        using var database = transaction.OpenDatabase(LmdbDurableStore.DatabaseName);
        using var cursor = transaction.CreateCursor(database);
        var records = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (key, value) in cursor.AsEnumerable())
            records.Add(Encoding.UTF8.GetString(key.CopyToNewArray()), value.CopyToNewArray());
        return records;
    }
}
