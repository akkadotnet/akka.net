#### 1.5.77 December 29th, 2026 ####

Akka.NET v1.5.77 adds a MySQL storage provider for Akka.Reminders and backports a large batch of bug fixes from `dev` for Cluster.Sharding, DistributedData, Cluster.Tools, Akka.Streams, Akka.Hosting, Akka.Remote and the core scheduler. It also fixes the `System.Memory` version conflicts that .NET Framework applications have seen since 1.5.72. Several of the fixes change behavior you may depend on, so read the next section before you upgrade.

**Check these before upgrading.** Each one is described in full in its component section below.

* **Builds:** the core `Akka` package now brings in Akka.Analyzers 0.4.0. Its new rule AK2006 is an error, and AK2007 is a warning that fails a build with warnings as errors.
* **Process exit codes:** Akka.Hosting and `akka.coordinated-shutdown.exit-clr = on` now exit with the shutdown reason's own code. A downed node exits 3, a failed cluster join exits 4, and a graceful cluster leave exits 0. Check any supervisor, alert or script that acts on the old codes.
* **Health checks:** the Akka.Persistence journal and snapshot store checks now report the `unHealthyStatus` you configured, which defaults to `Degraded`. They used to report `Unhealthy` always. ASP.NET Core answers HTTP 200 for `Degraded` by default, so a readiness probe that used to fail can now pass. Pass `HealthStatus.Unhealthy` to `WithHealthCheck` to keep the old result.
* **Hosting configuration:** `HoconAddMode.Replace` now discards HOCON added earlier. Use `HoconAddMode.Prepend` if you relied on the earlier HOCON as a fallback.
* **Kill switches:** an aborted stream now fails with the exception you passed to `Abort`, not an `AggregateException` that wraps it.
* **Pub-sub:** `PublishWithAck` no longer reports success for a local topic that has no subscribers.
* **Akka.Reminders:** the `Akka.Reminders.Sql` package is no longer published. Schedule calls throw `ArgumentException` for keys that are too long for the database, and interrupted SQL writes can throw `OperationCanceledException`.
* **Tests:** `TestBarrier.Await` now throws when it times out, multi-node specs whose roles can't be worked out now fail, and the Hosting TestKits no longer change the thread's actor context when a test reads `Sys` or `Host`.

Existing wire formats, journal formats and database schemas are unchanged.

