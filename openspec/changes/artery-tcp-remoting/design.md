## Context

Artery is more than a wire format. It is association lifecycle, UID-scoped handshake state, control/ordinary/large streams, reliable system-message delivery, bounded queues, actor-ref/manifest compression, and inbound/outbound lanes.

Akka.NET 1.6 adds an Artery-style TCP remoting stack **beside** classic remoting. Classic remoting (`EndpointWriter`/`EndpointReader`, `AkkaProtocolTransport`, `AkkaPduCodec`, protobuf `Payload`, `AssociationHandle.Write(ByteString)`) stays as the compatibility path. Artery is the new high-throughput path on the validated `SerializerV2` payload contract.

> **This document records the Artery architecture verified against Apache Pekko `main` (Apache 2.0) during design, the .NET-idiomatic mapping of each mechanism, and the invariants that must be preserved. Claims marked "(verified)" were read from Pekko source, not recalled.**

## Goals / Non-Goals

**Goals:**
- Add Artery-style remoting beside classic remoting (its own `RemoteTransport`, not classic Endpoints).
- Use `SerializerV2` for payloads.
- Start with plaintext TCP over `Akka.Streams.IO.Tcp` (see Decision 2).
- Implement handshake, UID tracking, association state, ordinary stream, control stream, and reliable system-message delivery.
- Preserve classic remoting independently.
- Build a protocol that can later host QUIC.

**Non-Goals:**
- Classic wire compatibility for Artery.
- Removing classic remoting.
- QUIC in 1.6.
- Compression before basic association + system-message correctness.
- TCP-level chunking of large messages (large messages get an isolated stream, not fragmentation — see Invariants).

## Verified Artery architecture (Pekko `main`)

**Three streams**, multiplexed by a 1-byte stream ID in the TCP connection header:

- **control** — handshake, heartbeats, system-message ACK/NACK, quarantine notifications. **Pierces quarantine**: `sendControl()` still delivers to a quarantined association (verified); the control channel must stay open so both systems can reconcile association state.
- **ordinary** — user messages, partitioned across **N inbound + outbound lanes** by recipient hash (per-recipient ordering preserved). **Blocked under quarantine** except `ActorSelectionMessage` / `ClearSystemMessageDelivery` (verified).
- **large** — messages to `large-message-destinations`, sent as single frames up to `maximum-large-frame-size`. Purpose is **head-of-line-blocking isolation, not chunking** — Artery TCP does not fragment (that is an Aeron/UDP behavior); oversized payloads are chunked at the application layer (Akka.Delivery / stream refs).

**Connection cardinality (clarified at G2, 2026-07-04).** The stream ID is a per-connection *type tag* (written once in the preamble), not a unique channel id. Per association: **1 control connection** (mandatory single — reliable system-message delivery is a per-association monotonic sequence; parallel control connections would break its ordering), **1 large connection** (when used — its purpose is isolation, not parallelism), and **N ordinary connections where N = the sender's `outbound-lanes`** (Pekko default 1; each outbound lane is a separately materialized stream ending in its own TCP connection). The receiver additionally sees one ordinary connection per remote peer — ALL inbound connections of a type, across peers and lanes, feed the one shared inbound pipeline via the hubs (Decision 2 rule 3). Per-recipient ordering survives because outbound lane selection and inbound lane partitioning both hash by recipient: same recipient → same outbound connection (TCP in-order) → same inbound lane.

**Outbound pipeline** (N actor threads → one socket):
```
Association.send() → pooled OutboundEnvelope → selectQueue()
  (priority→control · large-dest→large · else ordinary[uid % lanes])
→ bounded queue  (control/large = LinkedBlockingQueue; ordinary = ManyToOneConcurrentArrayQueue, lock-free MPSC, one per lane)
→ SendQueue (stream source over an EXTERNALLY-INJECTED queue)
→ OutboundHandshake
→ [control only: SystemMessageDelivery — seq / ACK / resend]
→ Encoder (envelope header + ref/manifest COMPRESSION + SerializerV2 payload → pooled EnvelopeBuffer)
→ TcpFraming (AKKA magic + 1-byte streamId header, 4-byte LE length)
→ Tcp().OutgoingConnection → socket
```

**Inbound pipeline** (socket → recipient actors):
```
Tcp().Bind → TcpFraming (parse header + frames → EnvelopeBuffer) → partition by streamId
→ Decoder (header + ref/manifest DECOMPRESSION → InboundEnvelope metadata)
→ [ordinary only: fan out to N lanes by recipient hash — via HUBS (JVM: MergeHub feeds the decode
   flow, FixedSizePartitionHub feeds separately-materialized lane sinks; no Partition, no .async) —
   ordering preserved]
→ Deserializer (payload; the expensive step lanes parallelize)
→ InboundHandshake → InboundQuarantineCheck
→ [control only: SystemMessageAcker — dedup + ACK]
→ messageDispatcherSink → MessageDispatcher.dispatch → recipient actor
```

**Amortization — this is NOT batching (verified).** One message = one envelope = one stream element = one materializer trip = one TCP frame. `SendQueue` pushes exactly one element per pull; there is no outbound aggregation. Throughput comes from **lanes (cross-core parallelism) + pooled buffers (zero steady-state alloc) + lock-free MPSC queues + ref/manifest compression + a coarse graph** — not from coalescing messages per frame.

**`SendQueue` lifecycle (verified, CORRECTED 2026-12-24).** The queue is **externally owned and injected** via `inject(q)` on the materialized `QueueValue`, so the association owns it rather than the stream. It survives a reconnect of the TCP connection **inside** a running stream (`ArteryTcpTransport.scala:168-305`). It does **not** survive a stream stop: the stopped stream's queue is drained to dead letters and the association installs fresh lazy queues; the next offer restarts the stream (`SendQueue.scala:154-189`, `Association.scala:1369-1395`). An earlier version of this note said the queue survives a stream restart; that was a misreading. Artery does not use `Source.queue` because it owns its buffer and bakes in one `OverflowStrategy`. See "Association outbound-stream lifecycle" below.

## Decisions

### 1. New `RemoteTransport`
`ArteryRemoting : RemoteTransport`, selected by config; not forced through `AkkaProtocolTransport`. Artery needs association state, stream separation, reliable system-message delivery, bounded queues, and compression-table lifecycle that do not fit `AssociationHandle.Write(ByteString)`.

### 2. Transport substrate = `Akka.Streams.IO.Tcp` — REVISED (was "direct System.IO.Pipelines")
Canonical Artery TCP is built on Streams TCP — **verified** against Pekko `ArteryTcpTransport`: inbound `Tcp(system).bind(...)`, outbound `Tcp(system).outgoingConnection(...)`, framing `.via(new TcpFraming(...))`, and the inbound/outbound pipelines are stream graphs. Akka.NET Artery TCP will do the same: **`Akka.Streams.IO.Tcp` (`Tcp().Bind` / `Tcp().OutgoingConnection`) as the socket + framing substrate**, with Artery owning framing/queueing/backpressure via the `TcpFraming` stage + the injected bounded queue + lanes.

**This reverses the earlier "direct `System.IO.Pipelines`" decision.** Rationale for the reversal: (a) it matches canonical Artery; (b) Artery's throughput comes from **lanes + pooling + compression**, so the per-message materializer cost is *recovered by parallelism*, not avoided; (c) it reuses the modernized Akka.IO/Streams TCP substrate rather than maintaining a parallel raw-Pipelines stack.

**Validation gate (measure-first, before building the full stack) — PASSED 2026-07-03, see `task0-results.md`.** The empirical unknown was whether .NET's per-message materializer cost clears the DotNetty baseline. Measured (N=3, naked, baseline re-pinned at ~1.39M msgs/s aggregate on the 9900X dev box — the documented 680K was 8-core hardware): the fused framing+decode island sustains **≈3.1M msgs/s** with deserialize off-island (2.2× the local baseline), interpreter tax vs a pure-actor pipeline is **5–8%** (the +30% estimate was pessimistic), and actor-lane fan-out scales heavy deserialize 3.6× by 4 lanes. **No `System.IO.Pipelines` fallback needed.** Two plumbing substitutions were forced by measurement (rules 2–3 below): `Source.Queue` is out, and the `Partition + .Async()` lane shape is out. *(The G0 follow-on amendment "lane fan-out is actor-based pending #8314" was superseded 2026-07-04 — see rule 3: canonical Artery lanes are hubs, which have no per-element boundary to fix.)*

**Fusion findings (verified against `Akka.Streams.Implementation.Fusing` / `ActorGraphInterpreter`).** `Fusing.Aggressive` fuses all stages into ONE interpreter island (one actor, in-process push/pull, no mailbox) unless separated by `.Async()` or a different dispatcher — `Partition`/`Balance`/`Merge` do **not** split. TCP does not add a fusion boundary; inbound `Tcp.Received` carries a whole `ByteString` (many framed messages per socket read), so the socket→stream hop is **amortized per TCP read, not per message** (~0/msg). Therefore:

- **Irreducible streams tax ≈ ONE boundary crossing per inbound message** — the `partition → lane` fan-out (1 mailbox `Tell` + 1 boxing alloc of the `OnNext` struct + a short chased push/pull through the fused chain). That single hop *is* the price of N-core parallel deserialize; it is 0 if you keep one island, but then deserialize is single-core. Outbound is **0–1/msg**: ~0 with a custom drain-many queue source + coalesced `Tcp.Write`, but **stock `Source.Queue` costs 1 hop/msg** (avoid it — see Decision 9).
- **The real throughput gate is NOT the lanes — it is the serial, single-actor islands** that cannot be parallelized per connection: the inbound decode/partition island, the outbound encode island, and the Akka.IO connection actor. Lanes scale deserialize linearly across cores until one of those serial islands saturates. If the decode/partition island's per-message work stays sub-microsecond (framing + a cheap recipient hash), its ceiling is multi-million/sec — comfortably above 680K — and lanes recover the ~+30% interpreter tax by spending cores. **The disqualifier is a serial-island ceiling at/near 680K**, or GC pressure from per-boundary boxing at rate. Measured, not assumed. If 680K must flow over a *single* connection, the single decode island is the number to prove.

