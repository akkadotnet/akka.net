// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Internal;
using Akka.Actor.Setup;
using Akka.Cluster;
using Akka.Cluster.Sharding;
using Akka.Cluster.Tools.PublishSubscribe;
using Akka.Configuration;
using Akka.DistributedData;
using Akka.DistributedData.Durable;
using Akka.DistributedData.Internal;
using Akka.DistributedData.LightningDB;
using Akka.DistributedData.Tests.LightningDb;
using Akka.Pattern;
using Akka.Remote;
using LightningDB;

if (args.Length != 1 || !Directory.Exists(args[0]))
{
    Console.Error.WriteLine("Pass an existing output directory for the fixture.");
    return 2;
}

var directory = Directory.CreateTempSubdirectory("akka-lmdb-golden-");
var timeout = TimeSpan.FromSeconds(30);
try
{
    var dataPath = Path.Combine(directory.FullName, "crdts");
    var shardingPath = Path.Combine(directory.FullName, "sharding");
    var rows = GoldenRows.Data();
    await WriteData(dataPath, rows);
    await WriteSharding(shardingPath);

    var shardRows = GoldenRows.Sharding();
    var records = ReadRecords(dataPath).Concat(ReadRecords(shardingPath)).ToDictionary();
    var expected = rows.Concat(shardRows).ToDictionary();
    if (!records.Keys.ToHashSet().SetEquals(expected.Keys) || records.Values.Any(value => value[0] == 0))
        throw new InvalidOperationException("LMDB contains unexpected keys or framed records.");

    await Verify(dataPath, rows);
    await Verify(shardingPath, shardRows);

    // Keep closed physical databases as well as the independent cursor dump.
    File.Copy(Path.Combine(dataPath, "data.mdb"), Path.Combine(args[0], "crdts.mdb"), true);
    File.Copy(Path.Combine(shardingPath, "data.mdb"), Path.Combine(args[0], "shards.mdb"), true);

    var empty = Path.Combine(directory.FullName, "empty");
    await WriteData(empty, new Dictionary<string, DataEnvelope>());
    File.Copy(Path.Combine(empty, "data.mdb"), Path.Combine(args[0], "empty.mdb"), true);

    var large = Path.Combine(directory.FullName, "large");
    var extra = new Dictionary<string, DataEnvelope>();
    for (var i = 0; i < 1500; i++)
    {
        var key = $"tenant/雪/{i:D4}/" + new string('x', 160);
        var note = new GoldenNote(new string('雪', i % 10 == 0 ? 5000 : 25) + i);
        extra.Add(key, new DataEnvelope(new LWWRegister<GoldenNote>(GoldenRows.Node, note, i + 1)));
    }
    await WriteData(large, extra);
    await Verify(large, extra);
    using (var input = File.OpenRead(Path.Combine(large, "data.mdb")))
    using (var output = File.Create(Path.Combine(args[0], "large.mdb.gz")))
    using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize))
        input.CopyTo(gzip);

    var outputPath = Path.Combine(args[0], GoldenRows.FileName);
    var lines = records.OrderBy(pair => pair.Key, StringComparer.Ordinal)
        .Select(pair => $"{pair.Key}\t{Convert.ToHexString(pair.Value)}");
    await File.WriteAllTextAsync(outputPath, string.Join('\n', lines) + "\n");
    Console.WriteLine($"Verified {records.Count} records with Akka.NET {typeof(ActorSystem).Assembly.GetName().Version}.");
    return 0;
}
finally
{
    directory.Delete(recursive: true);
}

async Task WriteData(string path, IReadOnlyDictionary<string, DataEnvelope> rows)
{
    using var cancellation = new CancellationTokenSource(timeout);
    foreach (var pubSub in new[] { false, true })
    {
        var config = StoreConfig(path);
        var system = ActorSystem.Create(GoldenSharding.SystemName, pubSub ? config.WithFallback(DistributedPubSub.DefaultConfig()) : config);
        try
        {
            var store = system.ActorOf(LmdbDurableStore.Props(config.GetConfig("akka.cluster.distributed-data.durable")));
            await Load(store, system, cancellation.Token);

            var serializerId = system.Serialization.FindSerializerForType(typeof(Send)).Identifier;
            if (serializerId != (pubSub ? 9 : 1))
                throw new InvalidOperationException($"Unexpected Send serializer ID {serializerId}.");

            if (system.Serialization.FindSerializerForType(typeof(GoldenNote)).Identifier != GoldenNoteSerializer.Id)
                throw new InvalidOperationException("The golden note serializer is not bound.");

            foreach (var (key, envelope) in rows.Where(row => (row.Key != GoldenRows.JsonKey) == pubSub))
            {
                var ack = await store.Ask<string>(replyTo =>
                    new Store(key, new DurableDataEnvelope(envelope), new StoreReply("stored", "failed", replyTo)),
                    timeout, cancellation.Token);
                if (ack != "stored")
                    throw new InvalidOperationException($"Store failed for {key}.");
            }
        }
        finally
        {
            await system.Terminate().WaitAsync(timeout);
        }
    }
}

