## Context

[`LmdbDurableStore`](../../../src/contrib/cluster/Akka.DistributedData.LightningDB/LmdbDurableStore.cs) resolves the directory in `PreStart`. Its current environment helper opens LMDB read/write with `NoLock` and creates the named `ddata` database. Calling it on an unknown source before deciding whether to migrate risks writing to the wrong file. The replicator waits for `LoadAllCompleted` and stops on `LoadFailedException`. The store also bypasses initial loading on actor restart.

The [upstream format break](https://github.com/CoreyKaylor/Lightning.NET/releases/tag/v0.23.0) affects the default dependencies of 1.5.76 and 1.6.0-beta1–3 users moving to beta4 or later. A package override can move that boundary. In tests, valid old files returned `MDB_INVALID` from 1.0. The existing [1.5.76 fixture](../../../src/contrib/cluster/Akka.DistributedData.Tests/Fixtures/lmdb-1.5.76/README.md) stores rows and recreates a database with the current engine. That covers record decoding but skips the file transition.

A Linux x64 .NET 10 Native AOT experiment using a managed reader and a LightningDB 0.25.0 writer matched all 1,518 key/value pairs across three databases written by released 1.5.76 actors. Independent 0.16.0 and 0.23.1 readers checked the source and destination respectively. Seven JIT recovery tests passed, including sharding restart. This establishes feasibility on one platform. It leaves startup coordination and filesystem durability to prove here.

## Goals / Non-Goals

- Recover supported legacy stores automatically during normal v1.6 startup with the existing package and configuration. Operators can opt out. Preserve user data, a usable pre-upgrade copy and actionable failure diagnostics.
- Keep the reader internal and compatible with Native AOT. Retain the current 1.0 writer dependency. Test against the pinned version directly. A package bump can ship independently.
- Exclude a general LMDB implementation, live or cross-node conversion, reverse migration, serializer changes, throughput work, public .NET options and a separate user-run tool. Full actor-system AOT support is a separate effort.

## Decisions

### 1. Put a single startup gate in the built-in store

Add `migration-mode = auto` to `akka.cluster.distributed-data.durable.lmdb` in `reference.conf`. Honor the sharding override at `akka.cluster.sharding.distributed-data.durable.lmdb` through existing fallback. A direct `Props(config)` without the setting also defaults to `auto`. Accept `off` to fail with guidance on legacy data. Reject other values before filesystem changes. Requiring opt-in would make unchanged, supported 1.5 deployments fail startup.

Resolve the existing path exactly once per actor instance, including the system, parent and port suffix. Keep directory creation and invalid-path diagnostics in `PreStart`. Serialize the work on the existing store dispatcher during initial `LoadAll`, before any create-capable open. Capture no actor state on background threads. Do no per-write probing. A replacement actor following `PostRestart` must reacquire ownership and confirm the already initialized current store before entering `Active`. It must never bypass failed initialization, create a replacement for missing data or issue a second load reply.

Hold an exclusive OS-backed guard on a stable file inside the directory plus an in-process guard for the same resolved store. Acquire before inspection and retain through actor stop, releasing in a finally block after the pending write-behind flush. A leftover guard filename alone does not indicate a live owner. Fail on contention or unsupported locking. This coordinates cooperating v1.6 stores. Earlier `NoLock` processes and external tools do not honor it. Require a quiescent, single-owner volume for upgrade.

### 2. Classify existing data without writing

**Fast path.** After acquiring the lifetime guard, use the normal `LoadAll` environment open with `ReadOnly | NoLock`. On success, open the existing `ddata` database without create flags and load from that same environment and read transaction. Bypass the create-if-missing helper for existing data. Successful recovery is the version check. Do not open a probe handle, read a header separately, enumerate the directory, consult a marker, inspect a backup, or allocate migration state on this path. This applies even if a backup or abandoned staging directory exists. The ordinary load still reads all rows once.

Keep the decision outside the environment helper shared with `Store` and write-behind. Do not add a per-write flag check. The one-time ownership guard is a separate cost. Measure it explicitly so it cannot hide a startup regression.

**Cold paths.** Limit fallback to failures from the initial environment open. Inspect the native cause, including wrapped LightningDB exceptions with outer status zero. Never catch errors from opening the named database, reading records or invoking user serializers as file format errors.

- For an absent file, confirm absence without swallowing permission errors. Check for migration artifacts or earlier store evidence only on this path before fresh initialization. Ignore the coordination file. Reject missing active files with remnants.
- Only a potential format mismatch (`MDB_INVALID` or `MDB_VERSION_MISMATCH`) permits a bounded read-only probe. For the supported layout read at most the two 152-byte metadata headers at offsets 0 and 4096 into stack buffers. Stop on inconsistent, truncated or unsupported metadata. Other errors propagate unchanged. For `off`, stop after positive recognition without creating migration artifacts.
- Only after positive identification in auto mode perform backup reconciliation and the full legacy traversal. A native error, filename or Akka version alone never authorizes conversion. Validate the entire committed tree before publication.

### 3. Internal managed reader and bounded copy

Adapt the proven scanner into internal, nullable-enabled types in `Akka.DistributedData.LightningDB`. Use read-only positioned file reads, explicit little-endian primitives, reusable buffers and a synchronous visitor over borrowed key/value spans. Use the [0.9.29](https://github.com/LMDB/lmdb/blob/LMDB_0.9.29/libraries/liblmdb/mdb.c) and [0.9.35](https://github.com/LMDB/lmdb/blob/LMDB_0.9.35/libraries/liblmdb/mdb.c) layouts as references. Shipping an old library or invoking a dump utility would require maintaining additional native binaries for every runtime.

Start with validated 64-bit little-endian, 4 KiB pages, ordinary byte ordering and a single named `ddata` database. Add other page sizes only with native fixtures and platform evidence. Check both metadata slots, transaction generations, committed extent, catalog, depth, page identities, slot bounds, child links, key ordering, overflow lengths, duplicate visits and database statistics. Follow reachable pages from the latest committed root, ignoring free pages and uncommitted tails. Support empty named databases and larger allocated overflow extents after shrinking a value. Bound traversal and allocations using checked lengths, the file extent and configured map budget. Never allocate directly from unchecked lengths.

Copy all rows, regardless of current durable-key filters. Keep key and value bytes opaque, including tombstones, pruning, custom payloads and unknown keys. Use a fresh staging environment inside the resolved directory with the configured `map-size` and synchronous commits. Use no-overwrite puts and check every return code. Commit at 1,024 rows or 4 MiB of input, whichever comes first, allowing one larger valid record. No plaintext dump. Peak working memory includes visited pages, tree depth, largest value and the normal recovered dictionary.

### 4. Verify first, publish one file

Reserve `data.mdb.0.9.bak` and a private, uniquely named staging subdirectory. Refuse unsafe links or collisions. Preserve restrictive source permissions and protect all temporary data. Check available space where meaningful and handle actual write failures. Never rename the configured directory, which may itself be a mounted volume.

1. Record source identity, extent and both metadata generations. Create a byte-for-byte backup in staging, flush and compare it against the stable source. Publish the backup under its reserved name without overwriting an existing file. Persist the directory update before replacing any active data.
2. Read the verified backup to build a fresh 1.0 environment. Close it, reopen read-only and compare every key and value in order against a second managed scan, including count and explicit cursor exhaustion. No backup or staged file becomes active on a mismatch.
3. Run the existing `ReadRecord` path on the verified rows before cutover and retain the normal owned recovery dictionary for delivery. This catches missing application serializers and undecodable records while the old file is still active. Do not deserialize just to copy or serialize any value again. Existing headerless records still require the legacy outer Protobuf codec.
4. Close all handles and mappings except the guard. Recheck source identity, generations and bytes against the backup. Flush the staged file and use a same-filesystem atomic replacement of `data.mdb` with the staged data file. Require tested platform-specific file and directory durability guarantees. Never implement replacement as delete then move. Failure to provide the required guarantees blocks conversion.
5. Reopen the published named database without creation. Only after successful validation emit the usual `LoadData` when nonempty and one `LoadAllCompleted`, then enter `Active`. On failure preserve the cause in `LoadFailedException` and emit neither message. Never automatically swap back after publication.

### 5. Determine recovery from the active file

The active filename is the commit point. Two directory renames would leave a window with no active directory. A separate phase journal would introduce a second source of truth.

| Observed on restart | Action |
| --- | --- |
| Valid 0.9, no backup | In auto mode build anew. Never promote abandoned output. |
| Valid 0.9, matching complete backup | In auto mode reuse the byte-identical backup and build a fresh stage. |
| 0.9 with conflicting backup, invalid active data, or missing active file with migration evidence | Fail closed, preserve artifacts and report paths. |
| Valid 1.0 with backup or abandoned stage | Use current data, even if the backup predates newer writes. Retain backup. |
| Legacy input with migration disabled | Leave all data and migration artifacts untouched and explain how to enable conversion. |

Only remove temporary files proven to belong to the current attempt. Report abandoned attempts encountered on recovery paths for operator cleanup. Do not search for them during successful 1.0 startup. Never follow links, delete unrelated files or age out backups automatically. Log start, resolved path, backup, completion counts, bytes and elapsed time, or failure phase with remediation. Never log user keys or values.

## Risks / Trade-offs

- **Extra disk use and startup delay** → Budget for two copies of the original plus the new file at peak. Measure cold startup with realistic stores and document readiness probe allowances. Keep normal write-behind and acknowledgement semantics.
- **Legacy writers can bypass the guard** → Stop all earlier users of the volume first. Check for changes before publication. File comparisons cannot make concurrent writers safe.
- **Unsupported formats or undetectable damage** → Preserve the original, explain manual recovery and test damaged inputs. Structural checks cannot detect every possible corrupted payload.
- **Different filesystem guarantees** → Exercise interruption on each supported OS and fail closed on filesystems without the required exclusion and replacement semantics.

## Migration Plan

Document the beta4 boundary and the separate record-format change from [#9161](https://github.com/akkadotnet/akka.net/pull/9161) in the v1.6 breaking-change ledger and upgrade guide. Inventory actual per-node paths, including sharding and port-expanded directories. Quiesce writers, take an independent consistent backup, confirm disk space, start v1.6 and verify recovery before admitting traffic. Existing 1.0 beta users skip conversion. Avoid shared-volume rolling upgrades.

For rollback, stop all writers and preserve the current file. Only restore the retained 0.9 copy with a compatible binary if no newer state must be retained. Startup itself can write state. Once state advances, reconcile or roll forward. Operators remove the backup after acceptance under their retention policy.

## Open Questions

- Which additional source layouts, particularly 16 KiB pages, can be demonstrated with real legacy fixtures before v1.6 ships?
- Which local filesystems can pass the lock, replacement and crash-durability tests on Windows, Linux and macOS? Unsupported combinations must fail safely with guidance.
