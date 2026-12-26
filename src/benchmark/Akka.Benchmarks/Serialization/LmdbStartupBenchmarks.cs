// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using Akka.Benchmarks.Configurations;
using Akka.DistributedData.LightningDB;
using BenchmarkDotNet.Attributes;
using LightningDB;

namespace Akka.Benchmarks.Serialization;

/// <summary>Isolate open, ownership and complete cursor recovery from serializer costs.</summary>
[Config(typeof(MicroBenchmarkConfig))]
public class LmdbStartupBenchmarks
{
    private const long MapSize = 100 * 1024 * 1024;
    private DirectoryInfo _directory = null!;

    [Params(0, 10, 10000)]
    public int Rows { get; set; }

    [Params(false, true)]
    public bool RetainedBackup { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _directory = Directory.CreateTempSubdirectory("akka-lmdb-startup-");
        using (var env = OpenPrevious())
        using (var tx = env.BeginTransaction())
        using (var db = tx.OpenDatabase(LmdbDurableStore.DatabaseName))
        {
            Span<byte> key = stackalloc byte[4];
            var value = new byte[256];
            for (var i = 0; i < Rows; i++)
            {
                BinaryPrimitives.WriteInt32BigEndian(key, i);
                tx.Put(db, key, value).ThrowOnError();
            }
            tx.Commit().ThrowOnError();
        }

        if (RetainedBackup)
            File.Copy(Path.Combine(_directory.FullName, "data.mdb"), Path.Combine(_directory.FullName, LmdbStartup.Backup));
    }

    private LightningEnvironment OpenPrevious()
    {
        var env = new LightningEnvironment(_directory.FullName) { MapSize = MapSize, MaxDatabases = 1 };
        env.Open(EnvironmentOpenFlags.NoLock);
        using var tx = env.BeginTransaction();
        using var db = tx.OpenDatabase(LmdbDurableStore.DatabaseName,
            new DatabaseConfiguration { Flags = DatabaseOpenFlags.Create });
        tx.Commit().ThrowOnError();
        return env;
    }

    [Benchmark]
    public void Ownership() => LmdbFiles.Acquire(_directory.FullName).Dispose();

    [Benchmark]
    public void PreviousOpen() => OpenPrevious().Dispose();

    [Benchmark]
    public void CurrentOpen() => LmdbStartup.CheckCurrent(_directory.FullName, MapSize);

    [Benchmark(Baseline = true)]
    public void PreviousRecovery()
    {
        using var env = OpenPrevious();
        using var tx = env.BeginTransaction(TransactionBeginFlags.ReadOnly);
        using var db = tx.OpenDatabase(LmdbDurableStore.DatabaseName);
        using var cursor = tx.CreateCursor(db);
        while (cursor.Next().Item1 == MDBResultCode.Success)
        {
        }
    }

    [Benchmark]
    public void CurrentRecovery()
    {
        using var lease = LmdbFiles.Acquire(_directory.FullName);
        LmdbStartup.Load(_directory.FullName, MapSize, true, static (_, _) => { });
    }

    [GlobalCleanup]
    public void Cleanup() => _directory.Delete(recursive: true);
}