**Graph-design rules (minimize per-element cost; rules 2–3 AMENDED by G0 measurement 2026-07-03 — see `task0-results.md`):** (1) keep framing+encode (outbound) and framing+decode (inbound) in single fused islands — no interior `.Async()` anywhere on the hot path; (2) feed outbound from the **existing `ChannelSource.FromReader`** (verified drain-many hot path: sync `TryRead` per pull, one coalesced wakeup on empty→non-empty; measured 67–74ns/msg, 1B/msg) — **`Source.Queue` is DISQUALIFIED by measurement**, not merely dispreferred: 1,148–1,229ns + 384B *per offer* (12–15×), which alone caps outbound below the DotNetty baseline; (3) **inbound lane fan-out is HUB-based — REVISED 2026-07-04** (supersedes the G0 "actor lanes pending #8314" amendment): the verified JVM Artery topology is `MergeHub.source → inboundFlow (framing/decode) → FixedSizePartitionHub(partitioner, lanes, buffer) → separately-materialized per-lane sinks` (Pekko `ArteryTcpTransport.scala:409–446`; the partitioner hashes destination+originUid, `ArteryTransport.scala:471`) — **no `Partition`, no `.Async()` on the message path**. G0's premise that `Partition + .Async()` was "the canonical Pekko inbound lane topology" was wrong; its measurement stands as a disqualification of that shape (`ActorOutputBoundary.OnNext` = one actor message + one `OnNext` alloc **per element**, ≈520ns + 230B/msg, deeper boundary buffers provably don't help), but the shape was never Artery's. Hubs sidestep the per-element boundary entirely: elements cross via a shared bounded buffer with amortized doorbell wakeups (verified in Akka.NET `Hub.cs` — producer `Offer` + `Wakeup` only when the consumer is parked; stock `MergeHub`/`PartitionHub` with the partitioner API already exist). The JVM wrote an Artery-internal `FixedSizePartitionHub` because stock `PartitionHub` was too heavy for the hot path — expect the same possibility here. Preliminary 4-way lane baseline (#8314 harness, i9-9900K, ~500ns/element representative work, warm): fused single island ≈2.0M/s flat; `Partition+.Async()` 1.07/1.35/1.26M at 1/4/8 lanes (below single-core inline, negative 4→8 scaling — the #8314 pathology reproduced with representative work); stock `PartitionHub` 0.70/2.04/2.59M (scales, ≈2× PartitionAsync at 8 lanes, producer-bound on the single feed island); actor `Tell` 2.05/6.64/8.21M (the ceiling, but fire-and-forget — no backpressure, not a drop-in). **G5-entry gate: re-baseline hub vs bounded actor-Tell fan-out on the Artery frame corpus + real decode island (9900X dev box, N≥3, naked)** to decide stock `PartitionHub` vs porting a fixed-size hub vs (fallback) actor lanes with explicit mailbox bounding. **#8314 (boundary element-batching) is a worthwhile general-purpose streams optimization but is DECOUPLED from Artery** — lanes do not wait on it, and it is no longer sequenced against G5; (4) keep the serial decode island light (recipient-hash only; heavy deserialize in the lanes — measured island ceiling ≈3.1M msgs/s with deserialize off-island); (5) coalesce `Tcp.Write`s; (6) pool framing buffers; (7) keep OTEL/tracing listeners off the hot path (the interpreter's per-push `Activity` check is free only when no listener is attached).

### 3. Framing (verified)
`TcpFraming`: connection header = `AKKA` magic + 1-byte stream ID; frame header = 4-byte little-endian length. Simple, proven, cleanly separates control/ordinary/large.

### 4. Artery envelope separate from `SerializerV2`
`SerializerV2` serializes payloads (`IBufferWriter<byte>` / `ReadOnlySequence<byte>`). The Artery envelope owns remoting metadata: version, flags, origin UID, serializer id, manifest, sender, recipient, control/system markers, payload boundaries. They evolve separately. **The envelope header *encoding* is serialization-shape-dependent and will differ from Pekko** (V2 non-CLR manifests, buffer-first) — the *semantics* transfer; the byte layout does not. Do not transliterate the header.

