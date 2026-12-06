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
        const string systemName = "lmdb-v2-recovery";
        var directory = Directory.CreateTempSubdirectory("akka-lmdb-v2-");
        var node = new UniqueAddress(new Address("akka.tcp", systemName, "counter.example", 2552), 17);
        var before = new DurableDataEnvelope(
            new LWWRegister<Send>(node, new Send("/user/a", "before"), 1));
        var after = new DurableDataEnvelope(
            new LWWRegister<Send>(node, new Send("/user/b", "after"), 2));
        try
        {
            var historical = Array.Empty<byte>();
            var expectedPayload = Array.Empty<byte>();
            await WithStore(false, (kit, _, loaded) =>
            {
                Assert.Empty(loaded);
                var serializer = new ReplicatorMessageSerializer((ExtendedActorSystem)kit.Sys);
                historical = serializer.ToBinary(before);
                return Task.CompletedTask;
            });
            WriteHeaderlessRecord(directory.FullName, "before", historical);

            await WithStore(true, async (kit, store, loaded) =>
            {
                var serialization = kit.Sys.Serialization;
                Assert.Equal(49, serialization.FindSerializerFor(((LWWRegister<Send>)after.Data).Value).Identifier);
                var writer = serialization.FindSerializerFor(after);
                Assert.Equal(useConfiguredSerializer ? ConfiguredSerializer.Id : 52, writer.Identifier);
                Assert.Equal(51, serialization.FindSerializerFor(after.Data).Identifier);
                expectedPayload = writer.ToBinary(after);
                Assert.Equal(before, Assert.Single(loaded).Value);
                await Store(kit, store, "after", after);
            });

            var records = ReadRecords(directory.FullName);
            Assert.Equal(historical, records["before"]);
            var historicalEnvelope = EnvelopeProto.Parser.ParseFrom(historical);
            var historicalRegister = RegisterProto.Parser.ParseFrom(historicalEnvelope.Data.EnclosedMessage);
            Assert.Equal(11, historicalEnvelope.Data.SerializerId);
            Assert.Equal(9, historicalRegister.State.SerializerId);

            Assert.Equal(2, records.Count);
            var record = records["after"];
            Assert.Equal(0, record[0]);
            Assert.Equal(1, record[1]);
            Assert.Equal(useConfiguredSerializer ? ConfiguredSerializer.Id : 52,
                BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(2)));
            var manifestLength = BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(6));
            Assert.Equal(useConfiguredSerializer ? ConfiguredSerializer.RecordManifest : "P",
                Encoding.UTF8.GetString(record.AsSpan(10, manifestLength)));
            Assert.Equal(expectedPayload, record[(10 + manifestLength)..]);

            if (useConfiguredSerializer)
            {
                var envelope = EnvelopeProto.Parser.ParseFrom(expectedPayload);
                Assert.Equal(51, envelope.Data.SerializerId);
            }

            await WithStore(false, (kit, _, loaded) =>
            {
                Assert.IsType<ReplicatorMessageSerializer>(kit.Sys.Serialization.FindSerializerFor(after));
                Assert.Equal(before, loaded["before"]);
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
            var config = ConfigurationFactory.ParseString($$"""
                akka.actor.serialization-v2 = {{(enabled ? "on" : "off")}}
                akka.actor.serializers.lmdb-test = "{{typeof(ConfiguredSerializer).AssemblyQualifiedName}}"
                akka.actor.provider = remote
                akka.remote.dot-netty.tcp.port = 0
                akka.cluster.distributed-data.durable.lmdb {
                    dir = "{{directory.FullName.Replace('\\', '/')}}"
                    map-size = 100 MiB
                    write-behind-interval = {{writeBehind}}
                }
                """).WithFallback(DistributedData.DefaultConfig());

            if (enabled && useConfiguredSerializer)
            {
                config = ConfigurationFactory.ParseString($$"""
                    akka.actor.serialization-bindings {
                        "{{typeof(DurableDataEnvelope).AssemblyQualifiedName}}" = lmdb-test
                    }
                    """).WithFallback(config);
            }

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
        using var database = transaction.OpenDatabase(LmdbDurableStore.DatabaseName);
        transaction.Put(database, Encoding.UTF8.GetBytes(key), bytes);
        transaction.Commit();
    }

    public sealed class ConfiguredSerializer(ExtendedActorSystem system) : SerializerWithStringManifest(system)
    {
        internal const int Id = 887162;
        internal const string RecordManifest = "envelope-雪";
        private readonly ReplicatorMessageSerializer _legacy = new(system);

        public override int Identifier => Id;
        public override string Manifest(object o) => RecordManifest;
        public override byte[] ToBinary(object obj) => _legacy.ToBinary(obj);

        public override object FromBinary(byte[] bytes, string manifest)
        {
            if (manifest != RecordManifest)
                throw new SerializationException($"Unexpected manifest {manifest}.");
            return _legacy.FromBinary(bytes, "P");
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