**Akka.Reminders**
* [Add a MySQL storage provider](https://github.com/akkadotnet/akka.net/pull/9314) - The new `Akka.Reminders.MySql` package stores reminders in MySQL 8.0.19 or later with InnoDB. Call `WithMySqlStorage(connectionString)`, or load HOCON with `WithMySqlStorageFromConfig()`. The provider creates its table on first use, or you can apply the creation script in the package and turn automatic initialization off.
* [Move the shared SQL storage code into `Akka.Reminders.Sql.Shared`](https://github.com/akkadotnet/akka.net/pull/9321) - The MySQL, PostgreSQL, SQL Server and SQLite providers now share one implementation. `Akka.Reminders.Sql.Shared` is a new package that the providers depend on. Keep installing the provider package for your database. No configuration or schema changes.
* [Stop publishing the `Akka.Reminders.Sql` package](https://github.com/akkadotnet/akka.net/pull/9316) - **Upgrade action:** 1.5.76 is the last 1.5 version of this combined package. Replace it with `Akka.Reminders.SqlServer`, `Akka.Reminders.PostgreSql` or `Akka.Reminders.Sqlite` and use that package's hosting extensions. Keep your connection string, schema and table name. Stored reminders are unchanged.
* [Reject reminder keys that are too long for SQL storage](https://github.com/akkadotnet/akka.net/pull/9257) - A key too long for the SQL Server or PostgreSQL table failed with a raw SQL error and made the scheduler start storage recovery as if the database were down. **Behavior change:** the client's schedule methods now throw `ArgumentException` with the measured lengths, and nothing is written. SQL Server allows 255 UTF-16 code units each for the shard region name, entity ID and reminder key, and 446 combined. PostgreSQL allows 255 characters each and 2,670 UTF-8 bytes combined. MySQL allows 255 characters each. SQLite and in-memory storage accept any length. The limits match the tables our scripts create; the check does not read your table's own column sizes. **Rolling upgrades:** the scheduler replies with a new response code, `InvalidKey` (3). A client on 1.5.76 does not throw for it, so treat every code other than `Success` as a failure. Fixes [#9234](https://github.com/akkadotnet/akka.net/issues/9234).
* Retry sooner after the first acknowledgement timeout ([#9177](https://github.com/akkadotnet/akka.net/pull/9177), [#9261](https://github.com/akkadotnet/akka.net/pull/9261)) - **Behavior change:** when the first delivery of a reminder isn't acknowledged in time, the scheduler now retries it after `ReminderSettings.AckTimeoutRedeliveryDelay`, 2 seconds by default, instead of the 60-second default backoff. This includes timeouts it finds at startup. Later timeouts, negative acknowledgements and missing shard regions keep the same capped exponential backoff as 1.5.76, and every timeout still counts toward `MaxDeliveryAttempts`.
* [Don't let a retry overwrite a concurrent acknowledgement or cancellation](https://github.com/akkadotnet/akka.net/pull/9276) - A retry could overwrite an acknowledgement or cancellation that committed while the scheduler was preparing it, so a finished reminder fired again. Retries are now written only if the stored row still matches what the scheduler read. All built-in providers support this. A custom storage provider keeps the old behavior until it implements `IConditionalReminderRetryStorage`. Fixes [#9081](https://github.com/akkadotnet/akka.net/issues/9081).
* [Keep committed acknowledgements when a SQL write is cancelled](https://github.com/akkadotnet/akka.net/pull/9330) - **Behavior change** for code that calls a SQL storage provider directly: an interrupted write can now throw `OperationCanceledException`. If a batch of acknowledgements is interrupted after its first result, you get one result per input in order, with `Error` for each row that isn't confirmed. A cancelled commit can still have reached the database, so check the occurrence before you retry it. The scheduler already handles this. Fixes [#9324](https://github.com/akkadotnet/akka.net/issues/9324).
* [Write buffered acknowledgements before the scheduler hands over](https://github.com/akkadotnet/akka.net/pull/9243) - Acknowledgements the scheduler had received but not yet written could be lost when its cluster singleton moved, so those reminders were delivered again.
* [Skip unreadable rows in the acknowledgement timeout scan](https://github.com/akkadotnet/akka.net/pull/9244) - One row whose payload couldn't be deserialized stopped timeout retries for every other reminder. Such rows are now skipped and logged, and stay `AwaitingAck`.
* [Deliver through shard region proxies](https://github.com/akkadotnet/akka.net/pull/9241) - `DefaultShardRegionResolver` now finds a shard region proxy as well as a hosted region, so the scheduler's node no longer has to host every region it delivers to. Fixes [#9108](https://github.com/akkadotnet/akka.net/issues/9108).
* [Quote SQL names and fix `WithSettings(Action)`](https://github.com/akkadotnet/akka.net/pull/9245) - Schema and table names that contain punctuation now work with SQL Server, PostgreSQL and SQLite. Index and primary key names stay the same for names that already worked. `WithSettings(Action<ReminderSettings>)` could never change a setting, and the clustered builder's version reset earlier settings to their defaults. It is now `[Obsolete]`; use the new `WithSettings(Func<ReminderSettings, ReminderSettings>)`, for example `WithSettings(s => s with { MaxDeliveryAttempts = 5 })`.
* [Read only the requested page when listing an entity's reminders](https://github.com/akkadotnet/akka.net/pull/9331) - The SQL providers read every row for the entity and threw most of them away. Reminders with the same scheduled time now come back in a stable order. Fixes [#9323](https://github.com/akkadotnet/akka.net/issues/9323).
* Faster SQL writes ([#9340](https://github.com/akkadotnet/akka.net/pull/9340), [#9341](https://github.com/akkadotnet/akka.net/pull/9341)) - SQL Server batch writes now send key parameters at the width of the indexed columns, and SQLite writes acknowledgements with a join on the key. In [local benchmarks](https://github.com/akkadotnet/akka.net/pull/9345), SQL Server dispatched 1.6 to 2.6 times as many reminders per second, and a 256-row SQLite acknowledgement flush went from 296 ms to 5 ms.
* [Ship the creation script and README in each provider package](https://github.com/akkadotnet/akka.net/pull/9343) - Each SQL provider package now has its creation script under `Scripts/`, and the README explains how to run it from an EF Core migration.
* [Hide connection strings in the settings' `ToString`](https://github.com/akkadotnet/akka.net/pull/9380) - `ToString` on the SQL storage settings printed the whole connection string, password included. It now prints `ConnectionString = ***`.

**Akka.Cluster.Sharding**
* [Handle `HandOff` and `LeaseLost` while a shard loads or hands off](https://github.com/akkadotnet/akka.net/pull/9412) - A shard that lost its lease during a hand-off kept its entities running, so the same entity could run on two nodes. It now stops them at once, and they don't get to finish their stop message. A shard that is still loading remembered entities now answers a hand-off right away instead of stalling it until `handoff-timeout`; messages it had stashed while loading go to dead letters. This only affects shards with `use-lease` or `remember-entities`, both off by default. Fixes [#9409](https://github.com/akkadotnet/akka.net/issues/9409).
* [Retry graceful shard shutdown and acknowledge the hand-off before the lease is released](https://github.com/akkadotnet/akka.net/pull/9411) - A region that is shutting down no longer gets new shards after one of its hand-offs times out, and the coordinator retries the remaining hand-offs. `ShardRegion` now answers a hand-off once the shard's entities have stopped, without waiting for the lease to be released. If the shard was already stopping, for example after losing its lease, the region answers when the shard has terminated. That case used to wait for the whole `handoff-timeout`, 60 seconds by default. Fixes [#9410](https://github.com/akkadotnet/akka.net/issues/9410).
* [Back off when sharding's DistributedData replicator keeps stopping](https://github.com/akkadotnet/akka.net/pull/9302) - Since 1.5.71, a node whose durable store couldn't be opened, for example because its folder wasn't writable, recreated the replicator in a tight loop, and sharding stayed stuck even after the folder was fixed. The first replacement is still immediate. Later ones back off using `coordinator-failure-backoff`, up to about 30 seconds by default, and sharding resends the requests it was waiting on.
* [Unwrap messages buffered through an `IShardingBufferMessageAdapter`](https://github.com/akkadotnet/akka.net/pull/9231) - Messages buffered for a shard whose home wasn't known yet reached entities still wrapped. A `buffer-size` below 10 also no longer crashes the region with a `DivideByZeroException`. Fixes [#9195](https://github.com/akkadotnet/akka.net/issues/9195).

**Akka.Cluster**
* [Publish local diagnostic events for cluster and shard decisions](https://github.com/akkadotnet/akka.net/pull/9344) - Subscribe to `IClusterDiagnosticEvent` on a node's `EventStream` to see split-brain decisions, who asked for a member to leave or be downed, shard hand-offs, removed regions, and shard allocations and their failures. The events stay on the node and there is nothing to configure. `Cluster.Down` and `Cluster.Leave` gain overloads that take a reason. An allocation strategy that returns an already-cancelled task no longer crashes the coordinator.

**Akka.DistributedData**
* [Fix lost concurrent adds in `ORSet`, LMDB write-behind and pruning](https://github.com/akkadotnet/akka.net/pull/9209) - Merging an `ORSet` remove delta could make a replica drop an element that another node had added at the same time. LMDB write-behind never started its timer for the first write, so a lone write waited for the next write or for shutdown. The pruning clock overflowed, so data from removed nodes might never be pruned. **Rolling upgrades:** the wire format is unchanged, but each node merges for itself, so nodes still on an older version keep the old `ORSet` behavior until you upgrade them. Fixes [#9191](https://github.com/akkadotnet/akka.net/issues/9191) and [#9192](https://github.com/akkadotnet/akka.net/issues/9192).
* [Fix CRDT equality, hashing and `VersionVector` ordering](https://github.com/akkadotnet/akka.net/pull/9227) - Some version vectors that were strictly ahead or behind were reported as `Concurrent`. `Equals` and `GetHashCode` now agree on `ORSet`, `ORDictionary` and its deltas, `GCounter`, `GSet` and `VersionVector`. **Behavior change:** their hash codes differ from earlier versions, and `GSet` equality now uses the default equality of its elements rather than the set's own comparer.

**Akka.Cluster.Tools**
* [Fix `PublishWithAck` success for empty topics, and group lookup across topic names](https://github.com/akkadotnet/akka.net/pull/9232) - **Behavior change:** `PublishWithAck` reported success when a local topic or group still existed but had no subscribers left. The message is now buffered until a subscriber returns or its timeout expires. A `PublishWithAck` to a topic that has only group subscribers now also times out instead of reporting success. An empty topic on another node can still report success. A group publish for `orders` no longer reaches topics such as `orders0`. Fixes [#9200](https://github.com/akkadotnet/akka.net/issues/9200).
* `GetTopics` returns real topic names ([#9235](https://github.com/akkadotnet/akka.net/pull/9235), [#9238](https://github.com/akkadotnet/akka.net/pull/9238)) - **Behavior change:** names are now decoded, so a topic named `orders/eu` comes back as `orders/eu` instead of `orders%2Feu`. Remove any decoding you do yourself. The set no longer contains `null` for groups and actors registered with `Put`.
* [Stop the singleton proxy reporting a false identification timeout on start](https://github.com/akkadotnet/akka.net/pull/9230) - `ClusterSingletonProxy` logged a warning and published `IdentifySingletonResult.Timeout` on every start and every change of the oldest node. Fixes [#8568](https://github.com/akkadotnet/akka.net/issues/8568).

**Akka.Remote**
* [Don't shut down the actor system when a TLS handshake fails for a transport reason](https://github.com/akkadotnet/akka.net/pull/9134) - A DotNetty client whose TLS handshake failed because the connection was reset or closed shut its whole `ActorSystem` down. The association now fails with a warning and is retried. A rejected certificate, a TLS alert or a protocol mismatch still shuts the client down.
* [Use default batching settings for named DotNetty transports](https://github.com/akkadotnet/akka.net/pull/9398) - A transport configured under its own name without a `batching` section stopped the `ActorSystem` from starting, with a `NullReferenceException`. Fixes [#7178](https://github.com/akkadotnet/akka.net/issues/7178).
* [Check that a remote exception type derives from `Exception`](https://github.com/akkadotnet/akka.net/pull/9111) - A serialized exception that names any other type is now refused with a `SerializationException` before any of its fields are read.
* [Copy payload bytes less often in the built-in serializers](https://github.com/akkadotnet/akka.net/pull/9124) - The remoting, persistence, DistributedData, stream ref and Cluster.Metrics serializers no longer copy each payload before writing it. The bytes they write are unchanged. A custom serializer that returns `null` now causes a `SerializationException` that names it.
* [Only blame a missing serializer when none is registered](https://github.com/akkadotnet/akka.net/pull/9149) - A registered serializer that throws while reading a message no longer produces an error that says the serializer is missing.
* [Avoid duplicate TLS connection errors in the log](https://github.com/akkadotnet/akka.net/pull/9015) - Handshakes that failed at the same moment could log the same certificate error twice within the suppression period.

**Akka.Streams**
* [Fail kill switch streams with the abort reason](https://github.com/akkadotnet/akka.net/pull/9376) - **Behavior change:** aborting a `UniqueKillSwitch` or `SharedKillSwitch` now fails the stream with the exception passed to `Abort`. Update code that matches on `AggregateException` or reads `.InnerException` from a kill switch failure. Fixes [#9373](https://github.com/akkadotnet/akka.net/issues/9373).
* [Release completed streams from `SharedKillSwitch`](https://github.com/akkadotnet/akka.net/pull/9268) - A `SharedKillSwitch` kept every completed stream in memory for as long as the switch was alive.
* [Fix cancellation and cleanup in `UnfoldResourceAsync`](https://github.com/akkadotnet/akka.net/pull/9406) - A cancelled create, read or close task no longer hangs the stream, and a read function that keeps throwing no longer overflows the stack. A close function that throws is called once instead of twice, a create function that returns `null` fails the stream, and a close that fails after the stream has stopped is logged as an error. `SelectAsync` is unchanged on 1.5.
* [Preserve buffered elements and report hub and stage termination](https://github.com/akkadotnet/akka.net/pull/9208) - `ChannelSource` and `ChannelSink` no longer drop an element or complete early when another reader or writer gets there first. `BroadcastHub` and `PartitionHub` report failures to current and late consumers. A second consumer of a stream ref is rejected without disturbing the first. `Sink.ActorRefWithAck` tells its target actor when the stage stops abruptly, and `Valve` controls fail with `StreamDetachedException` once the valve has stopped. Fixes [#9189](https://github.com/akkadotnet/akka.net/issues/9189) and [#9190](https://github.com/akkadotnet/akka.net/issues/9190).
* [Keep `PartitionHub`'s buffered elements when upstream completes early](https://github.com/akkadotnet/akka.net/pull/9278) - A hub that completed with elements still buffered and no consumer attached lost them. **Behavior change:** it now stays running until a consumer attaches or its materializer shuts down. Fixes [#9188](https://github.com/akkadotnet/akka.net/issues/9188).
* [Fix `SubFlow.WireTap(Action)`](https://github.com/akkadotnet/akka.net/pull/9399) - It always threw `NotImplementedException`.

**Akka**
* [Use the shutdown reason's exit code in `CoordinatedShutdown` and Akka.Hosting](https://github.com/akkadotnet/akka.net/pull/9366) - **Behavior change:** with `exit-clr = on` and the default `terminate-actor-system = on`, the process always exited with 0. It now exits with the reason's `ExitCode`. Akka.Hosting sets the same code: a downed node exits 3 instead of -1, a failed cluster join exits 4 instead of 0, a failed outbound TLS handshake exits 79 instead of 0, and a graceful cluster leave exits 0 instead of -1. Akka.Hosting never writes a zero, so an exit code your application set is kept.
* [Upgrade Akka.Analyzers to 0.4.0](https://github.com/akkadotnet/akka.net/pull/9408) - **Behavior change:** AK2006 (error) rejects handling `ISystemMessage` inside `ActorRefBase.TellInternal()`; handle system messages in `SendSystemMessage()` instead. AK2007 (warning) flags Akka.Streams `Aggregate` stages whose initial state is a mutable collection; use an immutable one. The analyzers also slow compilation down much less.
* [Fix `System.Memory` conflicts in .NET Framework consumers](https://github.com/akkadotnet/akka.net/pull/9160) - Since 1.5.72, Akka's `netstandard2.0` assemblies referenced `System.Memory` assembly version 4.0.2.0, which could cause `MSB3277` conflicts in .NET Framework applications. They reference 4.0.1.1 again. If you added a binding redirect or a package pin to work around this, check whether you still need it. Fixes [#8974](https://github.com/akkadotnet/akka.net/issues/8974).
* [Fix actor system termination, supervision timing and other concurrency bugs](https://github.com/akkadotnet/akka.net/pull/9206) - `CoordinatedShutdown` can now finish after the actor that started it stops. **Behavior change:** `ActorSystem.WhenTerminated` completes only after every `RegisterOnTermination` callback has run, so don't wait for `WhenTerminated` inside a callback. An exception in a callback is written to stdout, and the remaining callbacks still run. The same change makes `Backoff.OnFailure` supervisors reset their restart count at the end of the retry window, applies fractional backoff factors and jitter in `CircuitBreaker`, and fixes shared state in tail-chopping routers and the DNS cache. Fixes [#9184](https://github.com/akkadotnet/akka.net/issues/9184).
* Scheduler fixes ([#9215](https://github.com/akkadotnet/akka.net/pull/9215), [#9224](https://github.com/akkadotnet/akka.net/pull/9224), [#9279](https://github.com/akkadotnet/akka.net/pull/9279)) - `ActorSystem.Terminate()` no longer hangs when the system finishes terminating before it ever used its scheduler. The scheduler rejects new work if its timer loop dies, and work scheduled at the moment of shutdown either runs or throws. `Dispose` called from a scheduled action no longer waits for itself.
* [Handle more than one message per run with `throughput-deadline-time`](https://github.com/akkadotnet/akka.net/pull/9052) - Every dispatcher with a positive deadline, and every `PinnedDispatcher`, ended its mailbox run after a single message.
* [Fail only the router when a top-level pool can't create its routees](https://github.com/akkadotnet/akka.net/pull/9116) - The exception used to take down the whole `ActorSystem`. Fixes [#9100](https://github.com/akkadotnet/akka.net/issues/9100).
* [Fix a leaked `Ask` registration for cancelled tokens](https://github.com/akkadotnet/akka.net/pull/9005) - An `Ask` with an already-cancelled token left its temporary actor registered.
* TCP and UDP fixes ([#9229](https://github.com/akkadotnet/akka.net/pull/9229), [#9346](https://github.com/akkadotnet/akka.net/pull/9346)) - A TCP connection now closes when an actor that both opened and handles it dies, and it no longer hangs if the peer closes while a requested close waits for a write. If a pending write fails during a close, the handler gets `ErrorClosed`. A stopped UDP listener releases its port, connected UDP binds the local address you asked for, delayed sends are acknowledged to the sender, and `SuspendReading` now works on UDP listeners. Fixes [#9181](https://github.com/akkadotnet/akka.net/issues/9181) and [#9182](https://github.com/akkadotnet/akka.net/issues/9182).
* [Keep the wildcard flag when a local actor selection is forwarded](https://github.com/akkadotnet/akka.net/pull/9349) - A forwarded wildcard selection produced a dead letter or an empty `ActorIdentity` for every actor that didn't have the target. Selections forwarded to another node still behave as before, because the 1.5 wire format has no field for the flag.
* [Don't use console colors on Android, iOS, tvOS or in the browser](https://github.com/akkadotnet/akka.net/pull/9406) - Setting console colors throws on Android and iOS, which sent the default logger into an endless restart loop. This applies to the `net6.0` build; the `netstandard2.0` build is unchanged.

**Akka.Hosting**
* [Fix `HoconAddMode.Replace`, persistence health check status and `MemoryJournal` replay](https://github.com/akkadotnet/akka.net/pull/9354) - **Behavior changes:** `HoconAddMode.Replace` now discards HOCON added earlier, as documented; it used to behave like `Prepend`. The journal and snapshot store health checks report the configured `unHealthyStatus` when a plugin is unhealthy; a degraded plugin reports `Degraded`, or the configured status if that is less severe. The in-memory journal now replays the event itself to a recovering persistent actor instead of its `Tagged` wrapper.
* [Fix `ActorRegistry` waits and provider selection](https://github.com/akkadotnet/akka.net/pull/9204) - `ActorRegistry.GetAsync` no longer misses an actor that registers while a caller starts to wait. A `BootstrapSetup` that only supplies configuration no longer clears a provider chosen earlier, and `WithRemoting` keeps a cluster or custom provider already set in HOCON.
* [Only treat the core MAUI assembly as MAUI](https://github.com/akkadotnet/akka.net/pull/9400) - `AddAkka` no longer throws `PlatformNotSupportedException` in ordinary applications that use a library such as `Microsoft.Maui.Graphics`. Fixes [#8794](https://github.com/akkadotnet/akka.net/issues/8794).

**Akka.Persistence**
* [Fix in-memory queries and empty `PersistAllAsync` batches](https://github.com/akkadotnet/akka.net/pull/9204) - Current in-memory queries no longer leave out the last event when they read in batches, and the live persistence ID query emits each ID once. An empty `PersistAllAsync` batch does nothing instead of throwing. **Behavior change:** an in-memory tag query started from `Sequence(0)` now resumes after the first tagged event. Use `NoOffset` to read a tag from the beginning. Fixes [#9179](https://github.com/akkadotnet/akka.net/issues/9179).

**TestKits**
* [Isolate implicit senders in the Hosting TestKits](https://github.com/akkadotnet/akka.net/pull/8873) - **Behavior change:** reading `Sys` or `Host` no longer changes the thread's current actor cell in `Akka.Hosting.TestKit` or `Akka.Hosting.TestKit.Xunit2`. In the xUnit 2 TestKit, the implicit `TestActor` sender now flows through awaits and `Task.Run`. Pass `ActorRefs.NoSender` explicitly when replies should go to dead letters.
* [Don't lose `TestProbe` messages sent during host startup](https://github.com/akkadotnet/akka.net/pull/9136) - Messages sent to the registered `TestProbe` while the host was starting could go to dead letters.
* [Throw when `TestBarrier.Await` times out](https://github.com/akkadotnet/akka.net/pull/9335) - **Behavior change:** it returned normally when the timeout elapsed, so a test that passed in spite of a timeout now fails with a `TimeoutException`. Fixes [#9283](https://github.com/akkadotnet/akka.net/issues/9283).
* [Don't busy-loop before `AwaitAssert` and `AwaitCondition` time out](https://github.com/akkadotnet/akka.net/pull/9349) - They could retry hundreds of times in the last millisecond. Fixes [#9284](https://github.com/akkadotnet/akka.net/issues/9284).
* [Fix `RejectOnTypeWithDelay<T>` and mark unused settings obsolete](https://github.com/akkadotnet/akka.net/pull/9366) - In Akka.Persistence.TestKit, `RejectOnTypeWithDelay<T>` failed the write instead of rejecting it. `TestKitSettings.TestEventFilterLeeway` and `TestKitStartupTimeout` never had any effect and are now `[Obsolete]`.
* [Fail multi-node specs whose roles can't be worked out](https://github.com/akkadotnet/akka.net/pull/9128) - **Behavior change:** the multi-node test adapters used to drop these specs without running them. The adapters also no longer lose a node's last lines of output or stall a node that logs heavily ([#9018](https://github.com/akkadotnet/akka.net/pull/9018), [#9237](https://github.com/akkadotnet/akka.net/pull/9237)).
* [Report snapshot save failures in the persistence TCK](https://github.com/akkadotnet/akka.net/pull/9090) - The save-snapshot spec now fails with the real cause instead of a bare timeout.

**Docs**
* New pages on [when to use Akka.NET](https://github.com/akkadotnet/akka.net/pull/9328), [Akka.Reminders](https://github.com/akkadotnet/akka.net/pull/9358), [Tell versus Ask, message design and common beginner mistakes](https://github.com/akkadotnet/akka.net/pull/9392), and [actor hierarchies, long-running work and sagas](https://github.com/akkadotnet/akka.net/pull/9393).
* Akka.Hosting is now the recommended setup throughout, with a rewritten [Hosting section](https://github.com/akkadotnet/akka.net/pull/9352), [Getting Started tutorial](https://github.com/akkadotnet/akka.net/pull/9385) and [ASP.NET Core example](https://github.com/akkadotnet/akka.net/pull/9363).
* Corrected stale pages and documented 1.5 features that had shipped without docs ([#9357](https://github.com/akkadotnet/akka.net/pull/9357), [#9365](https://github.com/akkadotnet/akka.net/pull/9365), [#9384](https://github.com/akkadotnet/akka.net/pull/9384), [#9386](https://github.com/akkadotnet/akka.net/pull/9386)).

Many of these fixes link to the original pull request on `dev`. Where the 1.5 version differs, the notes above describe the 1.5 version.

5 contributors since release 1.5.76

| COMMITS | LOC+ | LOC- | AUTHOR |
| --- | --- | --- | --- |
| 86 | 40971 | 14430 | Aaron Stannard |
| 2 | 662 | 29 | Bojan Janjatović |
| 1 | 58 | 9 | Awesome |
| 1 | 380 | 34 | Drew |
| 1 | 22 | 2 | Ariel Fischer |

To see the full set of changes in Akka.NET v1.5.77, [click here](https://github.com/akkadotnet/akka.net/milestone/160?closed=1).

#### 1.5.76 November 30th, 2026 ####

Akka.NET v1.5.76 adds opt-in retry-until-acknowledged delivery for Akka.Reminders, makes the split-brain resolver down a node that a cluster member has quarantined, and fixes two cluster bugs where a restarted node's new incarnation could be dropped by its peers.

**Akka.Reminders**
* [Add opt-in retry-until-acknowledged delivery](https://github.com/akkadotnet/akka.net/pull/8977) - One-off reminders can now retry until they are acknowledged instead of stopping after the scheduler's configured attempt limit. Pass `ReminderRetryPolicy.UntilAcknowledged` to `ScheduleSingleReminderAsync`; the default stays `UseConfiguredAttemptLimit`, so existing calls keep bounded delivery. The policy is stored per reminder in a new `retry_policy` column. With `AutoInitialize = true` the provider adds the column itself. With `AutoInitialize = false` an existing database keeps working with bounded delivery, logs a warning, and rejects an explicit `UntilAcknowledged` request rather than silently downgrading it. Migration scripts for SQL Server, PostgreSQL and SQLite ship in `src/contrib/reminders/docs/migrations/retry-policy/`. **Upgrade note:** an older scheduler ignores the policy column and can exhaust delivery attempts for opted-in reminders, so upgrade every node that can host the scheduler before enabling the feature.

**Akka.Cluster**
* [SBR downs this node when a cluster member quarantines it](https://github.com/akkadotnet/akka.net/pull/9003) - A node that the rest of the cluster downed and removed while it was frozen or paused never learned it was removed: its peers quarantined it and stopped talking to it, and it never saw itself as Down. With lease-majority it could even take the released lease, down everyone else, and run on as a cluster of one that new nodes could join. The split-brain resolver now downs this node as soon as a current cluster member quarantines it, without waiting for `stable-after`. Quarantines from non-members, unknown UIDs, and members that are leaving, exiting or down are ignored, as are quarantines while this node is leaving. Controlled by the new setting `akka.cluster.split-brain-resolver.down-self-when-quarantined-by-member`, on by default. `ThisActorSystemQuarantinedEvent` gains a `RemoteUid` property and constructor; the old constructor is kept.
* [Publish `MemberRemoved` before member additions in `DiffMemberEvents`](https://github.com/akkadotnet/akka.net/pull/8995) - When one gossip diff replaced an incarnation at the same host:port, the new member's event was emitted before `MemberRemoved` for the old one. Subscribers that track members by `Address` — the DistributedData replicator, `ClusterRemoteWatcher`, `ClusterReceptionist`, and user code — added the new address and then removed it, dropping the live incarnation. Removals are now emitted first, matching Apache Pekko. Fixes [#8993](https://github.com/akkadotnet/akka.net/issues/8993).

**Akka.DistributedData**
* [Track replicas by `UniqueAddress` in the `Replicator`](https://github.com/akkadotnet/akka.net/pull/8997) - The replicator kept its member sets and unreachable set keyed by `Address`, so it could not tell two incarnations of one host:port apart. When a node restarted on the same address, the removal deleted the address the new incarnation had just added, and the replicator then dropped every `Read` and `Write` from the new incarnation as coming from an unknown node. Member tracking is now keyed by `UniqueAddress`, and one address never counts twice toward a majority. No wire-format or public API change. Fixes [#8994](https://github.com/akkadotnet/akka.net/issues/8994) and [#8991](https://github.com/akkadotnet/akka.net/issues/8991).

**Akka.TestKit**
* [Make `TestScheduler.Advance` safe when two threads call it at once](https://github.com/akkadotnet/akka.net/pull/8992) - Two threads calling `Advance` could pick the same slot, so one threw `ArgumentNullException`, both delivered the same items, and the unsynchronized clock update could lose time. `Advance`, `AdvanceTo` and scheduling now share one lock, and `Advance` claims each due slot before running its items, so a nested `Advance` from inside an action cannot run them again.

**Akka.Remote / TLS**
* [Avoid duplicate TLS certificate warnings after concurrent callbacks](https://github.com/akkadotnet/akka.net/pull/9016) - Concurrent certificate callbacks can finish in reverse start order. Each caller read the clock before its callback ran, so a delayed caller looked like the clock had gone backwards to the warning limiter, and the same fallback warning was logged twice inside the 5-minute suppression window. The clock is now read inside the limiter's lock. Affects DotNetty TLS with a certificate callback (`TlsCertificateSource.FromCallback`).

1 contributor since release 1.5.75

| COMMITS | LOC+ | LOC- | AUTHOR |
| --- | --- | --- | --- |
| 9 | 3025 | 500 | Aaron Stannard |

To see the full set of changes in Akka.NET v1.5.76, [click here](https://github.com/akkadotnet/akka.net/milestone/159?closed=1).

#### 1.5.75 November 16th, 2026 ####

Akka.NET v1.5.75 adds restart-free TLS certificate rotation for the DotNetty transport, fixes two certificate-validation gaps that silently disabled security checks, backports two Akka.Persistence ordering fixes, and brings Akka.Reminders to the 1.5 line as `Akka.Reminders.*` packages.

**Upgrading from `Aaron.Akka.Reminders`?** The package IDs are now `Akka.Reminders`, `Akka.Reminders.Sql`, `Akka.Reminders.SqlServer`, `Akka.Reminders.PostgreSql` and `Akka.Reminders.Sqlite`, and the module shares the Akka.NET version number. Change your package references; stored data is read-compatible, proven by a golden-database spec against data written by the released `Aaron.Akka.Reminders` 1.5.73 packages.

**Two behavior changes to check before upgrading.** `CertificateValidation.ValidateHostname(expectedHostname)` and `SslOptions.CustomValidator` now actually enforce what they were configured to enforce. Both were silently no-ops in earlier versions, so a peer that used to connect may now fail the TLS handshake. See the Akka.Remote / TLS section below.

**Akka.Remote / TLS**
* [Rotate DotNetty TLS certificates without a restart](https://github.com/akkadotnet/akka.net/pull/8960) - A node can now pick up a renewed TLS certificate with no restart. Set `akka.remote.dot-netty.tcp.ssl.certificate.common-name` to find the certificate in a store by name, or point `ssl.certificate.path` at a folder of PKCS#12/PEM files, and place the renewed certificate beside the old one. New connections use it within about 10 seconds; open connections keep the certificate they started with. In code, use `DotNettySslSetup.FromSource` with `TlsCertificateSource`, or `SslOptions.CertificateSource` in Akka.Hosting. Existing TLS setups are unchanged. **Behavior change:** a certificate source checks that the certificate is allowed for the role. With `require-mutual-authentication = true` (the default) the certificate must allow both client and server authentication. `X509Certificate`, a single-file `Path` and a `Thumbprint` are not checked this way, so a certificate that worked before may be skipped with a warning when moved to a source, and a node with no other usable certificate does not start.
* [Add `TlsCertificateSource` for TLS certificate rotation](https://github.com/akkadotnet/akka.net/pull/8959) - The new `Akka.IO.TlsCertificateSource` resolves a certificate from a store common name, a thumbprint, a single file, or a folder of files, and re-checks it once a minute. A certificate that cannot be used is judged again at the next look-up, so granting access to a private key later is picked up. The source never disposes a certificate it has published. PEM files need the `net6.0` target; the `netstandard2.0` build skips them and logs why.
* [Security fix: `CertificateValidation.ValidateHostname(expectedHostname)` now enforces the expected hostname](https://github.com/akkadotnet/akka.net/pull/8958) - In v1.5.74 and earlier this validator logged a warning and did not compare `expectedHostname` with the certificate, so a node that used it to check inbound client certificates accepted every client certificate. It now rejects any certificate that does not match the name, by the rules of .NET's `X509Certificate2.MatchesHostname`. **Behavior change:** a certificate that does not match now fails the TLS handshake, and on the dialing side that shuts the `ActorSystem` down with exit code 79. Only nodes that opt in are affected: `validate-certificate-hostname` defaults to `false`. A certificate whose subject alternative name extension holds a malformed entry is rejected, as in 1.6. `ValidateHostname()` without an argument is unchanged.
* [Security fix: `SslOptions.CustomValidator` in Akka.Remote.Hosting now applies when the certificate is set by file path or thumbprint](https://github.com/akkadotnet/akka.net/pull/8963) - In earlier versions the validator only ran when `SslOptions.X509Certificate` was set, and was otherwise ignored without a warning. **Behavior change:** the validator now runs, so a peer it rejects fails the TLS handshake. A `CustomValidator` with no certificate in the options now fails at startup with a `ConfigurationException`, and the certificate loads when `WithRemoting` runs rather than when the `ActorSystem` starts.
* [Log an unexpected failure of the once-a-minute TLS certificate check](https://github.com/akkadotnet/akka.net/pull/8972) - The check's catch block swallowed any unexpected exception without a trace. The source already logs every failure it expects, so anything reaching this catch is a bug, and it now logs a warning. The node keeps its current certificate, as before.

**Akka.Reminders**
* [Port Akka.Reminders to v1.5](https://github.com/akkadotnet/akka.net/pull/8952) - Akka.Reminders now ships on the 1.5 line, dual-targeted at `netstandard2.0` and `net10.0` so it reaches .NET Framework 4.8 through .NET 10. This is a port rather than a backport: the module is new to 1.5, so the whole thing was re-targeted onto the branch. It ships five packages — `Akka.Reminders`, `Akka.Reminders.Sql`, `Akka.Reminders.SqlServer`, `Akka.Reminders.PostgreSql` and `Akka.Reminders.Sqlite` — renamed from `Aaron.Akka.Reminders*` and now sharing the Akka.NET version number. A golden-database spec proves the new packages read data written by the released `Aaron.Akka.Reminders` 1.5.73 packages. AOT is not supported on Akka.NET 1.5, so the module carries no AOT annotations here. The module ships no `reference.conf` and no MultiNode specs; serializer registration goes through the Akka.Hosting API, so HOCON-only users have no configuration surface for it.
* [End every older live occurrence when a newer one is sent](https://github.com/akkadotnet/akka.net/pull/8971) - A recurring reminder could deliver an older occurrence after a newer one when its interval was well below `MaxSlippage` and its shard region was missing for a while and then came back. The recipient got the newer occurrence and then the older one, and both acknowledgements succeeded. When the newest occurrence of a series moves to `AwaitingAck`, every older live occurrence of that series now expires in the same storage commit. Fixes [#8965](https://github.com/akkadotnet/akka.net/issues/8965).
* [Cap the older occurrences one send ends at 256](https://github.com/akkadotnet/akka.net/pull/8975) - The fix above expires `ceil(earliness / interval)` older occurrences per early send with no upper bound, and Reminders accepts any interval above zero. A 1 ms interval put about 5,000 expiries in one commit, and a sub-millisecond interval could put millions into the scheduler's memory. The cap is 256 per send, nearest first. No interval of about 20 ms or more at the default 5 s `MaxSlippage` can reach it. Below that, during a shard region outage, an older occurrence more than 256 intervals back can still be sent after a newer one; `failure-modes.md` documents the limit.

**Akka.Persistence**
* [Do not run the `PersistAll` completion callback when the journal rejects the batch](https://github.com/akkadotnet/akka.net/pull/8950) - The completion callback of a `PersistAll` or `PersistAllAsync` call ran even when the journal rejected the batch, so an actor could act on a write that never happened. The defect was present since 1.5.57. Fixes [#8948](https://github.com/akkadotnet/akka.net/issues/8948).
* [Run stashed commands in order when an async persist handler completes asynchronously](https://github.com/akkadotnet/akka.net/pull/8943) - A persistent actor ran stashed commands out of order when an async `Persist` handler, or the async completion of `PersistAll`, did not complete synchronously: two calls unstashed in the same turn. These overloads first shipped in 1.5.57. Fixes [#8942](https://github.com/akkadotnet/akka.net/issues/8942).

**Docs**
* [TLS certificate rotation article](https://github.com/akkadotnet/akka.net/pull/8961) - New article covering how a node picks its certificate and when a renewed one is used, how to rotate, changing an existing setup, trust by CA and name, loading from Azure Key Vault, rotating with a rolling restart, and troubleshooting. It leads with Akka.Hosting, then HOCON, then code. `security.md` now says which certificate options can rotate without a restart, and no longer claims that revocation is checked, which the DotNetty transport does not do. A follow-up ([#8970](https://github.com/akkadotnet/akka.net/pull/8970)) corrected the article's note about `CustomValidator`, which does apply to thumbprint and single-file certificates since [#8963](https://github.com/akkadotnet/akka.net/pull/8963).

**Build and tests**
* [Skip the simultaneous-disassociate graceful-close spec on .NET Framework](https://github.com/akkadotnet/akka.net/pull/8900) - On net48 the tests load Akka.Remote's `netstandard2.0` build, where `HalfClose` falls back to a full close. When both sides disassociate at once, one side can close while the other's frames are still unread and its kernel sends an RST, so the spec failed intermittently. The two sibling "no reset" tests in the class already skip on .NET Framework for the same reason. This changes no product code.
* Akka.Reminders CI lane - The new module adds a Linux-only `net_tests_reminders_linux` lane with its own Incrementalist config, because `Akka.Reminders.Migration.Tests` starts SQL Server and PostgreSQL containers unconditionally and the Windows agents have no Docker. `src/contrib/reminders/**` is excluded from the Windows test configs.

1 contributor since release 1.5.74

| COMMITS | LOC+ | LOC- | AUTHOR |
| --- | --- | --- | --- |
| 13 | 40157 | 552 | Aaron Stannard |

To see the full set of changes in Akka.NET v1.5.75, [click here](https://github.com/akkadotnet/akka.net/milestone/158?closed=1).

#### 1.5.74 November 5th, 2026 ####

Akka.NET v1.5.74 backports a batch of Akka.Streams, Cluster.Sharding, Cluster.Tools, Persistence and Hosting bug fixes from `dev`, plus a large set of de-flaked tests. It also moves NuGet publishing to GitHub Actions.

**Akka.Streams**
* [Ignore `Dispose()` on the ActorSystem's shared default materializer](https://github.com/akkadotnet/akka.net/pull/8886) - `system.Materializer()` and `ActorMaterializer.Create(system)` with no custom settings return one materializer that the `ActorSystem` owns. Disposing it, for example in a `using` block, through a scoped DI registration, or in an actor's `PostStop`, shut it down for every caller until the system restarted. `Dispose()` on that shared instance is now ignored. The `ActorSystem` still shuts it down on termination, and an explicit `Shutdown()` still stops it. Materializers created with custom settings or on an `IActorContext` behave as before.
* [Fix `Flow.Setup` input forwarding](https://github.com/akkadotnet/akka.net/pull/8839) - `Flow.Setup` grabbed upstream elements but never pushed them into the flow it built, so they were lost.
* [Fix inherited attributes in deferred stream operators](https://github.com/akkadotnet/akka.net/pull/8842) - `LazyFlow`, `LazySink` and `Source.FromTaskSource` now materialize their inner graph with the attributes of the enclosing graph, so dispatcher, supervision and other attributes apply to it.
* [Honor `StreamRefAttributes` on `SourceRef`](https://github.com/akkadotnet/akka.net/pull/8879) - The `FinalTerminationSignalDeadline`, `BufferCapacity` and `DemandRedeliveryInterval` attributes now take effect on a `SourceRef`. Before, only `SubscriptionTimeout` did. Fixes [#8878](https://github.com/akkadotnet/akka.net/issues/8878).
* [Read `final-termination-signal-deadline` from HOCON](https://github.com/akkadotnet/akka.net/pull/7834) - `StreamRefSettings.FinalTerminationSignalDeadline` was never loaded from configuration and was always zero.
* [Stage correctness fixes](https://github.com/akkadotnet/akka.net/pull/8876):
  * `UnfoldFlow` no longer hangs on its initial seed ([#7867](https://github.com/akkadotnet/akka.net/pull/7867), [#7906](https://github.com/akkadotnet/akka.net/pull/7906)).
  * `KeepAlive` (`IdleInject`) no longer injects over an element that upstream already has ready, and its idle deadline starts at the first pull instead of at materialization ([#7863](https://github.com/akkadotnet/akka.net/pull/7863), [#7881](https://github.com/akkadotnet/akka.net/pull/7881)).
  * `MergePrioritized` keeps the configured priority ratios ([#7872](https://github.com/akkadotnet/akka.net/pull/7872)).
  * `RestartWithBackoff` sets its reset deadline before starting the inner graph, so a synchronous completion doesn't see a stale deadline ([#7861](https://github.com/akkadotnet/akka.net/pull/7861)).
  * `Source.Lazily` fails its materialized task with the factory's exception instead of a misleading "stopped without completing" error ([#8843](https://github.com/akkadotnet/akka.net/pull/8843)).
  * `PartitionHub` consumers report the real failure when a hub callback task is cancelled, instead of failing with a null exception ([#8064](https://github.com/akkadotnet/akka.net/pull/8064)).
  * The outgoing TCP stage completes cleanly when upstream finishes before the connection is established, instead of logging a `NullReferenceException` ([#8628](https://github.com/akkadotnet/akka.net/pull/8628)).

**Akka.Cluster.Sharding**
* [Defer `ShardingProducerController` cleanup until the delivery child terminates](https://github.com/akkadotnet/akka.net/pull/8869) - A message that arrived while an idle entity's `ProducerController` was stopping tried to create a new child with the same name, threw `InvalidActorNameException` and restarted the controller. Messages for that entity are now buffered until the old child has terminated. Fixes [#8850](https://github.com/akkadotnet/akka.net/issues/8850).
* [Preserve owner termination during shard handoff](https://github.com/akkadotnet/akka.net/pull/8865) - When the region that owned a shard terminated mid-rebalance, the handoff kept sending `HandOff` to the dead region and stalled until `handoff-timeout`. It now remembers the termination and finishes the handoff.

**Akka.Cluster.Tools**
* [Handle a failed lease release when `ClusterSingletonManager` leaves Oldest](https://github.com/akkadotnet/akka.net/pull/8065) - A faulted `Lease.Release()` became an unhandled `Status.Failure`, so nobody saw that the release failed. It is now handled and logged.

**Akka.Persistence**
* [Fix race condition in `ReceivePersistentActor` async handlers](https://github.com/akkadotnet/akka.net/pull/7873) - The `RunTask` continuation could run on the thread pool and touch actor state off the actor thread. It now runs synchronously, as intended.

**Akka**
* [Fix `ByteString.CopyTo(Span/Memory)` throwing "Destination is too short"](https://github.com/akkadotnet/akka.net/pull/8845) - The `Span<byte>` and `Memory<byte>` overloads threw whenever a copy stopped partway through a segment, including when the destination was sized exactly to `count`. Fixes [#8469](https://github.com/akkadotnet/akka.net/issues/8469).
* [Add `Match` extension methods for `Option<T>`](https://github.com/akkadotnet/akka.net/pull/8774) - New `Match` overloads in `Akka.Util.Extensions` take a function or action for the `Some` and `None` cases.

**Akka.Hosting**
* [MAUI detection no longer throws under InvariantGlobalization](https://github.com/akkadotnet/akka.net/pull/8783) - `AddAkka` threw `CultureNotFoundException` at startup when `InvariantGlobalization` was on and a satellite assembly, such as one from Microsoft.Data.SqlClient, was loaded.

**Build and tests**
* [Publish to NuGet via GitHub Actions trusted publishing](https://github.com/akkadotnet/akka.net/pull/8893) - Release packages are now pushed from GitHub Actions using NuGet trusted publishing (OIDC) instead of from Azure DevOps with a long-lived API key. Package contents are unchanged.
* De-flaked Remote, Hosting, core, Streams, Persistence, DI, Cluster.Sharding, Cluster.Tools, DistributedData and multi-node specs ([#8881](https://github.com/akkadotnet/akka.net/pull/8881), [#8882](https://github.com/akkadotnet/akka.net/pull/8882), [#8883](https://github.com/akkadotnet/akka.net/pull/8883), [#8884](https://github.com/akkadotnet/akka.net/pull/8884)). These change tests only.

4 contributors since release 1.5.73

| COMMITS | LOC+ | LOC- | AUTHOR |
| --- | --- | --- | --- |
| 65 | 3030 | 1265 | Aaron Stannard |
| 4 | 229 | 87 | Gregorius Soedharmo |
| 3 | 317 | 12 | Ariel Fischer |
| 2 | 48 | 9 | Matt Kotsenas |

To see the full set of changes in Akka.NET v1.5.74, [click here](https://github.com/akkadotnet/akka.net/milestone/157?closed=1).

#### 1.5.73 October 5th, 2026 ####

Akka.NET v1.5.73 restores the Microsoft.Extensions dependency ranges to their pre-1.5.72 width. 1.5.72 raised the minimum to 10.0 across core and Hosting during the Akka.Hosting import; this release rolls that back to keep applications on older Microsoft.Extensions versions working.

**Dependencies**
* Microsoft.Extensions minimums restored - `Akka` and `Akka.DependencyInjection` return to `[6.0.*,)` and all `Akka.Hosting.*` packages return to `[9.0.0,)`. The ranges still allow newer versions, so applications on the latest Microsoft.Extensions remain covered. Akka.Hosting continues to permit OpenTelemetry SDK 1.12.0 or later while explicitly requiring `OpenTelemetry.Api` 1.15.3 or later, which preserves the fix for [GHSA-g94r-2vxg-569j](https://github.com/advisories/GHSA-g94r-2vxg-569j) without forcing Microsoft.Extensions 10.

1 contributors since release 1.5.72

| COMMITS | LOC+ | LOC- | AUTHOR |
| --- | --- | --- | --- |
| 5 | 330 | 121 | Aaron Stannard |

To see the full set of changes in Akka.NET v1.5.73, [click here](https://github.com/akkadotnet/akka.net/milestone/156?closed=1).

#### 1.5.72 October 3rd, 2026 ####

Akka.NET v1.5.72 backports a non-blocking Cluster extension startup, test-infrastructure hardening, a Cluster.Sharding hand-over fix, and a batch of de-flaked specs from `dev`.

Starting with this release, **Akka.Hosting ships from this repository**. The `Akka.Hosting`, `Akka.Remote.Hosting`, `Akka.Cluster.Hosting`, `Akka.Persistence.Hosting`, `Akka.Hosting.TestKit`, and `Akka.Hosting.TestKit.Xunit2` packages are now built, tested, and published alongside every Akka.NET release at the same version number.

**Akka.Hosting**
* Akka.Hosting moves into the akka.net repository - The six Hosting packages now live under `src/contrib/hosting` and share the Akka.NET version and release cadence. No package IDs, namespaces, or public APIs changed; bump `Akka.Hosting.*` to the same version as `Akka.*`. Hosting-only hotfix versions (such as `1.5.60.1`) no longer exist: a Hosting fix ships in the next Akka.NET patch release. The documentation moved to [getakka.net/articles/hosting](https://getakka.net/articles/hosting/index.html). The [akkadotnet/Akka.Hosting](https://github.com/akkadotnet/Akka.Hosting) repository will be archived and keeps the full commit history and release notes for versions up to 1.5.71; the import was taken from commit [`cefe3c4c`](https://github.com/akkadotnet/Akka.Hosting/commit/cefe3c4ccdc3149c2a2b1c8980f956b303bf1b1a).
* Microsoft.Extensions minimum version moves to 10.0 - The `Akka`, `Akka.DependencyInjection` and all `Akka.Hosting.*` packages now require `Microsoft.Extensions.*` 10.0.0 or later (previously 6.0 for the core packages and 9.0 for Akka.Hosting). The 10.0 packages still ship `netstandard2.0` assets, so applications on .NET Framework 4.8, .NET 6 and .NET 8 keep working; NuGet will lift the transitive `Microsoft.Extensions.*` references in those applications to 10.0.x. Akka.Hosting's `OpenTelemetry` dependency moves to 1.15.3 or later, which clears [GHSA-g94r-2vxg-569j](https://github.com/advisories/GHSA-g94r-2vxg-569j).

**Akka.TestKit / Akka.TestKit.Xunit**
* [TestKit.Xunit: implement the async dispose chain](https://github.com/akkadotnet/akka.net/pull/8545) - `Akka.TestKit.Xunit.TestKit` now implements `InitializeAsync`/`DisposeAsync` directly instead of relying on a derived class's own no-op overrides. **Breaking change**: a derived spec that already declares its own `InitializeAsync`/`DisposeAsync` must mark them `override` and call the base method, or the build fails with `CS0114`. `Dispose(bool)` no longer terminates the `ActorSystem` by itself; the public `Dispose()`/`DisposeAsync()` entry points do, after calling the base chain.
* [Put the DotNetty batching override under akka.remote](https://github.com/akkadotnet/akka.net/pull/8561) - The TestKit's write-batching override now lands under the key the transport actually reads. Every TestKit-hosted and multi-node test system runs with DotNetty write batching genuinely off for the first time.
* [Add TestKitBase.ShutdownAsync](https://github.com/akkadotnet/akka.net/pull/8499) - New public `TestKitBase.ShutdownAsync` overloads shut an `ActorSystem` down without blocking a thread pool worker.
* [Eliminate the MultiNodeTestRunner conductor port race](https://github.com/akkadotnet/akka.net/pull/8515) - The conductor node now binds port 0 and reports the real port over a stdout sentinel, instead of guessing a free port in advance, removing a race that could leave every other node waiting out a timeout against a conductor that never started. Adds the public `ConductorBindException` and `ConductorPortSentinel` types, and a 20-minute backstop that kills a node process that never exits on its own.

**Akka.Streams**
* [Tcp Unbind completes immediately when idle](https://github.com/akkadotnet/akka.net/pull/8570) - `ServerBinding.Unbind()` used to always wait out the subscription timeout even when no connection was pending. It now completes right away in that case, and still correctly waits when a connection was accepted but never subscribed to.

**Akka.Cluster.Sharding**
* [Arm the remember-entities write timeout with updating-state-timeout](https://github.com/akkadotnet/akka.net/pull/8574) - Remember-entities writes are now timed against `updating-state-timeout` (5 seconds by default), matching what `reference.conf` always documented, instead of `waiting-for-state-timeout` (2 seconds). **Migration**: if you raised `waiting-for-state-timeout` to give a slow remember-entities store more time, move that value to `updating-state-timeout` instead - it no longer affects the write path.
* [A coordinator hand-over only stops the local ShardRegion when the node is leaving](https://github.com/akkadotnet/akka.net/pull/8586) - Fixes [#8583](https://github.com/akkadotnet/akka.net/issues/8583): a routine singleton hand-over during a rolling restart no longer stops a `ShardRegion` that isn't leaving the cluster, which used to leave that region permanently unusable for the life of the process.

**Akka.DistributedData**
* [Fix Replicator.IsKnownNode to trust members first seen as Leaving/Exiting/Downed](https://github.com/akkadotnet/akka.net/pull/8582) - A `Replicator` started after a member had already begun leaving no longer silently drops that member's writes and gossip.

**Akka.Cluster**
* [Prevent removed cluster members from being resurrected by stale gossip](https://github.com/akkadotnet/akka.net/pull/8484) - Gossip now carries UID-scoped removal tombstones and retains them for 24 hours by default (`akka.cluster.prune-gossip-tombstones-after`). The wire change is rolling-upgrade compatible: older nodes ignore the added protobuf field and upgraded nodes treat its absence as an empty tombstone set. Protection becomes fully effective after every node is upgraded; removals that occur while old nodes remain in the cluster are not guaranteed to retain their tombstones.
* [Akka.Cluster: make Cluster extension startup non-blocking](https://github.com/akkadotnet/akka.net/pull/8359) - The `Cluster` constructor no longer blocks on a 20 second ask, and `akka.actor.creation-timeout` is no longer consulted by Akka.Cluster at all (Akka.Cluster.Sharding still uses it to bound its own start-up asks). This removes the "Failed to startup Cluster" failure mode, which could shut down a healthy node whenever every thread the startup needed was parked - a small fork-join or other dedicated dispatcher pool, or a stock pool starved under load. **Behavior note**: `Cluster.Get()` now returns before core initialization completes, and the cluster's internal actor tree (`/system/cluster/core`, `/system/cluster/core/daemon`, `/system/cluster/heartbeatReceiver`) is created after `Cluster.Get()` returns rather than before it. All public cluster APIs are message-based, so typical code is unaffected; code that used `Cluster.Get()` as a "core is started" synchronization point, or that resolves one of those internal paths right after obtaining the extension, should await `JoinAsync`/`RegisterOnMemberUp` or a cluster event instead.
* [Akka.Cluster: route user commands through /system/cluster for the extension's lifetime; LeaveAsync re-sends its Leave](https://github.com/akkadotnet/akka.net/pull/8580) - All user-issued cluster commands (`Subscribe`, `Join`, `Leave`, `Down`, ...) now route through `/system/cluster` for the entire lifetime of the extension - two extra local mailbox hops on this low-traffic control plane - instead of switching to a direct core-daemon reference once startup resolves one, so back-to-back commands from one caller stay in order for good, not just during startup. A lost `Leave` no longer wedges every later `LeaveAsync()` for the life of the process. **Behavior note**: calling `Leave()`/`LeaveAsync()` again after the extension has already shut down now produces a dead-lettered `ClusterUserAction.Leave` - worth knowing about for dead-letter alerting or `EventFilter.DeadLetter` assertions.

**Testing**
* [Bugfix5962Spec de-flaked for the non-blocking cluster startup](https://github.com/akkadotnet/akka.net/pull/8398) - the spec's raw 1 second `ResolveOne` against `/system/cluster/core/daemon/downingProvider` raced the async cluster-extension init #8359 introduces above; replaced with a dilated retrying resolve, a dynamic port, and an async `TaskCompletionSource` member-up signal.
* De-flaked a large batch of Cluster, Cluster.Sharding, Cluster.Tools, DistributedData, Streams, and Remote specs, both single-process and multi-node, to remove timing-sensitive failures under load.

3 contributors since release 1.5.71

| COMMITS | LOC+ | LOC- | AUTHOR |
| --- | --- | --- | --- |
| 66 | 35268 | 2030 | Aaron Stannard |
| 1 | 94 | 47 | Bojan Janjatović |
| 1 | 2 | 1 | Matt Kotsenas |

To see the full set of changes in Akka.NET v1.5.72, [click here](https://github.com/akkadotnet/akka.net/milestone/155?closed=1).

#### 1.5.71 August 26th, 2026 ####

Akka.NET v1.5.71 is a maintenance release that fixes a Cluster Sharding private-replicator recovery bug, hardens MultiNodeTestRunner conductor reliability, flushes graceful `Disassociate` PDUs before transport force-close on shutdown, and resolves a handful of TestKit, ClusterClientDiscovery, and DotNetty fixes.

**Akka.Cluster.Sharding**
* [Fix Cluster Sharding private replicator recovery](https://github.com/akkadotnet/akka.net/pull/8480): Fixes a bug where a Cluster Sharding private replicator could fail to recover its state, leaving shard state inconsistent after a coordinated shutdown / recovery cycle. Adds a `ClusterShardingReplicatorResiliencySpec` covering the recovery path.

**Akka.Remote**
* [Backport #8421 to v1.5: flush graceful `Disassociate` PDUs before transport force-close on shutdown](https://github.com/akkadotnet/akka.net/pull/8487): Ensures in-flight graceful `Disassociate` control messages are flushed to the wire before the transport force-closes the connection on shutdown, preventing an abrupt teardown from silently dropping them.
* [Akka.Remote: stop, don't restart, failed throttler children](https://github.com/akkadotnet/akka.net/pull/8437) - Fixes [#8433](https://github.com/akkadotnet/akka.net/issues/8433) and [#8434](https://github.com/akkadotnet/akka.net/issues/8434): A failing outbound-throttler child is now stopped rather than restarted, avoiding an unbounded restart loop that could stall remote message throughput.
* [Clarify DotNetty hostname validation direction](https://github.com/akkadotnet/akka.net/pull/8464): Clarifies the direction of the DotNetty hostname validation check so it validates the expected peer identity instead of the local endpoint.

**Akka.Remote.TestKit (MultiNodeTestRunner)**
* [Backport MNTR conductor reliability to v1.5](https://github.com/akkadotnet/akka.net/pull/8488) - Backports [#8431](https://github.com/akkadotnet/akka.net/issues/8431) and [#8485](https://github.com/akkadotnet/akka.net/issues/8485): Hardens the MNTR `BarrierCoordinator`, `Conductor`, `Controller`, `Player`, and `RemoteConnection` against conductor-side races and disconnect handling, reducing multi-node spec flakiness.

**Akka.TestKit**
* [Add AutoDilate metadata to TestKit timeouts](https://github.com/akkadotnet/akka.net/pull/8441): Adds AutoDilate dilation metadata to TestKit timeout expectations so dilated deadlines are correctly tracked and reported.
* [Fix torn read in `PromiseActorRef.GetPath` that made `Path` return null](https://github.com/akkadotnet/akka.net/pull/8436): Fixes a torn read in `PromiseActorRef.GetPath` that could return `null` under concurrent access.
* [Fix double-dilated timeout in `ExpectMsgAsync<T>(Func<T, IActorRef, bool>, ...)`](https://github.com/akkadotnet/akka.net/pull/8430): Fixes a bug where the overload of `ExpectMsgAsync` that takes a predicate could apply its timeout dilation twice, causing spurious timeout failures.

**Akka.Cluster.Tools**
* [Fix ClusterClientDiscovery: preserve contact-point subscriptions across rediscovery](https://github.com/akkadotnet/akka.net/pull/8426): Ensures `ClusterClientDiscovery` keeps its contact-point subscriptions alive across rediscovery cycles instead of dropping them.

**Tests**
* [Make `ClusterShardingQueriesSpec` stats/region-state queries converge-then-assert (async)](https://github.com/akkadotnet/akka.net/pull/8311): Hardens `ClusterShardingQueriesSpec` by making its stats and region-state query assertions wait for convergence before asserting, reducing CI flakiness.

1 contributor since release 1.5.70

| COMMITS | LOC+ | LOC- | AUTHOR |
| --- | --- | --- | --- |
| 11 | 1376 | 468 | Aaron Stannard |

To see the full set of changes in Akka.NET v1.5.71, [click here](https://github.com/akkadotnet/akka.net/milestone/154?closed=1).

#### 1.5.70 July 2nd, 2026 ####

Akka.NET v1.5.70 is a maintenance release that adds a new "last-N" query offset to Akka.Persistence.Query, resolves two Akka.Streams reliability issues and improves `BroadcastHub` performance under high consumer counts, and fixes a consistent-hashing router bug that could wedge an entire cluster after a 32-bit hash collision.

**Akka.Persistence.Query**
* [Add `Offset.FromEnd(int count)` — "last-N events" query offset](https://github.com/akkadotnet/akka.net/pull/8245): Introduces `Offset.FromEnd(int count)`, a new query-input-only offset type that begins a read journal query at the Nth event from the end of history rather than from the beginning. The offset is resolved at stream materialization into a concrete `Sequence` start position; no interface changes or wire-format changes are required. Includes opt-in TCK spec (`FromEndOffsetSpec`) for plugin authors.

**Akka.Streams Bug Fixes**
* [Fix: async enumerable source disposal ordering](https://github.com/akkadotnet/akka.net/pull/8265): Fixes a race in `Source.From(IAsyncEnumerable<T>)` where the underlying enumerator could be disposed before all elements were delivered to downstream, causing `ObjectDisposedException` on high-throughput pipelines.
* [Fix: `ChannelSink` drops final element on backpressure](https://github.com/akkadotnet/akka.net/pull/8291) - Fixes [#8285](https://github.com/akkadotnet/akka.net/issues/8285): `ChannelSink` was discarding the last element in a sequence whenever the downstream `Channel<T>` applied backpressure during completion. The sink now correctly delivers all elements before signaling completion.

**Akka.Streams Performance**
* [Improve BroadcastHub high-consumer wheel performance](https://github.com/akkadotnet/akka.net/pull/8264): Reduces per-element cost in `BroadcastHub` when many consumers are attached by optimizing the internal consumer-wheel iteration, yielding measurable throughput improvements at high fan-out.

**Akka.Core Bug Fixes**
* [Fix: consistent-hashing router could wedge cluster-wide after a 32-bit hash collision](https://github.com/akkadotnet/akka.net/pull/8294) - Fixes [#8031](https://github.com/akkadotnet/akka.net/issues/8031): When two virtual nodes collided in the 32-bit consistent-hash ring (increasingly likely at high routee counts, e.g. when the ring was rebuilt after a node was downed), `ConsistentHash.Create` threw `"An entry with the same key already exists"`. The consistent-hashing router swallowed the exception and returned `NoRoutee` for **every** subsequent message until a manual restart. The ring now linear-probes to the next free slot on a collision instead of throwing. This keeps the hash distribution unchanged and produces a byte-identical ring to prior versions whenever no collision occurs (safe for rolling upgrades), and also protects `Akka.Cluster.Tools`' `ClusterReceptionist`, which builds the same ring.

2 contributors since release 1.5.69

| COMMITS | LOC+ | LOC- | AUTHOR |
| --- | --- | --- | --- |
| 22 | 2274 | 332 | Aaron Stannard |
| 1 | 97 | 4 | beminee |

To see the full set of changes in Akka.NET v1.5.70, [click here](https://github.com/akkadotnet/akka.net/milestone/153?closed=1).

#### 1.5.69 June 12th, 2026 ####

Akka.NET v1.5.69 is a maintenance release with bug fixes for Akka.DistributedData state propagation, Akka.Core message rejection handling, and Akka.Streams tracing reliability and backpressure cancellation.

**Akka.Streams**
* [Fix: propagate trace context across the `.Async()` actor boundary](https://github.com/akkadotnet/akka.net/pull/8246) - Fixes [#8243](https://github.com/akkadotnet/akka.net/issues/8243): With stream tracing enabled, per-element trace context was dropped at the publisher/subscriber actor boundary introduced by `.Async()`, leaving downstream stages with no ambient `ActivityContext`. Trace context now flows correctly across fused interpreter shells.
* [Add `OfferAsync(T, CancellationToken)` to `ISourceQueue<T>`](https://github.com/akkadotnet/akka.net/pull/8248) — enables cancellation of backpressured pending offers without emitting the cancelled element.

**Akka.Streams Bug Fixes**
* [Fix: observe discarded stream task faults](https://github.com/akkadotnet/akka.net/pull/8242) - Fixes [#8241](https://github.com/akkadotnet/akka.net/issues/8241): Resolves a `NullReferenceException` in the `GraphInterpreter` when tracing across actor boundaries — the interpreter now safely handles null activity context references during stream teardown.

**Akka.Core**
* [Fix: `RejectOnType<TMessage>` should use `Rejection`, not `Failure`](https://github.com/akkadotnet/akka.net/pull/8231) - Fixes [#8231](https://github.com/akkadotnet/akka.net/issues/8231): `RejectOnType` now correctly wraps rejected messages as `Rejection` rather than throwing a `Failure`, matching the expected stream contract.

**Akka.DistributedData**
* [Fix: propagate full state after pruning](https://github.com/akkadotnet/akka.net/pull/8220) - Fixes [#8220](https://github.com/akkadotnet/akka.net/issues/8220): Resolves a bug where pruning could cause incomplete state propagation in `ORSet` and `LWWDictionary`, leading to data inconsistencies during node merges.

1 contributor since release 1.5.68

Akka.NET v1.5.68 is a maintenance release with bug fixes for Akka.IO TCP connection handling, Akka.Streams stream materialized task faults, and Akka.TestKit xUnit 3 parallel context management.

**Akka.IO Bug Fixes**

* [Fix: report `Tcp.CommandFailed` when a scheduled connect retry throws](https://github.com/akkadotnet/akka.net/pull/8214) - Fixes [#8195](https://github.com/akkadotnet/akka.net/issues/8195): On Linux, a dropped TCP connection could permanently stall the user actor — it never received `Tcp.Connected` or `Tcp.CommandFailed` because a `PlatformNotSupportedException` thrown during a scheduled connect retry was swallowed by the `HashedWheelTimerScheduler`. The retry is now scheduled as a `RetryConnect` self-message via `IWithTimers`, ensuring any exception is surfaced to the commander as `Tcp.CommandFailed` and the connection actor stops cleanly. The pending timer is also canceled automatically when the actor stops, removing a latent use-after-dispose bug.

**Akka.Streams Bug Fixes**

* [Fix: observe discarded stream task faults](https://github.com/akkadotnet/akka.net/pull/8212) - Fixes [#8209](https://github.com/akkadotnet/akka.net/issues/8209) and [#8210](https://github.com/akkadotnet/akka.net/issues/8210): `IgnoreSink`, `QueueSource`, and `LazySink` now observe their internal materialized `Task` faults, preventing them from surfacing later as `UnobservedTaskException` events on the thread pool.

**Akka.TestKit Bug Fixes**

* [Fix: wrap outer `SynchronizationContext` in `ActorCellKeepingSynchronizationContext`](https://github.com/akkadotnet/akka.net/pull/8182) - `ActorCellKeepingSynchronizationContext` now accepts an optional inner `SynchronizationContext` and delegates scheduling to it while wrapping callbacks with the cell-pinning window. This prevents test hangs in downstream consumers such as `Akka.Hosting.TestKit` whose async `IHost` lifecycle depends on xUnit v3's `MaxConcurrencySyncContext` scheduling.

1 contributor since release 1.5.67

| COMMITS | LOC+ | LOC- | AUTHOR |
| --- | --- | --- | --- |
| 3 | 476 | 119 | Aaron Stannard |

To see the full set of changes in Akka.NET v1.5.68, [click here](https://github.com/akkadotnet/akka.net/milestone/151?closed=1).

#### 1.5.67 April 25th, 2026 ####

Akka.NET v1.5.67 is a hotfix release that reverts a breaking change to the persistence plugin contract introduced in v1.5.66.

**Akka.Persistence: Revert async `WriteMessagesAsync`/`SaveAsync` dispatch ([#8163](https://github.com/akkadotnet/akka.net/pull/8163))**

v1.5.66 added `Task.Yield()` inside `AsyncWriteJournal.ExecuteBatch` and `SnapshotStore` to move persistence plugin `WriteMessagesAsync`/`SaveAsync` calls off the actor thread. While this improved throughput in benchmarks, it silently broke the implicit contract that persistence plugins rely on — that the synchronous preamble of these methods executes in actor context.

This caused failures in plugins that:
* Access `Self` inside `WriteMessagesAsync` (e.g. Akka.Persistence.Sql, Akka.Persistence.EventStore) — throws `NotSupportedException` off the actor thread
* Use non-thread-safe collections for write tracking (e.g. `Dictionary<string, Task>`) — concurrent access from actor thread and thread pool causes `InvalidOperationException`
* Send messages to subscribers after writes complete (e.g. Akka.Persistence.Redis) — accesses shared actor state off-thread

This release removes the `Task.Yield()` calls and restores the original dispatch behavior. A future version may reintroduce this optimization with a more targeted approach that preserves the plugin threading contract.

**If you are on v1.5.66**, upgrade to v1.5.67 immediately if you use any third-party persistence plugin.

| COMMITS | LOC+ | LOC- | AUTHOR |
| --- | --- | --- | --- |
| 1 | 3 | 17 | Aaron Stannard |

#### 1.5.66 April 24th, 2026 ####

Akka.NET v1.5.66 is a significant release with persistence bug fixes, major Akka.Streams improvements including OpenTelemetry trace propagation and non-blocking materialized values, and new serialization security controls.

**Akka.Streams: OpenTelemetry Trace Context Propagation**

Akka.Streams now propagates `System.Diagnostics.Activity` trace context end-to-end through stream graphs, including across async stage boundaries, fan-in merges, and fan-out broadcasts. This enables full distributed tracing visibility into stream pipelines when using OpenTelemetry.

For full documentation, see: https://getakka.net/articles/streams/stream-tracing.html

* [Akka.Streams: end-to-end OpenTelemetry trace context propagation](https://github.com/akkadotnet/akka.net/pull/8160)

**Akka.Streams: Non-Blocking Materialized-Value TaskCompletionSource**

All `TaskCompletionSource` instances used for materialized values across Akka.Streams now use `TaskCreationOptions.RunContinuationsAsynchronously`, eliminating potential deadlocks and thread-pool starvation when continuations run synchronously on completion.

* [Non-blocking materialized-value TaskCompletionSource](https://github.com/akkadotnet/akka.net/issues/8161)

**Akka.Persistence**
* [Redesign MemoryJournal and MemorySnapshotStore with channel-based drain-on-read pattern](https://github.com/akkadotnet/akka.net/pull/8184)
* [Ensure WriteMessagesAsync/SaveAsync is called asynchronously](https://github.com/akkadotnet/akka.net/pull/8163)

**Akka.Core**
* [Filter link-local (APIPA) addresses from DNS resolution results](https://github.com/akkadotnet/akka.net/pull/8178)
* [Fix multi-node adapter output race](https://github.com/akkadotnet/akka.net/pull/8180)

**New Features**
* [Add `allow-unregistered-types` serialization setting](https://github.com/akkadotnet/akka.net/pull/8173) — when set to `false`, `FindSerializerForType` throws `SerializationException` if no explicit serializer binding exists, rather than falling back to the default serializer.
* [Widen ActorTaskScheduler(ActorCell) ctor to protected internal](https://github.com/akkadotnet/akka.net/pull/8158)

**Documentation**
* [Surface serialization security guidance on remoting security page](https://github.com/akkadotnet/akka.net/pull/8177)
* [Replace TBD XML doc placeholders in Scheduler and Stash](https://github.com/akkadotnet/akka.net/pull/8119)

4 contributors since release 1.5.65

| COMMITS | LOC+ | LOC- | AUTHOR |
| --- | --- | --- | --- |
| 18 | 3962 | 991 | Aaron Stannard |
| 8 | 1627 | 1952 | Gregorius Soedharmo |
| 6 | 214 | 177 | Matt Kotsenas |
| 1 | 55 | 39 | schdooz |

To see the full set of changes in Akka.NET v1.5.66, [click here](https://github.com/akkadotnet/akka.net/milestone/149?closed=1).

#### 1.5.65 April 10th, 2026 ####

Akka.NET v1.5.65 is a maintenance release with important bug fixes for Akka.Cluster.Sharding, Akka.Core configuration, and Akka.TestKit.

**Akka.Cluster.Sharding Bug Fixes**

* [Fix cluster sharding lease coordination bugs](https://github.com/akkadotnet/akka.net/pull/8150) - Fixes three chained bugs that cause shard unavailability (~6 minutes) during rolling restarts when using distributed lease coordination (e.g. Kubernetes leases):
  * [#8146](https://github.com/akkadotnet/akka.net/issues/8146): The backup `ShardStopped` safety net from #8055 fires spuriously after every successful rebalance, causing the same shard to be allocated to 2+ nodes simultaneously.
  * [#8147](https://github.com/akkadotnet/akka.net/issues/8147): `AwaitingLease` stashes `HandOff` messages indefinitely, preventing the coordinator from reclaiming stuck shards.
  * [#8148](https://github.com/akkadotnet/akka.net/issues/8148): `StartShardRebalanceIfNeeded` silently skips shards during graceful shutdown when a rebalance is already in progress.

**Akka.Core Bug Fixes**

* [Fix Settings.InjectTopLevelFallback race condition bug](https://github.com/akkadotnet/akka.net/pull/8156) - Fixes a race condition in `Settings.InjectTopLevelFallback` that could cause configuration corruption under concurrent access.

**Akka.TestKit Bug Fixes**

* [Fix broken xUnit 3 explicit sender (IAsyncLifetime)](https://github.com/akkadotnet/akka.net/pull/8149) - Fixes broken xUnit 3 explicit sender support when using `IAsyncLifetime`.

1 contributor since release 1.5.64

| COMMITS | LOC+ | LOC- | AUTHOR         |
|---------|------|------|----------------|
| 3       | 263  | 19   | Aaron Stannard |

To see the full set of changes in Akka.NET v1.5.65, [click here](https://github.com/akkadotnet/akka.net/milestone/148?closed=1).

#### 1.5.64 March 31st, 2026 ####

Akka.NET v1.5.64 is a maintenance release focused on completing the xUnit 3 migration for TestKit packages, removing the FluentAssertions transitive dependency, and merging the Multi-Node Test Runner back into the core repository.

**FluentAssertions Removal**

Due to the recent [commercialization of FluentAssertions](https://fluentassertions.com/releases/#800), we have completed the removal of the FluentAssertions transitive dependency from **all** `Akka.TestKit.*` packages. If your tests relied on the transitive FluentAssertions dependency provided by Akka.NET TestKit packages, you will need to add a direct reference to FluentAssertions in your own project.

**TestKit Package Naming Convention**

As part of the ongoing xUnit 3 migration, TestKit packages now follow a naming convention: packages with the `.Xunit` postfix provide xUnit 3 support, while packages with the `.Xunit2` postfix provide xUnit 2 support.

* [Remove FluentAssertions dependency from all TestKit](https://github.com/akkadotnet/akka.net/pull/8130) - Removes the FluentAssertions transitive dependency from all `Akka.TestKit.*` packages.
* [Merge MNTR back to core](https://github.com/akkadotnet/akka.net/pull/8134) - Merges the Akka.NET Multi-Node Test Runner (MNTR) back into the core repository to simplify future Akka.NET development.
* [[xUnit 3] Convert Akka.Cluster.TestKit](https://github.com/akkadotnet/akka.net/pull/8137) - Converts `Akka.Cluster.TestKit` to xUnit 3.
* [[xUnit 3] Convert Akka.MultiNode.TestAdapter](https://github.com/akkadotnet/akka.net/pull/8138) - Converts `Akka.MultiNode.TestAdapter` to xUnit 3.

1 contributor since release 1.5.63

| COMMITS | LOC+ | LOC- | AUTHOR              |
|---------|------|------|---------------------|
| 5       | 17427| 3874 | Gregorius Soedharmo |

To see the full set of changes in Akka.NET v1.5.64, [click here](https://github.com/akkadotnet/akka.net/milestone/147?closed=1).

#### 1.5.63 March 24th, 2026 ####

Akka.NET v1.5.63 is a maintenance release that includes a **critical Akka.Remote bug fix** along with Akka.Streams fixes and a major migration of all test projects to xUnit 3. 
**All users running Akka.Remote or Akka.Cluster are strongly encouraged to upgrade.**

* [Fix stale ACK causing irrecoverable quarantine after transient network disruption](https://github.com/akkadotnet/akka.net/pull/8116) - Fixes stale ACK could cause an irrecoverable quarantine.
* [Fix race condition in QueueSource offer handling](https://github.com/akkadotnet/akka.net/pull/7875) - Fixes a race condition in `QueueSource`.
* [Fix race condition in UnfoldResourceAsyncSource callback invocation](https://github.com/akkadotnet/akka.net/pull/7859) - Fixes a race condition in `UnfoldResourceAsyncSource`.
* [Remove FluentAssertions from Akka.Persistence.TCK and Akka.Persistence.TCK.Xunit2](https://github.com/akkadotnet/akka.net/pull/8111) - Removes FluentAssertions dependency from the persistence TCK packages.
* [Migrate all test projects to xUnit 3](https://github.com/akkadotnet/akka.net/pull/8060) - Complete migration of all Akka.NET test projects to xUnit 3.

**Important Akka.Remote Bug Fix**

Fixes a critical issue where a stale ACK from a previous connection could cause an irrecoverable quarantine state after a transient network disruption, permanently preventing nodes from re-establishing communication.
In affected scenarios, the only recovery option was a full restart of the quarantined node. This fix ensures that stale ACKs are correctly discarded during reconnection, allowing nodes to recover automatically after network interruptions.

2 contributors since release 1.5.62

| COMMITS | LOC+ | LOC- | AUTHOR              |
|---------|------|------|---------------------|
| 28      | 4009 | 1637 | Gregorius Soedharmo |
| 2       | 42   | 21   | Aaron Stannard      |

To see the full set of changes in Akka.NET v1.5.63, [click here](https://github.com/akkadotnet/akka.net/milestone/146?closed=1).

#### 1.5.62 March 3rd, 2026 ####

Akka.NET v1.5.62 is a maintenance release with an important bug fix for logging stability when using third-party logging providers.

**Bug Fixes**

* [Fix: catch FormatException in log formatters to prevent third-party logger crashes](https://github.com/akkadotnet/akka.net/pull/8070) - Fixes a crash caused by malformed log format strings.

1 contributor since release 1.5.61

| COMMITS | LOC+ | LOC- | AUTHOR              |
|---------|------|------|---------------------|
| 1       | 213  | 35   | Aaron Stannard      |

To see the full set of changes in Akka.NET v1.5.62, [click here](https://github.com/akkadotnet/akka.net/milestone/145?closed=1).

#### 1.5.61 February 26th, 2026 ####

Akka.NET v1.5.61 is a maintenance release with important bug fixes for Akka.Cluster.Sharding, Akka.Cluster, and Akka.Core.

**Akka.Cluster.Sharding Bug Fixes**

* [Port Pekko ShardStopped handler + handoff safety net](https://github.com/akkadotnet/akka.net/pull/8055) - Fixes [issue #7500](https://github.com/akkadotnet/akka.net/issues/7500). Resolves a critical issue where shards could fail to hand off indefinitely during scale-up events. 
* [Fix Shard remember-entities flag mismatch causing entity restart failures](https://github.com/akkadotnet/akka.net/pull/8054) - Fixes a bug where the `Entities` class was initialized with the wrong `RememberEntities` flag.
* [Correct self-comparison in ShardCoordinator ResendShardHost handler](https://github.com/akkadotnet/akka.net/pull/8050) - Fixes a bug where the `ResendShardHost` handler compared a region variable to itself instead of comparing against the message's region.

**Akka.Cluster Bug Fixes**

* [VectorClock inequality fixes](https://github.com/akkadotnet/akka.net/pull/8058) - Fixes the `!=` operator which incorrectly delegated to `IsConcurrentWith` instead of being the logical negation of `==`, and fixes the `<` operator to correctly exclude the equal case.
* [Correct format index in 3-arg LogInfo overload](https://github.com/akkadotnet/akka.net/pull/8056) - Fixes a logging bug where the 3-arg `LogInfo` overload used the wrong format index.

**Bug Fixes**

* [Fix wrong randomFactor argument type on RetrySupport.Retry()](https://github.com/akkadotnet/akka.net/pull/8061) - Fixes [issue #8059](https://github.com/akkadotnet/akka.net/issues/8059). Changes the `randomFactor` parameter type from `int` to `double` to match the expected behavior for jitter calculations.
* [AppVersion.CompareTo missing else if breaks comparison symmetry](https://github.com/akkadotnet/akka.net/pull/8051) - Fixes a bug where release versions appeared less than their pre-release counterparts.
* [Remove stray dollar signs from interpolated strings](https://github.com/akkadotnet/akka.net/pull/8057) - Fixes three string interpolation bugs in output in `ClusterHeartbeat`, `ShardRegion`, and `SinkRefImpl`.

**Improvements**

* [Downgrade VirtualPathContainer RemoveChild log from Warning to Debug](https://github.com/akkadotnet/akka.net/pull/8048) - Fixes [issue #8037](https://github.com/akkadotnet/akka.net/issues/8037). Eliminates noisy warnings during high-load `Ask` operations.

4 contributors since release 1.5.60

| COMMITS | LOC+ | LOC- | AUTHOR              |
|---------|------|------|---------------------|
| 4       | 2085 | 27   | Aaron Stannard      |
| 5       | 52   | 14   | Matt Kotsenas       |
| 3       | 151  | 9    | Gregorius Soedharmo |
| 1       | 2    | 2    | Apoorv Darshan      |

To see the full set of changes in Akka.NET v1.5.61, [click here](https://github.com/akkadotnet/akka.net/milestone/144?closed=1).

#### 1.5.60 February 9th, 2026 ####

Akka.NET v1.5.60 is a maintenance release with a bug fix and a new feature for structured logging.

**Bug Fixes**

* [Fix TestActor initialization race in parallel test startup](https://github.com/akkadotnet/akka.net/pull/8023) - Fixes a race condition where `TestActor` could receive messages before its initialization was complete when tests were run in parallel, causing intermittent test failures.

**New Features**

* [Add logging context enrichment and scopes](https://github.com/akkadotnet/akka.net/pull/8042) - Fixes [issue #7535](https://github.com/akkadotnet/akka.net/issues/7535). Adds `WithContext()` and `BeginScope()` extension methods to `ILoggingAdapter` for structured logging context enrichment. Context properties are automatically included in log output and forwarded to downstream logging providers like Serilog and NLog. [See documentation](https://getakka.net/articles/utilities/logging.html#context-enrichment-and-scopes).

  ```csharp
  var log = Logging.GetLogger(Sys, "example");

  // Enrich a logger with additional structured context
  var enrichedLog = log
      .WithContext("Tenant", "foo")
      .WithContext("Partition", 12);

  enrichedLog.Info("Processing {Offset}", 42);
  // Output: [INFO][...][akka://sys/user/a][Tenant=foo][Partition=12] Processing 42

  // Create a temporary logging scope
  using (var scope = log.BeginScope("RequestId", "REQ-123"))
  {
      scope.Log.Info("Handling request {RequestId}", "REQ-123");
  }
  ```

| COMMITS | LOC+ | LOC- | AUTHOR |
| --- | --- | --- | --- |
| 2 | 581 | 89 | Aaron Stannard |

To see the full set of changes in Akka.NET v1.5.60, [click here](https://github.com/akkadotnet/akka.net/milestone/143?closed=1).

#### 1.5.59 January 27th, 2026 ####

Akka.NET v1.5.59 is a maintenance release with critical bug fixes and new features for observability.

**Critical Bug Fixes**

* [Fix MergeSeen to filter Seen against current Members](https://github.com/akkadotnet/akka.net/pull/8011) - Fixes [issue #8009](https://github.com/akkadotnet/akka.net/issues/8009). Resolves a cluster gossip serialization failure that could occur with the error "Unknown address in cluster message" when the `Seen` table contained addresses of members that had already left the cluster.

**Bug Fixes**

* [Fix logger initialization continuation race in LoggingBus](https://github.com/akkadotnet/akka.net/pull/8006) - Fixes a race condition during logger initialization that could cause logging failures during actor system startup.
* [Fix Inbox.AwaitResult throwing AggregateException instead of TimeoutException](https://github.com/akkadotnet/akka.net/pull/8005) - `Inbox.AwaitResult` now correctly throws `TimeoutException` when a timeout occurs, rather than wrapping it in an `AggregateException`.
* [Fix DeferAsync async handler nesting bug in CommandAsync](https://github.com/akkadotnet/akka.net/pull/7999) - Fixes [issue #7998](https://github.com/akkadotnet/akka.net/issues/7998). Resolves an issue where `DeferAsync` with an async handler would throw "RunTask calls cannot be nested" when called from `CommandAsync`.
* [Fix AwaitAssertAsync logic causing premature timeout](https://github.com/akkadotnet/akka.net/pull/7986) - Fixes `AwaitAssertAsync` in Akka.TestKit to correctly wait for the full timeout duration before failing assertions.

**New Features**

* [Add ActivityContext capture to LogEvent for trace correlation](https://github.com/akkadotnet/akka.net/pull/7995) - Log events now automatically capture the current `System.Diagnostics.ActivityContext` when created, enabling correlation between Akka.NET logs and distributed traces in observability platforms like OpenTelemetry, Application Insights, and Jaeger.
* [Add BroadcastHub startAfterNrOfConsumers parameter](https://github.com/akkadotnet/akka.net/pull/8018) - Fixes [issue #8017](https://github.com/akkadotnet/akka.net/issues/8017). Port from Apache Pekko - adds a `startAfterNrOfConsumers` parameter to `BroadcastHub.Sink<T>()` that delays broadcasting until the specified number of consumers have subscribed:
  ```csharp
  // Wait for 3 consumers before starting to broadcast
  var sink = BroadcastHub.Sink<int>(startAfterNrOfConsumers: 3, bufferSize: 256);
  ```

**Improvements**

* [CoordinatedShutdown: clearly log the reason why we're exiting](https://github.com/akkadotnet/akka.net/pull/7988) - `CoordinatedShutdown` now logs the specific reason for shutdown at INFO level, making it easier to diagnose why an actor system terminated.

To see the full set of changes in Akka.NET v1.5.59, [click here](https://github.com/akkadotnet/akka.net/milestone/142?closed=1).

#### 1.5.58 January 8th, 2026 ####

Akka.NET v1.5.58 is a maintenance release with important bug fixes and performance improvements.

**.NET 10 Compatibility Fix**

* [Fix .NET 10 CLR shutdown hook breaking change](https://github.com/akkadotnet/akka.net/pull/7964) - Resolves an issue where the CLR shutdown hook behavior changed in .NET 10, ensuring graceful actor system termination works correctly.

**Bug Fixes**

* [Fix TcpListener to not stop accepting connections on transient accept errors](https://github.com/akkadotnet/akka.net/pull/7970) - The `TcpListener` now properly handles transient socket accept errors without stopping to accept further connections.
* [Fix race condition in cluster sharding when entity constructor fails](https://github.com/akkadotnet/akka.net/pull/7981) - Resolves a race condition that could occur when an entity actor's constructor throws an exception.
* [Fix race condition in QueueSink causing async enumerable timeout](https://github.com/akkadotnet/akka.net/pull/7973) - Fixes a race condition in `QueueSink` that could cause timeouts when using async enumerables.
* [Make RemotingTerminator non-FSM to avoid racy FSM log init](https://github.com/akkadotnet/akka.net/pull/7967) - Fixes potential race conditions during actor system shutdown logging.

**Performance Improvements**

* [LogMessage GetProperties without FrozenDictionary](https://github.com/akkadotnet/akka.net/pull/7968) - Improves semantic logging performance by avoiding FrozenDictionary allocations in hot paths.
* [Skip parsing PropertyNames when empty Parameters](https://github.com/akkadotnet/akka.net/pull/7960) - Additional logging optimization that skips unnecessary parsing when log messages have no parameters.

**New Features**

* [Akka.TestKit: configurable expect-no-message-default value](https://github.com/akkadotnet/akka.net/pull/7006) - Fixes [issue #6675](https://github.com/akkadotnet/akka.net/issues/6675). You can now configure the default timeout for `ExpectNoMsg()` via HOCON:
  ```hocon
  akka.test.expect-no-message-default = 100ms
  ```

6 contributors since release 1.5.57

| COMMITS | LOC+ | LOC- | AUTHOR              |
|---------|------|------|---------------------|
| 7       | 158  | 36   | Aaron Stannard      |
| 2       | 483  | 55   | Gregorius Soedharmo |
| 2       | 11   | 41   | Rolf Kristensen     |
| 1       | 100  | 22   | Yaroslav Paslavskiy |
| 1       | 37   | 53   | Jarkko Pöyry        |
| 1       | 11   | 2    | Petri Kero          |

#### 1.5.57 December 11th, 2025 ####

Akka.NET v1.5.57 is a minor release containing significant new features for Akka.Persistence and structured/semantic logging.

**Akka.Persistence Completion Callbacks and Async Handler Support**

* [Persistence completion callbacks via Defer - simplified alternative](https://github.com/akkadotnet/akka.net/pull/7957) - This release adds completion callback and async handler support to `Persist`, `PersistAsync`, `PersistAll`, and `PersistAllAsync` methods in Akka.Persistence. Key improvements include:
    - **Async Handler Support**: All persist methods now support `Func<TEvent, Task>` handlers for async event processing
    - **Completion Callbacks**: `PersistAll` and `PersistAllAsync` now accept optional completion callbacks (both sync `Action` and async `Func<Task>`) that execute after all events are persisted and handled
    - **Ordering Guarantees**: Completion callbacks use `Defer`/`DeferAsync` internally to maintain strict ordering guarantees
    - **Zero Breaking Changes**: All new APIs are additive overloads

**Persistence Code Examples:**

```csharp
// Async handler support - process events asynchronously
Persist(new OrderPlaced(orderId), async evt =>
{
    await _orderService.ProcessOrderAsync(evt);
});

// PersistAll with completion callback - know when all events are done
PersistAll(orderEvents, evt =>
{
    _state.Apply(evt);
}, onComplete: () =>
{
    // All events persisted and handlers executed
    _logger.Info("Order batch completed");
    Sender.Tell(new BatchComplete());
});

// PersistAll with async handler AND async completion callback
PersistAll(events,
    handler: async evt => await ProcessEventAsync(evt),
    onCompleteAsync: async () =>
    {
        await NotifyCompletionAsync();
        Sender.Tell(Done.Instance);
    });

// PersistAllAsync with completion - allows commands between handlers
PersistAllAsync(largeEventBatch,
    handler: evt => _state.Apply(evt),
    onComplete: () => Sender.Tell(new BatchProcessed()));
```

The implementation maintains Akka.Persistence's strict ordering guarantees by using `Defer`/`DeferAsync` for completion callbacks, ensuring they execute in order even when called with empty event collections. The new async handler invocations (`IAsyncHandlerInvocation`) are processed via `RunTask` to preserve the actor's single-threaded execution model.

**Native Semantic Logging Support**

* [Add native semantic logging support with property extraction](https://github.com/akkadotnet/akka.net/pull/7955) - Fixes [issue #7932](https://github.com/akkadotnet/akka.net/issues/7932). This release adds comprehensive structured logging support to Akka.NET with both positional (`{0}`) and named (`{PropertyName}`) message template parsing, enabling seamless integration with modern logging frameworks like Serilog, NLog, and Microsoft.Extensions.Logging. Key capabilities include:
    - New `LogMessage.PropertyNames` and `GetProperties()` APIs for property extraction
    - `SemanticLogMessageFormatter` as the new default formatter
    - Performance optimized with 75% allocation reduction compared to the previous implementation
    - Zero new dependencies and fully backward compatible
    - EventFilter support for semantic templates in unit tests

1 contributor since release 1.5.56

| COMMITS | LOC+ | LOC- | AUTHOR         |
|---------|------|------|----------------|
| 2       | 3703 | 81   | Aaron Stannard |

To see the full set of changes in Akka.NET v1.5.57, click here:
* [1.5.57-beta1 milestone](https://github.com/akkadotnet/akka.net/milestone/140?closed=1)
* [1.5.57-beta2 milestone](https://github.com/akkadotnet/akka.net/milestone/141?closed=1)

#### 1.5.57-beta2 December 2nd, 2025 ####

Akka.NET v1.5.57-beta2 is a beta release containing significant new APIs for Akka.Persistence that add completion callbacks and async handler support.

**New Features:**

* [Persistence completion callbacks via Defer - simplified alternative](https://github.com/akkadotnet/akka.net/pull/7957) - This release adds completion callback and async handler support to `Persist`, `PersistAsync`, `PersistAll`, and `PersistAllAsync` methods in Akka.Persistence. Key improvements include:
  - **Async Handler Support**: All persist methods now support `Func<TEvent, Task>` handlers for async event processing
  - **Completion Callbacks**: `PersistAll` and `PersistAllAsync` now accept optional completion callbacks (both sync `Action` and async `Func<Task>`) that execute after all events are persisted and handled
  - **Ordering Guarantees**: Completion callbacks use `Defer`/`DeferAsync` internally to maintain strict ordering guarantees
  - **Zero Breaking Changes**: All new APIs are additive overloads

**Code Examples:**

```csharp
// Async handler support - process events asynchronously
Persist(new OrderPlaced(orderId), async evt =>
{
    await _orderService.ProcessOrderAsync(evt);
});

// PersistAll with completion callback - know when all events are done
PersistAll(orderEvents, evt =>
{
    _state.Apply(evt);
}, onComplete: () =>
{
    // All events persisted and handlers executed
    _logger.Info("Order batch completed");
    Sender.Tell(new BatchComplete());
});

// PersistAll with async handler AND async completion callback
PersistAll(events,
    handler: async evt => await ProcessEventAsync(evt),
    onCompleteAsync: async () =>
    {
        await NotifyCompletionAsync();
        Sender.Tell(Done.Instance);
    });

// PersistAllAsync with completion - allows commands between handlers
PersistAllAsync(largeEventBatch,
    handler: evt => _state.Apply(evt),
    onComplete: () => Sender.Tell(new BatchProcessed()));
```

**Technical Details:**

The implementation maintains Akka.Persistence's strict ordering guarantees by using `Defer`/`DeferAsync` for completion callbacks, ensuring they execute in order even when called with empty event collections. The new async handler invocations (`IAsyncHandlerInvocation`) are processed via `RunTask` to preserve the actor's single-threaded execution model.

1 contributor since release 1.5.57-beta1

| COMMITS | LOC+ | LOC- | AUTHOR |
| --- | --- | --- | --- |
| 1 | 1386 | 67 | Aaron Stannard |

To [see the full set of changes in Akka.NET v1.5.57-beta2, click here](https://github.com/akkadotnet/akka.net/milestone/141?closed=1)

#### 1.5.57-beta1 December 2nd, 2025 ####

Akka.NET v1.5.57-beta1 is a beta release containing a significant new feature for structured/semantic logging.

**New Features:**

* [Add native semantic logging support with property extraction](https://github.com/akkadotnet/akka.net/pull/7955) - Fixes [issue #7932](https://github.com/akkadotnet/akka.net/issues/7932). This release adds comprehensive structured logging support to Akka.NET with both positional (`{0}`) and named (`{PropertyName}`) message template parsing, enabling seamless integration with modern logging frameworks like Serilog, NLog, and Microsoft.Extensions.Logging. Key capabilities include:
  - New `LogMessage.PropertyNames` and `GetProperties()` APIs for property extraction
  - `SemanticLogMessageFormatter` as the new default formatter
  - Performance optimized with 75% allocation reduction compared to the previous implementation
  - Zero new dependencies and fully backward compatible
  - EventFilter support for semantic templates in unit tests

1 contributor since release 1.5.56

| COMMITS | LOC+ | LOC- | AUTHOR |
| --- | --- | --- | --- |
| 1 | 2317 | 14 | Aaron Stannard |

To [see the full set of changes in Akka.NET v1.5.57-beta1, click here](https://github.com/akkadotnet/akka.net/milestone/140?closed=1)

#### 1.5.56 November 25th, 2025 ####

Akka.NET v1.5.56 is a patch release containing important bug fixes for Akka.Remote and Akka.Streams.

**Bug Fixes:**

* [Fix: Akka.Remote should not shutdown on invalid TLS traffic](https://github.com/akkadotnet/akka.net/pull/7952) - Fixes [issue #7938](https://github.com/akkadotnet/akka.net/issues/7938) where invalid traffic (like HTTP requests) hitting a TLS-enabled Akka.Remote port would cause the entire ActorSystem to shut down. Server now rejects invalid connections gracefully without terminating.

* [fix(streams): prevent race condition in ChannelSource on channel completion](https://github.com/akkadotnet/akka.net/pull/7951) - Fixes [issue #7940](https://github.com/akkadotnet/akka.net/issues/7940) where a `NullReferenceException` could occur when completing a `ChannelWriter` while the stream is waiting for data. Added atomic flag to prevent race condition between `OnReaderComplete` and `OnValueRead` callbacks.

1 contributor since release 1.5.55

| COMMITS | LOC+ | LOC- | AUTHOR |
| --- | --- | --- | --- |
| 2 | 162 | 6 | Aaron Stannard |

To [see the full set of changes in Akka.NET v1.5.56, click here](https://github.com/akkadotnet/akka.net/milestone/139?closed=1)

#### 1.5.55 October 26th, 2025 ####

Akka.NET v1.5.55 is a patch release containing important stability and security improvements for Akka.Remote.

**Akka.Remote Stability Improvements:**

* [Akka.Remote: harden EndpointWriter against serialization failures](https://github.com/akkadotnet/akka.net/pull/7925) - Fixes [issue #7922](https://github.com/akkadotnet/akka.net/issues/7922) by hardening the `EndpointWriter` against a broader range of potential serialization failures, improving overall remoting stability.

**Akka.Remote Security Improvements:**

* [Custom certificate validation with single execution path - fixes mTLS asymmetry bug](https://github.com/akkadotnet/akka.net/pull/7921) - Fixes [issue #7914](https://github.com/akkadotnet/akka.net/issues/7914) by introducing programmatic certificate validation helpers through the new `CertificateValidation` factory class. This release adds 7 new validation helper methods including `ValidateChain()`, `ValidateHostname()`, `PinnedCertificate()`, `ValidateSubject()`, `ValidateIssuer()`, `Combine()`, and `ChainPlusThen()`. The update also fixes an mTLS asymmetry bug where server-side hostname validation was not being applied consistently with client-side validation, all while maintaining full backward compatibility with existing HOCON-based validation.

* [Fix DotNettySslSetup being ignored when HOCON has valid SSL config](https://github.com/akkadotnet/akka.net/pull/7919) - Fixes [issue #7917](https://github.com/akkadotnet/akka.net/issues/7917) where programmatic `DotNettySslSetup` settings were incorrectly being overridden by HOCON configuration. Programmatic configuration now correctly takes precedence over HOCON defaults as intended.

1 contributor since release 1.5.54

| COMMITS | LOC+ | LOC- | AUTHOR |
| --- | --- | --- | --- |
| 3 | 1605 | 289 | Aaron Stannard |


To [see the full set of changes in Akka.NET v1.5.55, click here](https://github.com/akkadotnet/akka.net/milestone/138?closed=1)

#### 1.5.54 October 17th, 2025 ####

Akka.NET v1.5.54 is a patch release containing important bug fixes for Akka.Streams and Akka.DistributedData.

**Bug Fixes:**

* [Fix SourceRef.Source and SinkRef.Sink non-idempotent property bug](https://github.com/akkadotnet/akka.net/pull/7907) - Fixes [issue #7895](https://github.com/akkadotnet/akka.net/issues/7895) where `ISourceRef<T>.Source` and `ISinkRef<T>.Sink` properties created new stage instances on every access, causing race conditions and intermittent subscription timeouts. These properties are now idempotent using `Lazy<T>`, preventing failures from accidental property access (debugger inspection, logging, serialization frameworks).

* [Fix LWWDictionary.Delta ArgumentNullException when underlying delta is null](https://github.com/akkadotnet/akka.net/pull/7912) - Fixes [issue #7910](https://github.com/akkadotnet/akka.net/issues/7910) where `LWWDictionary.Delta` would throw `ArgumentNullException` when the underlying `ORDictionary.Delta` was `null`, which is a legitimate state after initialization or calling `ResetDelta()`.

1 contributor since release 1.5.53

| COMMITS | LOC+ | LOC- | AUTHOR |
| --- | --- | --- | --- |
| 2 | 159 | 20 | Aaron Stannard |


To [see the full set of changes in Akka.NET v1.5.54, click here](https://github.com/akkadotnet/akka.net/milestone/137?closed=1)

#### 1.5.53 October 9th, 2025 ####

Akka.NET v1.5.53 is a security patch containing important fixes for TLS/SSL hostname validation and improved error diagnostics for certificate authentication issues.

**Security Fixes:**

* [Fix TLS hostname validation bug and add configurable validation](https://github.com/akkadotnet/akka.net/pull/7897) - Fixes a critical bug where TLS clients validated against their own certificate DNS name instead of the remote server address, particularly affecting mutual TLS scenarios. This release also adds a new `validate-certificate-hostname` configuration option to `akka.remote.dot-netty.tcp` (defaults to `false` for backward compatibility) and introduces type-safe validation APIs through the new `TlsValidationCallbacks` factory class.

**Improvements:**

* [Improve TLS/SSL certificate error messages during handshake failures](https://github.com/akkadotnet/akka.net/pull/7891) - Provides human-readable, actionable error messages for TLS/SSL certificate validation failures with detailed troubleshooting guidance, significantly improving the developer experience when configuring certificate-based authentication.

1 contributor since release 1.5.52

| COMMITS | LOC+ | LOC- | AUTHOR |
| --- | --- | --- | --- |
| 2 | 1060 | 77 | Aaron Stannard |


To [see the full set of changes in Akka.NET v1.5.53, click here](https://github.com/akkadotnet/akka.net/milestone/136?closed=1)

#### 1.5.52 October 6th, 2025 ####

**SECURITY PATCH**

Akka.NET v1.5.52 is a security patch containing crucial fixes for enforcing certificate-based authentication using mTLS enforcement. Please see https://getakka.net/articles/remoting/security.html for details on how this works.

* [Akka.Remote: implement mutual TLS authentication support](https://github.com/akkadotnet/akka.net/pull/7851)
* [Akka.Remote: validate SSL certificate private key access at server startup](https://github.com/akkadotnet/akka.net/pull/7847)

Other fixes:

* [Akka.Cluster.Sharding: ShardedDaemonSets: randomize starting worker index](https://github.com/akkadotnet/akka.net/pull/7857)

1 contributors since release 1.5.51

| COMMITS | LOC+ | LOC- | AUTHOR |
| --- | --- | --- | --- |
| 3 | 1193 | 149 | Aaron Stannard |


To [see the full set of changes in Akka.NET v1.5.52, click here](https://github.com/akkadotnet/akka.net/milestone/135?closed=1)

#### 1.5.51 October 1st, 2025 ####

Akka.NET v1.5.51 is a minor patch containing a remoting bug fix and add required codes to support persistence health check.

* [Remote: Fix DotNetty TLS handshake error handling](https://github.com/akkadotnet/akka.net/pull/7839)
* [Persistence: Add health check handling code](https://github.com/akkadotnet/akka.net/pull/7842)

2 contributors since release 1.5.50

| COMMITS | LOC+ | LOC- | AUTHOR              |
|---------|------|------|---------------------|
| 1       | 609  | 31   | Aaron Stannard      |
| 1       | 139  | 5    | Gregorius Soedharmo |

To [see the full set of changes in Akka.NET v1.5.51, click here](https://github.com/akkadotnet/akka.net/milestone/134?closed=1)

#### 1.5.50 September 22nd, 2025 ####

Akka.NET v1.5.50 is a minor patch containing a bug fix.

* [Remote: Propagate error from DotNetty TLS Handshake failure to Akka.Remote](https://github.com/akkadotnet/akka.net/pull/7824)

1 contributor since release 1.5.49

| COMMITS | LOC+ | LOC- | AUTHOR              |
|---------|------|------|---------------------|
| 1       | 187  | 1    | Gregorius Soedharmo |

To [see the full set of changes in Akka.NET v1.5.50, click here](https://github.com/akkadotnet/akka.net/milestone/133?closed=1)

#### 1.5.49 September 10th, 2025 ####

Akka.NET v1.5.49 is a minor patch containing several bug fixes.

* [Core: Fix IIS/Windows Service console race condition](https://github.com/akkadotnet/akka.net/pull/7793)
* [DData: Fix Replicator.ReceiveUnsubscribe boolean logic](https://github.com/akkadotnet/akka.net/pull/7809)
* [Streams: Fix ConcurrentAsyncCallback with ChannelSource throws NRE](https://github.com/akkadotnet/akka.net/pull/7808)

3 contributors since release 1.5.48

| COMMITS | LOC+ | LOC- | AUTHOR              |
|---------|------|------|---------------------|
| 18      | 6011 | 9343 | Aaron Stannard      |
| 18      | 3760 | 3880 | Gregorius Soedharmo |
| 1       | 1    | 1    | dependabot[bot]     |

To [see the full set of changes in Akka.NET v1.5.49, click here](https://github.com/akkadotnet/akka.net/milestone/132?closed=1)

#### 1.5.48 August 21st, 2025 ####

Akka.NET v1.5.48 is a minor patch containing stability improvement to Akka.TestKit.

* [TestKit: Fix deadlock during parallel test execution](https://github.com/akkadotnet/akka.net/pull/7787)

2 contributors since release 1.5.47

| COMMITS | LOC+ | LOC- | AUTHOR              |
|---------|------|------|---------------------|
| 4       | 5494 | 5561 | Aaron Stannard      |
| 2       | 204  | 66   | Gregorius Soedharmo |

To [see the full set of changes in Akka.NET v1.5.48, click here](https://github.com/akkadotnet/akka.net/milestone/131?closed=1)

* Core: Add `ILoggingAdapter` context enrichment, explicit scopes, and bracketed context output in StandardOutLogger and Xunit logger
* Akka.Streams: Add cancellation-aware `Source.Queue` offers so backpressured pending offers can be canceled without later emitting the canceled element.
* Akka.Streams: Fixed `Source.From(IAsyncEnumerable<T>)` cleanup so cancellation waits for any in-flight `MoveNextAsync()` before disposing the async enumerator and its cancellation token source.
* Build: Bump `MessagePack` to 3.1.7 to address [CVE-2026-48109](https://github.com/advisories/GHSA-hv8m-jj95-wg3x) (LZ4 decompression out-of-bounds read)

#### 1.5.47 August 12th, 2025 ####

Akka.NET v1.5.47 is a minor patch containing several stability improvements to Akka.TestKit.

* [TestKit: Replace Thread.Sleep with SpinWait](https://github.com/akkadotnet/akka.net/pull/7745)
* [TestKit: Fix excessive AggregateException nesting when cancelling ExpectMessageAsync](https://github.com/akkadotnet/akka.net/pull/7747)
* [TestKit: Add async overload to multi-node TestConductor API](https://github.com/akkadotnet/akka.net/pull/7750)
* [Core: Move ByteBuffer alias to global using](https://github.com/akkadotnet/akka.net/pull/7681)

4 contributors since release 1.5.46

| COMMITS | LOC+ | LOC- | AUTHOR              |
|---------|------|------|---------------------|
| 7       | 4185 | 3156 | Aaron Stannard      |
| 5       | 352  | 142  | Gregorius Soedharmo |
| 1       | 2    | 2    | dependabot[bot]     |
| 1       | 13   | 22   | Simon Cropp         |

To [see the full set of changes in Akka.NET v1.5.47, click here](https://github.com/akkadotnet/akka.net/milestone/130?closed=1)

#### 1.5.46 July 17th, 2025 ####

Akka.NET v1.5.46 is a minor patch containing a fix for the Akka.IO.Dns extension.

* [Core: Resolve ManagerClass type from IDnsProvider](https://github.com/akkadotnet/akka.net/pull/7727)

3 contributors since release 1.5.45

| COMMITS | LOC+ | LOC- | AUTHOR              |
|---------|------|------|---------------------|
| 1       | 4    | 0    | Aaron Stannard      |
| 1       | 1    | 1    | Pavel Anpin         |
| 1       | 1    | 0    | Gregorius Soedharmo |

To [see the full set of changes in Akka.NET v1.5.46, click here](https://github.com/akkadotnet/akka.net/milestone/129?closed=1)

#### 1.5.45 July 7th, 2025 ####

Akka.NET v1.5.45 is a minor patch containing bug fixes for Core Akka and Akka.Cluster.Sharding plugin.

* [Core: Code modernization, use deconstructor for variable swapping](https://github.com/akkadotnet/akka.net/pull/7658)
* [Sharding: Fix unclean `ShardingConsumerControllerImpl` shutdown](https://github.com/akkadotnet/akka.net/pull/7714)
* [Core: Convert `Failure` to `Exception` for `Ask<object>`](https://github.com/akkadotnet/akka.net/pull/7286)
* [Core: Fix `Settings.InjectTopLevelFallback` race condition](https://github.com/akkadotnet/akka.net/pull/7721)
* [Sharding: Make remembered entities honor supervision strategy decisions](https://github.com/akkadotnet/akka.net/pull/7720)

**Supervision Strategy For Sharding Remembered Entities**

* We've added a `SupervisorStrategy` property to `ClusterShardingSettings`. You can use any type of `SupervisionStrategy`, but it is recommended that you inherit `ShardSupervisionStrategy` if you're making your own custom supervision strategy.
* Remembered shard entities will now honor `SupervisionStrategy` decisions and stops remembered entities if the `SupervisionStrategy.Decider` returned a `Directive.Stop` or if there is a maximum restart retry limitation.

4 contributors since release 1.5.44

| COMMITS | LOC+ | LOC- | AUTHOR              |
|---------|------|------|---------------------|
| 10      | 823  | 108  | Gregorius Soedharmo |
| 1       | 7    | 13   | Simon Cropp         |
| 1       | 60   | 18   | ondravondra         |
| 1       | 1    | 0    | Aaron Stannard      |

To [see the full set of changes in Akka.NET v1.5.45, click here](https://github.com/akkadotnet/akka.net/milestone/128?closed=1)

#### 1.5.44 June 19th, 2025 ####

Akka.NET v1.5.44 is a minor patch that contains a bug fix to the Akka.Persistence plugin.

* [Persistence: Make sure that EventSourced timer is canceled when persistent actor is stopped](https://github.com/akkadotnet/akka.net/pull/7693)

3 contributors since release 1.5.43

| COMMITS | LOC+ | LOC- | AUTHOR              |
|---------|------|------|---------------------|
| 10      | 438  | 323  | Gregorius Soedharmo |
| 2       | 4    | 2015 | Aaron Stannard      |
| 1       | 47   | 43   | Simon Cropp         |

To [see the full set of changes in Akka.NET v1.5.44, click here](https://github.com/akkadotnet/akka.net/milestone/127?closed=1).

#### 1.5.43 June 10th, 2025 ####

Akka.NET v1.5.43 contains several bug fixes and also adds new quality of life features.

* [Cluster.Tools: Fix PublishWithAck response message type](https://github.com/akkadotnet/akka.net/pull/7673)
* [Sharding: Allows sharding delivery consumer to passivate self](https://github.com/akkadotnet/akka.net/pull/7670)
* [TestKit: Fix CallingThreadDispatcher async context switching](https://github.com/akkadotnet/akka.net/pull/7674)
* [Persistence.Query: Add non-generic `ReadJournalFor` API method](https://github.com/akkadotnet/akka.net/pull/7679)
* [Core: Simplify null checks](https://github.com/akkadotnet/akka.net/pull/7659)
* [Core: Propagate CoordinatedShutdown reason to application exit code](https://github.com/akkadotnet/akka.net/pull/7684)
* [Core: Bump AkkaAnalyzerVersion to 0.3.3](https://github.com/akkadotnet/akka.net/pull/7685)
* [Core: Improve IScheduledTellMsg DeadLetter log message](https://github.com/akkadotnet/akka.net/pull/7686)

**New Akka.Analyzer Rules**

We've added three new Akka.Analyzer rules, AK2003, AK2004, and AK2005. All of them addresses the same Akka anti-pattern where a `void async` delegate is being passed into the `ReceiveActor.Receive<T>()` (AK2003), `IDslActor.Receive<T>()` (AK2004), and `ReceivePersistentActor.Command<T>()` (AK2005) message handlers.

Here are the documentation for each new rules:
* [AK2003 documentation](https://getakka.net/articles/debugging/rules/AK2003.html)
* [AK2004 documentation](https://getakka.net/articles/debugging/rules/AK2004.html)
* [AK2005 documentation](https://getakka.net/articles/debugging/rules/AK2005.html)

4 contributors since release 1.5.42

| COMMITS | LOC+ | LOC- | AUTHOR              |
|---------|------|------|---------------------|
| 7       | 435  | 19   | Gregorius Soedharmo |
| 2       | 26   | 23   | Mark Dinh           |
| 1       | 49   | 136  | Simon Cropp         |
| 1       | 4    | 0    | Aaron Stannard      |

To [see the full set of changes in Akka.NET v1.5.43, click here](https://github.com/akkadotnet/akka.net/milestone/126?closed=1).
