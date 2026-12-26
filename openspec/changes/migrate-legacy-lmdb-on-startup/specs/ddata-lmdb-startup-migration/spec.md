## ADDED Requirements

### Requirement: Automatic migration belongs to the built-in LMDB store

The built-in store SHALL default to `migration-mode = auto` under `akka.cluster.distributed-data.durable.lmdb`, including direct store configuration with the setting omitted. It SHALL honor sharding's existing overrides and fallback, accept `off` and reject unknown modes before modifying data.

#### Scenario: Existing application upgrades without configuration changes

- **WHEN** a v1.6 store receives its initial `LoadAll` for a supported 0.9 environment with no migration setting
- **THEN** it SHALL migrate and recover that store before accepting writes without requiring an external utility or legacy native library

#### Scenario: Independent policy for remembered entities

- **WHEN** the DData policy is automatic and `akka.cluster.sharding.distributed-data.durable.lmdb.migration-mode` is `off`
- **THEN** the sharding store SHALL refuse legacy conversion without changing the legacy file or creating a stage or backup
- **AND** ordinary DData SHALL retain its own policy

#### Scenario: Unknown migration mode

- **WHEN** the configured mode is neither `auto` nor `off`
- **THEN** initialization SHALL report the invalid setting before creating or changing any store files

#### Scenario: No built-in store is in use

- **WHEN** an application uses only in-memory DData or supplies an unrelated custom store
- **THEN** the migration code SHALL perform no filesystem operations for that replicator

### Requirement: Establish ownership and identify the source safely

The store SHALL guard the resolved directory against concurrent cooperating owners before inspection and through its final flush. It MUST distinguish an absent database, a valid current database, a supported legacy database and an unreadable or ambiguous store before a create-capable open. An open error alone MUST NOT trigger migration.

#### Scenario: Fresh directory

- **WHEN** the configured path resolves to a new or empty directory without evidence of an earlier store
- **THEN** normal initial database creation SHALL work in either mode without creating a migration backup

#### Scenario: Current directory

- **WHEN** the resolved path already holds a valid 1.0 store
- **THEN** the store SHALL load it directly in either mode without rewriting it for migration or scanning the legacy tree

#### Scenario: Invalid, unknown or ambiguous data

- **WHEN** the active file is empty, truncated, inaccessible, corrupt, unsupported or missing while prior-store evidence remains
- **THEN** recovery SHALL fail without initializing an empty database, substituting an older generation or replacing the source
- **AND** an `MDB_INVALID` error alone SHALL never authorize a conversion

#### Scenario: Another actor or process owns the store

- **WHEN** a second cooperating owner starts against the same resolved directory or exclusive ownership cannot be established
- **THEN** the new owner SHALL fail before creating, copying or changing database files
- **AND** actor restart SHALL reacquire ownership before any direct transition to active operation

### Requirement: Constant-cost detection on current stores

Format detection SHALL reuse the ordinary read-only recovery open. Its incremental work on a valid 1.0 store SHALL be independent of database size and directory contents. The lifetime ownership guard is acquired once per actor instance. Detection SHALL add no work to writes.

#### Scenario: Reopen after migration with a large backup

- **WHEN** a valid 1.0 store starts with or without a retained backup or staging remnants
- **THEN** the same environment and read transaction SHALL serve the ordinary load with no additional opens, header reads, backup access, directory walks, migration allocations or second scan for detection

#### Scenario: Store and flush steady-state updates

- **WHEN** the active actor handles immediate writes, write-behind flushes or a shutdown flush
- **THEN** those paths SHALL perform no migration checks, file probes or ownership reacquisition

#### Scenario: Bound the failure path

- **WHEN** the initial native environment open fails with a possible format mismatch
- **THEN** detection SHALL inspect at most two fixed-size metadata headers before deciding whether to invoke the legacy importer
- **AND** unrelated I/O failures and errors after the environment opens SHALL bypass the legacy reader entirely

### Requirement: Lossless managed import of supported legacy stores

