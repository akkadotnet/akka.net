#### 1.6.0-beta9 December 11th, 2026 ####

Akka.NET 1.6.0-beta9 ports the Cluster, Cluster.Sharding, DistributedData, DistributedPubSub, ClusterSingleton, Cluster.Metrics, stream ref and Reliable Delivery messages to Serialization V2, makes the V2 generator serialize inherited `[AkkaField]` members, cuts allocations on the Artery and core actor paths, and fixes bugs in Akka.IO, Akka.Streams, DistributedData, DistributedPubSub and the scheduler. Read the [v1.6 getting started guide](https://github.com/akkadotnet/akka.net/blob/dev/GETTING_STARTED_V1.6.md) for the full upgrade path, and the new [What's new in Akka.NET v1.6](https://github.com/akkadotnet/akka.net/blob/dev/docs/community/whats-new/akkadotnet-v1.6.md) page for an overview of Serialization V2 ([#9140](https://github.com/akkadotnet/akka.net/pull/9140)).

**Serialization V2: built-in module serializers**

* Every port below applies only when `akka.actor.serialization-v2 = on`, which is off by default. The legacy serializer IDs stay registered, so a node with the switch on still reads what a node with it off sends. **Migration:** upgrade every node to this version before you turn the switch on anywhere, because an older node cannot read the new IDs.
* Cluster protocol messages and cluster router pools write serializer ID 45 instead of legacy ID 5. If `use-legacy-heartbeat-message` is on while V2 writes heartbeats, a startup warning says the setting is ignored. ([#9139](https://github.com/akkadotnet/akka.net/pull/9139))
* Cluster.Sharding messages, including coordinator state and remember-entities records, write ID 53 instead of legacy ID 13. `ShardingEnvelope` writes its payload with the payload's own serializer. While nodes switch over one at a time, DistributedData re-gossips the coordinator key every interval until all nodes have switched; this stops once they have. ([#9171](https://github.com/akkadotnet/akka.net/pull/9171), fixes [#8684](https://github.com/akkadotnet/akka.net/issues/8684))
* **Behavior change:** DistributedData writes CRDT state and deltas with ID 51 and Replicator messages with ID 52. The CRDT format carries type tokens instead of CLR type names and builds CRDTs without reflection: a built-in token, or a serializer ID and manifest, identifies each element type. With V2 on, CRDT element, key and value types must be built-in kinds or have a generated V2 serializer. V2 refuses nested maps, built-in sets and registers stored as plain values (such as the inner set in `ORSet<ORSet<int>>`), and custom CRDTs in map values, keys, set elements and register values. The Replicator rejects such an update, logs once per key, and keeps replicating other keys. V2 is smaller than legacy on 48 of 59 measured workloads; a 10-add string `ORSet` delta is 304 bytes, down from 984. **Migration:** upgrade every peer and register V2 serializers for your custom element types before you enable V2. Keep mixed bindings short-lived, because differing digests cause extra gossip and durable writes. Store custom CRDTs directly in the Replicator with their own serializer, and flatten nested maps into one map with composite keys. See the [v1.6 breaking-change ledger](https://github.com/akkadotnet/akka.net/blob/dev/BREAKING_CHANGES_V1.6.md). ([#9174](https://github.com/akkadotnet/akka.net/pull/9174), fixes [#8678](https://github.com/akkadotnet/akka.net/issues/8678), [#8679](https://github.com/akkadotnet/akka.net/issues/8679))
* DistributedPubSub messages write ID 49 instead of legacy ID 9. `Send`, `SendToAll`, `Publish` and `SendToOneSubscriber` write the user payload with that payload's own serializer. ClusterClient applications write `Send`, `SendToAll` and `Publish` to receptionists through this serializer, so upgrade them too before turning the switch on. ([#9152](https://github.com/akkadotnet/akka.net/pull/9152), fixes [#8680](https://github.com/akkadotnet/akka.net/issues/8680))
* The four ClusterSingleton hand-over messages write ID 54 instead of legacy ID 14, with the same manifests. ([#9151](https://github.com/akkadotnet/akka.net/pull/9151), fixes [#8682](https://github.com/akkadotnet/akka.net/issues/8682))
* Akka.Cluster.Metrics writes ID 50 instead of legacy ID 10. Gossip sends each metric name once and refers to it by index, which is 8 to 21% smaller than legacy at 1 to 100 nodes. Pools and selectors keep the legacy layout. ([#9112](https://github.com/akkadotnet/akka.net/pull/9112), fixes [#8683](https://github.com/akkadotnet/akka.net/issues/8683))
* Stream ref protocol messages (`SequencedOnNext`, `CumulativeDemand`, `RemoteStreamFailure`, `RemoteStreamCompleted`, `OnSubscribeHandshake`) write ID 70 instead of legacy ID 30. Bare `SourceRef` and `SinkRef` keep ID 30 and the same bytes. ([#9159](https://github.com/akkadotnet/akka.net/pull/9159), fixes [#8693](https://github.com/akkadotnet/akka.net/issues/8693))
* **Behavior change:** Reliable Delivery has a Native AOT-compatible MessagePack serializer, ID 76. With the switch on, Reliable Delivery traffic and durable producer-queue records write ID 76 instead of Protobuf ID 36, and both IDs read. The serializer now reads typed delivery messages and producer-queue records only for payload types registered on the receiving actor system; typed controllers and event-sourced producer queues register their types when they are created. **Migration:** upgrade every reader before you enable V2 writes, and don't roll back to a reader without ID 76 after writing it. To keep writing ID 36 with V2 on elsewhere, bind `"Akka.Delivery.Internal.IDeliverySerializable, Akka"` to `reliable-delivery`. Call `DeliverySerialization.Register<T>(system)` on startup when messages can arrive before their controller exists, including Cluster Sharding hosts that create consumers on demand. See the [v1.6 breaking-change ledger](https://github.com/akkadotnet/akka.net/blob/dev/BREAKING_CHANGES_V1.6.md). ([#9168](https://github.com/akkadotnet/akka.net/pull/9168), refs [#8677](https://github.com/akkadotnet/akka.net/issues/8677))
* Compact address encoding: the Cluster, DistributedData, DistributedPubSub and Sharding V2 formats write the protocol and actor system name once per address collection instead of once per address. At 100 nodes, `GCounter` and `PNCounter` state is 39% smaller and PubSub `Status` and `Delta` are 41% and 13% smaller; a 200-member `GossipEnvelope` is 22% smaller. DistributedData digests and Cluster gossip are written sorted, so equal state produces identical bytes. These V2 formats were not in any earlier beta. ([#9175](https://github.com/akkadotnet/akka.net/pull/9175))
* **Behavior change:** the LMDB durable store for DistributedData writes new records with a header holding the serializer ID and manifest, whether or not V2 is on. Unframed records written by earlier releases with the built-in Protobuf serializer still read, and both forms can sit in one database. A serializer that returns null now fails recovery with `LoadFailedException`. **Migration:** existing built-in records need no migration, but an older release cannot reopen a database once it holds framed records. If unframed records used a custom outer serializer, convert them to the built-in Protobuf format before upgrading. See the [v1.6 breaking-change ledger](https://github.com/akkadotnet/akka.net/blob/dev/BREAKING_CHANGES_V1.6.md). ([#9161](https://github.com/akkadotnet/akka.net/pull/9161), fixes [#8716](https://github.com/akkadotnet/akka.net/issues/8716))

**Serialization V2: generator and wire format**

* **Behavior change:** the V2 generator now serializes `[AkkaField]` members declared on base classes, including bases in other assemblies. Earlier 1.6 betas ignored them, so derived types left inherited data off the wire. An affected type now writes extra map entries. A reader from an earlier beta skips them, but a reader built with this version throws `SerializationException` ("Missing required field") on bytes from an earlier beta when an inherited member is required, meaning its type is not nullable and its constructor parameter has no default. Two cases that used to compile now fail the build: AKKASG028 (a private or protected base `[AkkaField]`, or an internal one from another assembly without `InternalsVisibleTo`) and AKKASG026 (a base property with a non-public setter that no derived constructor parameter covers). The temporary warning AKKASG056 names each affected type, and AKKASG057 flags a `new` member without `[AkkaField]` that hides an annotated base member. **Migration:** if nothing is persisted, upgrade every node that exchanges these types together, or make the required inherited members nullable or defaulted until every node is upgraded. If any are persisted, keep them nullable for as long as an old record can be read, because upgrading does not rewrite stored bytes. See [Inherited Members](https://github.com/akkadotnet/akka.net/blob/dev/docs/articles/serialization/source-generated-serialization.md#inherited-members) and the [v1.6 breaking-change ledger](https://github.com/akkadotnet/akka.net/blob/dev/BREAKING_CHANGES_V1.6.md). ([#9138](https://github.com/akkadotnet/akka.net/pull/9138)) Paste this prompt into a coding agent working in your repository to migrate it:

  ```text
  In Akka.NET 1.6.0-beta9 and later, `[AkkaField]` members declared on a base class are serialized as part of every derived `[AkkaSerializable]` type. Earlier 1.6 betas ignored them, so the bytes of those types change. Migrate this repository:

  1. Find every affected type. Run `dotnet build --no-incremental -p:TreatWarningsAsErrors=false` and collect AKKASG005, AKKASG026, AKKASG028, AKKASG055, AKKASG056 and AKKASG057. An error stops dependent projects from building, so fix and rebuild until everything compiles. The warning does not cover everything: types included from a referenced assembly, and closed generic constructions, are not reported. So also list every `[AkkaSerializable]` type that has an annotated base class, or overrides an annotated member, at any level, and treat each as affected whether or not it warned.
  2. Resolve clashes between base and derived members (AKKASG005, AKKASG055). The derived member's index is already in existing bytes: never change it. Change the base member's index (AKKASG005) or remove its annotation (AKKASG055); this affects every type deriving from it. If the base type is itself sent or stored, either choice breaks existing bytes: let the human decide. AKKASG028 on an inherited member means the generated code cannot read it (for example it is `protected`); it was silently ignored before. Do not change the base's visibility or remove its annotation yourself: let the human decide. AKKASG057 means a `new` member without `[AkkaField]` hides an annotated base member and drops its data: put `[AkkaField]` with the base member's index on the `new` member.
  3. Fix constructors that miss an inherited member (AKKASG026): add a constructor parameter named like the member (matching is case-insensitive), or make the member settable in its declaring class (only where you own that class). List the required inherited members: a member is optional on read if its type is nullable (`T?` with nullable reference types enabled, or a nullable value type) or its constructor parameter has a default value, which is used when the key is missing. A new reader throws on old bytes that lack any other required member.
  4. Ask the human; do not decide yourself: are all nodes upgraded together, is it a rolling upgrade, and is any of this data persisted (journal, snapshots, durable state)?
     - Upgraded together and nothing persisted: no further change.
     - Rolling upgrade, nothing persisted: make required inherited members and their constructor parameters nullable, and handle null. They may become required again once every node is upgraded.
     - Persisted data, however nodes are upgraded: make them nullable, and keep them nullable for as long as any old record can be read. Upgrading nodes does not rewrite stored bytes.
     - The base class is in an assembly you do not own, so you cannot make its members nullable: leave it alone. Either keep the old bytes by registering a formatter for the derived type, or do not upgrade the nodes or data that exchange it. Ask the human which.
  5. Verify: no new build diagnostics, and serialization tests pass. Expect wire snapshots of affected types to change; review each diff.

  Do not suppress AKKASG056 before reviewing a type. After review, use `#pragma warning disable`, `NoWarn` or `.editorconfig`. Do not remove any other `[AkkaField]` to silence it.
  ```

* Schema evolution: a field added later to an existing message needs a default or a `?`. When a constructor parameter has a default value and its key is missing from older data, the generated serializer now passes the default instead of throwing "Missing required field". For example, `record OrderPlaced([property: AkkaField(1)] string OrderId, [property: AkkaField(2)] int Retries = 3)` reads old data as `Retries = 3`. Only constructor parameters count, including positional record parameters, and only when the parameter type matches the field type; property initializers don't count, and a `null` default on a non-nullable field is ignored, so that field stays required. A key present with an explicit nil still reads as null, and writes are unchanged. A constructor default also makes an inherited member optional. See [Adding a field to an existing message](https://github.com/akkadotnet/akka.net/blob/dev/docs/articles/serialization/source-generated-serialization.md). ([#9127](https://github.com/akkadotnet/akka.net/pull/9127))
* **Behavior change:** with nullable annotations enabled, a generated serializer throws `SerializationException`, naming the field, when a non-nullable reference-typed `[AkkaField]` (`string`, `byte[]`, `object`, collections, `IActorRef`, nested messages, unions) holds null. Earlier betas wrote nil for some of these, which could not be read back. Members in a `#nullable disable` context write nil instead of throwing, and nil reads as null for every reference-typed field. **Migration:** make the member nullable (`T?`) or don't pass null. See the [v1.6 breaking-change ledger](https://github.com/akkadotnet/akka.net/blob/dev/BREAKING_CHANGES_V1.6.md). ([#9109](https://github.com/akkadotnet/akka.net/pull/9109))
* **Behavior change:** a payload held in an `object` field (an envelope) whose serializer is source-generated is now written inline as one MessagePack value under key 4, instead of as `bin` bytes under key 3, which saves a buffer and a copy and 2 to 5 bytes per nesting level. Payloads from hand-written or classic serializers still use key 3, and this version reads both. An earlier 1.6 beta cannot read the inline form ("Missing envelope payload bytes"). Envelopes also omit an empty manifest, saving 2 bytes; beta5 and later already read that ([#9173](https://github.com/akkadotnet/akka.net/pull/9173)). **Migration:** upgrade all nodes that exchange these messages together, and don't roll back to an earlier beta while inline envelopes are in flight or persisted. A top-level `[AkkaFormatter]` type's `Read` must consume exactly one MessagePack value. See the [v1.6 breaking-change ledger](https://github.com/akkadotnet/akka.net/blob/dev/BREAKING_CHANGES_V1.6.md). ([#9153](https://github.com/akkadotnet/akka.net/pull/9153))
* **Behavior change:** a fieldless message is written as the single byte `0x80` (the same bytes as before) and read without creating a reader. If the type declares an immutable static `Instance` of its own type, reads return that shared instance instead of constructing a new object, including when it is read as a nested field or union member. **Migration:** make the `Instance` safe to share, or rename or remove it to keep one new object per read. See the [v1.6 breaking-change ledger](https://github.com/akkadotnet/akka.net/blob/dev/BREAKING_CHANGES_V1.6.md). ([#9120](https://github.com/akkadotnet/akka.net/pull/9120), fixes [#9083](https://github.com/akkadotnet/akka.net/issues/9083))
* `[AkkaField]` can go on public and internal instance fields, `readonly` or mutable, as well as on properties. `[field: AkkaField]` on an auto-property now reports AKKASG028 and points to `[property: AkkaField]`; it used to be silently ignored. AKKASG046 now also warns about public fields without `[AkkaField]`, which can fail warnings-as-errors builds. ([#9105](https://github.com/akkadotnet/akka.net/pull/9105))
* `[AkkaSerializable]` and `[AkkaField]` moved into the core `Akka` assembly, still in the `Akka.Serialization.V2` namespace, with type forwards from `Akka.Serialization.V2`. No `using` changes are needed, and a contract assembly that uses only these two attributes now needs to reference only `Akka`. ([#9089](https://github.com/akkadotnet/akka.net/pull/9089))
* The generator now emits `CreateSerializerDetails(ExtendedActorSystem)`, so a serializer class no longer has to declare it. Existing declarations still compile; one with the wrong accessibility, parameter or return type reports the new AKKASG032. ([#9219](https://github.com/akkadotnet/akka.net/pull/9219))
* F# support: keep protocol types in an F# assembly and declare the serializer in a small C# bridge project that references it, because F# projects can't run source generators. The generator handles F# unions (reference and struct, recursive, nested in records and collections), `option`, `voption`, `Result`, `unit`, and F# and C# tuples, without a FSharp.Core dependency in Akka.Serialization.V2. Union case names and field positions are part of the wire format, so only append fields. See the new "Serializing F# types" docs page. ([#9214](https://github.com/akkadotnet/akka.net/pull/9214), [#9217](https://github.com/akkadotnet/akka.net/pull/9217))
* New field types: `Akka.Util.Option<T>` (same bytes as `T?`), `IImmutableSet<T>`, `IImmutableList<T>` and `IImmutableDictionary<TKey, TValue>` (same bytes as the concrete types; reads build the default concrete type with default comparers), and unions as collection elements and dictionary values. ([#9095](https://github.com/akkadotnet/akka.net/pull/9095), [#9091](https://github.com/akkadotnet/akka.net/pull/9091), [#9096](https://github.com/akkadotnet/akka.net/pull/9096))
* `ISourceRef<T>` and `ISinkRef<T>` fields work without an attribute when the project references Akka.Streams, including inside collections and `Option<T>`. The new `[AkkaMessageFormatter<TTarget, TFormatter>]` attribute sets a default formatter for a field type on a message, and a serializer-level registration still overrides it. ([#8947](https://github.com/akkadotnet/akka.net/pull/8947), [#9158](https://github.com/akkadotnet/akka.net/pull/9158), fixes [#8673](https://github.com/akkadotnet/akka.net/issues/8673))
* `[AkkaSerializerIncludes<T>(Manifest = "...")]` accepts a type you don't own, with no `[AkkaSerializable]`, when the same serializer registers `[AkkaSerializerFormatter<T, TFormatter>]` for it. The serialization docs show how. ([#9088](https://github.com/akkadotnet/akka.net/pull/9088), [#9101](https://github.com/akkadotnet/akka.net/pull/9101), fixes [#9087](https://github.com/akkadotnet/akka.net/issues/9087))
* Generator fixes, with no wire change: nullable generic collection elements and nullable type arguments no longer produce CS1061, CS0037, CS8619 or CS8620 in generated code, and nested types of different generic constructions such as `Outer<A>.Inner` and `Outer<B>.Inner` no longer collide. ([#9146](https://github.com/akkadotnet/akka.net/pull/9146), fixes [#8728](https://github.com/akkadotnet/akka.net/issues/8728); [#9150](https://github.com/akkadotnet/akka.net/pull/9150), fixes [#9143](https://github.com/akkadotnet/akka.net/issues/9143), [#9144](https://github.com/akkadotnet/akka.net/issues/9144), [#9145](https://github.com/akkadotnet/akka.net/issues/9145); [#9172](https://github.com/akkadotnet/akka.net/pull/9172))
* `SerializerV2` gains a `Deserialize(ReadOnlySequence<byte> bytes, ReadOnlySequence<byte> manifest)` overload, and `Serialization` a matching `Deserialize` overload, that hand a serializer the manifest as UTF-8 bytes. Artery's inbound path uses them, and generated serializers dispatch on the bytes without allocating a manifest string. The default implementation decodes the bytes and calls the string overload, so existing serializers behave as before. The manifest is borrowed and must not be kept. **Migration:** a call that passes an untyped `default` as the manifest is now ambiguous; cast it or pass `null`. ([#9072](https://github.com/akkadotnet/akka.net/pull/9072), [#9074](https://github.com/akkadotnet/akka.net/pull/9074), [#9121](https://github.com/akkadotnet/akka.net/pull/9121))
* Generated `SizeHint` is about twice as fast, and sizing an `IActorRef` field no longer builds its path string (64.6 ns and 200 B to 37.1 ns and 0 B per call). `SerializerV2.ToBinary` writes into a pooled buffer, so a serializer must write every byte it advances past. ([#9142](https://github.com/akkadotnet/akka.net/pull/9142), [#9129](https://github.com/akkadotnet/akka.net/pull/9129), [#9086](https://github.com/akkadotnet/akka.net/pull/9086))
* The built-in remoting, cluster router pool, stream ref, DistributedData and Cluster.Metrics serializers wrap the inner serializer's output instead of copying it. Wire bytes are unchanged. A serializer that returns `null` now gets a `SerializationException` instead of writing an empty payload. ([#9123](https://github.com/akkadotnet/akka.net/pull/9123))

**Native AOT**

* `ProtobufSerializerSetup`, plus a matching Akka.Remote.Hosting helper, registers Protobuf message descriptors so registered messages deserialize through their generated parsers without dynamic type loading. Registration is per actor system, and serializer ID 2 and its manifests are unchanged. ([#8746](https://github.com/akkadotnet/akka.net/pull/8746), fixes [#8696](https://github.com/akkadotnet/akka.net/issues/8696))
* With `Akka.DynamicTypeLoading` off, built-in downing providers (such as the split brain resolver) and failure detectors are created directly. A Native AOT cluster node used to fail at startup with a `TypeLoadException` for `SplitBrainResolverProvider`. Custom providers and detectors still use dynamic type loading. ([#9164](https://github.com/akkadotnet/akka.net/pull/9164), fixes [#8718](https://github.com/akkadotnet/akka.net/issues/8718))
* With `Akka.DynamicTypeLoading` off, remote deployment is rejected up front instead of failing deep inside deserialization. The deploying node logs an error and doesn't send the request; a receiving node drops `DaemonMsgCreate` and logs an error. `ActorOf` still returns a ref and the parent sees `Terminated`. **Migration:** `PublishAot` and `PublishTrimmed` apps, which turn the switch off, can't use remote deployment, including cluster pool routers that deploy remotely. Re-enable dynamic type loading or avoid remote deployment. Nothing changes with the switch on, the default. ([#9094](https://github.com/akkadotnet/akka.net/pull/9094), fixes [#9093](https://github.com/akkadotnet/akka.net/issues/9093))

**Akka.Remote / Artery**

* **Behavior change:** Artery envelope version 2. The fixed header grows from 32 to 48 bytes and carries sender and recipient ref ids, so the receiver can skip resolving the recipient path through a cache of local refs. Envelope v2 is not wire compatible with earlier 1.6 betas, so **upgrade all Artery nodes together**. A malformed remote sender path is no longer rejected on arrival; it fails where `Sender.Path` is first read. Classic remoting is unaffected. ([#9046](https://github.com/akkadotnet/akka.net/pull/9046))
* **Behavior change:** with more than one inbound or outbound lane, a message that has both a sender and a recipient ref id is laned by the sender-recipient pair, so traffic to a busy recipient such as a router or shard region spreads across lanes. Messages with the same sender ref and recipient still arrive in send order, but messages one actor sends to the same recipient under different sender refs (for example `Tell` followed by `Forward`) can now be reordered. Nothing changes at the default of one lane. ([#9053](https://github.com/akkadotnet/akka.net/pull/9053))
* **Behavior change:** a message that fails to encode is logged and dropped, and the rest of the stream keeps going in order; it used to fail the outbound stream. The sender now enforces `maximum-frame-size` and `maximum-large-frame-size`: an oversized message is dropped, logged and published as `Dropped`, where the receiver used to fail the whole inbound connection. **Migration:** keep both settings the same on every node. ([#9117](https://github.com/akkadotnet/akka.net/pull/9117), fixes [#9098](https://github.com/akkadotnet/akka.net/issues/9098))
* An inbound message whose sender or recipient path cannot be resolved is logged and dropped instead of aborting the TCP connection. A malformed child name sent to the remote daemon is dead-lettered and a malformed `DaemonMsgCreate` is dropped, and an inbound lane consumer that dies now tears the connection down instead of stalling it. Peer-supplied paths and names are escaped and cut to 256 characters before they are logged. ([#9028](https://github.com/akkadotnet/akka.net/pull/9028), fixes [#9027](https://github.com/akkadotnet/akka.net/issues/9027); [#9034](https://github.com/akkadotnet/akka.net/pull/9034); [#9085](https://github.com/akkadotnet/akka.net/pull/9085), fixes [#9033](https://github.com/akkadotnet/akka.net/issues/9033))
* With one inbound lane (the default), ordinary messages are dispatched inline by the processing stage. An exception thrown while dispatching one is logged and that message is dropped instead of failing the connection's sink. ([#9062](https://github.com/akkadotnet/akka.net/pull/9062))
* System-message delivery survives a control-connection reconnect between the same two incarnations. The receiver used to restart its expected sequence number at 1 and Nack every resend. ([#9031](https://github.com/akkadotnet/akka.net/pull/9031), fixes [#9030](https://github.com/akkadotnet/akka.net/issues/9030))
* A message held by the handshake stage when an outbound stream restarts goes back in front of the queue instead of behind newer messages, or being dropped if the queue is full. ([#9118](https://github.com/akkadotnet/akka.net/pull/9118), fixes [#9110](https://github.com/akkadotnet/akka.net/issues/9110))
* Serializer bindings added after startup through `Settings.InjectTopLevelFallback(...)` now apply to associations that are already open. ([#9009](https://github.com/akkadotnet/akka.net/pull/9009), fixes [#8642](https://github.com/akkadotnet/akka.net/issues/8642))
* A node quarantined while it was cut off now gets the quarantine notice when its heartbeats reach the peer, at most once a second per association. It used to miss the one-time notice for good. ([#9011](https://github.com/akkadotnet/akka.net/pull/9011))
* **Behavior change:** the system UID width now follows the transport: Artery always uses 64-bit UIDs, and classic DotNetty remoting always uses 31-bit UIDs for v1.5 compatibility. The `akka.remote.use-64bit-system-uids` setting from earlier 1.6 betas is removed and no longer has any effect. Actor UIDs under Artery now come from a per-system counter that starts at a random offset, so the `#uid` in actor paths is longer. **Migration:** delete `use-64bit-system-uids` from your configuration. ([#9040](https://github.com/akkadotnet/akka.net/pull/9040), [#9039](https://github.com/akkadotnet/akka.net/pull/9039))
* Outbound throughput and allocation: the ordinary outbound stream encodes up to 32 queued messages (16 KiB) into one element (default-lane ping-pong from 1.84M to 2.57M msgs/s in that PR's run), each frame allocates two objects instead of five, and a round trip allocates 24% fewer bytes for Ask and 37% fewer for tell. ([#9047](https://github.com/akkadotnet/akka.net/pull/9047), [#9061](https://github.com/akkadotnet/akka.net/pull/9061), [#9064](https://github.com/akkadotnet/akka.net/pull/9064), [#9043](https://github.com/akkadotnet/akka.net/pull/9043), [#9048](https://github.com/akkadotnet/akka.net/pull/9048), [#9020](https://github.com/akkadotnet/akka.net/pull/9020), [#9076](https://github.com/akkadotnet/akka.net/pull/9076))
* Inbound throughput: with more than one inbound lane the lane, not the connection reader, decodes envelope strings (4/4-lane ping-pong from 2.14M to 3.37M msgs/s), and inline dispatch at one lane adds about 9%. Contiguous frames, headers and literals are parsed without copies, and Artery TCP uses 32 KiB input and 64 KiB output pipe segments, which can raise memory held per connection. ([#9035](https://github.com/akkadotnet/akka.net/pull/9035), [#9062](https://github.com/akkadotnet/akka.net/pull/9062), [#9075](https://github.com/akkadotnet/akka.net/pull/9075), [#9077](https://github.com/akkadotnet/akka.net/pull/9077), [#9029](https://github.com/akkadotnet/akka.net/pull/9029), [#9073](https://github.com/akkadotnet/akka.net/pull/9073), [#9058](https://github.com/akkadotnet/akka.net/pull/9058), [#9004](https://github.com/akkadotnet/akka.net/pull/9004))

**Akka.Remote**

* **Behavior change:** an exception received from another node now arrives as `Akka.Remote.RemoteException`. This covers `Status.Failure` causes, including failed remote `Ask` replies, and the causes carried by `Failed`, `Recreate`, `Resume` and `Create` system messages, so `catch (MyException)` after a remote `Ask` no longer matches. `RemoteException.OriginalTypeName` holds the sender's type name, and the message, stack trace text and inner exceptions are kept. `ActorInitializationException`, `ActorKilledException`, `DeathPactException`, `AskTimeoutException` and `TaskCanceledException` keep their types. The reader no longer uses reflection, and the wire format is unchanged. **Migration:** catch `RemoteException` and check `OriginalTypeName`, `Message` and `InnerException`. See the [v1.6 breaking-change ledger](https://github.com/akkadotnet/akka.net/blob/dev/BREAKING_CHANGES_V1.6.md). ([#9113](https://github.com/akkadotnet/akka.net/pull/9113))
* A DotNetty client whose TLS handshake fails because the connection was reset or closed no longer shuts the actor system down. The association fails with a warning and is retried like any failed connection. A rejected certificate, a TLS alert or a protocol mismatch still shuts the client down. ([#9133](https://github.com/akkadotnet/akka.net/pull/9133))
* The "Could not find any internal Akka.NET serializer with Id [N]" hint now appears only when no serializer is registered for that ID, instead of on every deserialization failure. ([#9148](https://github.com/akkadotnet/akka.net/pull/9148), fixes [#9147](https://github.com/akkadotnet/akka.net/issues/9147))
* Resolving an incoming local actor path, such as an Ask reply, parses the path once instead of twice. ([#9006](https://github.com/akkadotnet/akka.net/pull/9006))

**Akka.IO**

* **Behavior change:** a TCP read larger than 80 KiB is delivered as one multi-segment `Tcp.Received.Data` sequence of fresh arrays of at most 80 KiB each, so read buffers stay off the large object heap. Reads of 80 KiB or less are unchanged, and default Akka.IO and Akka.Streams TCP reads stay below that size. **Migration:** consume every segment or use sequence operations; do not assume `Data.First` holds the whole read. See the [v1.6 breaking-change ledger](https://github.com/akkadotnet/akka.net/blob/dev/BREAKING_CHANGES_V1.6.md). ([#9070](https://github.com/akkadotnet/akka.net/pull/9070))
* TCP: a connection whose commander registered itself as the handler now closes when that actor dies. UDP: a stopped listener releases its port, connected UDP binds the requested local address, acks for a delayed send go to the sender, and `SuspendReading` now holds datagrams. ([#9229](https://github.com/akkadotnet/akka.net/pull/9229), fixes [#9181](https://github.com/akkadotnet/akka.net/issues/9181), [#9182](https://github.com/akkadotnet/akka.net/issues/9182))
* TCP reads no longer allocate an async state machine per read, a 1.6 regression: 342 B to 214 B per read in the PR's workload. ([#8874](https://github.com/akkadotnet/akka.net/pull/8874))
* Concurrent TLS certificate callbacks no longer log the same warning twice within the suppression period. ([#9008](https://github.com/akkadotnet/akka.net/pull/9008), [#9015](https://github.com/akkadotnet/akka.net/pull/9015))

**Akka**

* **Behavior change:** `ActorPath` parses the `#uid` fragment as a 64-bit integer, and large uids format correctly. An actor uid must be zero or greater: `ActorPath.WithUid(long)` and the `ChildActorPath` constructor throw `ArgumentOutOfRangeException` for a negative uid, and parsing one throws `FormatException`. See the [v1.6 breaking-change ledger](https://github.com/akkadotnet/akka.net/blob/dev/BREAKING_CHANGES_V1.6.md). ([#9026](https://github.com/akkadotnet/akka.net/pull/9026))
* A top-level pool router whose routees fail to create no longer takes down the `ActorSystem`. Only the router fails, with `ActorInitializationException`, and its supervisor handles it. ([#9115](https://github.com/akkadotnet/akka.net/pull/9115), fixes [#9100](https://github.com/akkadotnet/akka.net/issues/9100))
* `throughput-deadline-time` no longer ends every mailbox run after one message. The configured duration was treated as an absolute deadline, which affected every dispatcher with a positive deadline and every `PinnedDispatcher`, including Akka.IO's. ([#9052](https://github.com/akkadotnet/akka.net/pull/9052))
* Scheduler fixes: `ActorSystem.Terminate()` no longer hangs when the system finishes terminating before its scheduler was first used, the scheduler rejects new work if its timer loop dies, and work scheduled at the moment of shutdown either runs or throws. ([#9215](https://github.com/akkadotnet/akka.net/pull/9215); [#9224](https://github.com/akkadotnet/akka.net/pull/9224), fixes [#9221](https://github.com/akkadotnet/akka.net/issues/9221), [#9222](https://github.com/akkadotnet/akka.net/issues/9222))
* `CoordinatedShutdown.Run` called from a non-default scheduler (such as inside an actor) starts its phases on the thread pool, so shutdown can finish after the actor that started it stops. `ActorSystem.WhenTerminated` now completes only after every termination callback has run, and an exception in one callback no longer stops the rest. **Migration:** don't wait on `WhenTerminated` inside a termination callback. The same PR fixes `BackoffOnRestartSupervisor` resetting its restart count, `CircuitBreaker` overflow with fractional backoff and jitter, tail-chopping routers shuffling shared routee state, and `SimpleDnsCache` cleanup dropping live entries. ([#9206](https://github.com/akkadotnet/akka.net/pull/9206), fixes [#9184](https://github.com/akkadotnet/akka.net/issues/9184))
* Ask no longer leaks its temporary actor registration when the token is already canceled, when sending the request throws, or when an Ask issued inside `ReceiveAsync` outlives the asking actor. Cleanup runs inline when the Ask completes. ([#9005](https://github.com/akkadotnet/akka.net/pull/9005), [#9045](https://github.com/akkadotnet/akka.net/pull/9045))
* Lower allocation and contention on hot paths: `AskFiniteTimeout` allocation went from 1,207 B to 552 B over the Ask series, and an async `ReceiveAsync` handler that returns a completed task from 415 B to 103 B per message. The mailbox run loop skips the system-queue exchange when it is empty (in-memory PingPong +25%), `ActorCell` and dispatcher counters no longer share cache lines with hot read fields (PingPong +14%, `SpawnBenchmark` -13%), and `Receive<T>` matches with a type check. ([#9042](https://github.com/akkadotnet/akka.net/pull/9042), [#9055](https://github.com/akkadotnet/akka.net/pull/9055), [#9019](https://github.com/akkadotnet/akka.net/pull/9019), [#9041](https://github.com/akkadotnet/akka.net/pull/9041), [#9036](https://github.com/akkadotnet/akka.net/pull/9036), [#9054](https://github.com/akkadotnet/akka.net/pull/9054), [#9066](https://github.com/akkadotnet/akka.net/pull/9066), [#9044](https://github.com/akkadotnet/akka.net/pull/9044), [#9051](https://github.com/akkadotnet/akka.net/pull/9051), [#9065](https://github.com/akkadotnet/akka.net/pull/9065), [#9057](https://github.com/akkadotnet/akka.net/pull/9057), [#9037](https://github.com/akkadotnet/akka.net/pull/9037))

**Akka.Streams**

* Fixes for dropped elements and missed termination signals: `ChannelSource` and `ChannelSink` no longer drop an element or complete early when another reader or writer wins a race, `BroadcastHub` and `PartitionHub` report failures to current and late consumers, a late `PartitionHub` consumer completes, a second `StreamRef` consumer is rejected without disturbing the first, an `ActorRefBackpressureSink` reports its actor's abrupt stop, and `Valve` controls fail with `StreamDetachedException` once the valve stops. ([#9208](https://github.com/akkadotnet/akka.net/pull/9208), fixes [#9189](https://github.com/akkadotnet/akka.net/issues/9189), [#9190](https://github.com/akkadotnet/akka.net/issues/9190))
* Value-type elements crossing a substream handoff (`GroupBy`, `PrefixAndTail` and similar) are no longer boxed. ([#9012](https://github.com/akkadotnet/akka.net/pull/9012))

**Akka.Persistence**

* `PersistAll` and `PersistAllAsync` with an empty batch are a no-op instead of throwing. ([#9204](https://github.com/akkadotnet/akka.net/pull/9204))
* In-memory queries: batched current queries return their final row, and live `PersistenceIds` emits each ID once. **Behavior change:** an in-memory tag query started from `Sequence(0)` now resumes after the first tagged event instead of replaying it; use `NoOffset` to read a tag from the beginning. ([#9204](https://github.com/akkadotnet/akka.net/pull/9204), fixes [#9179](https://github.com/akkadotnet/akka.net/issues/9179))
* The persistence message and snapshot serializers wrap the payload bytes instead of copying them (`ToBinary` 17 to 49% faster in short runs). A payload serializer that returns `null` now gets a `SerializationException`. ([#9119](https://github.com/akkadotnet/akka.net/pull/9119))

**Akka.Cluster**

* With the split brain resolver, a node now downs itself as soon as a current cluster member quarantines it, without waiting for `stable-after`. This stops a node that was frozen or paused while it was removed from running on as a cluster of one. It is on by default; set `akka.cluster.split-brain-resolver.down-self-when-quarantined-by-member = off` to disable it. Port of the v1.5 fix. ([#9011](https://github.com/akkadotnet/akka.net/pull/9011), fixes [#9010](https://github.com/akkadotnet/akka.net/issues/9010))
* **Behavior change:** within one membership change, `Cluster.Subscribe` subscribers receive `MemberRemoved` before `MemberJoined`, `MemberUp` and other status events, so code that tracks members by `Address` no longer drops a node restarted on the same `host:port`. Apache Pekko uses the same order, and the same fix shipped in v1.5.76. See the [v1.6 breaking-change ledger](https://github.com/akkadotnet/akka.net/blob/dev/BREAKING_CHANGES_V1.6.md). ([#9000](https://github.com/akkadotnet/akka.net/pull/9000), fixes [#8993](https://github.com/akkadotnet/akka.net/issues/8993))

**Akka.Cluster.Sharding**

* With an `IShardingBufferMessageAdapter` configured, messages buffered for a shard whose home was not yet known are unwrapped on delivery instead of reaching entities still wrapped. A `buffer-size` below 10 no longer crashes the region with `DivideByZeroException`. ([#9231](https://github.com/akkadotnet/akka.net/pull/9231), fixes [#9195](https://github.com/akkadotnet/akka.net/issues/9195))
* `ShardRegion` per-message shard lookups are about 15% cheaper and no longer allocate a closure per routed message. ([#9049](https://github.com/akkadotnet/akka.net/pull/9049), [#9060](https://github.com/akkadotnet/akka.net/pull/9060))

**Akka.Cluster.Tools**

* **Behavior change:** DistributedPubSub `PublishWithAck` no longer reports success when a local topic or group actor exists but has no subscribers; the publish is buffered until a subscriber returns or its timeout expires. A group publish for `orders` no longer reaches topics such as `orders0`. ([#9232](https://github.com/akkadotnet/akka.net/pull/9232), fixes [#9200](https://github.com/akkadotnet/akka.net/issues/9200))
* DistributedPubSub `GetTopics` returns decoded topic names (`orders/eu`, not `orders%2Feu`) and no longer includes `null` entries for groups and `Put` registrations. ([#9238](https://github.com/akkadotnet/akka.net/pull/9238), [#9235](https://github.com/akkadotnet/akka.net/pull/9235))
* `ClusterSingletonProxy` no longer logs a false identification-timeout warning, or publishes `IdentifySingletonResult.Timeout`, on every start and oldest-node change. ([#9230](https://github.com/akkadotnet/akka.net/pull/9230), fixes [#8568](https://github.com/akkadotnet/akka.net/issues/8568))

**Akka.Cluster.Metrics**

* **Behavior change:** `akka.cluster.metrics.moving-average-half-life` now takes effect. It was read but never used, so adaptive routing reacted to single readings. Memory and CPU metrics now carry an exponentially weighted moving average, and adaptive routing follows it. If routing now reacts too slowly, tune the half-life. ([#9102](https://github.com/akkadotnet/akka.net/pull/9102), fixes [#9097](https://github.com/akkadotnet/akka.net/issues/9097))

**Akka.DistributedData**

* `Equals` and `GetHashCode` on `ORSet`, `ORDictionary` and its deltas, `GCounter`, `GSet` and `VersionVector` now agree, and `VersionVector` comparison no longer reports `Concurrent` for some vectors that are strictly ahead or behind. `VersionVector` comparisons are 56 to 83% faster and `ORSet` merges 55 to 60% faster. ([#9227](https://github.com/akkadotnet/akka.net/pull/9227))
* An `ORSet` remove delta preserves concurrent adds, LMDB write-behind flushes a lone write on its timer, the pruning clock no longer overflows, and gossip and quorum reads carry replica incarnation fields. During membership convergence a quorum read can return `GetFailure` if too few replicas recognize the sender. ([#9209](https://github.com/akkadotnet/akka.net/pull/9209), fixes [#9191](https://github.com/akkadotnet/akka.net/issues/9191), [#9192](https://github.com/akkadotnet/akka.net/issues/9192), [#9193](https://github.com/akkadotnet/akka.net/issues/9193))
* The Replicator tracks members by `UniqueAddress`, so a node restarted on the same `host:port` is no longer treated as unknown forever. Port of the v1.5 fix. ([#9001](https://github.com/akkadotnet/akka.net/pull/9001), fixes [#8994](https://github.com/akkadotnet/akka.net/issues/8994))

**Akka.Hosting**

* `ActorRegistry.GetAsync` no longer misses an actor that registers while a caller waits. A config-only `BootstrapSetup` no longer clears an `ActorRefProvider` chosen earlier, and `WithRemoting` keeps a cluster or custom provider already set in HOCON. **Behavior change:** `HoconAddMode.Replace` now discards earlier builder configuration; use `HoconAddMode.Prepend` to keep it as a fallback. ([#9204](https://github.com/akkadotnet/akka.net/pull/9204))

**Akka.Reminders**

* `DefaultShardRegionResolver` finds shard region proxies as well as hosted regions, so a node that only proxies a region can schedule and deliver reminders to it. ([#9241](https://github.com/akkadotnet/akka.net/pull/9241), fixes [#9108](https://github.com/akkadotnet/akka.net/issues/9108))
* **Behavior change:** an acknowledgement timeout retries after a fixed 2 seconds instead of the failure backoff, including timeouts found when the scheduler starts. Each timeout still counts toward `MaxDeliveryAttempts`. **Migration:** set `AckTimeoutRedeliveryDelay` to tune it; `RetryBackoffBase` and `MaxRetryBackoff` still govern nacks and missing shard regions. See the [v1.6 breaking-change ledger](https://github.com/akkadotnet/akka.net/blob/dev/BREAKING_CHANGES_V1.6.md). ([#9176](https://github.com/akkadotnet/akka.net/pull/9176))

**Test tooling**

* **Behavior change:** `Akka.Hosting.TestKit` and `Akka.Hosting.TestKit.Xunit2` no longer change the thread's actor context when a test reads `Sys` or `Host`. In xUnit2 the implicit TestActor sender flows through the execution context, including `Task.Run` and `ConfigureAwait(false)`, and is revoked when the fixture is disposed. **Migration:** pass `ActorRefs.NoSender` explicitly when replies should go to dead letters, and use `TestActor` for test identity. See the [v1.6 breaking-change ledger](https://github.com/akkadotnet/akka.net/blob/dev/BREAKING_CHANGES_V1.6.md). ([#8872](https://github.com/akkadotnet/akka.net/pull/8872), fixes [Akka.Hosting#764](https://github.com/akkadotnet/Akka.Hosting/issues/764))
* `Akka.Hosting.TestKit` no longer loses messages sent to the registered `TestProbe` during host startup. ([#9131](https://github.com/akkadotnet/akka.net/pull/9131))
* `TestScheduler.Advance` is safe when two threads call it at once. ([#8996](https://github.com/akkadotnet/akka.net/pull/8996))
* Akka.MultiNode.TestAdapter fails a spec whose roles can't be worked out instead of silently skipping it, so builds with such specs may start failing. The runner keeps a node's last output lines when it exits, and reads node output on dedicated threads so a busy thread pool no longer stalls nodes writing to the console. `AKKA_MNTR_SERIALIZATION_V2=on` turns on Serialization V2 for every spec that doesn't set it. ([#9107](https://github.com/akkadotnet/akka.net/pull/9107), fixes [#9099](https://github.com/akkadotnet/akka.net/issues/9099); [#9018](https://github.com/akkadotnet/akka.net/pull/9018); [#9237](https://github.com/akkadotnet/akka.net/pull/9237); [#9220](https://github.com/akkadotnet/akka.net/pull/9220))
* The Persistence TCK `SnapshotStoreSaveSnapshotSpec` reports the real cause of a failed snapshot save instead of a bare timeout. ([#9090](https://github.com/akkadotnet/akka.net/pull/9090))

**Docs and samples**

* The old `Akka.AspNetCore` sample is removed, and the ASP.NET Core deployment page now uses Akka.Hosting. No package changes. ([#7457](https://github.com/akkadotnet/akka.net/pull/7457))

7 contributors since release 1.6.0-beta8

| COMMITS | LOC+ | LOC- | AUTHOR          |
|---------|------|------|-----------------|
| 133     | 53297 | 6105 | Aaron Stannard  |
| 5       | 2074 | 922  | Ariel Fischer   |
| 3       | 3    | 3    | dependabot[bot] |
| 1       | 429  | 27   | ArinF1          |
| 1       | 246  | 15   | Enes Kartal     |
| 1       | 214  | 36   | Petri Kero      |
| 1       | 98   | 9    | Orca            |

#### 1.6.0-beta8 November 18th, 2026 ####

Akka.NET 1.6.0-beta8 adds TLS certificate rotation without a restart on both DotNetty and Artery, brings Akka.Reminders into the repository, and fixes a PersistAll completion bug plus two recurring-reminder ordering bugs. Read the [v1.6 getting started guide](https://github.com/akkadotnet/akka.net/blob/dev/GETTING_STARTED_V1.6.md) for the full upgrade path.

**Akka.IO / TLS**

* `TlsCertificateSource` picks the certificate a node presents from a folder, a certificate store by common name, or a callback, and picks up a renewed certificate without a restart. A folder or store source is re-read in the background at most once every 10 seconds and the result is reused in between; a callback is called every time. Startup waits for the first look-up, and a source with nothing usable throws `ConfigurationException` so the node never binds. A connection that cannot get a certificate fails alone and the node stays up. ([#8966](https://github.com/akkadotnet/akka.net/pull/8966), relates to [#7663](https://github.com/akkadotnet/akka.net/issues/7663))
* Certificate errors are logged at most once a minute per cause, so one bad certificate does not log a Warning for every connection. DotNetty and Artery now share `Akka.IO.TlsCertificateRotation` for that limiter, the startup check and the one-minute poll interval, but each transport keeps its own instance so one transport never hides another's errors. ([#8982](https://github.com/akkadotnet/akka.net/pull/8982))
* On Artery's provider path, a failed certificate look-up now surfaces as an internal `TlsCertificateUnavailableException` that wraps the original cause, instead of writing a flag into the caller's own exception object. The only visible difference is one more `--->` level in the stack trace of Akka.Streams' "Restarting graph due to failure." warning. Fixed-certificate TLS and DotNetty are unaffected. ([#8982](https://github.com/akkadotnet/akka.net/pull/8982))

**Akka.Remote / DotNetty**

* DotNetty TLS certificates now rotate without a restart. `DotNettySslSetup.FromSource`, the HOCON keys `certificate.common-name` and `certificate.path` (a folder), `SslOptions.CertificateSource` and `SslCertificateOptions.CommonName` wire a `TlsCertificateSource` into the transport and Akka.Hosting. ([#8967](https://github.com/akkadotnet/akka.net/pull/8967))
* Artery rotates TLS certificates through the same `TlsCertificateSource`. Three new factories on `ArteryTlsSettings` - `Mutual(TlsCertificateSource, TlsPeerPolicy)`, a two-policy `Mutual` overload, and `ServerOnly(TlsCertificateSource, TlsPeerPolicy)` - take a source, and the node asks it for a certificate each time it builds a connection. Akka.Remote.Hosting needs no new API: `ArteryRemoteOptions.Tls` takes the profile. A startup look-up with nothing usable throws `ConfigurationException` and the node never binds, and a connection that cannot get a certificate fails alone while the node stays up. ([#8979](https://github.com/akkadotnet/akka.net/pull/8979), relates to [#7663](https://github.com/akkadotnet/akka.net/issues/7663))
* **Behavior change:** `SslOptions.CustomValidator` now runs when the certificate comes from `SslOptions.CertificateOptions` (a file `Path` or a `Thumbprint`). It used to run only with `SslOptions.X509Certificate`; with the other two it was silently ignored, so a security check you configured never ran. A validator that was ignored can now fail a TLS handshake, and on the dialing side a failed handshake shuts the `ActorSystem` down. With `EnableSsl = true`, a `CustomValidator` and no certificate in the options, `WithRemoting` now throws `ConfigurationException`. The certificate also loads when `WithRemoting` runs rather than when the `ActorSystem` starts, so a missing file or thumbprint fails earlier. See the [v1.6 breaking-change ledger](https://github.com/akkadotnet/akka.net/blob/dev/BREAKING_CHANGES_V1.6.md). ([#8964](https://github.com/akkadotnet/akka.net/pull/8964))

**Akka.Reminders (new module)**

* Akka.Reminders now ships from this repository as `Akka.Reminders` and its storage packages, replacing the standalone `Aaron.Akka.Reminders` packages. It provides durable, re-entrant reminders for Akka.Cluster.Sharding with SQL Server, PostgreSQL, SQLite and in-memory storage, a cluster-singleton scheduler, and Akka.Hosting integration. **Migration:** the package ID changed, so update your `PackageReference` and namespaces. ([#8946](https://github.com/akkadotnet/akka.net/pull/8946))
* Opt-in retry-until-acknowledged delivery: a reminder can require an explicit acknowledgement before it counts as delivered, with exponential backoff between attempts. The policy is persisted in all four storage backends, and existing signatures and default-policy wire layouts are unchanged. Opted-in schedules, responses and listings use versioned manifests, so **upgrade every potential scheduler host and policy-message reader before enabling the feature** - older schedulers must not take over while opted-in rows exist. Manual migration scripts for each provider live in `src/contrib/reminders/docs/migrations/retry-policy/`, and every provider and potential scheduler host must be recreated after migrating because schema capabilities are cached. ([#8973](https://github.com/akkadotnet/akka.net/pull/8973))
* An early send of a recurring reminder now ends every older live occurrence atomically with the newer delivery, suppresses those rows for the rest of the fetch pass, and prevents a stale row from writing them back as Pending. Previously only the previous occurrence was ended, so a series with an interval below `MaxSlippage` could deliver stale occurrences after a newer one during a shard-region outage. ([#8971](https://github.com/akkadotnet/akka.net/pull/8971), [#8976](https://github.com/akkadotnet/akka.net/pull/8976), fixes [#8965](https://github.com/akkadotnet/akka.net/issues/8965))
* That cleanup is capped at 256 older occurrences per send, nearest first. A 1 ms interval would otherwise put thousands of expiries in one commit, and a sub-millisecond interval could put millions into the scheduler's memory. Below roughly a 20 ms interval at the default 5 s `MaxSlippage`, an older occurrence more than 256 intervals back can still be delivered after a newer one during a shard-region outage. ([#8975](https://github.com/akkadotnet/akka.net/pull/8975), [#8976](https://github.com/akkadotnet/akka.net/pull/8976))

**Akka**

* `Unwatch` now clears the sole watcher from an optimized actor state. `DefaultActorState.RemoveWatchedBy` never cleared its optimized slot, so a target kept a reference to an actor that had unwatched it. `FullActorState` already removed watchers correctly. No public API or wire-format change. ([#8936](https://github.com/akkadotnet/akka.net/pull/8936))

**Akka.Persistence**

* The `PersistAll` completion callback no longer runs when the journal rejects the batch. `OnPersistRejected` fired for each event and then the completion callback ran anyway, so a handler saw a completion for a batch that was never persisted. This affected all eight `PersistAll`/`PersistAllAsync` overloads. Journal write failures are unchanged: the actor stops before the completion's message is processed. ([#8949](https://github.com/akkadotnet/akka.net/pull/8949), fixes [#8948](https://github.com/akkadotnet/akka.net/issues/8948))

**Akka.Remote / Artery**

* Artery's inbound stage now reports a framing error when a peer closes after a partial connection preamble, frame length or frame body, instead of silently completing the connection. Empty connections and complete frame boundaries still close cleanly, and cancellation and upstream failure keep their existing semantics. Artery is new in v1.6, so this changes unreleased behavior only. ([#8956](https://github.com/akkadotnet/akka.net/pull/8956))

**Serialization**

* Native module replacements can preserve legacy serializer type names through an optional type-alias map, so a ported serializer keeps reading data written under the original assembly-qualified name. Each declared name resolves to an existing module row using the declared type's assembly simple name and the existing strict name-matching rules; subclasses are not matched. Missing or ambiguous aliases, non-serializer types and conflicting registrations are rejected. No serializer rows, ids or configuration switches are added. ([#8920](https://github.com/akkadotnet/akka.net/pull/8920))

**Akka.Hosting**

* `Akka.Hosting`, `Akka.Cluster.Hosting`, `Akka.Remote.Hosting`, `Akka.Persistence.Hosting` and `Akka.Persistence.Embedded.Hosting` now ship their own module READMEs on nuget.org instead of the generic Akka.NET one. Relative links were rewritten to absolute GitHub permalinks because nuget.org cannot resolve relative paths. ([#8945](https://github.com/akkadotnet/akka.net/pull/8945))

**Docs**

* New [TLS certificate rotation](https://github.com/akkadotnet/akka.net/blob/dev/docs/articles/remoting/certificate-rotation.md) article covers folder, store and callback sources, when a renewed certificate is used, what happens when a look-up finds nothing usable, and the error-logging behavior. Both the DotNetty transport and Artery rotate certificates the same way. ([#8968](https://github.com/akkadotnet/akka.net/pull/8968), relates to [#7663](https://github.com/akkadotnet/akka.net/issues/7663))

**Internal**

* `MultiNodeSpec` now terminates a replacement actor system when initialization fails, including on caller cancellation, and preserves the original exception. ([#8955](https://github.com/akkadotnet/akka.net/pull/8955))
* `RemotePingPong` validates delivery and compares authenticated TCP, and measures latency at a scheduled offered load with per-run reporting that separates generator lateness, dispatch delay, send-to-echo and scheduled-to-echo latency. ([#8953](https://github.com/akkadotnet/akka.net/pull/8953), [#8957](https://github.com/akkadotnet/akka.net/pull/8957))
* Artery's DeathWatch ACK-loss test now witnesses TCP system-message retries by counting dropped ACKs per peer UID and cumulative sequence. ([#8954](https://github.com/akkadotnet/akka.net/pull/8954))
* `ShardedDaemonProcessSpecs` waits for sharded daemon restarts with one overall deadline instead of back-to-back 3-second waits, fixing a Windows CI timeout. ([#8981](https://github.com/akkadotnet/akka.net/pull/8981))
* Slopwatch upgraded to 0.5.0 with a regenerated schema-v2 baseline. ([#8980](https://github.com/akkadotnet/akka.net/pull/8980))
* The Serialization V2 port-comparison test kit now compares the root message's members in its structural fallback and checks the exact runtime type before the equality fast path, and supports shared system names. Test-only; no production API, bindings or wire bytes change. ([#8916](https://github.com/akkadotnet/akka.net/pull/8916))

1 contributor since release 1.6.0-beta7

| COMMITS | LOC+ | LOC- | AUTHOR          |
|---------|------|------|-----------------|
| 22      | 44500 | 1088 | Aaron Stannard  |

#### 1.6.0-beta7 November 10th, 2026 ####

Akka.NET 1.6.0-beta7 adds opt-in TLS to Akka.IO TCP, Akka.Streams TCP and Artery remoting, fixes two Akka.Persistence ordering bugs, and ships a DotNetty-to-Artery migration guide. Read the [v1.6 getting started guide](https://github.com/akkadotnet/akka.net/blob/dev/GETTING_STARTED_V1.6.md) for the full upgrade path.

**Akka.IO / TLS**

* TCP now supports opt-in TLS. Pass `TlsClientSettings` to `Tcp.Connect` or `TlsServerSettings` to `Tcp.Bind` and the connection is encrypted and authenticated before any bytes flow. Server-only TLS authenticates the server; mutual TLS has both peers present and validate a certificate. A command without `Tls` uses plaintext TCP exactly as before, and Akka.IO never falls back to plaintext when a configured handshake fails. ([#8771](https://github.com/akkadotnet/akka.net/pull/8771))
* Peer trust is an explicit policy: `TlsPeerPolicy.SystemTrust()` uses the OS chain, `PinnedCertificates(...)` trusts a leaf thumbprint, and `CustomTrust(callback)` hands the decision to your code. Compose extra checks with `.And(...)` - `TlsCertificateValidation.ValidateHostname()`, `ValidateSubject(...)`, `ValidateIssuer(...)` - to narrow an already-trusted peer. `SystemTrust()` ignores only a name-mismatch error and does not check a host name by itself, so add `ValidateHostname()` when DNS identity matters. ([#8771](https://github.com/akkadotnet/akka.net/pull/8771))
* New public types: `TlsClientSettings` and `TlsServerSettings` (immutable, with `ServerOnly`/`Mutual` factories, `WithHandshakeTimeout` and `WithProtocols`), `TlsPeerPolicy`, `TlsCertificateValidation` and the `TlsCertificateValidationCallback` delegate. Certificates stay caller-owned and must outlive the actor system. ([#8771](https://github.com/akkadotnet/akka.net/pull/8771))
* An outgoing `Tcp.Connected` is sent only after the handshake succeeds, and a failed or timed-out handshake (10s default, `WithHandshakeTimeout`) arrives as the existing `Tcp.CommandFailed`. An incoming connection reaches its handler only after its handshake succeeds; the listener stays available for other clients. ([#8771](https://github.com/akkadotnet/akka.net/pull/8771))
* `TlsCertificateLoader` loads PKCS#12 certificates from a file or byte array, or finds one in an X.509 store. It requires an accessible RSA or ECDSA private key and returns a caller-owned certificate - keep it alive until the actor system and every transport using it have stopped. ([#8787](https://github.com/akkadotnet/akka.net/pull/8787))
* **Migration:** `ITransportConnection` implementors must add `InitializeAsync(CancellationToken)` and `Start()`, and `TcpTransportConnection` constructors no longer start pumps automatically. This affects only the v1.6 beta API; v1.5 is unchanged. See the [v1.6 breaking-change ledger](https://github.com/akkadotnet/akka.net/blob/dev/BREAKING_CHANGES_V1.6.md). ([#8771](https://github.com/akkadotnet/akka.net/pull/8771))

**Akka.Streams**

* `Tcp.BindTls`, `Tcp.BindAndHandleTls` and `Tcp.OutgoingConnectionTls` add TLS listeners and outgoing connections, using the same `TlsClientSettings`/`TlsServerSettings` as Akka.IO. `BindAndHandleTls` completes when the listener is ready, and an outgoing graph's materialized value completes after authentication. Existing plaintext `Bind`, `BindAndHandle` and `OutgoingConnection` keep their current behavior, and TLS does not change back-pressure or half-close semantics. ([#8788](https://github.com/akkadotnet/akka.net/pull/8788), addresses [#2750](https://github.com/akkadotnet/akka.net/issues/2750))
* A failed TCP command now surfaces its original exception as the `InnerException` of the `StreamTcpException` instead of dropping it, so a TLS handshake failure reports why it failed. ([#8788](https://github.com/akkadotnet/akka.net/pull/8788))

**Akka.Remote / Artery (experimental)**

* Artery can now run over TLS. Add one `ArteryTlsSetup` carrying an immutable `ArteryTlsSettings` profile to the actor-system setup and Artery uses TLS for inbound connections and every outbound channel - control, ordinary and large-message traffic. Without it, Artery stays on plaintext TCP, and a failed handshake closes the connection rather than retrying as plaintext. Profiles and validation callbacks are configured in code; there is no Artery TLS HOCON schema. ([#8791](https://github.com/akkadotnet/akka.net/pull/8791), refs [#4436](https://github.com/akkadotnet/akka.net/issues/4436))
* **Deployment note:** TLS is all-or-nothing per transport. A TLS-enabled Artery node cannot associate with a plaintext Artery node, and a TLS-enabled Akka.IO listener will not accept plaintext clients. Configure every participating node the same way. ([#8771](https://github.com/akkadotnet/akka.net/pull/8771), [#8791](https://github.com/akkadotnet/akka.net/pull/8791))
* Akka.Hosting's `WithArteryRemoting` exposes the same profile. It enables Artery, allows explicit bind host and port overrides, preserves an already selected Cluster, Remote or custom actor-ref provider, and adds or replaces the typed TLS setup when `Tls` is set. ([#8791](https://github.com/akkadotnet/akka.net/pull/8791))

**Akka.Persistence**

* Stashed commands now run in send order when an async `Persist`/`PersistAll` handler, or the async `onCompleteAsync` callback of `PersistAll`, completes asynchronously. Two unstashes used to fire for the same invocation in the same turn, and because each `Unstash()` puts the oldest stashed command at the front of the mailbox, the second overtook the first. The same double unstash hit `PersistAsync`, `PersistAllAsync` and `DeferAsync` with async handlers. Synchronous handlers behave as before. ([#8941](https://github.com/akkadotnet/akka.net/pull/8941), fixes [#8942](https://github.com/akkadotnet/akka.net/issues/8942))
* `Desequenced` is now exempt from serialization verification. With `akka.actor.serialize-messages = on`, every journal write reply was round-tripped through the `System.Object` JSON fallback before reaching the persistent actor, so the persist callback received a JSON copy of the event instead of the instance that was persisted. For a C# 15 union event that copy arrived with `Value == null`, so the handler saw an empty event. ([#8912](https://github.com/akkadotnet/akka.net/pull/8912), fixes [#8910](https://github.com/akkadotnet/akka.net/issues/8910))

**Docs**

* New [TLS for Akka.IO, Akka.Streams, and Artery](https://github.com/akkadotnet/akka.net/blob/dev/docs/articles/remoting/tls-for-io-streams-artery.md) guide covers server-only and mutual TLS, trust policies, certificate lifetime, and the Streams and Artery APIs. ([#8771](https://github.com/akkadotnet/akka.net/pull/8771), [#8787](https://github.com/akkadotnet/akka.net/pull/8787), [#8788](https://github.com/akkadotnet/akka.net/pull/8788), [#8791](https://github.com/akkadotnet/akka.net/pull/8791))
* New [Migrating From DotNetty to Artery](https://github.com/akkadotnet/akka.net/blob/dev/docs/articles/remoting/dotnetty-to-artery.md) guide covers the transport change, cluster transition, address changes, Hosting, and bind-address limitations. ([#8913](https://github.com/akkadotnet/akka.net/pull/8913))

**Internal**

* Native AOT verification uses the serviced .NET 10 SDK 10.0.403. ([#8914](https://github.com/akkadotnet/akka.net/pull/8914))

1 contributor since release 1.6.0-beta6

| COMMITS | LOC+ | LOC- | AUTHOR          |
|---------|------|------|-----------------|
| 8       | 5511 | 284  | Aaron Stannard  |

#### 1.6.0-beta6 November 7th, 2026 ####

Akka.NET 1.6.0-beta6 adds top-level C# 15 union serialization and makes distributed data the default store for cluster sharding coordinator state. Read the [v1.6 getting started guide](https://github.com/akkadotnet/akka.net/blob/dev/GETTING_STARTED_V1.6.md) for the full upgrade path.

**Serialization V2**

* C# 15 unions can now be sent or persisted as top-level messages with `[AkkaSerializable(Manifest = "...")]`. Deserialization reconstructs the boxed union, so `Receive<TUnion>` and `Recover<TUnion>` handlers continue to match. Closed generic unions register each construction with `[AkkaSerializerIncludes<T>]`. Standalone cases retain their own manifests, and explicitly included types discovered in referenced assemblies no longer cause duplicate registrations. ([#8908](https://github.com/akkadotnet/akka.net/pull/8908), fixes [#8906](https://github.com/akkadotnet/akka.net/issues/8906))
* Top-level unions use their own manifest with the existing union-field payload frame. Writing `default(TUnion)` at the top level throws `SerializationException`; field nil semantics are unchanged. AKKASG051 now requires an explicit manifest on a marked union. Reordering cases preserves the wire format; adding cases requires readers to upgrade before writers use them, and removing cases prevents reading stored values of those cases. Switching between a union and a closed hierarchy still requires a migration for top-level messages. ([#8908](https://github.com/akkadotnet/akka.net/pull/8908))

**Akka.Cluster.Sharding - behavior change**

* `akka.cluster.sharding.state-store-mode` now defaults to `ddata` instead of `persistence`. Coordinator state is replicated through Akka.DistributedData. The previous default silently used the in-memory journal when no durable journal was configured, losing coordinator state when the coordinator moved. ([#8905](https://github.com/akkadotnet/akka.net/pull/8905), addresses [#8903](https://github.com/akkadotnet/akka.net/issues/8903))
* **Migration:** set `akka.cluster.sharding.state-store-mode = persistence` explicitly to preserve the previous behavior. With `remember-entities = on`, the new default follows `remember-entities-store`, which defaults to `ddata`, rather than forcing the event-sourced store. Set `akka.cluster.sharding.remember-entities-store = eventsourced` to keep reading remembered entities from the journal. See the [v1.6 breaking-change ledger](https://github.com/akkadotnet/akka.net/blob/dev/BREAKING_CHANGES_V1.6.md). ([#8905](https://github.com/akkadotnet/akka.net/pull/8905))

2 contributors since release 1.6.0-beta5

| COMMITS | LOC+ | LOC- | AUTHOR          |
|---------|------|------|-----------------|
| 2       | 328  | 30   | Aaron Stannard  |
| 1       | 1    | 1    | dependabot[bot] |

#### 1.6.0-beta5 November 4th, 2026 ####

Akka.NET 1.6.0-beta5 removes `[AkkaUnion]` in favor of inferring unions from the property type, teaches the source generator to serialize C# 15 union types, and fixes a sharding producer-controller crash plus four Akka.Streams bugs. Read the [v1.6 getting started guide](https://github.com/akkadotnet/akka.net/blob/dev/GETTING_STARTED_V1.6.md) for the full upgrade path.

**Serialization V2**

* A property typed as an interface, an abstract class, or a closed hierarchy is now a union over every `[AkkaSerializable]` type that implements or derives from it - no attribute needed. `AkkaUnionAttribute` is deleted, and AKKASG018, AKKASG038, AKKASG049 and AKKASG050 retire with it. Framework types and collection-like types are never inferred. The wire format is unchanged. ([#8890](https://github.com/akkadotnet/akka.net/pull/8890))
* C# 15 union types work as field types. The generator detects a union as a struct implementing `IUnion`, uses its public single-parameter constructors as the member set, and dispatches on `Value`. `TUnion?` and `default(TUnion)` both read back as null. ([#8888](https://github.com/akkadotnet/akka.net/pull/8888))
* `[AkkaSerializable<T>]` is renamed to `[AkkaSerializerIncludes<T>]`. A non-generic included type now takes its manifest from its own `[AkkaSerializable(Manifest = ...)]`; setting `Manifest` on the include of a non-generic type is the new AKKASG053 error. Closed generic constructions keep `Manifest`/`ManifestPrefix` on the include. ([#8891](https://github.com/akkadotnet/akka.net/pull/8891))
* AKKASG048 fails the build when a concrete implementor in the compilation lacks `[AkkaSerializable]`, and AKKASG019 now fires on an empty discovered union instead of emitting a dispatch helper with no arms. AKKASG025 (unsealed union member) is now a Warning instead of Info. ([#8887](https://github.com/akkadotnet/akka.net/pull/8887))
* New AKKASG052 catches a property typed as a concrete, non-sealed nested value class that some class in the compilation derives from - the property would be written as the base's own fields and lose the subclass state. ([#8890](https://github.com/akkadotnet/akka.net/pull/8890))

**Akka.Streams**

* `Dispose()` on the `ActorSystem`'s shared default materializer no longer shuts it down for every user of the system. A `using` block, a scoped DI registration, or an actor disposing it in `PostStop` used to break `system.Materializer()` and every later materialization. The `ActorSystem` still stops it on termination, and `Shutdown()` still stops it explicitly. ([#8895](https://github.com/akkadotnet/akka.net/pull/8895), fixes [#8885](https://github.com/akkadotnet/akka.net/issues/8885))
* `SourceRef` now honors `StreamRefAttributes` for buffer capacity, demand redelivery interval and final termination signal deadline, falling back to `StreamRefSettings` when no attribute is set. ([#8880](https://github.com/akkadotnet/akka.net/pull/8880), fixes [#8878](https://github.com/akkadotnet/akka.net/issues/8878))
* `StreamRefSettings` now initializes `FinalTerminationSignalDeadline` from its constructor, and gains a `WithFinalTerminationSignalDeadline` method. ([#8877](https://github.com/akkadotnet/akka.net/pull/8877))
* Deferred stream operators now pass inherited attributes through when they materialize their inner graph, so attributes set above a `LazySource`, `LazySink` or `Setup` stage reach the stages inside it. ([#8842](https://github.com/akkadotnet/akka.net/pull/8842))
* `Flow.Setup` forwards its input correctly instead of dropping elements. ([#8839](https://github.com/akkadotnet/akka.net/pull/8839))

**Akka.Cluster.Sharding**

* `ShardingProducerController` no longer throws `InvalidActorNameException` and restarts when a message arrives for an entity whose delivery child is still terminating. Cleanup now marks the entity as stopping and buffers for it, and the entry is removed only once the child's name is free. Producer demand keeps flowing while the child stops. ([#8869](https://github.com/akkadotnet/akka.net/pull/8869), fixes [#8850](https://github.com/akkadotnet/akka.net/issues/8850))

**Internal**

* NuGet publishing moves to GitHub Actions trusted publishing, replacing the Windows release pipeline. ([#8892](https://github.com/akkadotnet/akka.net/pull/8892))
* `ReliableDeliveryShardingSpec` no longer races on a legal at-least-once duplicate of msg-3. ([#8894](https://github.com/akkadotnet/akka.net/pull/8894))

2 contributors since release 1.6.0-beta4

| COMMITS | LOC+ | LOC- | AUTHOR          |
|---------|------|------|-----------------|
| 10      | 4482 | 1834 | Aaron Stannard  |
| 2       | 256  | 10   | Ariel Fischer   |

#### 1.6.0-beta4 October 28th, 2026 ####

Akka.NET 1.6.0-beta4 simplifies source-generated serializer registration, adds three generator diagnostics that catch schema mistakes earlier, and cuts allocations across Artery, TCP and Akka.Streams. Read the [v1.6 getting started guide](https://github.com/akkadotnet/akka.net/blob/dev/GETTING_STARTED_V1.6.md) for the full upgrade path.

**Serialization V2**

* Generated serializers now return core `SerializerDetails` instead of the removed `Akka.Serialization.V2.SerializerRegistration`. Declare `CreateSerializerDetails(ExtendedActorSystem)` and pass its method group to Akka.Hosting's `WithCustomSerializer`, or invoke it inside `SerializationSetup.Create`. ([#8852](https://github.com/akkadotnet/akka.net/pull/8852))
* The generator now validates a marked type's shape as soon as `[AkkaSerializable]` appears, before any serializer references it. Missing fields, duplicate indices, inaccessible declarations and inaccessible getters report at their source declarations, including on open generic definitions. Malformed types that used to compile silently now fail. ([#8860](https://github.com/akkadotnet/akka.net/pull/8860), fixes [#8853](https://github.com/akkadotnet/akka.net/issues/8853))
* AKKASG046 warns when a marked type declares a public stored property with no `[AkkaField]` - that property is not serialized. AKKASG047 warns when a type carries `[AkkaField]` annotations but no `[AkkaSerializable]`, so the annotations are ignored. Both are warnings, and both fail a warnings-as-errors build. ([#8861](https://github.com/akkadotnet/akka.net/pull/8861), fixes [#8854](https://github.com/akkadotnet/akka.net/issues/8854); [#8862](https://github.com/akkadotnet/akka.net/pull/8862), fixes [#8856](https://github.com/akkadotnet/akka.net/issues/8856))
* Generated message helper names no longer collide when two message types share a simple name across namespaces. ([#8859](https://github.com/akkadotnet/akka.net/pull/8859))

**Akka.Remote / Artery (experimental)**

* An idle Artery association no longer reconnects to a peer that shut down. A failed stream with no queued traffic or unacknowledged system messages goes dormant instead of retrying forever; channels and reliable delivery state stay intact, and normal sends or `ActorSelection.ResolveOne` wake the association with a fresh handshake. ([#8858](https://github.com/akkadotnet/akka.net/pull/8858), fixes [#8857](https://github.com/akkadotnet/akka.net/issues/8857))
* Quarantine notices survive bounded control-stream retries, and quarantined reliable delivery resets before restart replay. ([#8863](https://github.com/akkadotnet/akka.net/pull/8863))
* Artery envelope encoding no longer allocates a closure per message, and metadata is written as UTF-8 straight into the frame buffer. ([#8804](https://github.com/akkadotnet/akka.net/pull/8804), [#8805](https://github.com/akkadotnet/akka.net/pull/8805))

**Akka.Streams**

* `Source.Lazily` now surfaces a factory exception through the materialized task instead of losing it. ([#8843](https://github.com/akkadotnet/akka.net/pull/8843))
* Value-type elements stay typed across fused connections and restart substream ingress, so they no longer box on every hop. ([#8807](https://github.com/akkadotnet/akka.net/pull/8807), [#8824](https://github.com/akkadotnet/akka.net/pull/8824))
* Async callbacks skip closure allocation when ingress tracing is off. ([#8823](https://github.com/akkadotnet/akka.net/pull/8823))

**Akka.Cluster.Sharding**

* A shard handoff no longer drops the owner's termination signal while handoff acknowledgements are still in flight. ([#8865](https://github.com/akkadotnet/akka.net/pull/8865))

**Performance**

* TCP reads avoid per-read closures and nested async wrappers. ([#8825](https://github.com/akkadotnet/akka.net/pull/8825))
* Generated serializers skip counting-writer allocations for known buffer writers, and `IReadOnlyList` serialization no longer boxes enumerators. ([#8822](https://github.com/akkadotnet/akka.net/pull/8822), [#8808](https://github.com/akkadotnet/akka.net/pull/8808))

**Dependency updates**

* MessagePack 3.1.12, Google.Protobuf 3.36.2, LightningDB 0.23.1, Microsoft.Data.Sqlite, Grpc.Tools 2.84.0, FsCheck.Xunit 3.6.0. ([#8803](https://github.com/akkadotnet/akka.net/pull/8803), [#8776](https://github.com/akkadotnet/akka.net/pull/8776), [#8797](https://github.com/akkadotnet/akka.net/pull/8797), [#8801](https://github.com/akkadotnet/akka.net/pull/8801), [#8593](https://github.com/akkadotnet/akka.net/pull/8593), [#8833](https://github.com/akkadotnet/akka.net/pull/8833))

2 contributors since release 1.6.0-beta3

| COMMITS | LOC+ | LOC- | AUTHOR          |
|---------|------|------|-----------------|
| 21      | 7970 | 1605 | Aaron Stannard  |
| 1       | 61   | 2    | Ariel Fischer   |

#### 1.6.0-beta3 October 6th, 2026 ####

Akka.NET 1.6.0-beta3 fixes two bugs found in 1.6.0-beta2: persistence plugins that stored the wrong manifest for `SerializerV2` and source-generated serializers, and an Akka.Hosting startup crash under `InvariantGlobalization`.

**Serialization V2**

* `SerializerV2` and source-generated serializers now derive from `SerializerWithStringManifest`. Persistence plugins that pick the stored manifest with the v1.5-era `is SerializerWithStringManifest` check (Akka.Persistence.Sql, Akka.Persistence.Redis snapshots and many third-party plugins) store the serializer's own manifest again. Under 1.6.0-beta2 they stored a CLR type name, so writes were acknowledged but could not be recovered. Rows that 1.6.0-beta2 already wrote this way are not repaired. The same check also gets the v1.5 manifests back for `PrimitiveSerializers` (`"S"`, `"I"`, `"L"`) and `byte[]` (`""`). ([#8785](https://github.com/akkadotnet/akka.net/pull/8785), fixes [#8784](https://github.com/akkadotnet/akka.net/issues/8784))
* Library authors: a `SerializerV2` subclass built against 1.6.0-beta1 or beta2 that overrides `FromBinary(byte[], Type)` fails to load; move that logic to `FromBinary(byte[], string)` and recompile.

**Akka.Hosting**

* `AddAkka` no longer crashes at startup with `InvariantGlobalization=true` when the app ships satellite resource assemblies (for example, Microsoft.Data.SqlClient). ([#8783](https://github.com/akkadotnet/akka.net/pull/8783), fixes [#8782](https://github.com/akkadotnet/akka.net/issues/8782))

1 contributor since release 1.6.0-beta2

| COMMITS | LOC+ | LOC- | AUTHOR          |
|---------|------|------|-----------------|
| 3       | 771  | 48   | Aaron Stannard  |

#### 1.6.0-beta2 October 6th, 2026 ####

Akka.NET 1.6.0-beta2 builds on the first public beta of the 1.6 line. It keeps the `.NET 10`-only target and the experimental Artery TCP transport, and it hardens the `SerializerV2` API and the Native AOT story.

**Serialization V2**

The `SerializerV2` work continues, including the generator:

* Formatters inside collections (G-1). ([#8726](https://github.com/akkadotnet/akka.net/pull/8726))
* Native `TimeSpan` and small scalars (G-3). ([#8727](https://github.com/akkadotnet/akka.net/pull/8727))
* The V2 switch is HOCON-only; the `SerializationV2Setup` object is dropped. ([#8729](https://github.com/akkadotnet/akka.net/pull/8729))
* The V2 switch is a global opt-in, off by default. ([#8724](https://github.com/akkadotnet/akka.net/pull/8724))
* Delete the built-in serializer rows from module HOCON. ([#8711](https://github.com/akkadotnet/akka.net/pull/8711))
* Remote `PrimitiveSerializers` become a native `SerializerV2` (same id 17, same bytes). ([#8719](https://github.com/akkadotnet/akka.net/pull/8719))
* Fix docs and diagnostics drift; diagnose private nested message types. ([#8721](https://github.com/akkadotnet/akka.net/pull/8721))

**Native AOT**

* Akka.Persistence.Embedded: SQLite journal, snapshot store and read journal, AOT-compatible. ([#8739](https://github.com/akkadotnet/akka.net/pull/8739))
* Persistence.Hosting: start plugin types from code (Native AOT). ([#8738](https://github.com/akkadotnet/akka.net/pull/8738))
* Akka.Streams: build island-boundary subscribers without runtime generics (Native AOT). ([#8732](https://github.com/akkadotnet/akka.net/pull/8732))

**Core and fixes**

* Resolve `akka.loggers` names before starting any logger. ([#8778](https://github.com/akkadotnet/akka.net/pull/8778))
* Add `Match` extension methods for `Option<T>`. ([#8774](https://github.com/akkadotnet/akka.net/pull/8774))

**Docs**

* Complete XML documentation placeholders across Core, Cluster, Cluster Tools, Distributed Data, Persistence, Remote, Sharding, Streams and TestKit. ([#8760](https://github.com/akkadotnet/akka.net/pull/8760)) ([#8761](https://github.com/akkadotnet/akka.net/pull/8761)) ([#8762](https://github.com/akkadotnet/akka.net/pull/8762)) ([#8763](https://github.com/akkadotnet/akka.net/pull/8763)) ([#8764](https://github.com/akkadotnet/akka.net/pull/8764)) ([#8750](https://github.com/akkadotnet/akka.net/pull/8750)) ([#8751](https://github.com/akkadotnet/akka.net/pull/8751)) ([#8752](https://github.com/akkadotnet/akka.net/pull/8752)) ([#8755](https://github.com/akkadotnet/akka.net/pull/8755)) ([#8756](https://github.com/akkadotnet/akka.net/pull/8756)) ([#8757](https://github.com/akkadotnet/akka.net/pull/8757)) ([#8758](https://github.com/akkadotnet/akka.net/pull/8758))
* Document channel sink behavior and distributed data reads. ([#8767](https://github.com/akkadotnet/akka.net/pull/8767))
* Correct serializer loading and supervision documentation. ([#8766](https://github.com/akkadotnet/akka.net/pull/8766))
* Clarify journal write outcomes and snapshot selection bounds. ([#8765](https://github.com/akkadotnet/akka.net/pull/8765))

**Release pipeline**

* Publish suffixed tags (betas, RCs) as GitHub pre-releases. ([#8710](https://github.com/akkadotnet/akka.net/pull/8710))

3 contributors since release 1.6.0-beta1

| COMMITS | LOC+ | LOC- | AUTHOR          |
|---------|------|------|-----------------|
| 39      | 37456 | 17026 | Aaron Stannard  |
| 1       | 110   | 0    | Jan             |
| 2       | 0     | 0    | dependabot[bot] |

#### 1.6.0-beta1 October 2nd, 2026 ####

Akka.NET 1.6.0-beta1 is the first public beta of the 1.6 line. Every package now targets .NET 10 only. This beta adds an experimental Artery TCP remoting transport, a buffer-based `SerializerV2` API with a source generator for your own messages, a rewritten Akka.IO TCP layer, Native AOT support for local and Akka.Hosting apps, and code-based serializer registration for Akka's built-in modules. Akka.Hosting now ships from this repository. This release has breaking changes.

Start here: [Akka.NET v1.6 getting started guide](https://github.com/akkadotnet/akka.net/blob/1.6.0-beta1/GETTING_STARTED_V1.6.md)

Upgrading from 1.5? Read the [breaking changes](https://github.com/akkadotnet/akka.net/blob/1.6.0-beta1/BREAKING_CHANGES_V1.6.md).

**Breaking changes**

The ledger linked above lists every change with its migration step. The ones most apps will hit:

* **.NET 10 only.** Every package, Akka.Hosting included, targets `net10.0` only, so .NET Framework, .NET 6 and .NET 8 apps can't reference 1.6. Dependency minimums rise to `Microsoft.Extensions.*` 10.0 for `Akka`, `Akka.DependencyInjection` and Akka.Hosting (Akka.Hosting 1.5.71 needed 9.0), Google.Protobuf 3.36.1 ([#8577](https://github.com/akkadotnet/akka.net/pull/8577)), LightningDB 0.22.0 for Akka.DistributedData.LightningDB ([#8338](https://github.com/akkadotnet/akka.net/pull/8338)) and FSharp.Core 10.1.302 for Akka.FSharp and Akka.Persistence.FSharp ([#8386](https://github.com/akkadotnet/akka.net/pull/8386)). Move your app to .NET 10. ([#8132](https://github.com/akkadotnet/akka.net/pull/8132), [#8594](https://github.com/akkadotnet/akka.net/pull/8594))
* **`Akka.IO.ByteString` is gone.** TCP (`Tcp.Received`, `Tcp.Write`) and the Streams byte APIs (`Framing`, `JsonFraming`, `FileIO`, `StreamConverters`, `Tcp`) use `ReadOnlySequence<byte>`, UDP uses `ReadOnlyMemory<byte>`, and `ByteOrder` moved to `Akka.Util`. Replace `ByteString` with `byte[]`, `ReadOnlyMemory<byte>` or `ReadOnlySequence<byte>`. ([#8132](https://github.com/akkadotnet/akka.net/pull/8132))
* **No more HOCON from `App.config` / `Web.config`.** `ConfigurationFactory.Load()`, `AkkaConfigurationSection` and Akka.FSharp's `Configuration.load` are removed. Load HOCON from a string or file with `ConfigurationFactory.ParseString`, or configure through Akka.Hosting. ([#7456](https://github.com/akkadotnet/akka.net/pull/7456))
* **Akka.Hosting** ships in lockstep with Akka.NET, so reference every `Akka.Hosting.*` package at the same version as `Akka.*`. `WithExtension<T>()` now registers through `ExtensionsSetup`; see **Akka.Hosting now ships from this repository** below. ([#8594](https://github.com/akkadotnet/akka.net/pull/8594), [#8649](https://github.com/akkadotnet/akka.net/pull/8649))
* **Serialization.** An `akka.actor.serialization-identifiers` override for a built-in serializer no longer has any effect ([#8694](https://github.com/akkadotnet/akka.net/pull/8694)). A second alias that names a built-in Akka.Remote/Akka.Cluster/... serializer type gets the shared built-in instance, and its own `serialization-settings` block is ignored ([#8698](https://github.com/akkadotnet/akka.net/pull/8698)). `Serializer` gains virtual `FromBinary(byte[], string)` and `Manifest(object)`, so `FromBinary(bytes, null)` no longer compiles without a cast, and `ByteArraySerializer.IncludeManifest` is now `true` ([#8222](https://github.com/akkadotnet/akka.net/pull/8222)). Module serializers now handle some types that used to fall back to `json`; see **Serialization registration** below ([#8702](https://github.com/akkadotnet/akka.net/pull/8702)).
* **Akka.Cluster.Sharding** uses bounded rebalancing by default (`least-shard-allocation-strategy.rebalance-absolute-limit = 20`), which changes how a running cluster moves shards. Set it to `0` to keep the old strategy. ([#8445](https://github.com/akkadotnet/akka.net/pull/8445))

Also breaking - see the ledger: `long` system UIDs ([#8317](https://github.com/akkadotnet/akka.net/pull/8317)); Akka.IO TCP writes, UDP buffers and DNS ([#8132](https://github.com/akkadotnet/akka.net/pull/8132), [#8606](https://github.com/akkadotnet/akka.net/pull/8606), [#8646](https://github.com/akkadotnet/akka.net/pull/8646), [#8660](https://github.com/akkadotnet/akka.net/pull/8660)); `Cluster.Get()` no longer blocks ([#8359](https://github.com/akkadotnet/akka.net/pull/8359)); `Source.ActorRef<T>` ignores `PoisonPill`/`Kill` ([#8263](https://github.com/akkadotnet/akka.net/pull/8263)); DotNetty `ValidateHostname` checks the name ([#8465](https://github.com/akkadotnet/akka.net/pull/8465)); `Akka.DynamicTypeLoading` turns off for AOT/trimmed publishes ([#8608](https://github.com/akkadotnet/akka.net/pull/8608)); TestKit `IAsyncLifetime` ([#8545](https://github.com/akkadotnet/akka.net/pull/8545)); no more `TargetInvocationException` wrapping ([#8601](https://github.com/akkadotnet/akka.net/pull/8601) and others); `ProviderSelectionType`/`ProviderClass` ([#8599](https://github.com/akkadotnet/akka.net/pull/8599)); the multi-node `Player` needs `TestTransport = true` to throttle or blackhole ([#8378](https://github.com/akkadotnet/akka.net/pull/8378)); new trimming attributes on public APIs.

**Native AOT and trimming**

* CI publishes two apps with `PublishAot=true` and runs them on every pull request: a local `ActorSystem` (`src/aot/Akka.AOT.App`) and an Akka.Hosting app with dependency injection, a custom extension, `Microsoft.Extensions.Logging` and health checks (`src/aot/Akka.Hosting.AOT.App`). Both apps publish with no trim or AOT warnings from the Akka code they use. CI fails on any new warning in core (checked against a full, rooted analysis of `Akka.dll`) or in Akka.Hosting, Akka.DependencyInjection and Akka.Streams.
* A new feature switch, `Akka.DynamicTypeLoading`, controls whether Akka may resolve HOCON type names with `Type.GetType`. It stays on for ordinary builds. The `Akka` package turns it off for you when your project sets `PublishAot` or `PublishTrimmed`; with it off, only Akka's built-in type names resolve and nearly anything else throws a `ConfigurationException` that names the setting. To turn it back on, add `<RuntimeHostConfigurationOption Include="Akka.DynamicTypeLoading" Value="true" />`. ([#8601](https://github.com/akkadotnet/akka.net/pull/8601), [#8608](https://github.com/akkadotnet/akka.net/pull/8608))
* Two new `Setup` types, `LoggerSetup` (custom loggers and the log formatter, [#8218](https://github.com/akkadotnet/akka.net/pull/8218)) and `ExtensionsSetup` (extensions, [#8648](https://github.com/akkadotnet/akka.net/pull/8648)), join the existing `SerializationSetup` (serializers and bindings), so you can register your own types without HOCON type names. Combine them with `ActorSystemSetup` and pass the result to `ActorSystem.Create`. Akka.Hosting's `WithExtension<T>()` uses `ExtensionsSetup` ([#8649](https://github.com/akkadotnet/akka.net/pull/8649)).
* With the switch off, core doesn't register the reflection-based `json` serializer or its `System.Object` binding, so register a serializer for your own messages through `SerializationSetup`; the source-generated serializer in `Akka.Serialization.V2` is built for this. Stream refs need the switch left on.
* Not supported under Native AOT yet: classic DotNetty remoting (fails at startup, because it loads its transport by type name); Akka.Cluster (including Sharding and DData), Akka.Persistence and the cluster tools (ClusterClient, PubSub, Singleton); remote deployment; custom mailboxes and dispatchers. Artery is the target transport for Akka.Remote under AOT, but no CI check covers Artery under AOT yet.
* Full details: [Native AOT and Trimming](https://github.com/akkadotnet/akka.net/blob/1.6.0-beta1/docs/articles/deployment/native-aot.md). Progress is tracked in [#7246](https://github.com/akkadotnet/akka.net/issues/7246).

**Serialization registration**

* Built-in serializers declare their wire ids in code instead of reading them from `akka.actor.serialization-identifiers`. The ids don't change. A subclass of a built-in serializer still reads its id from HOCON. ([#8694](https://github.com/akkadotnet/akka.net/pull/8694))
* Akka's built-in modules (Remote, Streams, Cluster, Cluster.Tools, Cluster.Sharding, DistributedData, Cluster.Metrics, Persistence) each carry a C# table of their serializers, aliases and bindings, so their serializers resolve without `Type.GetType` ([#8645](https://github.com/akkadotnet/akka.net/pull/8645), [#8658](https://github.com/akkadotnet/akka.net/pull/8658), [#8666](https://github.com/akkadotnet/akka.net/pull/8666), [#8669](https://github.com/akkadotnet/akka.net/pull/8669), [#8695](https://github.com/akkadotnet/akka.net/pull/8695), [#8698](https://github.com/akkadotnet/akka.net/pull/8698)). The modules' HOCON serializer rows are still there.
* Every built-in module that ships with your app registers its serializers and bindings from that table as defaults when the `ActorSystem` starts, whether or not you configure or start that module. Precedence is module defaults, then HOCON, then `SerializationSetup`, each overriding the one before. A module message that arrives before its extension starts now deserializes instead of being dropped, and stream refs work before any materializer exists. Replacing a module default no longer logs the override warning. ([#8702](https://github.com/akkadotnet/akka.net/pull/8702))
* What that means for local apps: on any system that ships `Akka.Remote.dll` or `Akka.Cluster.dll`, even one that never turns on remoting or clustering, these types no longer fall back to `json` (or your own `System.Object` binding):
  * `string`, `int`, `long` go to `primitive` (id 17)
  * `Google.Protobuf.IMessage` goes to `proto` (id 2)
  * `Akka.dll` types such as `IActorRef`, `PoisonPill`, `Kill`, `Identify` / `ActorIdentity`, `Status.Success` / `Status.Failure`, the router pools and `Config` go to `akka-misc` (id 16); `ActorSelectionMessage` to `akka-containers` (id 6); `SystemMessage` to `akka-system-msg` (id 22)
  * `IDeliverySerializable` (reliable delivery, in Akka.dll) goes to `reliable-delivery` (id 36) when `Akka.Cluster.dll` ships

  Akka.Persistence writes events and snapshots of these types with the module serializer. 1.6 still reads your old rows, but a rollback to 1.5.x can't read the new ones unless that process also loads Akka.Remote's config (Akka.Cluster's for `reliable-delivery`). A type that implements one of these interfaces and one of your own bound interfaces now matches two bindings. To keep the old serializer for a type, or to settle an ambiguous match, bind the concrete type in `akka.actor.serialization-bindings` or through `SerializationSetup`.
* Serializers resolve their own manifests. `SystemMessageSerializer` and the two Persistence serializers map manifests to types from their own tables, and `SerializerV1Adapter` now calls a plain `Serializer`'s own `FromBinary(byte[], string)` override instead of skipping it. With `Akka.DynamicTypeLoading` off, the base `Serializer.FromBinary(byte[], string)` throws for a manifest it hasn't seen, so a custom serializer that writes a manifest should override that method or derive from `SerializerWithStringManifest`. ([#8697](https://github.com/akkadotnet/akka.net/pull/8697))

**SerializerV2 and source-generated serializers**

* `SerializerV2` is a new public base class that writes to an `IBufferWriter<byte>` and reads from a `ReadOnlySequence<byte>`, instead of returning a new `byte[]` per call. ([#8222](https://github.com/akkadotnet/akka.net/pull/8222))
* `Serialization` stores every serializer as a `SerializerV2`. Existing `Serializer` and `SerializerWithStringManifest` implementations get wrapped in `SerializerV1Adapter` automatically, keep working, and write the same bytes. HOCON and `SerializationSetup` registrations don't change, and the public lookup APIs still return `Serializer`.
* The new `Akka.Serialization.V2` package ships a Roslyn source generator that writes MessagePack serializers for your messages at compile time: mark messages with `[AkkaSerializable]` and `[AkkaField(n)]`, declare a `[AkkaSerializer<T>("name", id)]` partial class, and register its generated `CreateSerializerDetails` factory through core `SerializationSetup` or Akka.Hosting’s `WithCustomSerializer`. No reflection, and the analyzer reports schema mistakes as build errors. It depends on MessagePack 3.1.8, past the 3.1.7 fix for [CVE-2026-48109](https://github.com/advisories/GHSA-hv8m-jj95-wg3x).
* Akka's own Cluster, DistributedData, Sharding and Delivery messages keep their existing protobuf serializers in this beta. Only Artery's control messages use the generator today ([#8334](https://github.com/akkadotnet/akka.net/pull/8334)).

**Artery TCP remoting (experimental, off by default)**

* Akka.Remote gains Artery, a new TCP remoting transport built on Akka.Streams. It runs beside classic DotNetty remoting, which stays the default. Turn it on with `akka.remote.artery.enabled = on`. Akka.NET logs a warning at startup that it is experimental; don't use it in production.
* Artery has its own handshake, a dedicated control stream, reliable system-message delivery, optional inbound and outbound lanes (`akka.remote.artery.advanced.inbound-lanes` / `outbound-lanes`) and a separate stream for large messages (`akka.remote.artery.large-message-destinations`). No compression yet.
* Artery is not wire-compatible with classic remoting. It uses the `akka://` scheme and port 25520 by default, so every node in a cluster must run the same transport and your seed-node addresses change. `tcp` is the only transport, and there's no Akka.Hosting helper yet; configure it through HOCON.

**Akka.IO**

* `TcpConnection` now runs on `Stream` + `System.IO.Pipelines` instead of `SocketAsyncEventArgs`. With the `ReadOnlySequence<byte>` API, framing decode allocates less. ([#8132](https://github.com/akkadotnet/akka.net/pull/8132))
* `WriteAck` now means the write is in the connection's output buffer and that buffer is below its resume mark, not that the bytes reached the socket. ([#8646](https://github.com/akkadotnet/akka.net/pull/8646))
* `akka.io.tcp.write-commands-queue-max-size` now caps a single write instead of the backlog, so use ack-based writes for backpressure. ([#8132](https://github.com/akkadotnet/akka.net/pull/8132), [#8646](https://github.com/akkadotnet/akka.net/pull/8646))
* `Tcp.ResumeWriting`, `Tcp.WritingResumed` and the `useResumeWriting` parameter are removed; they never did anything. ([#8660](https://github.com/akkadotnet/akka.net/pull/8660))
* TCP connects to a `DnsEndPoint` use the OS resolver, not `akka.io.dns`. ([#8132](https://github.com/akkadotnet/akka.net/pull/8132))
* UDP no longer pools buffers. If you pointed `buffer-pool` at `direct-buffer-pool` or a custom pool, move its `buffer-size` to `disabled-buffer-pool.buffer-size`, or datagrams over 512 bytes are truncated. ([#8606](https://github.com/akkadotnet/akka.net/pull/8606))
* `akka.io.tcp.maximum-frame-size` keeps its 1.5 meaning on the new transport: it caps bytes per socket read and per socket send. ([#8663](https://github.com/akkadotnet/akka.net/pull/8663))
* A `Tcp.Close` sent while a `ConfirmedClose` is draining now upgrades it to a full close instead of being dropped ([#8636](https://github.com/akkadotnet/akka.net/pull/8636)). If the drain fails during a close, the connection now reports `ErrorClosed` instead of the requested close event ([#8630](https://github.com/akkadotnet/akka.net/pull/8630)).

**Akka.Hosting now ships from this repository**

* `Akka.Hosting`, `Akka.Remote.Hosting`, `Akka.Cluster.Hosting`, `Akka.Persistence.Hosting`, `Akka.Hosting.TestKit` and `Akka.Hosting.TestKit.Xunit2` now live under `src/contrib/hosting` and ship at the Akka.NET version (forward-port of [#8591](https://github.com/akkadotnet/akka.net/pull/8591)). Package ids and namespaces stay the same. Bump `Akka.Hosting.*` to the same version as `Akka.*`; Hosting-only versions no longer exist. The [akkadotnet/Akka.Hosting](https://github.com/akkadotnet/Akka.Hosting) repository keeps history up to 1.5.71 and will be archived.
* On 1.6 the Hosting packages target `net10.0` only and need `Microsoft.Extensions.*` 10.0 or later (Akka.Hosting 1.5.71 needed 9.0). Akka.Hosting's `OpenTelemetry` dependency moves to 1.15.3 or later, which clears [GHSA-g94r-2vxg-569j](https://github.com/advisories/GHSA-g94r-2vxg-569j).
* Hosting API changes: `WithExtension<T>()` / `WithExtensions(...)` now register through `ExtensionsSetup`, so `akka.extensions` no longer lists those extensions, and an extension id whose constructor throws now fails startup with a `ConfigurationException` (1.5 logged and skipped it). Read `Settings.Setup.Get<ExtensionsSetup>()` or call `HasExtension<T>()` instead of reading `akka.extensions`. `WithExtensions(params Type[])` is now marked `[RequiresUnreferencedCode]` - prefer `WithExtension<T>()`. `AddAkka<T>`, `WithHealthCheck<T>`, `WithDefaultLogMessageFormatter<T>` and `WithExtension<T>` carry new trimming attributes, so apps that run the trim analyzer can see new warnings at those call sites. ([#8649](https://github.com/akkadotnet/akka.net/pull/8649), [#8655](https://github.com/akkadotnet/akka.net/pull/8655))

**Other fixes and changes**

* Akka.Cluster: a node that is `Down` can no longer become leader of its own view, remove itself and keep running outside the cluster. ([#8652](https://github.com/akkadotnet/akka.net/pull/8652), forward-port of [#8650](https://github.com/akkadotnet/akka.net/pull/8650))
* Akka.Cluster: gossip keeps tombstones for removed members, so they can't come back; new setting `akka.cluster.prune-gossip-tombstones-after` (default `24h`). 1.5 nodes ignore the new field. ([#8484](https://github.com/akkadotnet/akka.net/pull/8484))
* Akka.Cluster.Metrics: a remote-deployed `AdaptiveLoadBalancingPool` with a non-default `MetricsSelector` now deserializes. ([#8704](https://github.com/akkadotnet/akka.net/pull/8704))
* Akka.DistributedData: `ReplicatorMessageSerializer` no longer starts a timer that nothing cancels. Its cache never worked and is gone; `serializer-cache-time-to-live` is still accepted but unused. ([#8699](https://github.com/akkadotnet/akka.net/pull/8699))
* Akka.Remote: classic remoting half-closes the socket on disassociate, so a Windows peer no longer loses the last frames we sent to a TCP reset. ([#8635](https://github.com/akkadotnet/akka.net/pull/8635))
* Akka.Remote: classic remoting decodes inbound envelopes with fewer allocations. No wire change. ([#8272](https://github.com/akkadotnet/akka.net/pull/8272))
* Akka.Streams: fixed a lost wakeup that could stall a `MergeHub`. ([#8665](https://github.com/akkadotnet/akka.net/pull/8665))
* Serialization: the JSON serializer no longer crashes the process with a stack overflow on an `ISurrogated` member that has no `$type` metadata. ([#8358](https://github.com/akkadotnet/akka.net/pull/8358))
* 1.6.0-beta1 also includes the fixes and features shipped in 1.5.x up to 1.5.71, such as logging context enrichment and scopes (1.5.60), cancellation-aware `Source.Queue` offers (1.5.69) and the consistent-hashing router collision fix for [#8031](https://github.com/akkadotnet/akka.net/issues/8031) (1.5.70).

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
