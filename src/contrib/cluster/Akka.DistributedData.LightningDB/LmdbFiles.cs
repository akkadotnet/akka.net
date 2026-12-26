// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Akka.DistributedData.LightningDB;

internal static class LmdbFiles
{
    internal const string Guard = ".akka-ddata.lock";

    // Keep the handle open until PostStop has finished flushing. The file itself can
    // outlive the process. Removing it while another opener waits would split the lock.
    internal static FileStream Acquire(string directory)
    {
        var path = Path.Combine(directory, Guard);
        RejectLink(path);
        var lease = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            // FileShare.None can be disabled on Unix. Explicitly require non-blocking
            // exclusive flock, including between separate open handles in one process.
            if (!OperatingSystem.IsWindows() && Flock(lease.SafeFileHandle, 2 | 4) != 0)
                throw new IOException("Unable to exclusively lock LMDB directory.", new Win32Exception());
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal static void RejectLink(string path)
    {
        var file = new FileInfo(path);
        if (file.LinkTarget != null || (file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            throw new IOException($"Refusing a link at [{path}].");
    }

    internal static string CreateStage(string directory)
    {
        var stage = Path.Combine(directory, $".akka-ddata-{Guid.NewGuid():N}");
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var access = new DirectorySecurity();
            access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            access.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
                AccessControlType.Allow));
            new DirectoryInfo(stage).Create(access);
        }
        else
        {
            Directory.CreateDirectory(stage, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return stage;
    }

    internal static void BackUp(FileInfo source, string backup, string stage)
    {
        RejectLink(backup);
        if (!File.Exists(backup))
        {
            var temp = Path.Combine(stage, LmdbStartup.Backup);
            File.Copy(source.FullName, temp);
            ProtectAndFlush(source, temp);
            Compare(source, temp);
            Move(temp, backup, replace: false);
        }
        else
        {
            Compare(source, backup);
            // A previous process may have exited before persisting the backup.
            using var existing = File.Open(backup, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            existing.Flush(flushToDisk: true);
        }
        SyncDirectory(source.DirectoryName!);
    }

    internal static void Publish(FileInfo source, string backup, string staged)
    {
        RejectLink(staged);
        ProtectAndFlush(source, staged);
        Compare(source, backup);
        Move(staged, source.FullName, replace: true);
        SyncDirectory(source.DirectoryName!);
    }

    private static void Compare(FileInfo source, string copy)
    {
        RejectLink(source.FullName);
        RejectLink(copy);
        var current = new FileInfo(source.FullName);
        if (source.Length != current.Length || source.LastWriteTimeUtc != current.LastWriteTimeUtc ||
            source.CreationTimeUtc != current.CreationTimeUtc)
            throw new IOException("LMDB source changed during migration.");

        using var left = File.OpenRead(source.FullName);
        using var right = File.OpenRead(copy);
        if (left.Length != right.Length || left.Length != source.Length)
            throw new IOException("LMDB backup length differs from the source.");
        Span<byte> a = stackalloc byte[8192];
        Span<byte> b = stackalloc byte[8192];
        while (left.Position < source.Length)
        {
            var length = (int)Math.Min(a.Length, source.Length - left.Position);
            left.ReadExactly(a[..length]);
            right.ReadExactly(b[..length]);
            if (!a[..length].SequenceEqual(b[..length]))
                throw new IOException("LMDB backup differs from the source. Preserve both files.");
        }
    }

    private static void ProtectAndFlush(FileInfo source, string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        if (OperatingSystem.IsWindows())
        {
            var permissions = source.GetAccessControl(AccessControlSections.Access);
            permissions.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
            new FileInfo(path).SetAccessControl(permissions);
        }
        else
        {
            const UnixFileMode required = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            if ((source.UnixFileMode & required) != required)
                throw new IOException("Migration requires owner read and write access to data.mdb.");
            File.SetUnixFileMode(stream.SafeFileHandle, required);
        }
        stream.Flush(flushToDisk: true);
    }

    private static void Move(string from, string to, bool replace)
    {
        if (OperatingSystem.IsWindows())
        {
            const int writeThrough = 8, replaceExisting = 1;
            if (!MoveFileEx(from, to, writeThrough | (replace ? replaceExisting : 0)))
                throw new IOException("Unable to publish LMDB file.", new Win32Exception());
        }
        else if (replace)
        {
            // File.Replace requires the same filesystem and cannot fall back to copying.
            File.Replace(from, to, null);
        }
        else
        {
            // link(2) publishes the flushed inode only if the destination is absent.
            // A check followed by rename could overwrite a concurrently created backup.
            if (Link(from, to) != 0)
                throw new IOException("Cannot publish an exclusive LMDB backup.", new Win32Exception());
            File.Delete(from);
        }
    }

    private static void SyncDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
            return; // MoveFileEx uses MOVEFILE_WRITE_THROUGH.
        using var handle = Open(directory, 0);
        if (handle.IsInvalid || Fsync(handle) != 0)
            throw new IOException("Cannot flush LMDB directory metadata.", new Win32Exception());
    }

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link([MarshalAs(UnmanagedType.LPUTF8Str)] string from,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string to);

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(SafeFileHandle handle, int operation);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern SafeFileHandle Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Fsync(SafeFileHandle handle);

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool MoveFileEx(string from, string to, int flags);
}
