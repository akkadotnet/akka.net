## Why

Akka.NET 1.6.0-beta4 switched the built-in DistributedData store to LMDB 1.0 in [#8797](https://github.com/akkadotnet/akka.net/pull/8797). That engine rejects healthy 0.9 files before the legacy record decoder can run, so upgrading a node can prevent durable DData and remembered entities from recovering.

Tracked in [#9317](https://github.com/akkadotnet/akka.net/issues/9317).

## What Changes

- Embed a managed, read-only LMDB 0.9 reader directly in `Akka.DistributedData.LightningDB`. Use the existing LightningDB dependency to write LMDB 1.0. Users need no migration executable, legacy native binary or package downgrade.
- **BREAKING** On the first v1.6 startup with a supported legacy store, automatically replace the active `data.mdb` with a verified 1.0 copy. Keep a byte-identical backup in the same directory. Older binaries cannot open the new file. Provide `durable.lmdb.migration-mode = off` to refuse conversion before any data changes. Default to `auto`.
- Preserve every raw key and value, including user-defined durable keys and sharding metadata. Keep the existing recovery and serialization contracts. Leave fresh stores, valid 1.0 stores, in-memory DData and other store implementations on their normal paths.
- Use the normal recovery open as the format check. A valid 1.0 store incurs no additional database opens, data reads or scans for detection. Writes perform no migration checks.
- Require exclusive ownership, verify the staged database before publication, and recover deterministically after interruption. Report failures with the affected path and recovery guidance. Never replace unreadable data with an empty store or replay a stale backup automatically.

## Capabilities

### New Capabilities

- `ddata-lmdb-startup-migration` covers format detection, startup policy, managed conversion, verified cutover, restart and operator recovery.

### Modified Capabilities

None.

## Impact

The implementation touches the LMDB store, DData reference configuration, recovery and sharding tests, the v1.6 breaking-change ledger and upgrade documentation. Operators need downtime for that local store and space for the original, backup and staged copy. Automatic migration concerns the local database format only. The cluster wire protocol, CRDT codecs, public .NET API and package dependencies stay unchanged.
