// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Akka.DistributedData.LightningDB;
using LightningDB;
using Xunit;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Akka.DistributedData.Tests.LightningDb;

public sealed class LmdbMigrationSpec : IDisposable
{
    private const int MapSize = 100 << 20;
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("akka-lmdb-migration-");
    private string Data => Path.Combine(_directory.FullName, "data.mdb");
    private string Backup => Data + ".0.9.bak";

    public void Dispose() => _directory.Delete(recursive: true);

    private byte[] Seed(string name = "crdts.mdb")
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "lmdb-1.5.76", name);
        if (name.EndsWith(".gz", StringComparison.Ordinal))
        {
            using var input = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
            using var output = File.Create(Data);
            input.CopyTo(output);
        }
        else
            File.Copy(path, Data);
        return File.ReadAllBytes(Data);
    }

    private int Load(bool auto = true, int mapSize = MapSize, Action? onRow = null)
    {
        using var lease = LmdbFiles.Acquire(_directory.FullName);
        var count = 0;
        LmdbStartup.Load(_directory.FullName, mapSize, auto, (_, _) =>
        {
            onRow?.Invoke();
            count++;
        });
        return count;
    }

    [Fact(DisplayName = "Should_RequireExclusiveOwnership_When_AnotherStoreIsActive")]
    public void Should_RequireExclusiveOwnership_When_AnotherStoreIsActive()
    {
        using (LmdbFiles.Acquire(_directory.FullName))
        {
            Assert.ThrowsAny<IOException>(() => Load());
            Assert.False(File.Exists(Data));
        }
        Assert.Equal(0, Load(auto: false));
        Assert.Equal(0, Load());
        Assert.False(File.Exists(Backup));
    }

    [Theory(DisplayName = "Should_VerifyAndReopen_When_MigratingLegacyData")]
    [InlineData("empty.mdb", 0)]
    [InlineData("large.mdb.gz", 1500)]
    public void Should_VerifyAndReopen_When_MigratingLegacyData(string name, int count)
    {
        var original = Seed(name);
        Assert.Equal(count, Load());
        Assert.Equal(original, File.ReadAllBytes(Backup));
        Assert.Equal(count, Load(auto: false));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Backup));
            Assert.Equal(File.GetUnixFileMode(Backup), File.GetUnixFileMode(Data));
        }
    }

    [Fact(DisplayName = "Should_IgnoreBackupAndStage_When_CurrentStoreIsActive")]
    public void Should_IgnoreBackupAndStage_When_CurrentStoreIsActive()
    {
        Seed();
        var abandoned = _directory.CreateSubdirectory(".akka-ddata-abandoned");
        var unrelated = Path.Combine(abandoned.FullName, "unrelated");
        File.WriteAllText(unrelated, "keep");
        Assert.Equal(14, Load());
        var current = File.ReadAllBytes(Data);
        using (File.Open(Backup, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(14, Load());
            Assert.Equal(14, Load(auto: false));
        }
        Assert.Equal(current, File.ReadAllBytes(Data));
        Assert.Equal("keep", File.ReadAllText(unrelated));
        File.WriteAllBytes(Data, []);
        Assert.ThrowsAny<Exception>(() => Load());
        Assert.Empty(File.ReadAllBytes(Data));
    }

    [Fact(DisplayName = "Should_FailBeforeInitialization_When_ActiveFileIsMissingButBackupRemains")]
    public void Should_FailBeforeInitialization_When_ActiveFileIsMissingButBackupRemains()
    {
        var original = Seed();
        File.Move(Data, Backup);
        Assert.Throws<IOException>(() => Load());
        Assert.False(File.Exists(Data));
        Assert.Equal(original, File.ReadAllBytes(Backup));
    }

    [Fact(DisplayName = "Should_RejectMissingNamedDatabase_When_EnvironmentIsCurrent")]
    public void Should_RejectMissingNamedDatabase_When_EnvironmentIsCurrent()
    {
        using (var env = new LightningEnvironment(_directory.FullName) { MaxDatabases = 1, MapSize = MapSize })
        {
            env.Open(EnvironmentOpenFlags.NoLock);
            using var tx = env.BeginTransaction();
            using var db = tx.OpenDatabase("other", new DatabaseConfiguration { Flags = DatabaseOpenFlags.Create });
            tx.Commit().ThrowOnError();
        }

        var original = File.ReadAllBytes(Data);
        Assert.ThrowsAny<LightningException>(() => Load());
        Assert.Equal(original, File.ReadAllBytes(Data));
        Assert.False(File.Exists(Backup));
    }

    [Fact(DisplayName = "Should_ResumeFromVerifiedBackup_When_StageCommitRunsOutOfMapSpace")]
    public void Should_ResumeFromVerifiedBackup_When_StageCommitRunsOutOfMapSpace()
    {
        var original = Seed("large.mdb.gz");
        var failure = Assert.Throws<IOException>(() => Load(mapSize: 256 * 1024));
        Assert.IsType<LightningException>(failure.InnerException);
        Assert.Equal(original, File.ReadAllBytes(Data));
        Assert.Equal(original, File.ReadAllBytes(Backup));
        Assert.Equal(1500, Load());
    }

    [Fact(DisplayName = "Should_PreserveBothFiles_When_BackupConflicts")]
    public void Should_PreserveBothFiles_When_BackupConflicts()
    {
        var original = Seed();
        var conflict = original.ToArray();
        conflict[^1] ^= 1;
        File.WriteAllBytes(Backup, conflict);
        Assert.Throws<IOException>(() => Load());
        Assert.Equal(original, File.ReadAllBytes(Data));
        Assert.Equal(conflict, File.ReadAllBytes(Backup));
    }

    [Fact(DisplayName = "Should_RejectReplacement_When_OriginalChangesDuringVerification")]
    public void Should_RejectReplacement_When_OriginalChangesDuringVerification()
    {
        var original = Seed();
        Assert.Throws<IOException>(() => Load(onRow: () => File.WriteAllText(Data, "changed")));
        Assert.Equal("changed", File.ReadAllText(Data));
        Assert.Equal(original, File.ReadAllBytes(Backup));
    }

    [Fact(DisplayName = "Should_RejectLinkedBackup_When_LegacyStoreIsActive")]
    public void Should_RejectLinkedBackup_When_LegacyStoreIsActive()
    {
        if (OperatingSystem.IsWindows()) // Creating symlinks requires elevated privileges.
            return;
        var original = Seed();
        File.CreateSymbolicLink(Backup, Data);
        Assert.Throws<IOException>(() => Load());
        Assert.Equal(original, File.ReadAllBytes(Data));
    }

    [Theory(DisplayName = "Should_RejectCorruptLegacyInput_When_Importing")]
    [InlineData("metadata")]
    [InlineData("truncated")]
    [InlineData("catalog")]
    [InlineData("flags")]
    [InlineData("cycle")]
    [InlineData("count")]
    [InlineData("slot")]
    public void Should_RejectCorruptLegacyInput_When_Importing(string damage)
    {
        var bytes = Seed("large.mdb.gz");
        const int page = 4096;
        var meta = ReadInt64LittleEndian(bytes.AsSpan(144)) > ReadInt64LittleEndian(bytes.AsSpan(page + 144)) ? 0 : page;
        var catalog = page * ReadInt32LittleEndian(bytes.AsSpan(meta + 128));
        var descriptor = catalog + ReadUInt16LittleEndian(bytes.AsSpan(catalog + 16)) + 13;
        var root = page * ReadInt32LittleEndian(bytes.AsSpan(descriptor + 40));
        switch (damage)
        {
            case "metadata": bytes[144] ^= 1; break;
            case "truncated": Array.Resize(ref bytes, bytes.Length - 1); break;
            case "catalog": bytes[descriptor - 1] ^= 1; break;
            case "flags": bytes[descriptor + 4] = 1; break;
            case "cycle":
                var firstChild = root + ReadUInt16LittleEndian(bytes.AsSpan(root + 16));
                WriteInt32LittleEndian(bytes.AsSpan(firstChild), root / page);
                break;
            case "count": bytes[descriptor + 32] ^= 1; break;
            case "slot": WriteInt16LittleEndian(bytes.AsSpan(root + 16), 0); break;
            default: throw new ArgumentOutOfRangeException(nameof(damage));
        }
        File.WriteAllBytes(Data, bytes);
        Assert.Throws<InvalidDataException>(() => LegacyLmdbReader.Scan(Data, MapSize, (_, _) => { }));
        Assert.ThrowsAny<Exception>(() => Load());
        Assert.Equal(bytes, File.ReadAllBytes(Data));
    }
}