**V2 dependency status (verified against `dev`).** `SerializerV2` + the MessagePack sourcegen are already committed (PRs #8222, #8230) — the OpenSpec checkboxes lag the code. The four API-shape decisions the envelope consumes are **settled and exercised end-to-end**: buffer shape (`IBufferWriter<byte>` write / `ReadOnlySequence<byte>` read), bytes-written result, native non-CLR manifests, and exact-or-unknown `SizeHint`. The payload-write hook already exists: `internal Serialization.Serialize(object, IBufferWriter<byte>) → {SerializerId, Manifest, BytesWritten}`; `Deserialize(ReadOnlySequence<byte>, serializerId, manifest)` structurally enforces decode-metadata-before-payload; a working envelope POC lives in `Akka.Serialization.V2/MessagePackSerializer.cs`. **Envelope *design* can start now.** Three items must close before *locking the wire byte-layout* (not before designing): (a) explicit **sync-vs-async** sign-off (currently sync; async deferred — serializer-v2 task 1.7); (b) messagepack task **6.8** oversized-payload determinism (frame-length accounting); (c) messagepack task **8.7** "record V2 API changes required before Artery" (formal hand-off gate). The classic-remoting / persistence V2 bridge tasks do **not** block Artery (compat, covered by `SerializerV2 : Serializer` inheritance).

### 5. Control stream before lanes
Correctness before throughput. Control stream + reliable system-message delivery land before ordinary lanes; system messages must not be starved by user traffic.

### 6. UID-scoped state
Handshake, quarantine, compression tables, and reliable system-message state are keyed by remote address + UID/incarnation. Stale state after a remote `ActorSystem` restart corrupts actor refs, manifests, and system-message delivery.

### 7. Bounded queues + overflow policy (verified asymmetry)
Outbound queues are bounded. **Overflow is asymmetric by lane:** ordinary overflow → drop to dead-letters (deterministic, no quarantine); control/system overflow → **quarantine**. In .NET: a bounded `Channel` per lane, `TryWrite` → false → apply the policy — never `WriteAsync`-await, which would block a producing actor thread on a slow remote.

### 8. Faithful semantics, idiomatic primitives (standing rule for the whole port)
> **Implement Artery's protocol and invariants faithfully; express every mechanism with the best-fit .NET primitive; validate each substitution against the invariant it replaces, baseline-first.**

Keep faithful: framing/envelope semantics, association + UID + handshake + quarantine, reliable system-message ACK/NACK/resend, lane ordering, bounded-queue + overflow policy, compression-table lifecycle. Re-express idiomatically: the plumbing (Decision 9). Each substitution is a **choice to validate, not a free win** — proven by the 1.6 transport experiments where "idiomatic" swaps (consumer-driven `PipeReader`, lock-free SPSC hand-off) *regressed* against the thing they replaced.

### 9. .NET primitive mapping

| Pekko/JVM mechanism | Purpose | Idiomatic .NET |
|---|---|---|
| `EnvelopeBufferPool` (direct `ByteBuffer`s) | zero-alloc reusable wire buffers | `MemoryPool<byte>` / `ArrayPool<byte>` / the V2 `IBufferWriter`; POH-pinned array only if pinning churn shows in measurement |
| `ManyToOneConcurrentArrayQueue` + `SendQueue` | bounded lock-free MPSC buffer + pull-on-demand stream source w/ cross-thread wakeup | **one** bounded `Channel` (`SingleReader=true`) owned by the Association + the **existing `ChannelSource.FromReader`** (G0-verified drain-many hot path: sync `TryRead` per pull, coalesced wakeup, #7940 completion-race guard; measured 67–74ns/msg, 1B/msg, ~14M msgs/s). **NOT `Source.Queue`** — G0 DISQUALIFIED it by measurement: 1,148–1,229ns + 384B per offer (12–15× slower), below the DotNetty baseline on its own. The Channel outlives each stream run; a stopped run drains it (group 9) |
| direct `ByteBuffer` (off-heap, to skip JVM bounce-copy) | socket-ready buffer | `Memory<byte>` over a pooled managed array (no bounce-copy in .NET); POH/native only if pinning is measured to hurt |
| `ImmutableLongMap` / `LruBoundedCache` (compression tables) | ref/manifest ↔ small-int tables | .NET immutable/LRU equivalents |
| async callbacks / `Future` per offer | hot-path async | `ValueTask` / `IValueTaskSource`; sync `TryWrite` on the offer path |
| runtime serialization | payload codec | `SerializerV2` source-generated MessagePack over `ReadOnlySequence` |

## Envelope wire layout (working draft)

Little-endian throughout. **✓ = verified from Pekko source; ◇ = our design decision / to verify.**

- **Connection preamble** (once per TCP connection) ✓: `AKKA` magic (4B) + stream id (1B: 1=control, 2=ordinary, 3=large).
- **Per frame** ✓: `[ frame length u32 LE ][ envelope ]`; length = header + payload, **back-patched from bytes-written, not predicted** (no `SizeHint` dependency — see below).
- **Envelope fixed header — 32 bytes** (offsets; the 28-byte draft was REVISED at G1, 2026-07-04: an explicit **payload-offset** field was added at offset 28. The draft derived the payload as `frame_length − header_length`, which breaks whenever a literal tail is present; the explicit offset makes the payload slice O(1) and position-independent of the tail. Cost: 4 B/frame; on the warm hot path it is the constant 32.):

```
 off  sz  field
  0   1   version                 (= 1; decoder rejects any other value)
  1   1   flags                   (bit 0 = metadata section present; bits 1–7 reserved-must-be-zero, decoder rejects)
  2   1   actorRef  compression-table version   (= 0 in MVP)
  3   1   manifest  compression-table version   (= 0 in MVP)
  4   8   origin UID              int64 LE
 12   4   serializer id           int32 LE
 16   4   sender    ref  TAG      u32 LE
 20   4   recipient ref  TAG      u32 LE
 24   4   manifest       TAG      u32 LE
 28   4   payload offset          u32 LE  (== 32 when no metadata section and no literals)
 32  ..   [metadata section iff flags.0: u32 LE length + bytes][literals]*
 payloadOffset .. frame end       payload
```

- **32-bit TAG** (sender / recipient / manifest) ✓ masks, CLOSED at G1: tag == `0x00000000` → **ABSENT** (no-sender / no-recipient / empty manifest — unambiguous because a literal offset is always ≥ 32); top byte `0xFF000000` != 0 → **COMPRESSED**, encoder writes `0xFF000000 | index`, low 16 bits `0x0000FFFF` = table index; else → **LITERAL**, tag value = absolute byte offset of the literal from envelope offset 0 (≥ 32, < `0x00FFFFFF`).
- **Literal encoding** (CLOSED at G1): u16 LE byte length + UTF-8 bytes; encode rejects a path/manifest over 64 KB.
- **Variable / optional tail** @32 (CLOSED at G1): optional metadata container (present iff flags bit 0; u32 LE length + bytes; MVP never writes one, the decoder skips it), then the length-prefixed literals for any LITERAL tag. Tags carry absolute offsets, so literal placement is not load-bearing; the encoder's convention is sender, recipient, manifest. All literals sit in `[32, payloadOffset)`.
- **Payload**: V2-serialized bytes (msgpack where the type uses the generator); slice = `[payloadOffset, frame end)` — explicit, O(1), independent of the tail. **Single-pass encode is possible because `SerializerV2.Manifest(object)` is available UPFRONT** (verified: abstract on `SerializerV2`): look up serializer → id + manifest known → write header + literals → `Serialize(obj, IBufferWriter)` streams the payload directly into the frame buffer → back-patch the frame length only.
- **Hot path** (compression warm): `[ len ][ 32B fixed hdr, all tags compressed, payloadOffset=32 ][ payload N ]` = 36 + N bytes, zero tail, every metadata field an O(1) offset read.
- **Manifest = V2 non-CLR token** — the manifest TAG behaves exactly like the ref tags (compressed index or literal string), no CLR-type coupling. This is the one intended divergence from Pekko's encoding.

**Decode order (structural, not an optimization).** The header is parsed *before* any payload deserialization, because it carries the recipient (→ which lane) and the serializer-id + manifest (→ how to deserialize). Flow: `TcpFraming → header parse + ref/manifest decompression on the SERIAL decode island → partition to lane by recipient hash → payload deserialization on the lane (parallel)`. The header parse is on the serial critical path, so it must stay O(1)/sub-microsecond — which is exactly why it is a fixed-offset binary header, and why keeping it cheap protects the serial-island ceiling (Decision 2).

**Sub-decisions CLOSED at G1 (2026-07-04):** version = 1 (reject others); flags bit 0 = metadata present, bits 1–7 reserved-must-be-zero (reject — silently tolerating an unknown semantic flag would misparse; layout changes bump the version); ABSENT = tag `0x0`; literal = u16 LE length + UTF-8 at an absolute offset; metadata container = u32 LE length + bytes at offset 32; payload boundary = explicit payload-offset header field (see layout note). The byte layout deliberately diverges from Pekko's `EnvelopeBuffer` (payload-offset field, V2 non-CLR manifests) per Decision 4 — semantics transfer, bytes do not.

## Handshake + association/UID (gate G2)

Verified against Pekko `Handshake.scala` / `Association.scala` / `ArteryTransport.scala` + Akka.NET classic `AkkaProtocolTransport.cs` / `RemoteActorRefProvider.cs`.

**`ProtocolStateActor` has NO Artery analogue — the FSM is replaced by stream stages.** Classic's per-connection handshake FSM (`AkkaProtocolTransport.ProtocolStateActor`, Closed→WaitHandshake→Open, `HandshakeInfo{Origin, Uid:int}`) is not used by Artery (it stays for classic remoting). Artery does the handshake as **`OutboundHandshake` / `InboundHandshake` GraphStages** over the control stream, with state in a lock-free `AssociationState` object.

**Handshake protocol:** `HandshakeReq(from: UniqueAddress, to: Address)` + `HandshakeRsp(from: UniqueAddress)` over the **control stream** (streamId 1); `UniqueAddress = (Address, uid — 64-bit as of #8317)`; both sides exchange full address + UID.

**G2 staging (2026-07-04):** the control stream itself lands at G3 (Decision 5; task 6.3 moves handshake routing there). At G2 the handshake stages ride the single **ordinary** connection — the stages are stream-position-agnostic, so relocating them onto the control stream at G3 is a wiring change, not a redesign. **Control/handshake message encoding (pinned at G2): V2 source-generated MessagePack types** — `HandshakeReq`/`HandshakeRsp` (and the G3 control messages) are internal V2 msgpack-serialized types with literal manifests, dogfooding the sourcegen on the hottest internal path; they must never depend on compression state (they are what bootstraps it). Fallback if the generator cannot target Akka.Remote cleanly: a hand-written `MessagePackSerializer<T>` subclass (still V2, still msgpack) with a tracked follow-up to move onto the generator.
- **OutboundHandshake stage** — Start → ReqInProgress → Completed. On the first user element it injects `HandshakeReq` and **holds the element (`pendingMessage`) without pulling further** — user traffic queues behind the stage while the handshake runs. Retry timers (`handshake-retry-interval` / `inject-handshake-interval` = 1s); `handshake-timeout` = 20s → `HandshakeTimeoutException` stops the outbound stream, which drops what it held and queued (group 9). On completion it emits the pending element, then passes through transparently.
- **InboundHandshake stage** — validates `to == localAddress`, `completeHandshake(from)` registers the peer UID, replies `HandshakeRsp` over control; drops envelopes from unknown origin (`isKnownOrigin`).

**Association state machine:** `AssociationRegistry` keyed by remote **Address** (one Association per address, CAS-materialized) + an `association(uid)` reverse lookup (None until handshake completes). Per-association `AssociationState` (volatile, CAS-swapped) with `uniqueRemoteAddress`: **Associating** (UID unknown — gates OutboundHandshake) → **Associated** (`completeHandshake` sets it) → **Quarantined**. A **different** incoming UID (remote restart) → `newIncarnation` + atomic swap + clear outbound compression (UID-change → reset); the old UID is not auto-quarantined.

**Quarantine (UID-scoped):** acts only if the uid matches the current `uniqueRemoteAddress().uid`; any other uid is only recorded (AMENDED by group 9 rule 11: a stale uid stays cut off, a uid that has not handshaked yet is quarantined once it does); swaps `newQuarantined`, emits `QuarantinedEvent`, clears compression, and sends `ArteryQuarantined`. The reliable-delivery owner (or stopped-stream restart cleanup) observes quarantine in atomic association state and resets its buffer/sequence once for that incarnation before replay, independently of queued control frames. Staged reliable replay is discarded while pass-through controls remain; queued raw system messages cannot repopulate delivery state for the quarantined UID. The final pre-encode gate also filters reliable envelopes already held downstream when the current UID is quarantined. No transport thread mutates the reliable buffer, and no queued clear is tagged from a later incarnation snapshot. `ClearSystemMessageDelivery` remains a supported local-only command. Only `ActorSelectionMessage` pierces ordinary send gating; control frames use the separate control path. The pierce is not uid-checked and may reach the quarantined incarnation itself, which processes it; the inbound quarantine check drops the reply, so the exchange is one-directional. This is deliberate: the sender cannot learn that the peer restarted without sending to it, and the not-restarted case is the price of that discovery. Classic remoting differs -- it refuses the quarantined uid at handshake (`HopelessAssociation` via `refuseUid`), so a pierce there can only ever reach a new incarnation. A **new incarnation re-associates** (keyed by Address; a new UID installs a fresh non-quarantined incarnation while the old UID stays quarantined). Prune after `remove-quarantined-association-after` = 1h. **Implementation gap:** the config key is not parsed and no pruning exists yet -- `QuarantinedUids` accumulates per association for the life of the process (classic bounds the same state with `prune-quarantine-marker-after = 5 d`, documented there as leak GC, not re-admission).

**Provider integration:** the `RemoteTransport` seam already exists — `RemoteActorRef.Tell → Remote.Send`; the provider creates refs via `new RemoteActorRef(Transport,…)`; `DefaultAddress` / `LocalAddressForRemote` / `Quarantine` all delegate to the transport. So `ArteryRemoting : RemoteTransport` implements **9 abstract members** (two `ManagementCommand` overloads — the design draft said 8) and needs **no change** to `RemoteActorRef` or the ref-creation path. **The one wiring change:** `RemoteActorRefProvider.CreateInternals()` hard-codes `new Remoting(…)` — add a config switch (`akka.remote.artery.enabled = on` → `ArteryRemoting`, else classic) by making it read `RemoteSettings` or overriding in a subclass. **Two nodes must run the same transport** (wire + scheme differ: classic `akka.tcp://`, Artery `akka://`) — homogeneous cluster; fail fast on a mixed config.

**Reuse:** the `RemoteTransport`/`RemoteActorRef` seam (no change), `QuarantinedEvent` + lifecycle events (Cluster already consumes them), `AddressUidExtension` (but see UID width), Akka.Streams `GraphStage`. **Build new:** `AssociationState` (immutable + `Interlocked.CompareExchange`), `Association`, Address-keyed `AssociationRegistry` + uid reverse index, `InboundContext`, the two handshake stages, `HandshakeReq/Rsp` proto + framing.

### UID width — DECIDED: widen Akka.NET to 64-bit UID (v1.6-wide)

Akka.NET's classic UID is a 32-bit `int` (`AddressUidExtension.Uid` → `int`; `Cluster.SelfUniqueAddress` is built from it; `MiscMessageSerializer` even has a `// TODO: change to uint32`). Pekko/Artery's UID is a 64-bit `long`.

**DECISION (maintainer, v1.6): widen Akka.NET's UID to 64-bit** — make it the v1.6 baseline, not an Artery-only concern. Rationale: adopting Artery already requires a full-cluster restart (homogeneous transport; no classic↔Artery interop), so the breaking UID change rides that same downtime; it matches Pekko's wire; and the widening is independently wanted (the `MiscMessageSerializer` TODO).

**This is a v1.6 FOUNDATION change, bigger than Artery — and a prerequisite for it.** It touches `AddressUidExtension`, `Cluster.SelfUniqueAddress`, gossip, `RemoteWatcher`, the quarantine API (`RemoteTransport.Quarantine(Address, int? uid)` → add a `long`-uid overload, extend-only), and the affected serializers / wire formats. It needs its own scoping (task #39), likely **its own OpenSpec change/milestone sequenced before Artery**, plus a `BREAKING_CHANGES_V1.6.md` entry.

**Scoping outcome (#39, verified):**
- **Scope:** only the **address/system UID** is in scope. The ActorPath incarnation uid (`#12345`) is **already `long`** — leave it (`ActorPath.Uid`, `Failed.Uid`, `SystemMessageFormats.proto` all 64-bit already).
- **Wire is far cheaper than feared:** only `ClusterMessages.proto`'s `UniqueAddress.uid` (`uint32`) must widen to `uint64`. The handshake (`WireFormats.proto fixed64`), RemoteWatcher heartbeat (`ContainerFormats.proto uint64`) and DistributedData (`ReplicatorMessages.proto int64`) are **already 64-bit on the wire** and only narrow in C#.
- **Rolling upgrade is safe:** `uint32 → uint64` is the same protobuf varint wire type, so widening is binary-compatible for values ≤ `uint32.MaxValue`. Widen the **type** everywhere now but keep generated values in int-range (default `ThreadLocalRandom.Next()`); flip to true 64-bit generation (custom RNG — `Random.NextInt64` is net6+ only, absent on netstandard2.0/net48) behind a config switch **only** after the whole cluster + all remote peers are on v1.6. Full-cluster restart is required only to enable >32-bit generation, not to adopt the wider type.
- **The real cost is the public API surface** (10 approved members: `UniqueAddress`, `AddressUid`, `AddressUidExtension.Uid`, `QuarantinedEvent`, `RemoteWatcher.HeartbeatRsp`/`AddressUid`, and all `Quarantine(Address, int? uid)` members) + the internal `int→long` sweep (`Endpoint*.cs`, `EndpointManager.cs`, `EndpointRegistry.cs`, `AkkaProtocolTransport.cs`, `RemoteWatcher.cs`).
- **→ Its own OpenSpec change `widen-system-uid-to-64bit`, sequenced FIRST** (before Artery, coordinated with `serializer-v2`'s schema).
- **One sub-decision:** *extend-only* (add `long` members + `[Obsolete]` the `int` ones — awkward for the un-overloadable `Uid` fields/props) vs a *clean hard re-type* (defensible since v1.6 is already a breaking cycle).

**G2 correctness suite:** happy-path associate (UID both ways; `association(uid)` None→Some); traffic-stall buffering (pre-completion messages delivered in order, zero drops); timeout + retry cadence; incarnation change (new UID resets association, ordering preserved); quarantine (+ new-UID re-associate, stale-UID ignored, pruning); InboundHandshake guards (wrong `to`, unknown origin); **Cluster integration — `SelfUniqueAddress` UID == observed handshake UID (the test that pins the int/long decision)**; config switch + coexistence (mixed-transport fails fast).

## Association outbound-stream lifecycle (group 9, REVISED 2026-12-24 to follow Pekko)

The first group 9 design kept every queue across stream restarts and restarted streams eagerly
while work was queued. It rested on the misreading of `SendQueue` corrected above, and it left
work stranded: a send to a peer that never answered was retried for ever, and a cluster member
removed before any handshake left a survivor reconnecting for ever (#9297, also #8857, #9118,
#9266). The lifecycle now follows Pekko `main` (`585dc77`). References: A = `Association.scala`,
T = `tcp/ArteryTcpTransport.scala`, H = `Handshake.scala`, SMD = `SystemMessageDelivery.scala`,
SQ = `SendQueue.scala`.

**Rules.**

1. **Retry inside a running stream (T:168-305).** Each outbound stream (control, ordinary with
   all its lanes, large) runs its TCP connection inside a `RestartFlow` with backoff from
   `outbound-restart-backoff` to five times that. The queue and every stage upstream of the
   connection survive these retries; what is lost is listed under "In flight at a stop" below.
   The connection is opened again at once, not when the next element arrives as in Pekko
   (T:234-238, `lazyFlow`): a handshaked peer that died with nothing to send costs each stream
   three reconnects over about 12 s before it goes quiet. Budget per stream run:
   - ordinary and large: no limit while the peer's uid is unknown (`handshake-timeout` ends the
     run), then 3 restarts; the count resets once a connection has stayed up for
     `outbound-restart-backoff` (T:170-205).
   - control: no limit while a system message waits anywhere in the control queue (counted when
     queued and uncounted when the stream's source or a drain reads it, off the ordinary send
     path; one lost in flight after it was read no longer counts) or for its acknowledgement, for at most
     `give-up-system-message-after` without an established connection
     (a queued message the delivery stage never pulled has no give-up timer of its own). Otherwise
     the same budget as the message streams. Heartbeats, handshake
     requests, `Ack`/`Nack` and quarantine notices never extend it. This is the rule that keeps
     the 5 s control heartbeat from reconnecting to a departed peer for ever (#8857); Pekko has no
     limit for control at all (T:283-291).
   - when the budget runs out the run stops (Pekko: `PostHandshakeRestartsExhausted`, T:269-303).
   - a connect that has not completed within `advanced.tcp.connection-timeout` (5 s) fails and
     counts like a refused one, as in Pekko (T, the `connectTimeout` of `outgoingConnection`).
     Artery enforces it over the whole connect, whatever the TCP layer retries; a connect that
     completes after the deadline is closed and does not count as the run's connection. With TLS
     the connect completes only after the TLS handshake, so the deadline is `connection-timeout`
     plus the TLS handshake timeout; Pekko's covers the TCP connect alone. One attempt therefore
     costs at most the backoff plus that deadline on any platform. A deadline that passes just as
     the connect completes may let a few frames into the connection before it closes: frames
     handed to a connection that then failed, as in the list of losses at a stop.
2. **A stopped run drains (SQ:154-189, H:127-138, SMD:131).** Whatever stops a run (handshake
   timeout, budget used up, quarantine, cluster removal, transport shutdown), the elements it
   holds and its queue end up published as `Dropped` on the event stream, never kept, except
   what is "in flight at a stop" below and rule 12's system messages:
   - the element the handshake stage holds, the envelopes the batch encoder holds, and a
     non-system control element (a remote deployment request, say) waiting in the delivery stage;
   - unacknowledged system messages. If there were any and the peer's uid is known, that uid is
     quarantined (SMD:128-134), unless the uid was closed by the cluster or the transport is
     shutting down. Queued system messages that never got a number quarantine the same way
     (A:1061-1118).
   - the queue itself.
3. **Only a send restarts a stream (A:1369-1395).** Nothing restarts eagerly. After the drain the
   run's gate is reset and the queue checked once more: a send that raced the stop is either
   drained or starts the next run. A stream that fails to start drains its queue, resets the gate
   and drains once more, so nothing waits for a later send (Pekko leaves it waiting); so does a
   start refused because the transport is shutting down. Housekeeping alone never restarts
   control: the quarantine notice a stop handler sends after a lost system message is drained
   with it. A reply this side owes a live peer (`HandshakeRsp` to its liveness request, a
   heartbeat reply, an `Ack`) is a send and starts control, as in Pekko, so a live peer that keeps
   talking to us keeps prompting reconnects after a stop; a silent or departed peer prompts none.
   The stop handler runs on the thread pool, never on the task scheduler of the actor
   whose send started the run. The send path stays as it is (enqueue, then one volatile read of
   the gate).
4. **The control stream carries the handshake for all three streams.** When it stops for any
   reason but shutdown or a handshake timeout, the ordinary and large runs that were running when
   its connection side ended stop with it; a run a later send started is left alone. After a handshake timeout no peer answered, and a message run started since has its
   own timeout and may be talking to a system that has just started. Pekko gets the
   same outcome by quarantining the peer when control fails (A:1470-1480).
5. **Sequence numbers.** The next system-message number stays on the association across runs to
   the same incarnation, so the receiver's acker, which keeps its expectation per sender uid,
   accepts the next message. A new incarnation starts again at 1, and the delivery stage publishes
   what it held for the old one as `Dropped`, as Pekko's `clear()` drops it (SMD:302-316).
6. **A new incarnation stops the message streams.** Each ordinary and large run records the uid
   its handshake completed against. When a handshake installs a different uid, every run that
   holds another uid stops, so what it queued for the old incarnation is published as `Dropped`
   instead of reaching the new one. This holds whatever reset the association-wide "answered"
   flag first (a control reconnect, another run's stop). A run records its uid, then checks the
   current one, so a new uid that arrives meanwhile cannot miss it. A run still waiting for its
   answer has sent nothing; it goes on to the new one.
7. **Restart after a handshake (H:181-185).** A run that starts with the peer's uid already known
   (for the message streams: answered one of our requests, #8496) completes its handshake at
   once, but still sends one `HandshakeReq` first, as Pekko does. Every stop also forgets that the
   peer answered, so the next message-stream run waits for a fresh answer before it sends: a peer
   that came back under a new uid never receives frames it cannot place. This costs one round
   trip after a stop and replaces the forced re-handshake (`ForceReqOnStart`, `HandshakeGeneration`).
8. **Quarantine stops the streams (A:880-906; deviations 9 and 10 below).** Once nothing has
   arrived from a quarantined uid for the larger of `stop-quarantined-after-idle` (3 s, new key)
   and three `control-heartbeat-interval`s (15 s at the defaults), every stream of the association
   stops. The timer counts the peer's idle time: any message FROM the quarantined uid pushes it
   back, heartbeats, handshake requests and its answers to this side's heartbeats included.
   Traffic from an older uid of the same address does not count while another uid is current.
   Nothing this side sends does, housekeeping or not: our notices, handshake replies, transport
   heartbeats and selections leave the timer alone, so a peer that is gone, and answers nothing,
   never keeps this side alive (#9297). A send toward the quarantined uid, or a uid quarantined
   before its handshake handshaking, arms the timer, so a run that traffic started again stops
   again. Only that quarantined path pays: it records the time, and the timer, when it fires
   early, schedules itself for the rest. It reads the idle time again just before it stops the
   streams, so traffic that arrived meanwhile is not cut off.
   The floor of three heartbeat intervals keeps a live peer on one connection. A live peer whose
   control stream is idle sends a heartbeat within two intervals, or answers one of ours; with a
   shorter wait, the stop would fire between two of its heartbeats and the next would open a new
   connection, every few seconds for as long as the peer lives.
   The quarantine check answers a heartbeat from the quarantined uid with a notice at most once a
   second (#9010, built by #9011); any other message from it always draws a notice, with no rate
   limit, as before this change. The notice may start a stopped control stream, as may the reply
   to the peer's handshake request: a node cut off for longer than the streams live sends only
   heartbeats when it returns, and learns it was quarantined only from that notice, which it
   needs to down itself (`down-self-when-quarantined-by-member`). A notice from the peer never
   draws one. A live quarantined peer that keeps sending or answering holds one control
   connection for as long as it lives, as before this change. Once it goes quiet (it downed
   itself, died, or was cut off again) the streams stop after the wait above, and nothing runs
   until it talks again.
   When the timer fires it stops the streams only if the current uid is quarantined.
9. **Cluster removal ends the same way (#9277, #9297).** `ClusterRemoteWatcher` still closes a
   gracefully removed member's uid `quarantine-removed-node-after` the removal. The close now
   stops every stream and drains every queue when the uid is the current one **or no uid is known
   yet** (the survivor never completed a handshake). It records the uid as closed, so a late
   handshake from it is refused. This is Pekko's harmless quarantine
   (`ClusterRemoteWatcher.scala:143-152`) without the `QuarantinedEvent`; a downed member is
   still quarantined.
10. **System messages wait for a fresh answer after a reconnect.** When the control stream's
    connection is opened again inside a run, it may reach a new incarnation at the same address.
    The association forgets that the peer answered, and the delivery stage keeps its system
    messages in the buffer, sends a `HandshakeReq` instead, and resends the buffer only once the
    peer answers. If the answer carries a new uid, rule 5 drops the buffer first. Without this, a
    new incarnation that has learnt our uid acknowledges a number meant for the old one, and then
    drops the first real system message to it as a duplicate. Pekko has this gap; Akka.NET's old
    forced re-handshake did not. One element the lost connection never took waits in the restart
    stage and goes out first on the new connection; if it is a system message (the control
    stream notes whether the last element it passed was one), the new connection drops it and the
    delivery buffer sends it again after the answer, so it is neither lost nor sent early. Heartbeats, handshake replies and `Ack`/`Nack` are not held, so
    two systems that dial each other cannot wait on each other.
11. **A quarantine before the handshake is remembered.** Quarantining a uid that is not the
    current peer records it. If that uid later completes a handshake, it is quarantined from the
    start: its answer never counts as answered, so the message streams release nothing to it; no
    delivery window opens; the inbound check tells it so; and the quarantined stop is armed at the
    handshake, so its streams stop once it has been quiet for the wait of rule 8. Pekko ignores such a request, and resends to that peer can then
    run until `give-up-system-message-after`.

12. **System messages to an address that never answered wait for it.** When control stops on a
    handshake timeout and no uid is known, no peer has seen its system messages. They stay in the
    delivery buffer (queued ones are numbered into it), with no stream and no timer, and go out
    when a handshake with the address next completes: any send, or the peer dialling us, starts
    control. A later death of a watched actor there then still produces `Terminated`, which the
    cluster's remote watcher would not otherwise repair: it re-watches only nodes it heartbeats,
    and it does not heartbeat members. Their `give-up-system-message-after` counts from the moment
    the first uid is known, not from when they started to wait, so a peer that answers late is
    not quarantined for the wait. They are published as `Dropped` when the cluster closes a uid,
    on any quarantine of the address (with or without a uid: the remote watcher gives up on an
    address that never answered with a uid-less quarantine), and on transport shutdown, whatever
    uid a handshake that completed just before the stop installed. The drop by a uid-less
    quarantine also covers a control run alive at that moment; once done, later system messages
    may wait again. At most `system-message-buffer-size` wait; more are dropped. Pekko drops
    them, and the base kept them in a stream that retried for ever.

**Deviations from Pekko's mechanism.** The complete list of deliberate differences:

1. Control has a restart budget (rule 1).
2. No `withRestartOn`, and a clean close counts (rule 1).
3. The actor system is never terminated (rule 1).
4. Eager reconnects (rule 1).
5. Drain, not queue replacement (rule 2).
6. The stop signal waits for the stages (rule 2).
7. A failed start drains the queue (rule 3).
8. Control does not quarantine on failure (rule 4).
9. A heartbeat's notice may start control (rule 8).
10. The quarantined stop counts what arrives from the peer (rule 8).
11. A fresh answer after a reconnect (rule 10).
12. A remembered early quarantine (rule 11).
13. System messages wait for an address that never answered (rule 12).
14. Not built: `stop-idle-outbound-after`, `quarantine-idle-outbound-after` and `remove-quarantined-association-after` (rules 1 and 8).

Notes on each:

1. Pekko has no limit for control at all (T:283-291). Here control's run is unlimited only while
   a system message waits, for at most `give-up-system-message-after`; otherwise it has the
   message streams' budget, so the 5 s heartbeat does not reconnect to a departed peer for ever
   (#8857).
2. Akka.NET's `RestartSettings` has no `withRestartOn`, and its inbound side closes the outbound
   read side at once. The connection wrapper therefore ignores the read side's end, treats every
   end of the write side (failure or clean close) as a restart, and enforces the budget in the
   flow factory, which fails the run when the budget is used up.
3. Pekko terminates the actor system after more than `outbound-max-restarts` failures in
   `outbound-restart-timeout` (A:1496-1513). Here the handshake timeout and the in-stream budget
   bound every run; there is no restart counter.
4. The connection is opened again at once, not when the next element arrives (T:234-238). A lazy
   connection is a larger change; the cost is three reconnects per stream after a handshaked peer
   dies idle, logged as one WARNING per outage.
5. Pekko swaps in new lazy queues and has producers drain a retired queue (SQ:77-104, 174-189). A
   .NET `Channel` allows a concurrent `TryRead`, so the channel stays and the run's stop handler
   drains it, resets the gate and checks again. No per-send `retired` check is needed.
6. A run counts as stopped once the head of each chain, its handshake stage, its delivery stage
   (control) and its write side have all stopped. The write side can finish before upstream
   `postStop` runs (A:1132-1136); draining or starting the next run before then would race the
   old stages. A stop of the run takes effect at the head of each chain, the stage that reads the
   queue (`OutboundQueueSource`): it stops reading and fails with the run's reason, so the failure
   flows down and each stage gets the element in transit to it before the failure. Pekko gets the
   same with a kill switch at the head (Association.scala:1124, 1209, 1237, 1322); here the head
   does it itself, so no stage is added to every message. With several lanes the merge tail ends
   once every lane has ended, so it cannot cancel a lane from below while the stop flows down.
7. Pekko leaves the work of a stream that failed to start waiting for a later send. Here the
   queue is drained, the gate reset and the queue drained once more.
8. Pekko quarantines the peer when control fails (A:1470-1480). Here a control run with an
   unacknowledged system message keeps retrying until `give-up-system-message-after`, which
   quarantines, and a control stop stops the message streams instead. The delivery stage lives
   across connection retries, so its give-up timer fires even when connections fail faster than
   `system-message-resend-interval`.
9. Pekko sends no notice for a heartbeat from a quarantined uid, to avoid starting an outbound
   stream for it (`InboundQuarantineCheck.scala:63-64`). Here a heartbeat draws a notice at most
   once a second, and the notice starts control if it has stopped: a node back from a long cut
   sends only heartbeats, and must still learn that it was quarantined (#9010).
10. Pekko re-arms `stop-quarantined-after-idle` on every send and control message to the
    quarantined association (`Association.scala:560-566, 886-892`). Here the stop counts what
    arrives from the peer, answers to our heartbeats included, and our sends only arm it; the
    wait is never less than three heartbeat intervals. A gone peer answers nothing, so this
    side's own heartbeats and notices cannot keep its streams running (#9297); a live one keeps
    one connection.
11. Pekko has this gap: after a control reconnect inside a run, a new incarnation can acknowledge
    a number meant for the old one. Here the delivery stage waits for a fresh answer first.
12. Pekko ignores a quarantine of a uid that has not handshaked yet, and resends to that peer can
    then run until `give-up-system-message-after`. Here it is remembered and applies at the
    handshake.
13. Pekko drops them when the handshake times out. Here a `Watch`, `Unwatch` or other system
    message sent to an address that has never answered waits in memory, with no connection and
    no timer, and is delivered when the address first answers. Only one stop keeps them: a
    control stream that stops on a handshake timeout while no uid is known. Everything else
    drops them, published as `Dropped`: a cluster close, any quarantine of the address (the
    remote watcher's give-up on a non-cluster address is one), transport shutdown, and give-up.
    At most `system-message-buffer-size` (default 20,000) wait per address. A cluster member that
    is never downed and never answers holds them for ever, with nothing running; down it, or let
    the cluster remove it, to free them.
14. Rule 1's budget already stops idle streams to a dead peer, and rule 8 those to a quarantined
    one; a live idle peer keeps its streams, as before. Association removal touches the cached
    send path, so it is left out: associations are never removed, no removal can race a
    restart, and `QuarantinedUids` still grows for the life of the process.

**Known limit.** After a peer restarts at the same address, the inner retry of a run that is
still going can reconnect to the new incarnation and write ordinary frames queued for the old one
(rule 10 covers system messages). The new system drops envelopes from an origin it does not know
until it learns this side's uid (`InboundHandshakeStage`, Pekko H:362-371). It learns it from a
handshake with this side, and this side learns the new uid from the same exchange, which stops
the run (rule 6). So frames reach the new system only in the time between it learning our uid and
us learning its uid: at most about one network trip. Pekko has the same gap. Closing it needs a
wire change. A run that started after a stop is not exposed (rule 7).

**Known limit.** When a lane fails to start, the gate is reset while the lanes that did start are
still stopping, so an old lane's head can read one message meant for the next run and lose it,
unreported, in the aborted merge hub. Only a failed start does this, in practice at teardown.

**Known limit.** Once a head has completed because its queue completed (only at transport
shutdown), a later stop of the run no longer reaches the stages below it; the transport's kill
switch ends them. Pekko, and a kill switch at the head, behave the same.

**In flight at a stop, not reported.** A stop publishes `Dropped` for everything it can see. These
are not seen, and all of them were lost the same way before this change (`d60937c99`):
- frames handed to a TCP connection that then failed;
- one element the lost connection never took, waiting in the restart stage during backoff (an
  encoded frame, or an encoded batch on the ordinary stream);
- with `outbound-lanes` above 1, encoded batches buffered in the merge hub (up to 16 per lane);
- when something inside the chain ends it (a handshake timeout, the restart budget used up, a
  stage that fails by itself, such as the encoder on a system message it cannot serialize, or the
  transport's kill switch once `flush-wait-on-shutdown` has passed), the stages upstream of that
  point are cancelled, and an element in transit between two of them is lost: at most one per
  stage boundary, and only when the interpreter was paused at its event limit. Past the encoder
  that element is already encoded: on the ordinary stream, a batch of up to 32 messages. On
  control such an element can be a system message that has left the queue but not yet reached
  the delivery buffer.
A stop of the run from outside the chain (quarantine, close, a new incarnation, control stopping
the message streams) starts at the head and loses nothing between the queue and the encoder.
None of these is reachable without changing Akka.Streams' restart stage, merge hub or interpreter.
A system message already in the delivery buffer is reported or resent from there; an ordinary
message, a selection or a remote deployment request among these is lost unreported.

**Quarantine notices.** A notice dropped with a stopped control stream is not sent again. The
peer learns of its quarantine the next time it speaks to this system: the inbound quarantine check
answers with a fresh notice, which starts control again if it has stopped (rule 8). Only heartbeats
are limited to one notice a second; every other message from a quarantined uid draws its own. Re-sending on every stop instead would keep a departed peer's control
stream starting for ever.

**What a user sees.** Ordinary messages are at-most-once across stream stops: a message queued for
a peer that never answers is published as `Dropped` after `handshake-timeout` instead of waiting
for ever; a restarted peer does not receive what was queued for its previous incarnation. A send
after the peer is back is delivered. Logging: one WARNING when the first stream of an
association loses its connection, every further reconnect attempt at DEBUG, one INFO line when a
run gives up after its budget, recovery at INFO, and a WARNING when a handshake times out.

**Group 9 correctness suite.** `ArteryPeerGoneEndStateSpec` (handshake state × how the peer left ×
what was pending: every row ends with nothing queued, held or awaiting acknowledgement, no stream
running and no connection attempts, and a new system at the address is reachable; each pending
message is published as `Dropped` at most once, and exactly once without a handshake; a close
stops the pending stream at once);
`ArteryBacklogStopSpec` (a connected run with a deep backlog behind a stalled receiver, at 1 and 4
lanes: each message delivered or dropped once, apart from what was in flight);
`ArteryRestartOrderSpec` (send order while the handshake retries, and across a lost connection on
one or four lanes and on the large-message stream);
`ArteryOutboundLifecycleSpec` (never-handshaked address with one send, a Watch, sends racing the
stop; a system that starts after the first send; a blip inside the budget keeps the queue; a blip
longer than the budget with an unacknowledged system message is not quarantined; housekeeping
alone does not reconnect; give-up fires while connections fail fast; numbering across a clean
restart and a new incarnation; a restarted peer does not receive the old incarnation's messages,
also when it restarts under running streams; a run started from an actor's async handler; a Watch
left from a lost control connection; a quarantined peer told by a lone heartbeat after the streams
stopped; a live one that only heartbeats keeps one connection at the default ratio of the two
settings, and its streams stop once it dies; a Watch queued behind handshake requests; a
Watch sent before the address first answered, waiting longer than give-up; a handshake answer that
comes too late; a stream that fails to start; a large message to a new incarnation after a
quarantine);
`DownSelfQuarantinedStaleNodeSpec` over Artery (the stale node heals only after the majority's
streams to it stopped, and must down itself). It still passes when a notice cannot start control,
because the reply to the stale node's handshake request starts it; it fails only when neither
can. The heartbeat test in `ArteryOutboundLifecycleSpec` pins the notice path alone;
`NodeLeavingAndExitingAndBeingRemovedSpec` over Artery with a survivor cut off from the leaving
member before any handshake, and a handshake-timeout longer than its waits, so only the close can
end that stream.

## Reliable system-message delivery (gate G3)

Verified against Pekko `SystemMessageDelivery.scala` + Akka.NET `AckedDelivery.cs` / `Endpoint.cs`.

**Protocol decision: port the Artery protocol (new code); plain `long` seqNos (AMENDED 2026-07-05, maintainer-approved — was "reuse `SeqNo`").** Two protocols exist — Akka.NET *classic* (`AckedDelivery`) is a heavyweight selective-NACK + inbound reorder-buffer scheme; Pekko *Artery* is deliberately simpler for the stream model: one strictly-monotonic seqNo per message, single-point `Ack(n)`/`Nack(n)`, **no inbound reorder buffer** (out-of-order is dropped + NACK'd; the *sender* re-sends in order). Sequence numbers are **plain `long`s with total-order comparison**, NOT the classic wrap-safe `SeqNo` struct: (a) seqNos are per-incarnation, reset on restart — wrapping an Int64 within one incarnation is unreachable (~29,000 years at 10M msgs/s); (b) Pekko's own `SystemMessageDelivery` uses a bare `Long`; (c) total ordering is MORE robust to garbage input — TCP-style serial arithmetic classifies half the number space as "behind", so a corrupt huge seqNo could read as a silently-dropped duplicate instead of a gap → Nack → orderly resend. Do **not** bolt the classic reorder buffers onto Artery.

- **Outbound `SystemMessageDelivery` stage (control stream):** per-incarnation seqNo; wrap each msg `SystemMessageEnvelope(msg, seqNo, ackReplyTo)`; bounded `unacknowledged` deque (`system-message-buffer-size` = 20000); resend timer (`system-message-resend-interval`); `Ack(n)` pops seq ≤ n; `Nack(n)` pops prefix + immediate tail resend; **give-up → quarantine** on buffer overflow OR `give-up-system-message-after` timeout (bypasses the restart counter); `ClearSystemMessageDelivery(incarnation)` resets seqNo + empties the buffer.
- **Inbound `SystemMessageAcker` stage (control stream):** per-sender-**UID** expected-seq map; `n == expected` → deliver + `Ack(n)`; `n < expected` → duplicate, drop, re-`Ack(expected-1)`; `n > expected` → gap, drop, `Nack(expected-1)`. No inbound buffering — the sender restores order.
- **Semantics:** at-least-once on the wire (resend) + inbound dedup ⇒ **effectively exactly-once, strictly in-order** to the destination actor. `Ack`/`Nack` are best-effort control-stream replies (loss covered by the resend timer); only the `SystemMessageEnvelope` is reliable.
- **What rides it:** the DeathWatch triple (`Watch`/`Unwatch`/`DeathWatchNotification`) + `Terminate` — correctness-critical (a lost `Watch` → no `Terminated` → broken Cluster failure detection / Singleton / Sharding). **Remote deploy does NOT ride it** — `DaemonMsgCreate` is an ordinary message; only the DeathWatch on the deployed child must be reliable. Don't over-scope the reliable layer to remote deploy.

**Invariants (must preserve):** (1) exactly-once, strictly in-order to the destination; (2) per-incarnation seqNo reset, inbound state keyed by sender UID, new incarnation → expected restarts at 1; (3) **stale-ACK guard (mandatory):** a late `Ack` from a *prior* association (seq > current max) must NEVER quarantine — `isFromCurrentRemote` UID check (= Akka.NET #6414's `CumulativeAck > MaxSeq` fix); (4) give-up (overflow OR timeout) → quarantine, never a silent drop; (5) control lane dedicated + un-starvable, system messages NEVER hashed onto ordinary lanes (hard constraint on the lanes work); (6) Ack/Nack best-effort — correctness rests only on the resend timer + inbound dedup.

**Open decisions:** inbound expected-seq map needs an eviction policy (Pekko has an unbounded-growth `TODO`); wire-format scope (.NET-native vs Pekko-protobuf for future JVM interop — freeze extend-only in `BREAKING_CHANGES_V1.6.md`); default divergence (Pekko give-up 6 h vs classic ~3 m — pick deliberately); give-up vs Cluster failure-detector interplay; graceful-shutdown for in-flight system messages (dead-letter vs quarantine).

**G3 correctness suite:** happy-path; ACK-loss (resend + dedup, no dupes); gap → NACK → in-order restore; reordering (proves no inbound buffer needed); buffer-overflow → quarantine; give-up-timeout → quarantine; new-incarnation + stale-ACK regression (#6414); control-lane non-starvation under ordinary-lane load; DeathWatch end-to-end under loss; idempotent `Clear`; graceful-shutdown.

## Actor-ref / manifest compression (deferred — post-MVP)

Verified against Pekko `compress/*`. **Deferred**, but researched now to confirm the envelope accommodates it and to have the design ready.

**MVP obligation (the only now-work):** the envelope already reserves the two table-version header bytes (actorRef @off 2, manifest @off 3) and the compressed-index-or-literal tag scheme — **verified byte-for-byte compatible with Pekko** (`TagTypeMask 0xFF000000` top byte = compressed, `TagValueMask 0x0000FFFF` low 16 = index). Writing version `0` + all-literal tags is the forward-safe no-compression encoding; **not reserving these would be a guaranteed wire break** when compression lands, so they stay in the MVP header. One derived constraint: keep `maximum-frame-size` **well under 16 MB** so literal offsets stay < `0x00FFFFFF` (the tag discriminator depends on it).

**The scheme (receiver-driven, per-UID, versioned string interning):** the *receiver* observes its heavy-hitter refs/manifests, builds a `value → int` table, and **advertises it to the sender over the CONTROL stream**; the sender then writes a 16-bit index instead of the literal and stamps the table version into the header byte. Decode = bounds-checked array index (O(1), alloc-free). Ownership is inverted — receiver builds (holds `int → ActorRef` resolution), sender encodes. Max 65,536 entries/table (16-bit index; never a real limit).

- **Heavy-hitters:** CountMinSketch (approx frequency) + fixed top-K `TopHeavyHitters` (open-addressing hash + min-heap). **Adaptive sampling** (effectively off < 1000 msg/s, then ~every 64th/128th/256th) keeps it off the per-message hot path — port the sampling, do not count every message.
- **Advertisement protocol:** `ActorRefCompressionAdvertisement` / `ClassManifestCompressionAdvertisement` (+ Acks) over control; receiver builds → advertises (resend ≤3), sender adopts → acks, receiver confirms → promotes (`nextTable → activeTable`, retains ≤3 old tables so in-flight messages on the prior version still decode). Header version byte selects the table (active / ≤3 old / next); **no match → drop the message, do not reset the stream**.
- **UID-scoped lifecycle:** keyed by originUid; remote restart = new UID = fresh table (v0), old dead; `close(originUid)` on quarantine/removal. Outbound compression is disabled for handshake/system traffic (avoids desync across restart).

**.NET mapping:** `DecompressionTable<T>` = `T?[]` + originUid + version, `Get` = bounds-check + index (zero alloc); table-selection = linear scan over a ≤5-entry immutable snapshot; cache the per-association `InboundCompression` on the association to skip a per-message dictionary hit; outbound table = `FrozenDictionary<TKey,int>` (.NET 8) built once on advertisement; port `TopHeavyHitters` + `CountMinSketch` (fixed-size, sampled); funnel advertise/confirm mutations onto the single owning stage via async callback (single-threaded, lock-free).

**Open decisions:** the interning KEY for `IActorRef` — Pekko uses object identity, but we should likely key on the serialized path string (`RemoteActorRef`/`RepointableActorRef` identity is historically thorny in Akka.NET); table-selection structure; sampling thresholds; lifecycle wiring; and mirror Pekko's "don't reserve index 0 / skip temporary (ask) refs".

## Invariants to preserve

- **Outbound queue is Association-owned** (not stream-owned). It survives connection retries inside a running stream; a stopped stream drains it, and only a send starts the next run (group 9).
- **Single reader per lane** (MPSC / `SingleReader`) — preserves per-lane ordering and keeps the queue cheap.
- **Per-recipient lane ordering**: same recipient → same lane (hash by recipient); different recipients parallelize.
- **Quarantine gating at the send-routing layer, per message type**: ordinary dropped; control + `ActorSelection` allowed; the control stream stays alive and drainable while quarantined.
- **Large stream = isolation, not chunking**: separate stream/connection; single frames up to `maximum-large-frame-size`; application-level chunking above that.
- **Overflow asymmetry**: ordinary drops, control quarantines; never block the producing actor.
- **Envelope metadata decoded before payload deserialization.**

## Risks / Trade-offs

- **The serial single-actor islands are the throughput gate — not the lanes** (verified; Decision 2; G0-measured). The inbound decode island ceiling measured ≈3.1M msgs/s on the 9900X dev box (2.2× the local DotNetty peak) — comfortable, but it is still the per-connection bound; keep the island's per-message work fixed-offset and sub-microsecond. The `.Async()` boundary's per-element cost (≈520ns + 230B/msg) disqualifies any graph shape that puts a per-element interior boundary on the hot path — hubs (the canonical lane mechanism, rule 3) don't have one. Remaining lane risks: hub feed-island saturation (stock `PartitionHub` measured producer-bound ≈2.6M/s in the #8314 harness — above the decode-island ceiling, but re-measure with the real corpus), and, if bounded actor lanes end up the fallback, mailbox bounding/backpressure (an actor mailbox does not backpressure the island the way a hub's bounded buffer does).
- **Lane ordering**: wrong partitioning violates actor ordering. Start single-lane; add lane-ordering tests before enabling N lanes.
- **System-message reliability**: ACK/NACK/resend must be correct *before* performance tuning.
- **Remote lifecycle compatibility**: quarantine, DeathWatch, and remote deployment are subtle; keep tests close to classic behavior.
- **Serialization shape churn**: V2/sourcegen differs from Pekko's model; the envelope + compression *encoding* will not dovetail 1:1 — do not transliterate it.
- **Backpressure**: bounded queues expose problems classic remoting hid by buffering unboundedly.

## Implementation milestones & gates

Phased, **correctness-before-throughput**. Each gate is a HARD stop — do not start the next phase until it passes. All benchmarks are naked / baseline-first (per the repo benchmarking discipline: no scripts, read the tool's own output, N≥3 for any decision). These are the *within-change* gates; they sit under the epic-level M4/M5 criteria in `IMPLEMENTATION_ORDER.md`.

- **G0 — Substrate (Task 0). ✅ PASSED 2026-07-03 (maintainer sign-off; `task0-results.md`).** Measured against the re-pinned local baseline (~1.39M msgs/s): decode-island ceiling ≈3.1M (criterion i), lanes recover deserialize 3.6× at 5–8% tax via actor-lane fan-out (criterion ii). Amendments: `ChannelSource.FromReader` mandatory for outbound ingress; interior per-element `.Async()` boundaries disqualified on the hot path (≈520ns+230B/msg); default inbound lanes = 4. *(2026-07-04 correction: the further "actor lanes pending #8314" amendment rested on treating `Partition + .Async()` as the canonical lane shape — it is not; JVM Artery lanes are hubs, which have no per-element boundary. See rule 3; #8314 is decoupled from Artery and no longer sequenced against G5.)*
- **G1 — Framing + envelope round-trip.** `TcpFraming` (connection header, LE length, oversized-frame rejection) + envelope encode/decode (fixed header + tags + literal fallback + payload back-patch) round-trip in-memory and multi-segment. Unit tests green. No async/lifecycle yet.
- **G2 — Basic ordinary messaging.** Two ActorSystems exchange ordinary user messages over Artery TCP (single stream, single lane, no compression); handshake + UID established. Gate: message sent → received → dispatched to the correct actor, with classic remoting unaffected.
- **G3 — Control stream + reliable system messages (CORRECTNESS GATE — before any perf work).** Control stream cannot be starved; system-message ACK/NACK/resend correct under duplicate, gap, and out-of-order; DeathWatch + remote-deploy behave; quarantine is UID-scoped and control-pierce works. Gate: the system-message correctness suite is green. **Do NOT tune throughput before this passes.**
- **G4 — Bounded queues + backpressure.** Bounded per-lane + control queues; overflow policy (ordinary → drop to dead-letters, control → quarantine); slow-receiver tests prove memory cannot grow unbounded.
- **First END-TO-END baseline (MEASURED 2026-07-07, RemotePingPong over Artery.Tcp, 9900X idle box; harness = the new `artery` flag on RemotePingPong, branch `feature/artery-perf`).** ~625K msgs/s peak and **FLAT** — ~615K at 1 client, still ~600–625K at 30 clients — vs DotNetty ~1.51M (which SCALES with clients via EndpointWriter write-batching). This empirically confirms Decision 2's serial-island theory: adding parallel clients does nothing, so the cap is the per-connection SERIAL path (outbound encode + the one-frame-per-`Tcp.Write` syscall), not a shortage of cores. **Implication + RESEQUENCE:** for small messages the lever is **graph-rule 5 (coalesce `Tcp.Write`s) — demand-driven "flush batching"** — NOT G5 lanes (lanes parallelize inbound *deserialize*, which is near-free for tiny messages, so they cannot move this number). So: profile the serial encode/write island and implement rule-5 write-coalescing **BEFORE** G5 lanes. This does NOT contradict Decision 5 ("NOT batching"): one message still = one envelope = one frame (no message aggregation, no wire change); coalescing only packs multiple *already-framed* messages into one socket write *while the socket is backpressured* — latency-free when uncontended, throughput win only when the write side can't keep up. (The `Flow.batch`/`OnNextBatch` #8326 pattern, applied to the write path.)
- **Write-coalescing IMPLEMENTED (2026-07-07) — the rule-5 lever, ported from Pekko's streams TCP stage.** Root cause of the flat 625K, confirmed by CPU profile (no thread saturated; ~2.5 threadpool work-items/msg; the deficit is per-message SCHEDULING, not compute — every Artery/Streams/IO frame is <=0.01% self-time): Akka.NET's `TcpConnectionStage` write side was LOCK-STEP — one `Tcp.Write` per element, no next `Pull` until that write's `WriteAck` round-trip returned (~1.6us/msg ceiling, dead flat 1->30 clients). Pekko's stage keeps pulling WHILE a write is in flight, accumulating into a `writeBuffer`, and flushes the whole accumulation as ONE write on the ack — demand-driven "flush batching", latency-free when uncontended, coalescing only when the write side is backpressured. Ported into `Akka.Streams/Implementation/IO/TcpStages.cs` (a GENERAL Akka.Streams win — every streams-TCP user benefits; byte-capped at 16 KiB like Pekko's `write-buffer-size` default; copies each element into the buffer rather than zero-copy-chaining, because pull-ahead outruns `ArteryEncodeStage`'s pooled-buffer recycling — the poison-pool tests proved it). RESULT: RemotePingPong over Artery.Tcp **~625K -> ~1.8M msgs/s** (2.9x), past DotNetty (~1.51M) and the G6 target (1.39M) — single connection, single lane, no lanes/compression. Does NOT contradict Decision 5 (one message still = one envelope = one frame; wire-transparent). Two supporting fixes the win forced out (both `ArteryRemoting`): (a) the coalesced high-throughput bursts sprang a kernel **silly-window-syndrome** stall (receiver window shrinks below loopback MSS under memory pressure -> sender refuses to send sub-MSS forever; `ss`: rwnd_limited 99.9%, notsent+persist-timer, every app layer idle) — fixed by pinning 1 MiB `SO_RCVBUF`/`SO_SNDBUF` on Artery sockets so the window stays >> MSS; (b) the kill-switch-only shutdown (adopted earlier this branch) leaked stages parked on a never-arriving `WriteAck` (memory dump: ~31 orphaned interpreter actors, zombie ActorSystems) — fixed by REAPING the materializer (`_materializer.Shutdown()`) AFTER the kill switch, safe now that `_isShutdown` + `_materializer.IsShutdown` guard the late-materialization race the reaper-removal originally worried about. KNOWN FOLLOW-UPS (teardown-only, NOT correctness — all rows complete, Artery suite 169/169): a residual ~10s CoordinatedShutdown `actor-system-terminate` timeout per system (may be pre-existing — only surfaced at WARNING level); and a stage-level guard so a coalescing `TcpStreamLogic` fails on its connection's `Terminated` mid-run rather than relying on the shutdown reaper.
- **Zero-copy outbound write path — ATTEMPTED, MEASURED ~10% SLOWER than the copy, being redesigned (2026-07-08).** Followed the coalescing copy (above) with a genuinely zero-copy path: the encoded pooled buffer's ownership rides in an owner-carrying `ReadOnlySequenceSegment<byte>` (`OwnedSequenceSegment`) through `Tcp.Write.Data`, disposed at the pipe-copy point in `TcpConnection` (modernize-akka-io-tcp Decision 8 / ownership-carrying `Tcp.Write`, shipped in #8341; `ArteryEncodeStage` owner-passthrough + `TcpStages` coalescing zero-copy-chaining on `feature/artery-perf`, **NOT pushed**). Correct (Artery poison-pool 169/169). **But a clean 3-way quiet-box macro (RemotePingPong Artery, stock 1→30 sweep, N=3, load ~2.3, reproduced across 2 runs within 1–2%) shows it is a REGRESSION, not a win:** pre-PR1 copy `ef854f4ea` peaks **1.83M**, post-PR1 copy `293c5835d` **1.79M** (PR1 itself ~innocent, −1.9%), zero-copy `b297bc572` **1.61M** — **−10% vs the copy, fully attributable** (B and C differ ONLY by this change). An earlier busy-box A/B that read "flat" was contamination; the lesson is re-run perf on a quiet box (the micro-benchmark-as-you-go discipline).
  - **Alloc is a TRADE, not a pure win** (`[MemoryDiagnoser]` micro-decomposition, load-independent): encode **+56 B/msg** (the `OwnedSequenceSegment` node — a heap object where the old code used a `ReadOnlySequence` struct) vs coalescing **−(payload-scaled)** (removed `ToArray`; treatment flat ~200 B/op regardless of payload, the copy scales 248→472→4312 B at 32/256/4096). Net ≈ **−196 B/msg** at RemotePingPong's ~256 B frame — real but small, frame-size-dependent, and it INVERTS below ~56 B frames.
  - **Root-cause hypothesis (pool-swap experiment running to confirm): cross-thread `ArrayPool<byte>.Shared` churn.** Zero-copy RENTS the buffer on the stream interpreter thread (encode) but RETURNS it on `TcpConnection`'s actor thread (the pipe-copy disposal); `ArrayPool.Shared`'s per-core/thread-local buckets thrash under rent-here/return-there, costing more than the memcpy the change removed. The copy version returned buffers same-thread (the encode 2-gen lag's `OnPull`, on the interpreter) and let the `byte[]` copies GC — cheaper. PR1's `DisposeOwnedSegments` walk is exonerated (micro: ~0.5 ns/segment, ~1 ns/msg amortized, 0 alloc).
  - **The reframe: Decision 8 fixed the disposal SIGNAL but moved the SITE.** The original 2-gen lag returned in the stream, same-thread (right SITE), on a fragile generation count (wrong SIGNAL). Decision 8 fixed the signal (dispose exactly at the pipe copy) but moved the site to the actor thread — introducing the cross-thread cost. The `WriteAck` is ALREADY the exact "bytes in the pipe, safe to reuse" signal AND it lands back on the stream's interpreter thread — so the fix is **keep the site in the stream, drive it off the `WriteAck` signal**.
  - **Proposed fix — `WriteAck`-driven same-thread return (Idea 1):** the coalescing stage collects owners (`DetachOwner`) during append, moves the flushed batch to an `_inFlight` list on flush, and RETURNS them to the pool in its `WriteAck` handler (interpreter thread = rent thread). `TcpConnection` reverts to treating the write's memory as BORROWED (no disposal). Abort/`PostStop` dispose the buffer's + `_inFlight`'s owners. Keeps zero-copy + no memcpy + same-thread return + the exact WriteAck lifetime — the 2-gen lag done right (right site, right signal). Makes Decision-8 connection-side disposal unnecessary FOR THE ARTERY PATH (Decision 8 stays a valid general Akka.IO mechanism for callers wanting connection-side disposal). Alternatives if insufficient: a dedicated cross-thread-friendly Artery buffer pool (MPSC free-list, Pekko `EnvelopeBufferPool`-style, topology-independent); pooling the segment nodes too (toward true zero per-message alloc); or fresh-alloc/no-pool (gives up zero-alloc, keeps no-memcpy — the throughput floor).
  - **RESOLVED (2026-07-08): the fix is a one-line pool swap, `ArrayPool<byte>.Create()`, and Idea 1 is NOT needed.** Confirmed cross-thread `ArrayPool.Shared` as the cause via a pool-swap sweep on the zero-copy build (quiet box): `.Shared` 1.64M vs no-op-fresh-alloc 1.81M vs concurrent-free-list 1.82M — any non-thread-local pool recovers. `ArrayPool<byte>.Create()` (the built-in `ConfigurableArrayPool` — no thread-local layer, per-bucket locked stacks, already bounded + size-classed) macro-sanity peaks **1.82M**, matching the copy (1.79M) and pre-PR1 (1.83M). So the plan: swap `_encodeBufferPool` from `.Shared` to `.Create()` (transport-scoped, Pekko `EnvelopeBufferPool`-shaped) — NO custom pool, NO Idea 1 disposal rework. Zero-copy + `Create()` then beats the copy on BOTH throughput (1.82M ≥ 1.79M) and allocation (−196 B/msg).
  - **The pool was only a ~10% effect; the real single-lane ceiling (~1.8M) is cross-thread COORDINATION, not the pool.** Isolated cross-thread micro (custom two-thread rent/return harness): a single producer→consumer handoff caps ~4M/s on the 9900X **regardless of pool** (same-thread runs 20–100M; cross-thread all cluster 3.5–5M — the handoff, not the pool, is the wall), and `Create()` ranks with the lock-free pools while allocating less. `4M ÷ ~2.5 work-items/msg ≈ 1.8M` — corroborating that the ceiling is per-message coordination (handoffs/doorbells), so **do NOT hand-roll a lock-free pool** (no headroom at this bottleneck). Next frontier past 1.8M: coordination amortization (inbound doorbell/dispatch batching — the #8314 `OnNextBatch` pattern mirrored on the receive path), NOT the pool and NOT lanes. `feature/artery-perf` zero-copy is NOT pushed pending the `Create()` swap + re-validation.
- **G5 — Lanes + ordering.** Enable N ordinary lanes. **Entry:** the hub-vs-bounded-actor-Tell re-baseline on the Artery frame corpus + real decode island (rule 3; 9900X, N≥3, naked) decides the lane mechanism — stock `PartitionHub`, a ported Artery-internal fixed-size hub, or bounded actor lanes. Gate: per-recipient ordering tests green across lanes before N>1 is allowed on by default. **NOTE (2026-07-07): resequenced behind write-coalescing above — the flat 625K baseline shows lanes are the wrong first lever for small-message throughput.**
- **G6 — Performance milestone (headline gate).** RemotePingPong on Artery TCP **> 680K msgs/sec** (naked, N≥3); the Artery envelope codec beats the classic protobuf PDU path on allocation + throughput microbenchmarks; generated MessagePack beats V1-adapter fallback. FAIL → profile the serial islands (Decision 2) before shipping.
- **G7 — Soak + hardening.** Long-running soak (connection churn, restart-with-new-UID, quarantine cycles) with no leaks/hangs; bug-fix pass; API-approval + `dotnet build -warnaserror` clean.

**Deferred to later changes (not MVP gates):** ref/manifest compression (tables + advertisement), large-message-stream tuning, TLS (its own change), QUIC (1.7).