async Task WriteSharding(string path)
{
    using var cancellation = new CancellationTokenSource(timeout);
    // Bind an ephemeral port, but give the single node a fixed advertised address and UID.
    var config = ConfigurationFactory.ParseString($"akka.remote.dot-netty.tcp.public-port = {GoldenSharding.WriterPort}")
        .WithFallback(GoldenSharding.Config(path));
    var system = new ActorSystemImpl(GoldenSharding.SystemName, config, ActorSystemSetup.Empty);
    var uid = system.WithExtension<AddressUid, AddressUidExtension>();
    typeof(AddressUid).GetField(nameof(AddressUid.Uid))!.SetValue(uid, GoldenSharding.WriterUid);
    system.Start();
    try
    {
        var cluster = Cluster.Get(system);
        if (!cluster.SelfUniqueAddress.Equals(GoldenSharding.WriterNode))
            throw new InvalidOperationException($"Unexpected sharding node {cluster.SelfUniqueAddress}.");

        await cluster.JoinAsync(cluster.SelfAddress, cancellation.Token);
        var region = await GoldenSharding.StartAsync(system, system.IgnoreRef).WaitAsync(cancellation.Token);
        foreach (var id in GoldenSharding.EntityIds)
        {
            var ack = await region.Ask<ShardRegion.StartEntityAck>(new ShardRegion.StartEntity(id), timeout, cancellation.Token);
            if (ack.EntityId != id || ack.ShardId != GoldenSharding.ShardId(id))
                throw new InvalidOperationException($"Unexpected sharding acknowledgement {ack}.");
        }
    }
    finally
    {
        await system.Terminate().WaitAsync(timeout);
    }
}

async Task Verify(string path, IReadOnlyDictionary<string, DataEnvelope> rows)
{
    using var cancellation = new CancellationTokenSource(timeout);
    var config = StoreConfig(path).WithFallback(DistributedPubSub.DefaultConfig());
    var system = ActorSystem.Create(GoldenSharding.SystemName, config);
    try
    {
        var store = system.ActorOf(LmdbDurableStore.Props(config.GetConfig("akka.cluster.distributed-data.durable")));
        var loaded = await Load(store, system, cancellation.Token);
        if (loaded.Count != rows.Count)
            throw new InvalidOperationException($"Expected {rows.Count} records in {path}, read {loaded.Count}.");

        foreach (var (key, expected) in rows)
        {
            if (!loaded.TryGetValue(key, out var actual) || !expected.Equals(actual.DataEnvelope))
                throw new InvalidOperationException($"1.5.76 read back {actual?.DataEnvelope} for {key}, expected {expected}.");
        }
    }
    finally
    {
        await system.Terminate().WaitAsync(timeout);
    }
}

static async Task<ImmutableDictionary<string, DurableDataEnvelope>> Load(
    IActorRef store, ActorSystem system, CancellationToken cancellationToken)
{
    var completion = new TaskCompletionSource<ImmutableDictionary<string, DurableDataEnvelope>>(TaskCreationOptions.RunContinuationsAsynchronously);
    var reader = system.ActorOf(Props.Create(() => new LoadReader(completion)));
    try
    {
        store.Tell(LoadAll.Instance, reader);
        return await completion.Task.WaitAsync(cancellationToken);
    }
    finally
    {
        system.Stop(reader);
    }
}

static Config StoreConfig(string path) => ConfigurationFactory.ParseString($$"""
    akka.actor.provider = remote
    akka.remote.dot-netty.tcp.hostname = "127.0.0.1"
    akka.remote.dot-netty.tcp.port = 0
    akka.loglevel = WARNING
    akka.cluster.distributed-data.durable.lmdb {
        dir = "{{path.Replace('\\', '/')}}"
        map-size = 100 MiB
        write-behind-interval = off
    }
    """).WithFallback(GoldenNoteSerializer.Binding).WithFallback(DistributedData.DefaultConfig());

static Dictionary<string, byte[]> ReadRecords(string path)
{
    using var environment = new LightningEnvironment(path) { MapSize = 100 * 1024 * 1024, MaxDatabases = 1 };
    environment.Open(EnvironmentOpenFlags.NoLock);
    using var transaction = environment.BeginTransaction(TransactionBeginFlags.ReadOnly);
    using var database = transaction.OpenDatabase(LmdbDurableStore.DatabaseName);
    using var cursor = transaction.CreateCursor(database);

    var records = new Dictionary<string, byte[]>(StringComparer.Ordinal);
    foreach (var (key, value) in cursor.AsEnumerable())
        records.Add(Encoding.UTF8.GetString(key.CopyToNewArray()), value.CopyToNewArray());
    return records;
}

internal sealed class LoadReader : ReceiveActor
{
    public LoadReader(TaskCompletionSource<ImmutableDictionary<string, DurableDataEnvelope>> completion)
    {
        var data = ImmutableDictionary<string, DurableDataEnvelope>.Empty;
        Receive<LoadData>(loaded => data = data.AddRange(loaded.Data));
        Receive<LoadAllCompleted>(_ => completion.SetResult(data));
    }
}
