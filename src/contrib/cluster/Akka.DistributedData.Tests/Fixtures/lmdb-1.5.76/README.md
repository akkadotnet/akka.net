# LMDB records written by Akka.NET 1.5.76

`records.tsv` contains every record in the two temporary LMDB databases written by
the released Akka.NET **1.5.76** packages. Each line holds the UTF-8 durable key, a
tab, and the uppercase hexadecimal value from LMDB. The file uses LF and UTF-8
without a BOM.

The generator sends CRDT envelopes through the real 1.5.76 `LmdbDurableStore`. It
also joins a single-node 1.5.76 cluster and starts three entities in two shards.
Sharding writes its own shard index and entity sets through its ddata replicator
and the same LMDB store. The generator reopens both databases with the released
store and compares the recovered data, version vectors, and pruning metadata to
`Shared/GoldenRows.cs` before emitting the dump.

| Key | Recorded value |
| --- | --- |
| `flag` | Enabled flag |
| `gcounter` | Two node contributions (11 and 7) |
| `pncounter` | Increment of 12 and decrement of 3 on different nodes |
| `gset` | Grow-only set of fruit names |
| `legacy-json` | `LWWRegister<Send>` with the nested `Send` written by JSON (serializer ID 1) |
| `legacy-pubsub` | The same register with the nested `Send` written by PubSub (serializer ID 9) |
| `lww-int` | `LWWRegister<int>` with 42 written by the primitive serializer (ID 17) |
| `lww-note` | `LWWRegister<GoldenNote>` with an application serializer (ID 871601, manifest `note-v1`) |
| `lwwdictionary` | Last-writer-wins dictionary with an integer value (gzip) |
| `ordictionary` | Observed-remove dictionary with a `GCounter` value (gzip) |
| `ormultivaluedictionary` | One key with two color values (gzip) |
| `orset` | Observed-remove string set with two distinct dots (gzip) |
| `pncounterdictionary` | Dictionary with a positive and a negative counter component (gzip) |
| `pruned` | Counter after collapsing a removed node, with the persisted pruning marker |
| `shard-golden-all` | Remembered shard index (`east` and `west`) |
| `shard-golden-east-2` | Remembered entity `east-1` (gzip) |
| `shard-golden-east-4` | Remembered entity `east-2` (gzip) |
| `shard-golden-west-4` | Remembered entity `west-1` (gzip) |

The 1.6 tests migrate copies of the original databases and compare every legacy
value against `records.tsv` using a native LMDB cursor. They write a new framed
record and reopen the store with a different serializer binding to check that
both legacy and framed records recover together.
They also start Sharding over the legacy Sharding records and observe the entities
starting without sending any entity messages.

## Do not regenerate casually

The dump preserves what a released version wrote. Regenerate only to extend
coverage and review the resulting byte diff. Keep the package pins at 1.5.76.

To regenerate from the repository root, run:

```bash
fixture="$PWD/src/contrib/cluster/Akka.DistributedData.Tests/Fixtures/lmdb-1.5.76"
nice -n 10 dotnet build "$fixture/generator/GoldenGenerator.csproj" -c Release -m:4
nice -n 10 dotnet run --project "$fixture/generator/GoldenGenerator.csproj" -c Release --no-build -- "$fixture"
```

The standalone generator has local MSBuild props and exact NuGet version
references. Its assembly name matches the DData test assembly so it can use
the released pruning API exposed to that assembly. DotNetty binds an ephemeral
port for the generator cluster. The generator fixes the advertised port and sets
the UID before cluster startup so the genuine Sharding writes are reproducible.

## Physical LMDB 0.9 upgrade fixtures

The generator also saves closed `crdts.mdb` (14 rows), `shards.mdb` (4 rows) and `empty.mdb` (zero rows) files from the released actors. Tests copy each to a disposable directory as `data.mdb` before starting the current store. The ordered TSV remains the independent native cursor reference. `large.mdb.gz` contains a separate 1,500-key actor store with Unicode keys, application serializer 871601, and 150 multi-page payloads. Compression keeps repeated test values small in Git.

These files were produced on Linux x64, 4096-byte pages, with Akka.NET 1.5.76, LightningDB 0.16.0 and LMDB 0.9.29. Regenerate only with the pinned generator above. Use an empty output directory first and compare the TSV. The physical page layout can vary between runs. Never open the committed originals for writing.
