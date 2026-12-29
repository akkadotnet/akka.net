//-----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.IO;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Benchmarks.Configurations;
using Akka.Benchmarks.Dispatch;
using Akka.Cluster;
using Akka.Configuration;
using Akka.DistributedData;
using Akka.DistributedData.Durable;
using Akka.DistributedData.LightningDB;
using BenchmarkDotNet.Attributes;

namespace Akka.Benchmarks.Serialization;

[Config(typeof(MicroBenchmarkConfig))]
public class LmdbStoreBenchmarks
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private DirectoryInfo _directory = null!;
    private ActorSystem _system = null!;
    private IActorRef _store = null!;
    private Store _gCounter = null!;
    private Store _orSet = null!;

    [GlobalSetup]
    public async Task Setup()
    {
        _directory = Directory.CreateTempSubdirectory("akka-lmdb-bench-");
        var config = ConfigurationFactory.ParseString($$"""
            calling-thread-dispatcher.executor = "{{typeof(CallingThreadExecutorConfigurator).AssemblyQualifiedName}}"
            akka.cluster.distributed-data.durable.lmdb {
                dir = "{{_directory.FullName.Replace('\\', '/')}}"
                write-behind-interval = off
            }
            """).WithFallback(DistributedData.DistributedData.DefaultConfig());
        _system = ActorSystem.Create("lmdb-bench", config);
        // Keep serialization and the LMDB transaction on the thread measured by MemoryDiagnoser.
        _store = _system.ActorOf(LmdbDurableStore.Props(config.GetConfig("akka.cluster.distributed-data.durable"))
            .WithDispatcher("calling-thread-dispatcher"));
        await _store.Ask<LoadAllCompleted>(LoadAll.Instance, Timeout);

        var node = new UniqueAddress(new Address("akka.tcp", _system.Name, "127.0.0.1", 2552), 1);
        var counter = DistributedData.GCounter.Empty.Increment(node);
        var set = ORSet<string>.Empty;
        for (var i = 0; i < 100; i++)
            set = set.Add(node, $"element-{i:D3}");

        _gCounter = new Store("counter", new DurableDataEnvelope(counter));
        _orSet = new Store("set", new DurableDataEnvelope(set));
    }

    [Benchmark]
    public void StoreGCounter() => _store.Tell(_gCounter);

    [Benchmark]
    public void StoreORSetOf100Strings() => _store.Tell(_orSet);

    [GlobalCleanup]
    public async Task Cleanup()
    {
        await _system.Terminate();
        _directory.Delete(recursive: true);
    }
}
