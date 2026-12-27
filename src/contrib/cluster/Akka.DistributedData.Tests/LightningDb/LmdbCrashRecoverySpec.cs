// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.DistributedData.LightningDB;
using Xunit;

namespace Akka.DistributedData.Tests.LightningDb;

public sealed class LmdbCrashRecoverySpec(ITestOutputHelper output)
{
    private const int MapSize = 100 << 20;
    private const int Rows = 1500;
    private const string ChildPhase = "AKKA_TEST_LMDB_CRASH_PHASE";
    private const string Ready = ".test-checkpoint";

    [Fact(DisplayName = "Should_RecoverAllRows_When_OwnerDiesBeforeOrAfterReplacement")]
    public async Task Should_RecoverAllRows_When_OwnerDiesBeforeOrAfterReplacement()
    {
        // Run the same xUnit executable in a child so no fault hooks or test
        // dependencies are needed in the store. Only the parent kills a process.
        if (Environment.GetEnvironmentVariable(ChildPhase) is { } phase)
        {
            RunOwner(phase);
            return;
        }

        await InterruptAndRestartAsync(beforeReplacement: true, TestContext.Current.CancellationToken);
        await InterruptAndRestartAsync(beforeReplacement: false, TestContext.Current.CancellationToken);
    }

    private static void RunOwner(string phase)
    {
        using var input = new StreamReader(Console.OpenStandardInput());
        var path = input.ReadLine() ?? throw new EndOfStreamException();
        using var lease = LmdbFiles.Acquire(path);
        var count = 0;
        LmdbStartup.Load(path, MapSize, true, (_, _) =>
        {
            // The last visitor runs while verifying the reopened stage.
            if (++count == Rows && phase == "verify")
                Pause();
        });
        Assert.Equal(Rows, count);
        Assert.Equal("published", phase);
        Pause();

        void Pause()
        {
            // Runner banners and terminal formatting can share the child's stdout.
            // An empty marker in this test's unique directory is unambiguous.
            File.Create(Path.Combine(path, Ready)).Dispose();
            // EOF also releases the child if the test runner itself dies.
            input.ReadLine();
            throw new EndOfStreamException("Parent exited before terminating the LMDB owner.");
        }
    }

    private async Task InterruptAndRestartAsync(bool beforeReplacement, CancellationToken cancellationToken)
    {
        var directory = Directory.CreateTempSubdirectory("akka-lmdb-crash-");
        var path = directory.FullName;
        var data = Path.Combine(path, "data.mdb");
        var backup = Path.Combine(path, LmdbStartup.Backup);
        var verified = false;
        try
        {
            var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "lmdb-1.5.76", "large.mdb.gz");
            using (var input = new GZipStream(File.OpenRead(fixture), CompressionMode.Decompress))
            using (var file = File.Create(data))
                await input.CopyToAsync(file, cancellationToken);

            var original = File.ReadAllBytes(data);
            var phase = beforeReplacement ? "verify" : "published";
            await KillOwnerAsync(path, phase, cancellationToken);
            Assert.Equal(original, File.ReadAllBytes(backup));
            var active = File.ReadAllBytes(data);
            Assert.Equal(beforeReplacement, active.AsSpan().SequenceEqual(original));
            using var lease = LmdbFiles.Acquire(path);
            if (beforeReplacement)
            {
                var abandoned = Assert.Single(directory.GetDirectories(".akka-ddata-*"));
                var abandonedData = Path.Combine(abandoned.FullName, "data.mdb");
                Assert.True(File.Exists(abandonedData));

                // The abandoned stage already has every row. A byte comparison alone
                // cannot tell whether restart incorrectly promoted that file.
                var recovered = 0;
                LmdbStartup.Load(path, MapSize, true, (_, _) =>
                {
                    if (++recovered == 1)
                    {
                        var fresh = Assert.Single(directory.GetDirectories(".akka-ddata-*"),
                            stage => stage.FullName != abandoned.FullName);
                        Assert.True(File.Exists(Path.Combine(fresh.FullName, "data.mdb")));
                    }
                });
                Assert.Equal(Rows, recovered);
                Assert.True(File.Exists(abandonedData));
            }

            var expected = new Queue<(byte[] Key, byte[] Value)>();
            LegacyLmdbReader.Scan(backup, MapSize, (key, value) => expected.Enqueue((key.ToArray(), value.ToArray())));
            Assert.Equal(Rows, expected.Count);
            // Read the published database in both cases, independently of the migration visitor.
            LmdbStartup.Load(path, MapSize, false, (key, value) =>
            {
                var row = expected.Dequeue();
                Assert.True(key.SequenceEqual(row.Key));
                Assert.True(value.SequenceEqual(row.Value));
            });
            Assert.Empty(expected);
            Assert.Equal(original, File.ReadAllBytes(backup));
            if (!beforeReplacement)
                Assert.Equal(active, File.ReadAllBytes(data));
            verified = true;
        }
        finally
        {
            try
            {
                await DeleteTestDirectoryAsync(directory);
            }
            catch (IOException ex) when (!verified)
            {
                output.WriteLine($"Cleanup also failed: {ex}");
            }
        }
    }

    private static async Task DeleteTestDirectoryAsync(DirectoryInfo directory)
    {
        // Windows can briefly retain a mapping of the abandoned stage after
        // process termination. Never retry the actual lock or recovery checks.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                directory.Delete(recursive: true);
                return;
            }
            catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xffff) == 32 && attempt < 5)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50 << attempt), CancellationToken.None);
            }
        }
    }

    private async Task KillOwnerAsync(string path, string phase, CancellationToken cancellationToken)
    {
        var type = typeof(LmdbCrashRecoverySpec);
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            ArgumentList =
            {
                "exec", type.Assembly.Location, "-method",
                $"{type.FullName}.{nameof(Should_RecoverAllRows_When_OwnerDiesBeforeOrAfterReplacement)}"
            },
            Environment = { [ChildPhase] = phase },
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        output.WriteLine($"Starting LMDB owner for {phase} in [{path}].");
        var timer = Stopwatch.StartNew();
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start LMDB owner.");
        var diagnostics = child.StandardOutput.ReadToEndAsync(timeout.Token);
        try
        {
            await child.StandardInput.WriteLineAsync(path.AsMemory(), timeout.Token);
            var marker = Path.Combine(path, Ready);
            while (!File.Exists(marker))
            {
                Assert.False(child.HasExited, $"LMDB owner exited before reaching {phase}.");
                await Task.Delay(10, timeout.Token);
            }
            var elapsed = timer.ElapsedMilliseconds;
            var bytes = new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length);
            output.WriteLine($"{phase} reached in {elapsed} ms, owner peak working set {child.PeakWorkingSet64} bytes, store size {bytes} bytes.");
            Assert.ThrowsAny<IOException>(() => LmdbFiles.Acquire(path).Dispose());
        }
        finally
        {
            if (!child.HasExited)
                child.Kill();
            await child.WaitForExitAsync(CancellationToken.None);
            if (!timeout.IsCancellationRequested)
                output.WriteLine(await diagnostics);
        }
    }
}
