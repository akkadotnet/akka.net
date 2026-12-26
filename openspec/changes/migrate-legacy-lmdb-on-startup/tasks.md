## 1. Establish real upgrade fixtures

- [x] 1.1 Extend the isolated `Fixtures/lmdb-1.5.76/generator` to retain closed actor-created CRDT and sharding databases and native ordered row dumps. Keep the existing golden TSV unchanged and record package versions, page size and platform.
- [x] 1.2 Generate a larger actor-written database with Unicode keys, nested application serializers, multi-page values and enough rows for multiple batches. Keep legacy native packages confined to the fixture generator. Make the tests reproducible without private repository access.
- [x] 1.3 Add a regression test opening an original 0.9 file directly with the current store. Prove the pre-change load failure and source preservation, then use this fixture for automatic recovery.

## 2. Read legacy files in managed code

- [x] 2.1 Incorporate the managed scanner as internal nullable-enabled types in `Akka.DistributedData.LightningDB`. Implement read-only metadata inspection, checked bounds and catalog validation with explicit unsupported-format errors.
- [x] 2.2 Implement ordered traversal of branch, leaf and overflow pages, including empty roots and shrunk values. Validate unique visits, key order, counts, source stability and allocation limits. Expose borrowed spans only during the internal visitor call.
- [x] 2.3 Compare against independent 0.9.29 and 0.9.35 cursor output across splits, updates, deletions and page reuse. Reject malformed inputs, other databases, unsupported flags, truncation and corrupt page graphs without writing the source.

## 3. Implement staged conversion and recovery

- [x] 3.1 Establish exclusive directory ownership and reserved-path rules. Verify contention between actors and between processes, lock release on faults and safe handling of stale guard files.
- [x] 3.2 Reuse the ordinary read-only environment and transaction for current stores. Classify missing, legacy and ambiguous stores before any create-capable open. Limit legacy detection to two fixed-size headers on native format errors. Test permission failures, missing named databases, empty legacy stores, missing active files with orphaned artifacts and current beta stores.
- [x] 3.3 Create a protected staging directory and durable no-overwrite backup alongside the active file. Verify bytes, permissions and source identity. Reject conflicting backups and unsafe links. Reuse an identical backup after interruption.
- [x] 3.4 Implement the bounded 1.0 writer using the existing LightningDB pin, configured map size, checked put and commit results, and no key filtering. Reopen the stage and compare keys, values, count and cursor termination against a fresh source scan.
- [x] 3.5 Implement atomic same-filesystem replacement with platform-specific durability checks. Reopen without creation. Inject failures around backup publication, each batch, verification, replacement and reopen. Restart from each state and prove that current data always wins over stale copies.
- [x] 3.6 Exercise process termination on both sides of replacement, insufficient disk and map space, changed sources, failed commits, permission failures and unsupported filesystems. Verify no unrelated files or retained backups are deleted.

## 4. Integrate the durable store lifecycle

- [x] 4.1 Add `migration-mode = auto` with `off` support and invalid-value diagnostics. Test direct props defaults, resolved paths, DData and sharding fallback and overrides, and isolation from custom and in-memory stores.
- [x] 4.2 Route initial `LoadAll` through the guarded startup path. Reuse normal record decoding and owned payloads to validate staged records before replacement. Verify missing serializers and bad envelopes leave the legacy store active.
- [x] 4.3 Preserve the load protocol, `LoadFailedException` cause, restart behavior and final write-behind flush under ownership. Log paths, progress, counts, elapsed time and recovery guidance without application keys or values. Assert no partial replies or premature write acknowledgements.
- [x] 4.4 Run async TestKit recovery against the original files with serialization v2 on and off. Verify remembered entities restart without traffic, legacy and new framed rows coexist, and a second startup recovers subsequent writes without reconversion.
- [x] 4.5 Run DData and sharding multi-node tests with independent per-node volumes. Verify normal immediate writes, write-behind, restart and custom application serializers after migration.
- [x] 4.6 Count environment opens, scans, filesystem calls and importer invocations in tests. Prove zero additional detection I/O on existing 1.0 stores, including after migration with a backup, and zero checks on writes or flushes. Exercise wrapped format errors and unrelated failures.
- [x] 4.7 Use BenchmarkDotNet to compare unchanged and proposed startup on empty, small and large current stores with and without retained backups. Report time and allocations for open, ownership guard and full recovery separately. Verify no migration-specific allocation on a current open, no size-dependent detection cost and no measurable steady-state write regression.

## 5. Validate and document v1.6 rollout

- [x] 5.1 Publish and run a Native AOT import probe against the integrated path. Inspect packaged assets for legacy binaries and new trim warnings. Run the applicable Release test suites, API approvals and incremental checks.
- [x] 5.2 Exercise actual supported OS and filesystem combinations with native legacy fixtures, including mounted directories. Record validated layouts, cold startup time, peak disk and memory cost and failed-platform diagnostics. Confirm current stores avoid the migration copy.
- [x] 5.3 Update `BREAKING_CHANGES_V1.6.md` in the implementation PR with status, component, change type and migration guidance. Correct the dependency row and distinguish file conversion from headerless Protobuf compatibility in the #9161 entry.
- [x] 5.4 Document beta4, resolved directory examples, both configuration paths, opt-out, maintenance windows, free space, backups, unsupported custom outer serializers, operator cleanup and rollback limits in the v1.6 upgrade guide and DData documentation.
