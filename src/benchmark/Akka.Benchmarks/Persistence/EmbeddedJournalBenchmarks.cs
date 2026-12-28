//-----------------------------------------------------------------------
// <copyright file="EmbeddedJournalBenchmarks.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Benchmarks.Configurations;
using Akka.Benchmarks.Serialization;
using Akka.Configuration;
using Akka.Persistence;
using Akka.Persistence.Embedded;
using Akka.Persistence.Embedded.Query;
using Akka.Persistence.Journal;
using Akka.Persistence.Query;
using Akka.Streams;
using Akka.Streams.Dsl;
using BenchmarkDotNet.Attributes;

namespace Akka.Benchmarks.Persistence;

/// <summary>
/// Replay, tag queries, writes and snapshot loads of the SQLite plugin, with a V1 and a generated V2 payload serializer.
/// Everything is reported per event (per snapshot for the load).
/// </summary>
[Config(typeof(MicroBenchmarkConfig))]
public class EmbeddedJournalBenchmarks
{
    private const int EventCount = 1000;
    private const int WriteCount = 100;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private ActorSystem _system = null!;
    private ActorMaterializer _materializer = null!;
    private IActorRef _client = null!;
    private SqliteReadJournal _readJournal = null!;
    private BenchmarkBytesLeaf _payload = null!;
    private string _file = null!;
    private long _written;

    [Params(128, 4096)]
    public int PayloadBytes { get; set; }

    [Params(false, true)]
    public bool GeneratedV2 { get; set; }

    [GlobalSetup]
    public async Task Setup()
    {
        _file = Path.Combine(Path.GetTempPath(), $"akka-embedded-bench-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={_file}".Replace('\\', '/');
        var config = $$"""
            akka.loglevel = OFF
            akka.persistence.journal.plugin = "{{SqlitePersistence.JournalPluginId}}"
            akka.persistence.snapshot-store.plugin = "{{SqlitePersistence.SnapshotStorePluginId}}"
            {{SqlitePersistence.JournalPluginId}}.connection-string = "{{connectionString}}"
            {{SqlitePersistence.SnapshotStorePluginId}}.connection-string = "{{connectionString}}"
            """;
        _system = ActorSystem.Create("embedded-bench", BytesLeafSetup.Create(
            GeneratedV2, ConfigurationFactory.ParseString(config).WithFallback(SqlitePersistence.DefaultConfiguration)));
        _materializer = _system.Materializer();
        _readJournal = _system.ReadJournalFor<SqliteReadJournal>(SqliteReadJournal.Identifier);
        _payload = new BenchmarkBytesLeaf(new byte[PayloadBytes]);

        var persistence = Akka.Persistence.Persistence.Instance.Apply(_system);
        var journal = persistence.JournalFor(null);
        var snapshots = persistence.SnapshotStoreFor(null);
        _client = _system.ActorOf(Props.Create(() => new Client(journal, snapshots)));

        await Write("read", new Tagged(_payload, ["red"]), 1, EventCount);
        await _client.Ask<SaveSnapshotSuccess>(new SaveSnapshot(new SnapshotMetadata("read", EventCount, DateTime.UtcNow), _payload), Timeout);
        if (await TagQuery() != EventCount)
            throw new InvalidOperationException("The tag query did not return every event.");
        await Replay();
        if ((await LoadSnapshot()).Snapshot?.Snapshot is not BenchmarkBytesLeaf leaf || leaf.Bytes.Length != PayloadBytes)
            throw new InvalidOperationException("The snapshot did not load.");
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        await _system.Terminate().WaitAsync(Timeout);
        File.Delete(_file);
    }

    [Benchmark(OperationsPerInvoke = EventCount)]
    public async Task Replay()
    {
        var replayed = await _client.Ask<int>(new ReplayRequest("read"), Timeout);
        if (replayed != EventCount)
            throw new InvalidOperationException($"Replayed {replayed} events.");
    }

    [Benchmark(OperationsPerInvoke = EventCount)]
    public Task<int> TagQuery()
        => _readJournal.CurrentEventsByTag("red", Offset.NoOffset()).RunAggregate(0, static (n, _) => n + 1, _materializer);

    [Benchmark(OperationsPerInvoke = WriteCount)]
    public Task WriteEvents()
    {
        var from = _written + 1;
        _written += WriteCount;
        return Write("write", _payload, from, WriteCount);
    }

    [Benchmark]
    public Task<LoadSnapshotResult> LoadSnapshot()
        => _client.Ask<LoadSnapshotResult>(new LoadSnapshot("read", SnapshotSelectionCriteria.Latest, long.MaxValue), Timeout);

    private async Task Write(string persistenceId, object payload, long from, int count)
    {
        IImmutableList<IPersistentRepresentation> events = Enumerable.Range(0, count)
            .Select(i => (IPersistentRepresentation)new Persistent(payload, from + i, persistenceId, writerGuid: "bench"))
            .ToImmutableArray();
        var written = await _client.Ask<int>(new WriteRequest(new AtomicWrite(events)), Timeout);
        if (written != count)
            throw new InvalidOperationException($"Wrote {written} of {count} events.");
    }

    private sealed record ReplayRequest(string PersistenceId);

    private sealed record WriteRequest(AtomicWrite Write);

    /// <summary>Talks to the plugins directly, one request at a time, and counts the answers.</summary>
    private sealed class Client : UntypedActor
    {
        private readonly IActorRef _journal;
        private readonly IActorRef _snapshots;
        private IActorRef? _replyTo;
        private int _expected;
        private int _count;

        public Client(IActorRef journal, IActorRef snapshots)
        {
            _journal = journal;
            _snapshots = snapshots;
        }

        protected override void OnReceive(object message)
        {
            switch (message)
            {
                case ReplayRequest replay:
                    Start(0);
                    _journal.Tell(new ReplayMessages(1, long.MaxValue, long.MaxValue, replay.PersistenceId, Self));
                    break;
                case WriteRequest write:
                    Start(write.Write.Size);
                    _journal.Tell(new WriteMessages(new List<IPersistentEnvelope> { write.Write }, Self, 1));
                    break;
                case SaveSnapshot or Akka.Persistence.LoadSnapshot:
                    Start(0);
                    _snapshots.Tell(message);
                    break;
                case ReplayedMessage:
                    _count++;
                    break;
                case RecoverySuccess:
                    _replyTo!.Tell(_count);
                    break;
                case WriteMessageSuccess:
                    if (++_count == _expected)
                        _replyTo!.Tell(_count);
                    break;
                case LoadSnapshotResult or SaveSnapshotSuccess:
                    _replyTo!.Tell(message);
                    break;
                case WriteMessagesSuccessful:
                    break;
                default:
                    _replyTo!.Tell(new Status.Failure(new InvalidOperationException($"Unexpected answer: {message}")));
                    break;
            }
        }

        private void Start(int expected)
        {
            _replyTo = Sender;
            _expected = expected;
            _count = 0;
        }
    }
}
