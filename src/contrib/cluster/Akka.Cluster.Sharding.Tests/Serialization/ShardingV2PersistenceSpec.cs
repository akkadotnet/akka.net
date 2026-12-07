// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Sharding.Internal;
using Akka.Cluster.Configuration;
using Akka.Cluster.Tools.Singleton;
using Akka.Configuration;
using Akka.TestKit;
using Google.Protobuf;
using Xunit;
using ActorTestKit = Akka.TestKit.Xunit.TestKit;
using ProtoStarted = Akka.Cluster.Sharding.Serialization.Proto.Msg.EntityStarted;
using ProtoStopped = Akka.Cluster.Sharding.Serialization.Proto.Msg.EntityStopped;
using static Akka.Cluster.Sharding.ShardCoordinator;

namespace Akka.Cluster.Sharding.Tests;

public sealed class ShardingV2PersistenceSpec : AkkaSpec
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly ITestOutputHelper _output;
    public ShardingV2PersistenceSpec(ITestOutputHelper output) : base(output)
    {
        _output = output;
    }

    [Fact(DisplayName = "Should_RecoverStoredEntityEvents_When_V2IsEnabledThenDisabledAcrossSystems")]
    public Task Should_RecoverStoredEntityEvents_When_V2IsEnabledThenDisabledAcrossSystems() => VerifyRecovery(false);

    [Fact(DisplayName = "Should_RecoverRealEntitySnapshots_When_V2IsEnabledThenDisabledAcrossSystems")]
    public Task Should_RecoverRealEntitySnapshots_When_V2IsEnabledThenDisabledAcrossSystems() => VerifyRecovery(true);

    [Fact(DisplayName = "Should_RecoverLegacySingleEntityEvents_When_V2IsEnabled")]
    public async Task Should_RecoverLegacySingleEntityEvents_When_V2IsEnabled()
    {
        const string typeName = "historical-entities";
        const string persistenceId = "/sharding/historical-entitiesShard/s1";
        var directory = Directory.CreateTempSubdirectory("akka-sharding-historical-entities-");
        try
        {
            ShardingV2FileJournal.WriteRecords(directory.FullName, persistenceId,
            [
                new(1, 13, "CB", new ProtoStarted { EntityId = "survivor" }.ToByteArray(), "", "legacy", 0),
                new(2, 13, "CB", new ProtoStarted { EntityId = "removed" }.ToByteArray(), "", "legacy", 0),
                new(3, 13, "CD", new ProtoStopped { EntityId = "removed" }.ToByteArray(), "", "legacy", 0)
            ]);

            await using var kit = new ActorTestKit(StoreConfig(directory.FullName, enabled: true, snapshotAfter: int.MaxValue),
                "sharding-historical-recovery", _output);
            var settings = ClusterShardingSettings.Create(kit.Sys);
            var store = kit.Sys.ActorOf(EventSourcedRememberEntitiesShardStore.Props(typeName, "s1", settings));
            await AssertEntities(kit, store, "survivor");

            await Update(kit, store, ["new"], []);
            var latest = ShardingV2FileJournal.ReadRecords(directory.FullName, persistenceId).Last();
            Assert.Equal((4L, 53, "CE"), (latest.SequenceNr, latest.SerializerId, latest.Manifest));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private async Task VerifyRecovery(bool snapshots)
    {
        var directory = Path.Combine(Path.GetTempPath(), "akka-sharding-v2-" + Guid.NewGuid().ToString("N"));
        var typeName = "entities-" + Guid.NewGuid().ToString("N");
        var persistenceId = $"/sharding/{typeName}Shard/s1";
        Directory.CreateDirectory(directory);
        try
        {
            await WithSystem(false, async (kit, store) =>
            {
                await AssertEntities(kit, store);
                await Update(kit, store, ["legacy"], []);
                await AssertEntities(kit, store, "legacy");
                if (snapshots) await SnapshotCommitted(kit, 1, 13);
            });
            var historical = ShardingV2FileJournal.ReadRecords(directory, persistenceId).Single();
            Assert.Equal(13, historical.SerializerId);
            Assert.Equal("CE", historical.Manifest);

            await WithSystem(true, async (kit, store) =>
            {
                await AssertEntities(kit, store, "legacy");
                await Update(kit, store, ["v2"], ["legacy"]);
                await AssertEntities(kit, store, "v2");
                if (snapshots) await SnapshotCommitted(kit, 3, 53);
            });
            Assert.Equal(historical.Bytes, ShardingV2FileJournal.ReadRecords(directory, persistenceId).First().Bytes);

            await WithSystem(false, async (kit, store) =>
            {
                await AssertEntities(kit, store, "v2");
                await Update(kit, store, ["legacy-again"], []);
                await AssertEntities(kit, store, "v2", "legacy-again");
                if (snapshots) await SnapshotCommitted(kit, 4, 13);
            });
            var records = ShardingV2FileJournal.ReadRecords(directory, persistenceId);
            Assert.Equal(new[] { 13, 53, 53, 13 }, records.Select(record => record.SerializerId));
            Assert.Equal(new[] { "CE", "CE", "CF", "CE" }, records.Select(record => record.Manifest));

            async Task WithSystem(bool enabled, Func<ActorTestKit, IActorRef, Task> action)
            {
                var config = StoreConfig(directory, enabled, snapshots ? 1 : int.MaxValue);
                var kit = new ActorTestKit(config, "sharding-format-recovery", _output);
                try
                {
                    var settings = ClusterShardingSettings.Create(kit.Sys);
                    var store = kit.Sys.ActorOf(EventSourcedRememberEntitiesShardStore.Props(typeName, "s1", settings), "store");
                    await action(kit, store);
                }
                finally
                {
                    try
                    {
                        await kit.ShutdownAsync(Timeout, verifySystemShutdown: true);
                    }
                    finally
                    {
                        await kit.DisposeAsync();
                    }
                }
            }

            Task SnapshotCommitted(ActorTestKit kit, long sequenceNr, int id) =>
                AssertSnapshotCommitted(kit, directory, persistenceId, sequenceNr, id, "CA");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact(DisplayName = "Should_RecoverCoordinatorSnapshotsAndEvents_When_WritesMoveToV2")]
    public async Task Should_RecoverCoordinatorSnapshotsAndEvents_When_WritesMoveToV2()
    {
        const string typeName = "snapshot-coordinator";
        const string persistenceId = "/system/sharding/snapshot-coordinatorCoordinator/singleton/coordinator";
        var directory = Directory.CreateTempSubdirectory("akka-sharding-coordinator-v2-");
        var clusterConfig = ConfigurationFactory.ParseString("""
            akka.actor.provider = cluster
            akka.remote.dot-netty.tcp.hostname = "127.0.0.1"
            akka.remote.dot-netty.tcp.port = 0
            akka.cluster.gossip-interval = 200ms
            akka.cluster.leader-actions-interval = 200ms
            akka.cluster.periodic-tasks-initial-delay = 200ms
            """);
        try
        {
            await using var anchor = new ActorTestKit(clusterConfig, "sharding-coordinator-recovery", _output);
            var cluster = Cluster.Get(anchor.Sys);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            await cluster.JoinAsync(cluster.SelfAddress, cancellation.Token);
            var region = anchor.CreateTestProbe();
            var regionPath = region.Ref.Path.ToSerializationFormatWithAddress(cluster.SelfAddress);

            await WithCoordinator(false, [], ["legacy-1", "legacy-2"], 2, 13);
            await WithCoordinator(true, ["legacy-1", "legacy-2"], ["v2-1", "v2-2"], 4, 53);
            await WithCoordinator(false, ["legacy-1", "legacy-2", "v2-1", "v2-2"], [], 0, 0);

            var records = ShardingV2FileJournal.ReadRecords(directory.FullName, persistenceId);
            Assert.Equal(new[] { 13, 13, 13, 53, 53 }, records.Select(record => record.SerializerId));
            Assert.Equal(new[] { "AB", "AF", "AF", "AF", "AF" }, records.Select(record => record.Manifest));

            async Task WithCoordinator(bool enabled, string[] recovered, string[] allocate, long sequenceNr, int id)
            {
                var config = clusterConfig.WithFallback(StoreConfig(directory.FullName, enabled, snapshotAfter: 2));
                await using var kit = new ActorTestKit(config, anchor.Sys.Name, _output);
                var system = (ExtendedActorSystem)kit.Sys;
                await Cluster.Get(system).JoinAsync(cluster.SelfAddress, cancellation.Token);
                var settings = ClusterShardingSettings.Create(system).WithStateStoreMode(StateStoreMode.Persistence);
                var coordinator = system.ActorOf(PersistentShardCoordinator.Props(typeName, settings,
                    ShardAllocationStrategy.LeastShardAllocationStrategy(10, 1)));
                var remoteRegion = system.Provider.ResolveActorRef(regionPath);
                // The coordinator only sends HostShard for allocations it recovered or persisted.
                await foreach (var hosted in region.ExpectMsgAllOfAsync(Timeout,
                    recovered.Select(shard => new HostShard(shard)).ToArray(), cancellation.Token))
                    coordinator.Tell(new ShardStarted(hosted.Shard), remoteRegion);

                if (allocate.Length != 0)
                {
                    await anchor.AwaitAssertAsync(async () =>
                    {
                        coordinator.Tell(new Register(remoteRegion));
                        await region.ExpectMsgAsync<RegisterAck>(TimeSpan.FromSeconds(1), cancellationToken: cancellation.Token);
                    }, Timeout);
                    var requester = kit.CreateTestProbe();
                    foreach (var shard in allocate)
                    {
                        coordinator.Tell(new GetShardHome(shard), requester.Ref);
                        await requester.ExpectMsgAsync(new ShardHome(shard, remoteRegion), Timeout, cancellationToken: cancellation.Token);
                        await region.ExpectMsgAsync(new HostShard(shard), Timeout, cancellationToken: cancellation.Token);
                        coordinator.Tell(new ShardStarted(shard), remoteRegion);
                    }

                    await AssertSnapshotCommitted(kit, directory.FullName, persistenceId, sequenceNr, id, "AA");
                }
                await kit.ShutdownAsync(Timeout, verifySystemShutdown: true);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static Config StoreConfig(string directory, bool enabled, int snapshotAfter) =>
        ConfigurationFactory.ParseString($$"""
            akka.actor.serialization-v2 = {{(enabled ? "on" : "off")}}
            akka.persistence.journal.plugin = sharding-file-journal
            akka.persistence.snapshot-store.plugin = "akka.persistence.snapshot-store.local"
            akka.persistence.snapshot-store.local.dir = "{{Path.Combine(directory, "snapshots").Replace(Path.DirectorySeparatorChar, '/')}}"
            akka.cluster.sharding {
                journal-plugin-id = sharding-file-journal
                snapshot-plugin-id = "akka.persistence.snapshot-store.local"
                snapshot-after = {{snapshotAfter}}
                keep-nr-of-batches = 0
            }
            sharding-file-journal {
                class = "{{typeof(ShardingV2FileJournal).AssemblyQualifiedName}}"
                plugin-dispatcher = "akka.actor.default-dispatcher"
                dir = "{{directory.Replace(Path.DirectorySeparatorChar, '/')}}"
            }
            """).WithFallback(ClusterSharding.DefaultConfig())
            .WithFallback(ClusterSingleton.DefaultConfig()).WithFallback(ClusterConfigFactory.Default())
            .WithFallback(global::Akka.Persistence.Persistence.DefaultConfig());

    private static Task AssertSnapshotCommitted(ActorTestKit kit, string directory, string persistenceId,
        long sequenceNr, int id, string manifest) =>
        kit.AwaitAssertAsync(() =>
        {
            var path = Directory.GetFiles(Path.Combine(directory, "snapshots"),
                    $"snapshot-{Uri.EscapeDataString(persistenceId)}-{sequenceNr}-*")
                .Single(path => !path.EndsWith(".tmp", StringComparison.Ordinal));
            Assert.Equal((id, manifest), ReadSnapshotPayload(path));
            // Recovery has to load this snapshot to see the events tombstoned through this sequence number.
            Assert.Equal(sequenceNr, ShardingV2FileJournal.ReadDeletedTo(directory, persistenceId));
        }, Timeout, TimeSpan.FromMilliseconds(50));

    private static async Task Update(ActorTestKit kit, IActorRef store, string[] started, string[] stopped)
    {
        var probe = kit.CreateTestProbe();
        store.Tell(new RememberEntitiesShardStore.Update(started.ToImmutableHashSet(), stopped.ToImmutableHashSet()), probe.Ref);
        var ack = await probe.ExpectMsgAsync<RememberEntitiesShardStore.UpdateDone>(Timeout);
        Assert.True(ack.Started.SetEquals(started));
        Assert.True(ack.Stopped.SetEquals(stopped));
    }

    private static async Task AssertEntities(ActorTestKit kit, IActorRef store, params string[] expected)
    {
        var probe = kit.CreateTestProbe();
        store.Tell(RememberEntitiesShardStore.GetEntities.Instance, probe.Ref);
        var entities = await probe.ExpectMsgAsync<RememberEntitiesShardStore.RememberedEntities>(Timeout);
        Assert.True(entities.Entities.SetEquals(expected));
    }

    private static (int Id, string Manifest) ReadSnapshotPayload(string path)
    {
        // LocalSnapshotStore's existing PersistenceSnapshotSerializer stores a PersistentPayload.
        // Inspect its id/manifest without referencing Persistence's internal generated protobuf type.
        using var input = new CodedInputStream(File.ReadAllBytes(path));
        var id = 0;
        var manifest = "";
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            switch (tag)
            {
                case 8: id = input.ReadInt32(); break;
                case 26: manifest = input.ReadBytes().ToStringUtf8(); break;
                default: input.SkipLastField(); break;
            }
        }
        return (id, manifest);
    }
}
