// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster;
using Akka.Cluster.Tools.PublishSubscribe;
using Akka.Configuration;
using Akka.DistributedData.Durable;
using Akka.DistributedData.LightningDB;
using Akka.DistributedData.Serialization;
using Akka.TestKit;
using LightningDB;
using Xunit;
using ActorTestKit = Akka.TestKit.Xunit.TestKit;
using EnvelopeProto = Akka.DistributedData.Serialization.Proto.Msg.DurableDataEnvelope;
using RegisterProto = Akka.DistributedData.Serialization.Proto.Msg.LWWRegister;

namespace Akka.DistributedData.Tests.LightningDb;

public sealed class LmdbLegacySerializationSpec : AkkaSpec
{
    private const int MapSize = 100 * 1024 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly ITestOutputHelper _output;

    public LmdbLegacySerializationSpec(ITestOutputHelper output) : base(output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Should_KeepHeaderlessRecordsReadable_When_AStoredPayloadUsesV2OnTheNetwork")]
    [InlineData("off")]
    [InlineData("10ms")]
    public async Task Should_KeepHeaderlessRecordsReadable_When_AStoredPayloadUsesV2OnTheNetwork(string writeBehind)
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
            await WithStore(false, async (kit, store, loaded) =>
            {
                Assert.Empty(loaded);
                Assert.Equal(12, kit.Sys.Serialization.FindSerializerFor(before).Identifier);
                Assert.Equal(11, kit.Sys.Serialization.FindSerializerFor(before.Data).Identifier);
                Assert.Equal(9, kit.Sys.Serialization.FindSerializerFor(((LWWRegister<Send>)before.Data).Value).Identifier);
                await Store(kit, store, "before", before);
            });

            var historical = ReadRecords(directory.FullName)["before"];
            await WithStore(true, async (kit, store, loaded) =>
            {
                Assert.Equal(52, kit.Sys.Serialization.FindSerializerFor(before).Identifier);
                Assert.Equal(51, kit.Sys.Serialization.FindSerializerFor(before.Data).Identifier);
                Assert.Equal(49, kit.Sys.Serialization.FindSerializerFor(((LWWRegister<Send>)before.Data).Value).Identifier);
                Assert.Equal(before, Assert.Single(loaded).Value);
                await Store(kit, store, "after", after);
            });

            var records = ReadRecords(directory.FullName);
            Assert.Equal(historical, records["before"]);
            Assert.Equal(2, records.Count);
            foreach (var record in records.Values)
            {
                var envelope = EnvelopeProto.Parser.ParseFrom(record);
                Assert.Equal(11, envelope.Data.SerializerId);
                var register = RegisterProto.Parser.ParseFrom(envelope.Data.EnclosedMessage);
                Assert.Equal(9, register.State.SerializerId);
            }

            await WithStore(false, (kit, _, loaded) =>
            {
                Assert.Equal(before, loaded["before"]);
                Assert.Equal(after, loaded["after"]);
                var oldSerializer = new ReplicatorMessageSerializer((ExtendedActorSystem)kit.Sys);
                Assert.Equal(oldSerializer.ToBinary(before), records["before"]);
                Assert.Equal(oldSerializer.ToBinary(after), records["after"]);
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
                akka.actor.provider = remote
                akka.remote.dot-netty.tcp.port = 0
                akka.cluster.distributed-data.durable.lmdb {
                    dir = "{{directory.FullName.Replace('\\', '/')}}"
                    map-size = 100 MiB
                    write-behind-interval = {{writeBehind}}
                }
                """).WithFallback(DistributedData.DefaultConfig());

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
