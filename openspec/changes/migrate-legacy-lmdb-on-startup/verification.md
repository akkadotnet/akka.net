## Validation for #9317

Linux x64, .NET 10, LightningDB 0.23.1. The committed fixtures were written by
Akka.NET 1.5.76 with LightningDB 0.16.0 (LMDB 0.9.29). Run the regression from
the repository root with the following command.

```sh
dotnet test src/contrib/cluster/Akka.DistributedData.Tests -c Release \
  --filter 'FullyQualifiedName~LightningDb'
```

The upgrade test failed on the original store. It now migrates copies of
`crdts.mdb` and `shards.mdb`, verifies recovered state, and writes a framed record
using the legacy, v2, or custom envelope serializer. After shutdown it checks
the backup, compares all 18 legacy values across the two fixtures against
`records.tsv` through a native cursor, and verifies the new frame. A second actor
system reopens each store with the opposite serialization-v2 setting. A separate
sharding test recovers remembered entities without incoming entity messages.
The large actor test checks all 1,500 Unicode keys and application values.

### Additional Linux checks

These measurements used disposable copies and separate probe processes. They
describe this machine and are not performance thresholds.

- The final reader passed 17 differential and malformed-file tests per engine
  against LightningDB 0.16.0 and 0.22.0 (LMDB 0.9.35), including splits, updates,
  deletion, page reuse and shrinking overflow values.
- A Linux x64 Native AOT executable referencing the built store called
  `LmdbFiles.Acquire` and `LmdbStartup.Load` with a counting visitor. A separate
  native 0.23.1 cursor matched all 1,518 keys and values byte-for-byte, both from
  the original 0.9.29 files and after importing the same input with 0.9.35.
  The probe published without trim warnings. The package retains its 0.23.1
  dependency and contains no legacy engine. Full actor-system AOT was outside
  this test.
- Seven fresh processes per fixture on ext4 gave median startup and conversion
  times of 4.3 ms for empty, 5.0 ms for CRDTs, 4.8 ms for sharding and 10.1 ms
  for 1,500 rows. The OS cache was warm. The large probe peaked at 12,680 KiB
  RSS in a separate run. The two 3,166,208-byte legacy copies and the
  3,174,400-byte stage totaled 9,506,816 logical bytes before replacement.
  Budget separately for filesystem overhead, growth and the actor's decoded data.
- Exercised ownership contention between processes, permission denial, ext4 and
  tmpfs. Linux syscall fault injection covered backup publication, directory
  sync, both data commits, cross-device replacement and the final read-only
  reopen. Terminated the process immediately before and after replacement.
  Retrying recovered all rows and preserved the original backup in every case.
  Process termination does not simulate power loss.
- Traced both actor upgrade cases with `strace -f -e trace=%file,getdents64`.
  Each actor acquired the guard once. The write and shutdown flush used only
  the normal LMDB write handles. Each second load opened the active file once,
  read-only. Separate probe traces confirmed no backup access or store directory
  enumeration on current loads. The tests themselves open the backup to verify it.

### Current-store performance

```sh
dotnet run -c Release --project src/benchmark/Akka.Benchmarks -- \
  --filter '*Lmdb*Benchmarks*' --iterationTime 120 --warmupCount 2 --iterationCount 4
```

The startup comparison covers opening the environment and walking the entire raw
cursor with 256-byte values. It excludes actor startup and decoding. Current recovery
includes acquiring and releasing the ownership guard. Times are means in microseconds.

| Rows | Previous | Current | Previous with backup | Current with backup |
| ---: | ---: | ---: | ---: | ---: |
| 0 | 20.49 | 6.77 | 20.35 | 7.11 |
| 10 | 20.74 | 7.84 | 21.13 | 8.55 |
| 10,000 | 104.95 | 89.19 | 102.77 | 96.72 |

Across the six cases the lifetime guard cost 1.8–2.3 µs and 600 B. The read-only
open took 4.9–6.6 µs versus 20.0–22.4 µs previously, both allocating 328 B.
Raw recovery allocated 976 B including the guard versus 592 B previously.
Allocation was independent of row count and backup presence. The small write
benchmark measured 382.5 µs for GCounter and 441.3 µs for the 100-element ORSet.
The earlier means were 380.6 and 423.6 µs. Both differences were within run
variability. This short run cannot rule out small changes in throughput.

