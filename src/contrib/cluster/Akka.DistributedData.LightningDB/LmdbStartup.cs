// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Akka.Event;
using LightningDB;

namespace Akka.DistributedData.LightningDB;

/// <summary>Initial recovery under the store's lifetime directory lease. Never invoked by writes.</summary>
internal static class LmdbStartup
{
    private const string Database = LmdbDurableStore.DatabaseName;
    internal const string Backup = "data.mdb.0.9.bak";
    private const string Data = "data.mdb";

    internal static void Load(string directory, long mapSize, bool migrate, LegacyLmdbReader.Visit visit,
        ILoggingAdapter? log = null)
    {
        LightningEnvironment env;
        try
        {
            // The ordinary read-only open is the entire version check on a current store.
            env = Open(directory, mapSize);
        }
        catch (LightningException e) when (Status(e) == MDBResultCode.FileNotFound)
        {
            if (Directory.EnumerateFileSystemEntries(directory).Any(p => Path.GetFileName(p) != LmdbFiles.Guard))
                throw new IOException("Missing data.mdb in a nonempty directory. Check the volume and restore the store.", e);
            using var fresh = Open(directory, mapSize, create: true);
            using var create = fresh.BeginTransaction();
            using var db = create.OpenDatabase(Database, new DatabaseConfiguration { Flags = DatabaseOpenFlags.Create });
            create.Commit().ThrowOnError();
            return;
        }
        catch (LightningException e) when (Status(e) is MDBResultCode.Invalid or MDBResultCode.VersionMismatch)
        {
            Migrate(directory, mapSize, migrate, visit, log);
            return;
        }

        // A named database, cursor or deserialization error must never trigger conversion.
        using (env)
        using (var tx = env.BeginTransaction(TransactionBeginFlags.ReadOnly))
        using (var db = tx.OpenDatabase(Database))
        using (var cursor = tx.CreateCursor(db))
        {
            while (true)
            {
                var (status, key, value) = cursor.Next();
                if (status == MDBResultCode.NotFound)
                    break;
                status.ThrowOnError();
                visit(key.AsSpan(), value.AsSpan());
            }
        }
    }

    internal static void CheckCurrent(string directory, long mapSize)
    {
        using var env = Open(directory, mapSize);
        using var tx = env.BeginTransaction(TransactionBeginFlags.ReadOnly);
        using var db = tx.OpenDatabase(Database);
    }

    private static MDBResultCode Status(LightningException error)
    {
        // LightningDB wraps mdb_env_open failures with an outer status of zero.
        while (error.StatusCode == 0 && error.InnerException is LightningException inner)
            error = inner;
        return (MDBResultCode)error.StatusCode;
    }

    private static LightningEnvironment Open(string path, long mapSize, bool create = false)
    {
        var env = new LightningEnvironment(path) { MapSize = mapSize, MaxDatabases = 1 };
        try
        {
            env.Open(create ? EnvironmentOpenFlags.NoLock : EnvironmentOpenFlags.NoLock | EnvironmentOpenFlags.ReadOnly);
            return env;
        }
        catch
        {
            env.Dispose();
            throw;
        }
    }

    private static void Migrate(string directory, long mapSize, bool enabled, LegacyLmdbReader.Visit visit,
        ILoggingAdapter? log)
    {
        var source = Path.Combine(directory, Data);
        var backup = Path.Combine(directory, Backup);
        LmdbFiles.RejectLink(source);
        LegacyLmdbReader.ValidateFormat(source);
        if (!enabled)
            throw new InvalidOperationException("Detected LMDB 0.9. Set durable.lmdb.migration-mode = auto to upgrade.");

        var timer = Stopwatch.StartNew();
        var original = new FileInfo(source);
        original.Refresh();
        log?.Info("{0}", $"Migrating LMDB 0.9 [{source}] ({original.Length} bytes), retaining [{backup}].");
        foreach (var abandoned in Directory.EnumerateDirectories(directory, ".akka-ddata-*"))
            log?.Info("{0}", $"Leaving previous stage [{abandoned}] untouched. Inspect it offline.");

        var stage = LmdbFiles.CreateStage(directory);
        var phase = "backup";
        try
        {
            LmdbFiles.BackUp(original, backup, stage);
            phase = "copy";
            var count = Copy(backup, stage, mapSize, log);
            phase = "verify and deserialize";
            Verify(backup, stage, mapSize, count, visit);

            phase = "publish";
            LmdbFiles.Publish(original, backup, Path.Combine(stage, Data));
            phase = "reopen";
            CheckCurrent(directory, mapSize);
            log?.Info("{0}", $"Migrated [{source}] ({count} rows, {original.Length} bytes) in {timer.ElapsedMilliseconds} ms. Backup [{backup}].");
        }
        catch (Exception e)
        {
            throw new IOException($"LMDB migration failed during {phase} for [{source}]. Check volume, map size, serializers and backup [{backup}] before retrying.", e);
        }
        finally
        {
            // Never recursively delete a directory containing unexpected files.
            try
            {
                File.Delete(Path.Combine(stage, Data));
                File.Delete(Path.Combine(stage, Backup));
                Directory.Delete(stage);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log?.Info("{0}", $"Could not clean migration stage [{stage}]. Inspect it after stopping the store.");
            }
        }
    }

    private static long Copy(string backup, string stage, long mapSize, ILoggingAdapter? log)
    {
        using var env = Open(stage, mapSize, create: true);
        using var create = env.BeginTransaction();
        using var db = create.OpenDatabase(Database, new DatabaseConfiguration { Flags = DatabaseOpenFlags.Create });
        create.Commit().ThrowOnError();

        LightningTransaction? batch = null;
        long bytes = 0;
        var rows = 0;
        long committed = 0;
        try
        {
            var count = LegacyLmdbReader.Scan(backup, mapSize, (key, value) =>
            {
                batch ??= env.BeginTransaction();
                batch.Put(db, key, value, PutOptions.NoOverwrite).ThrowOnError();
                bytes += (long)key.Length + value.Length;
                if (++rows < 1024 && bytes < 4 * 1024 * 1024)
                    return;

                batch.Commit().ThrowOnError();
                batch.Dispose();
                batch = null;
                committed += rows;
                log?.Info("{0}", $"Copied {committed} rows to LMDB stage [{stage}].");
                rows = 0;
                bytes = 0;
            });
            batch?.Commit().ThrowOnError();
            return count;
        }
        finally
        {
            batch?.Dispose();
        }
    }

    private static void Verify(string backup, string stage, long mapSize, long count, LegacyLmdbReader.Visit visit)
    {
        using var env = Open(stage, mapSize);
        using var tx = env.BeginTransaction(TransactionBeginFlags.ReadOnly);
        using var db = tx.OpenDatabase(Database);
        using var cursor = tx.CreateCursor(db);
        var verified = LegacyLmdbReader.Scan(backup, mapSize, (key, value) =>
        {
            var (status, actualKey, actualValue) = cursor.Next();
            status.ThrowOnError();
            if (!actualKey.AsSpan().SequenceEqual(key) || !actualValue.AsSpan().SequenceEqual(value))
                throw new InvalidDataException("Imported LMDB bytes differ.");
            visit(key, value);
        });
        if (verified != count || cursor.Next().Item1 != MDBResultCode.NotFound)
            throw new InvalidDataException("Imported row count or cursor termination differs.");
    }
}
