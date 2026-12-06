// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Runtime.Serialization;
using System.Text;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster;
using Akka.Cluster.Tools.PublishSubscribe;
using Akka.Configuration;
using Akka.DistributedData.Durable;
using Akka.DistributedData.LightningDB;
using Akka.DistributedData.Serialization;
using Akka.Serialization;
using LightningDB;
using Xunit;
using ActorTestKit = Akka.TestKit.Xunit.TestKit;
using EnvelopeProto = Akka.DistributedData.Serialization.Proto.Msg.DurableDataEnvelope;
using RegisterProto = Akka.DistributedData.Serialization.Proto.Msg.LWWRegister;

namespace Akka.DistributedData.Tests.LightningDb;

public sealed class LmdbLegacySerializationSpec
{
    private const int MapSize = 100 * 1024 * 1024;
    // Captured from real LMDB writes by the released Akka.NET 1.5.76 store. The first row
    // used the default JSON binding for the nested Send; the second loaded the PubSub config.
    private const string LegacyJsonRecord =
        "0AE2010ADA01080212180A140A0F636F756E7465722E6578616D706C6510F81310111A7A0A767B22246964223A2231222C22" +
        "2474797065223A22416B6B612E436C75737465722E546F6F6C732E5075626C6973685375627363726962652E53656E642C20" +
        "416B6B612E436C75737465722E546F6F6C73222C2250617468223A222F757365722F61222C224D657373616765223A226265" +
        "666F7265227D100122400804123C416B6B612E436C75737465722E546F6F6C732E5075626C6973685375627363726962652E" +
        "53656E642C20416B6B612E436C75737465722E546F6F6C73100B220145";
    private const string LegacyPubSubRecord =
        "0AAB010AA301080212180A140A0F636F756E7465722E6578616D706C6510F81310111A430A3C0A072F757365722F611A310A" +
        "066265666F726510111A2553797374656D2E537472696E672C2053797374656D2E507269766174652E436F72654C69621009" +
        "22014322400804123C416B6B612E436C75737465722E546F6F6C732E5075626C6973685375627363726962652E53656E642C" +
        "20416B6B612E436C75737465722E546F6F6C73100B220145";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly ITestOutputHelper _output;

    public LmdbLegacySerializationSpec(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Should_RecoverLegacyAndFramedRecords_When_TheWriterBindingChanges")]
    [InlineData("off")]
    [InlineData("10ms")]
    public async Task Should_RecoverLegacyAndFramedRecords_When_TheWriterBindingChanges(string writeBehind)
    {
        const string systemName = "lmdb-v2-recovery";
        var directory = Directory.CreateTempSubdirectory("akka-lmdb-v2-");
        var node = new UniqueAddress(new Address("akka.tcp", systemName, "counter.example", 2552), 17);
        var before = new DurableDataEnvelope(
            new LWWRegister<Send>(node, new Send("/user/a", "before"), 1));
        var after = new DurableDataEnvelope(
            new LWWRegister<Send>(node, new Send("/user/b", "after"), 2));
        try
        {
            var legacyJson = Convert.FromHexString(LegacyJsonRecord);
            var legacyPubSub = Convert.FromHexString(LegacyPubSubRecord);
            WriteHeaderlessRecord(directory.FullName, "legacy-json", legacyJson);
            WriteHeaderlessRecord(directory.FullName, "legacy-pubsub", legacyPubSub);

            await WithStore(true, async (kit, store, loaded) =>
            {
                var serialization = kit.Sys.Serialization;
                Assert.Equal(49, serialization.FindSerializerFor(((LWWRegister<Send>)after.Data).Value).Identifier);
                Assert.IsType<ConfiguredSerializer>(serialization.FindSerializerFor(after));
                Assert.Equal(2, loaded.Count);
                Assert.Equal(before, loaded["legacy-json"]);
                Assert.Equal(before, loaded["legacy-pubsub"]);
                await Store(kit, store, "after", after);
            });

            var records = ReadRecords(directory.FullName);
            Assert.Equal(legacyJson, records["legacy-json"]);
            Assert.Equal(legacyPubSub, records["legacy-pubsub"]);
            Assert.Equal(3, records.Count);
            var record = records["after"];
            Assert.Equal(0, record[0]);
            Assert.Equal(1, record[1]);
            Assert.Equal(ConfiguredSerializer.Id, BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(2)));
            var manifestLength = BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(6));
            Assert.Equal(ConfiguredSerializer.RecordManifest, Encoding.UTF8.GetString(record.AsSpan(10, manifestLength)));

            var envelope = EnvelopeProto.Parser.ParseFrom(record.AsSpan(10 + manifestLength));
            Assert.Equal(11, envelope.Data.SerializerId);
            var register = RegisterProto.Parser.ParseFrom(envelope.Data.EnclosedMessage);
            Assert.Equal(49, register.State.SerializerId);

            await WithStore(false, (kit, _, loaded) =>
            {
                Assert.IsType<ReplicatorMessageSerializer>(kit.Sys.Serialization.FindSerializerFor(after));
                Assert.Equal(before, loaded["legacy-json"]);
                Assert.Equal(before, loaded["legacy-pubsub"]);
                Assert.Equal(after, loaded["after"]);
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
            var config = StoreConfig(directory.FullName, writeBehind, enabled);

            await using var kit = new ActorTestKit(config, systemName, _output);
            var store = kit.Sys.ActorOf(LmdbDurableStore.Props(
                config.GetConfig("akka.cluster.distributed-data.durable")));
            var probe = kit.CreateTestProbe();
            store.Tell(LoadAll.Instance, probe.Ref);
            var first = await probe.ExpectMsgAsync<object>(Timeout);
            var data = ImmutableDictionary<string, DurableDataEnvelope>.Empty;
            if (first is LoadData loaded)
            {
                data = loaded.Data;
                await probe.ExpectMsgAsync<LoadAllCompleted>(Timeout);
            }
            else
            {
                Assert.IsType<LoadAllCompleted>(first);
            }

            await verify(kit, store, data);
            await kit.ShutdownAsync(Timeout, verifySystemShutdown: true);
        }
    }

    [Fact(DisplayName = "Should_FailLmdbRecovery_When_AFramedSerializerReturnsNull")]
    public async Task Should_FailLmdbRecovery_When_AFramedSerializerReturnsNull()
    {
        var directory = Directory.CreateTempSubdirectory("akka-lmdb-null-envelope-");
        var config = StoreConfig(directory.FullName, "off", enabled: true);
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

    private static Config StoreConfig(string directory, string writeBehind, bool enabled)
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

        if (enabled)
        {
            config = ConfigurationFactory.ParseString($$"""
                akka.actor.serialization-bindings {
                    "{{typeof(DurableDataEnvelope).AssemblyQualifiedName}}" = lmdb-test
                }
                """).WithFallback(config);
        }
        return config;
    }

    private static async Task Store(ActorTestKit kit, IActorRef store, string key, DurableDataEnvelope data)
    {
        var probe = kit.CreateTestProbe();
        store.Tell(new Store(key, data, new StoreReply("stored", "failed", probe.Ref)));
        Assert.Equal("stored", await probe.ExpectMsgAsync<string>(Timeout));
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