### Release test results

Incrementalist selected five test projects from an isolated snapshot of the
worktree changes. Running them directly in the worktree passed 320 DistributedData,
267 sharding, 38 RemotePingPong, 37 API approval and 36 cluster hosting tests.
One pre-existing DistributedData merge fuzzing test was skipped. The targeted
multi-node runs passed another 10 durable data and 18 remembered-entity tests.

### Repeatable process interruption test

`LmdbCrashRecoverySpec` runs the actual storage code in a child process against
a fresh copy of the compressed 1,500-row fixture. It pauses on the last verification
callback or after the published database has reopened. At each point the parent
waits for an empty test marker in the disposable directory, verifies that
another owner cannot acquire the directory, kills the child without running
its cleanup, and waits for process exit. Neither lock acquisition nor recovery
is retried. Only removal of the test directory retries Windows sharing violations.

After the first interruption the test requires the original active file and an
abandoned stage. Restart must verify a fresh stage and leave the abandoned
database in place. After the second interruption the current store must remain
byte-identical. In both cases the test opens the published database with migration
disabled and compares every ordered key and value with a fresh scan of the
preserved backup. These tests exercise
process death with the OS still running. They do not simulate a power failure.

Run this command from the repository root on the target host. The platform
override lets the .NET host select the native architecture on Apple Silicon.

```sh
dotnet test src/contrib/cluster/Akka.DistributedData.Tests -c Release -p:PlatformTarget=AnyCPU --filter FullyQualifiedName~LmdbCrashRecoverySpec --logger "console;verbosity=detailed"
```

For a mounted filesystem, set `TMPDIR` on Unix or `TEMP` and `TMP` on Windows
to a writable directory on that volume before starting the runner. Verify the
reported path. Each run uses a new disposable subdirectory. Do not point these
variables at a live database. Record the filesystem, OS and architecture with
the test output, including any failures during lock, backup, sync or replacement.

The Windows x64 and macOS runners tested the merged store at `12e2668a8` with
the new crash test. Each passed all 38 LightningDB tests before the six upgrade
and serializer cases were consolidated into four. Both Mac runners
also repeated the crash test on a separately mounted 256 MiB APFS image.
The Linux runs used the same test against ext4 and tmpfs.

| Host and filesystem | Runs | Interruptions recovered | To verification | To published |
| --- | ---: | ---: | ---: | ---: |
| Linux x64, ext4 | 3 | 6 of 6 | 205 ms | 192 ms |
| Linux x64, tmpfs under `/dev/shm` | 3 | 6 of 6 | 196 ms | 192 ms |
| Windows Server 2025 x64, NTFS | 1 | 2 of 2 | 2,851 ms | 2,273 ms |
| macOS 15 Intel, APFS | 1 | 2 of 2 | 868 ms | 1,348 ms |
| macOS 15 Intel, mounted APFS image | 1 | 2 of 2 | 1,158 ms | 1,399 ms |
| macOS 15 Arm64, APFS | 1 | 2 of 2 | 272 ms | 269 ms |
| macOS 15 Arm64, mounted APFS image | 1 | 2 of 2 | 214 ms | 230 ms |

Times include starting a new .NET process, xUnit discovery and test coordination.
Linux times are medians. These are single-machine observations and unsuitable
for comparing host performance. Peak child working set including the runner
reached 94,707,712 bytes on Linux and 65,708,032 bytes on Windows.
The macOS `PeakWorkingSet64` counter returned zero, so no usable peak memory
measurement is available for those jobs.

The logical file sizes at verification and after publication were 9,506,816
and 6,340,608 bytes on the x64 hosts. On Arm64 macOS the sizes were 9,560,064
and 6,393,856 bytes. The Apple Silicon host reported 16 KiB system pages, and
the Intel Mac reported 4 KiB. Both read the same 4 KiB-page legacy fixture.
The reader still rejects 16 KiB **source** pages.