The reader SHALL support 64-bit little-endian LMDB 0.9 files with 4 KiB pages, default byte ordering and a single named `ddata` database. It SHALL validate committed metadata and tree structure, traverse only the newest committed snapshot and stream every key and value byte-for-byte into a separate LMDB 1.0 environment using the configured map size and bounded transactions. The importer MUST NOT depend on an LMDB 0.9 runtime, reserialize values or filter rows by current durable keys.

#### Scenario: Data written by released actors

- **WHEN** the source contains user CRDTs, nested application payloads, pruning state, tombstones or remembered-entity keys
- **THEN** every stored key and value SHALL survive independently of the selected v1.6 writer binding
- **AND** subsequent ordinary writes SHALL use the existing configured serialization path

#### Scenario: Multi-level tree with updates

- **WHEN** a store has branch pages, replaced or deleted keys, reused pages, Unicode keys and multi-page overflow values
- **THEN** the ordered output SHALL match an independent native 0.9 cursor in both count and bytes
- **AND** the original file SHALL remain byte-identical until publication

#### Scenario: Empty legacy database

- **WHEN** a valid committed `ddata` descriptor contains zero records
- **THEN** conversion SHALL create a verified empty named database and complete recovery without a `LoadData` message

#### Scenario: Unsafe traversal or unsupported layout

- **WHEN** metadata violates the format or transaction invariants, page references overlap or cycle, sizes exceed bounds, statistics differ, or another database or unsupported flags are present
- **THEN** the importer SHALL reject the input before publication, even if earlier staging batches committed successfully

### Requirement: Verify and preserve data before cutover

The store SHALL durably retain a byte-identical backup named `data.mdb.0.9.bak` beside the active file, compare the complete reopened destination with the source and validate normal record decoding before publishing. It SHALL protect staged and backup bytes at least as restrictively as the original. It MUST replace the active file atomically on the same filesystem while leaving the configured directory in place.

#### Scenario: Successful publication

- **WHEN** every key, value, row count, cursor termination and decoded record passes verification and the source remains unchanged
- **THEN** the store SHALL close the data handles, replace the active file and reopen the current database without creation
- **AND** the retained backup SHALL remain an independently readable copy of the original legacy file

#### Scenario: Verification, resource or decoding failure

- **WHEN** a put or commit fails, disk or map space runs out, source identity changes, comparison fails, a serializer cannot recover a record or safe replacement is unavailable
- **THEN** the store SHALL fail without publishing staged data or modifying the legacy source
- **AND** it MUST NOT overwrite a conflicting backup or delete unrelated files

### Requirement: Deterministic restart after interruption

On startup the store SHALL make the recovery decision from the validated active file. It MUST NOT promote abandoned staging output or automatically restore the legacy backup.

#### Scenario: Interrupted before publication

- **WHEN** automatic migration restarts with an intact 0.9 active file and an abandoned stage
- **THEN** it SHALL rebuild from the active state using a fresh stage
- **AND** it SHALL reuse an existing backup only after verifying byte equality, failing safely on a conflict

#### Scenario: Interrupted after publication or restarted after new writes

- **WHEN** a valid 1.0 file is active alongside a legacy backup or abandoned stage
- **THEN** recovery SHALL use the current file, preserve newer records and leave the backup unchanged
- **AND** if that active file later becomes unreadable the store SHALL report failure without restoring stale data

### Requirement: Preserve the durable store protocol and expose migration outcomes

The store SHALL preserve the existing recovery protocol, write acknowledgements, write-behind behavior and cluster wire formats. It SHALL report migration start and outcome with the resolved path, backup location, counts and elapsed time when available. Diagnostic messages MUST omit application keys and payloads.

#### Scenario: Successfully recovered data

- **WHEN** the published store reopens and recovered data is available
- **THEN** the replicator SHALL receive the recovered records via `LoadData` followed by exactly one `LoadAllCompleted` before normal writes resume
- **AND** DData-backed remembered entities SHALL restart without new entity traffic with serialization v2 enabled or disabled

#### Scenario: Recovery is blocked

- **WHEN** initial `LoadAll` cannot recover safely, including disabled migration on legacy data or failure to reopen after publication
- **THEN** the store SHALL surface `LoadFailedException` with the cause, phase, path and actionable recovery guidance
- **AND** it SHALL emit neither partial recovery data nor a completion or successful write acknowledgement
