---
uid: persistent-actors
title: Event Sourcing with Akka.Persistence Actors
---
# Event Sourcing

A persistent actor has to survive restarts without losing state, and it can't afford to save state that turns out to be invalid. Event sourcing handles both by separating the decision from the record:

1. The actor receives a *command* and checks it against its current state. The check can be as small as a field comparison or as large as a call to another service;
2. If the command is valid, the actor describes the outcome as one or more *events* and asks the [journal](xref:storage-plugins) to store them; and
3. Only once the journal confirms the write does the actor apply the events to its state.

On restart the actor replays its stored events through the same state-change code. Events record things that already passed validation, so replaying them can't fail the way a command can. Queries never change state, so they never produce events.

This page covers writing the actor. For the journal, snapshot store and Akka.Hosting setup, see [Akka.Persistence Overview](xref:persistence-architecture).

## Writing a Persistent Actor

Use `ReceivePersistentActor`. It gives you `Command<T>` handlers for normal processing and `Recover<T>` handlers for replay, in the same style as `ReceiveActor`. (`UntypedPersistentActor` is the switch-statement version, with `OnCommand` and `OnRecover` overrides.)

Start with the [messages](xref:designing-messages). Commands, events, and state are separate types:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/EventSourcing/EventSourcingCart.cs?name=es-cart-protocol)]

`CartState.Apply` is the only code that changes state, and both the command side and the recovery side call it. That's what guarantees a recovered actor ends up in the same state as the one that wrote the events.

Here's the actor:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/EventSourcing/EventSourcingCart.cs?name=es-cart-actor)]

A few things worth pointing out here:

1. `PersistenceId` identifies this actor's event stream in the journal. The next section covers how to choose one;
2. The `Recover<T>` handlers run only during recovery. `SnapshotOffer` arrives first if a snapshot exists, then every event after it, then `RecoveryCompleted`;
3. The `Command<T>` handlers validate first and reply with `CommandRejected` without persisting anything when the command is invalid;
4. `Persist(evt, Handle)` sends the event to the journal and returns immediately. `Handle` runs later, after the write is confirmed, and inside it `Sender` is still the sender of the original command, so replying from the callback is safe; and
5. `LastSequenceNr` is the sequence number of the most recent event. Saving a snapshot every 100 events caps how many events a recovery has to replay. See [Snapshots](xref:snapshots).

You can't persist during recovery: `Persist` throws an `InvalidOperationException` while `IsRecovering` is `true`. You can persist from the `RecoveryCompleted` handler onward.

> [!NOTE]
> If your command handlers switch behavior with `Become`, recovery doesn't replay those switches for you. Rebuild the right behavior from the recovered state, for example by calling `Become` from the `RecoveryCompleted` handler. Recovery always uses the `Recover<T>` handlers, and the new behavior takes effect once replay finishes.

## Choosing a PersistenceId

The `PersistenceId` must be the same every time this entity starts and different from every other entity in the same journal. Replay loads events by `PersistenceId`, so:

1. If it changes between incarnations, the actor starts empty and its old history is orphaned in the journal;
2. If two entities share one, each replays the other's events; and
3. If two live copies of the same entity run at once, both write the same sequence numbers and corrupt the stream.

Build it from the entity type and the entity's own ID, as `"cart-" + cartId` does above. In a cluster, run entities under [Cluster.Sharding](xref:cluster-sharding) so that only one copy of each entity is alive at a time.

## Recovery

A persistent actor recovers automatically when it starts and every time it restarts. Commands that arrive during recovery are [stashed](xref:receive-actor-api#stash) and processed after `RecoveryCompleted`, so they never interleave with replayed events.

Three behaviors to know about:

1. The actor always receives `RecoveryCompleted`, even when the journal and snapshot store have nothing for its `PersistenceId`;
2. `Sender` is `DeadLetters` for replayed events. The original sender is long gone. If you need to notify an actor after recovery, store its `ActorPath` in the event; and
3. `IsRecovering` and `IsRecoveryFinished` tell you which phase the actor is in.

Recovery fails if the snapshot, or the next replayed event, doesn't arrive within `recovery-event-timeout` (30 seconds by default, set per journal plugin). The actor gets a `RecoveryTimedOutException` in `OnRecoveryFailure` and stops. A slow or overloaded journal is the usual cause.

### Limiting Concurrent Recoveries

Restart a node that hosts 10,000 persistent actors and every one of them wants to replay its events at the same moment. Akka.Persistence prevents that stampede with recovery permits: an actor has to hold a permit before it loads its snapshot and events, and it returns the permit when recovery completes or fails. Actors without a permit wait, and commands sent to them wait in the internal stash.

`akka.persistence.max-concurrent-recoveries` sets the number of permits, 50 by default. Each journal plugin has its own pool of permits, so actors replaying from one database never queue behind actors replaying from another. To give one journal a different limit, set `max-concurrent-recoveries` inside that plugin's configuration block. With Akka.Hosting, add it next to your journal setup:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/EventSourcing/RecoveryLimitDocSpecs.cs?name=es-recovery-limit-hosting)]

`auditJournal.PluginId` is the plugin's configuration path, such as `akka.persistence.journal.audit`. The entity journal doesn't set a value, so it gets the global 50. The same settings in HOCON:

```hocon
akka.persistence {
  max-concurrent-recoveries = 50
  journal.audit.max-concurrent-recoveries = 10
}
```

Per-plugin limits are available since v1.5.35. Two things to know when you tune them:

1. Waiting for a permit has no timeout. `recovery-event-timeout` only starts once the actor holds a permit, so an actor at the back of a long queue looks slow rather than failed, and callers using `Ask` see timeouts first. The permitter logs `Exceeded max-concurrent-recoveries` at debug level when actors start queuing; and
2. A higher limit trades database load for startup time. If each recovery is slow because the actor replays thousands of events, [snapshots](xref:snapshots) shorten the replay itself, which helps more than running more replays in parallel.

### Recovery Customization

Override the `Recovery` property to change what gets replayed. The default, `Recovery.Default`, starts from the newest snapshot and replays every event after it.

To ignore snapshots and rebuild from the full event history, for example after a breaking change to the snapshot format:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/EventSourcing/EventSourcingDocSpecs.cs?name=es-recovery-skip-snapshots)]

Don't do this for an actor whose old events were deleted after a snapshot. Without the snapshot, it rebuilds from only the events that are left.

To rebuild state as it was at a specific point in history, bound the replay with `toSequenceNr`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/EventSourcing/EventSourcingDocSpecs.cs?name=es-recovery-point-in-time)]

The bound applies to both the snapshot and the events. Passing a `SnapshotSelectionCriteria` with a maximum sequence number on its own only limits which snapshot gets loaded; every event after that snapshot still replays. Use point-in-time recovery for read-only inspection. Persisting new events from that state writes them after events the actor never saw.

To skip recovery entirely:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/EventSourcing/EventSourcingDocSpecs.cs?name=es-recovery-none)]

`Recovery.None` still reads the highest stored sequence number, so new events never reuse an old number.

## Persist or PersistAsync?

Use `Persist` unless you've measured a throughput problem. The difference is what happens to the next command while the journal write is in flight.

`Persist` stashes incoming commands from the moment it's called until every handler for the current command has run. The next command always sees state that includes the previous command's events. That's the consistency most actors need, and it costs one journal round trip per command.

`PersistAsync` doesn't stash. The actor keeps processing commands while earlier events are still being written, and their handlers run later:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/EventSourcing/EventSourcingDocSpecs.cs?name=es-persist-async)]

Send this actor `"a"` and then `"b"`, and the handlers always run in the order the events were persisted: `evt-a-1`, `evt-a-2`, `evt-b-1`, `evt-b-2`. What isn't guaranteed is where command `"b"` lands relative to the `"a"` handlers. Use `PersistAsync` when a command doesn't depend on the outcome of the previous one, such as appending readings or log entries at a high rate.

Both methods lose their handlers if the actor stops or restarts before the journal confirms the write. The event may or may not have been stored, and the handler won't run in this incarnation. If it was stored, recovery replays it.

## Persisting Several Events at Once

`PersistAll` and `PersistAllAsync` take a collection of events and write them as one atomic batch: all of them are stored or none are. A recovery never sees half of a `PersistAll` call. A journal that can't write several events atomically rejects the batch, which calls `OnPersistRejected`.

`PersistAll` stashes incoming commands the way `Persist` does, and `PersistAllAsync` doesn't, the same as `PersistAsync`.

## Completion Callbacks

A command that persists several events usually needs one reply, not one per event. Replying from the event handler sends a reply per event, and working out inside the handler which event is the last one is easy to get wrong.

`PersistAll` and `PersistAllAsync` have overloads that take a completion callback, either `onComplete` (an `Action`) or `onCompleteAsync` (a `Func<Task>`). The callback runs once, after every event in the batch has been stored and its handler has run. Use it for work that belongs to the whole command, such as a single reply or one read-model update. Completion callbacks are available since v1.5.57.

Here's a stock-reservation actor that persists one event per order line and replies once per order. The messages:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/EventSourcing/PersistCompletionDocSpecs.cs?name=es-oncomplete-protocol)]

The command handler:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/EventSourcing/PersistCompletionDocSpecs.cs?name=es-persistall-oncomplete)]

A few things worth pointing out here:

1. The handler validates first. An empty `PersistAll` writes nothing but still runs its callback, so without the check an empty order would get a `ReservationConfirmed`;
2. `Apply` runs once per `StockReserved` event, then `onComplete` runs once. Inside the callback `Sender` is still the sender of the `ReserveStock` command, so the reply goes to the right place; and
3. `PersistAll` stashes. The next command, including a `GetReserved` query, waits until `onComplete` has run, so it always sees the whole order applied.

### Does the Next Command Wait for the Callback?

With `PersistAll`, yes. With `PersistAllAsync`, no. The callback follows the same stashing rule as the event handlers:

| Call | Callback runs | Next command waits for the callback? |
| --- | --- | --- |
| `PersistAll(events, handler, onComplete)` | After every handler in the batch | Yes. It stays stashed until the callback finishes, including the task returned by `onCompleteAsync`. |
| `PersistAllAsync(events, handler, onComplete)` | After every handler in the batch | No. The actor keeps processing commands while the batch is in flight. |

Use `PersistAllAsync` with a callback when batches don't depend on each other and throughput matters, such as acknowledging batches of sensor readings:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/EventSourcing/PersistCompletionDocSpecs.cs?name=es-persistallasync-oncomplete)]

Send three `RecordReadings` batches and the `BatchStored` replies come back in the order the batches were sent. Each total includes that batch's readings and none from later batches. What isn't fixed is when the second command runs relative to the first batch's handlers.

### Ordering Guarantees

A persistent actor keeps one queue of pending work. `Persist` and `PersistAsync` handlers, [`DeferAsync`](#deferring-work-until-handlers-have-run) actions and completion callbacks all join it in the order you call them, and they run in that order. A completion callback is a deferred action queued right behind its batch's events, which gives you four guarantees:

1. A callback never runs before the handlers of its own batch;
2. A `Persist`, `PersistAll` or `DeferAsync` call made after `PersistAll` in the same command runs after that callback;
3. A batch's callback runs before the handlers of any later batch, even with `PersistAllAsync`, where commands interleave; and
4. An empty batch writes nothing, but its callback still takes its place in the queue and runs after the work queued before it. With `PersistAll`, the next command still waits for it.

Stashing is the only difference between the two methods' callbacks. `PersistAllAsync` queues its callback with `DeferAsync`, which doesn't stash. `PersistAll` queues it as a deferred action that keeps commands stashed, which you can't do with the public `DeferAsync`. If you need a deferred action that holds back the next command, put it in the `onComplete` of the `PersistAll` call that persists the command's events.

### What Happens When the Batch Is Rejected or Fails?

The callback only runs for a batch the journal stored. There are four ways it doesn't:

1. The journal rejects the batch, usually because an event can't be [serialized](xref:custom-serialization). The whole batch is rejected: `OnPersistRejected` is called once per event, no handler runs, the callback doesn't run, and the actor continues with the next command;
2. The write fails. `OnPersistFailure` is called and the actor stops before the callback can run;
3. A handler or the callback throws. The events are already stored, and the actor fails as it would for any exception in a handler. Under the default supervision it restarts, anything still pending is dropped, and recovery replays the stored events; and
4. The actor stops or restarts before the journal confirms the write. Pending handlers and callbacks are dropped, the same as for `Persist`.

The first case is the one that catches people out. If the callback sends the only reply, a rejected batch leaves the caller waiting until its `Ask` times out. Override `OnPersistRejected` to send a failure instead. Inside it, `Sender` is the sender of the original command:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/EventSourcing/PersistCompletionDocSpecs.cs?name=es-oncomplete-rejected)]

The flag makes sure the caller gets one failure per command rather than one per event, and the command handler resets it before each `PersistAll`. That's only safe because `PersistAll` stashes, so every rejection for a batch arrives before the next command runs. With `PersistAllAsync`, batches overlap, so identify the command from the rejected event itself, for example by an ID it carries.

> [!NOTE]
> Run v1.5.75 or later if you depend on completion callbacks or async handlers. Earlier versions ran the callback even when the journal rejected the batch, and could run stashed commands out of order when an async handler or `onCompleteAsync` didn't complete synchronously.

## Async Persist Handlers

`Persist`, `PersistAll`, and their `Async` variants accept handlers that return a `Task`. The typical use is updating a read model immediately after the actor's state changes:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/EventSourcing/EventSourcingDocSpecs.cs?name=es-async-handlers)]

While an async handler runs, the actor processes no other messages, the same as a `ReceiveActor` running an async handler. Every await inside it adds that latency to every command, so keep the work small. The sample copies `Sender` into a local before the `await`, the same habit you'd use in any async actor handler.

Async handlers keep the ordering of their synchronous versions. Each handler finishes, including its last `await`, before the next queued handler or callback starts, and `Persist` holds back the next command until its handler's task completes. `PersistAsync` with an async handler doesn't stash, but the actor still can't take a command while that handler's task is running.

Use an async handler when the async work belongs to each event. When it belongs to the whole command, use `onCompleteAsync`, as the `AddItems` handler above does: one `await` per command instead of one per event.

Two failure modes to plan for:

1. The journal write and the async work aren't atomic. If the handler throws after the event is stored, the actor fails and the read model misses that update. Make read-model writes idempotent, and rebuild a read model that falls behind from [Persistence Query](xref:persistence-query) rather than from the actor; and
2. A slow dependency stalls the actor. A handler that awaits a 5-second call holds every command behind it for 5 seconds, and under steady load those commands pile up in the mailbox. Put a timeout on the call, or move slow side effects out of the handler by sending a message to another actor.

## Deferring Work Until Handlers Have Run

`DeferAsync` queues an action behind the handlers that are already pending, without writing anything to the journal. Use it for replies and side effects that have to happen after the events of the current command, but that aren't events themselves:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/EventSourcing/EventSourcingDocSpecs.cs?name=es-defer)]

Send `"a"` and then `"b"` to this actor and `evt-a-3` always arrives after `evt-a-1` and `evt-a-2` and before any of `b`'s events. `DeferAsync` doesn't stash commands, though: once the last `Persist` handler for `a` has run, the actor can process `"b"` before `evt-a-3` is delivered. If the next command must wait for the deferred action, persist an event instead, or move the action into the `onComplete` callback of a `PersistAll` call (see [Ordering Guarantees](#ordering-guarantees)). Inside the `DeferAsync` callback, `Sender` is the sender of the command that queued it.

When nothing is pending, the synchronous `DeferAsync` overload runs the action immediately. If an earlier write fails, the actor stops and the deferred action never runs.

## Nested Persist Calls

You can call `Persist` from inside a persist callback. The stashing guarantee extends to the nested calls, so the next command waits until the inner handlers have run too:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/EventSourcing/EventSourcingDocSpecs.cs?name=es-nested-persist)]

For commands `"a"` and `"b"`, the order is `a`, `a-outer-1`, `a-outer-2`, `a-inner-1`, `a-inner-2`, and only then `b` and its events. Both outer events are written before either inner event, because the inner `Persist` calls only happen when the outer handlers run. Nesting `PersistAsync` works the same way, without the stashing.

Nesting is legal, but it makes the order hard to read. A command handler that persists a flat list of events is easier to reason about.

> [!WARNING]
> Call `Persist` and its variants only from the actor's own context: a command handler, a persist callback, or an async handler the actor is awaiting. Calling them from `Task.Run`, a `ContinueWith`, or any other thread breaks the ordering and stashing guarantees.

## Batched Writes

While one write is in flight, the actor collects new events instead of sending them one at a time. When the journal confirms the write, the next request carries every event collected so far. There's no timer involved, so a lightly loaded actor writes immediately and a busy one writes in larger batches. With `PersistAsync` this means many commands can share one journal round trip. The old `max-message-batch-size` setting has no effect.

## The Internal Stash

A persistent actor stashes commands in an internal stash during recovery and while `Persist` handlers are pending. That stash is unbounded: `stash-capacity` doesn't limit it, so the `InternalStashOverflowStrategy` property and the `akka.persistence.internal-stash-overflow-strategy` setting (default `Akka.Persistence.ThrowExceptionConfigurator, Akka.Persistence`) never come into play.

If senders produce commands faster than the journal can write events, the stash grows until the process runs out of memory. Limit the inflow instead: have callers wait for a reply before they send the next command, or put [Akka.Delivery](xref:reliable-delivery) flow control in front of the actor.

The actor's own `Stash` is separate from the internal stash. One interaction to know about: `Stash.UnstashAll()` puts your stashed messages in front of the internal stash, so they're processed before commands that are already waiting on a `Persist`.

## Failures

The journal can fail in two ways, and the actor handles them differently.

A write failure means the journal couldn't confirm the write, typically because the database is unreachable or timed out. `OnPersistFailure` is called (it logs an error by default) and the actor stops unconditionally. It can't continue because it doesn't know whether the event was stored, and restarting right away would probably fail again against the same unavailable journal. Restart it after a delay with a `BackoffSupervisor`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/EventSourcing/EventSourcingDocSpecs.cs?name=es-backoff-supervisor)]

The random factor matters when the journal fails for thousands of actors at once: it keeps them from all retrying at the same moment. Entities under Cluster.Sharding are started again by their shard when the next message for them arrives. See [Supervision](xref:supervision#delayed-restarts-with-the-backoffsupervisor-pattern) for the other back-off options.

A rejection means the journal refused the event before storing it, usually because it couldn't be serialized. `OnPersistRejected` is called (it also logs an error by default), neither the handler for that event nor the completion callback of its batch runs, and the actor continues with the next message.

Recovery failures stop the actor too. If replaying an event throws, or the journal or snapshot store fails during recovery, `OnRecoveryFailure` is called and the actor stops. A snapshot that can't be loaded fails recovery the same way, unless the snapshot store sets `snapshot-is-optional = true`, in which case the actor falls back to replaying every event.

| Operation | On success | On failure | Afterwards |
| --- | --- | --- | --- |
| `Persist`, `PersistAll` and their `Async` variants | Handlers run, then the completion callback | `OnPersistFailure` | Actor stops |
| | | `OnPersistRejected` | Actor continues; no handler or completion callback runs |
| Recovery | `RecoveryCompleted` received | `OnRecoveryFailure` | Actor stops |
| `DeleteMessages` | `DeleteMessagesSuccess` received | `DeleteMessagesFailure` received | Nothing automatic |
| `SaveSnapshot` | `SaveSnapshotSuccess` received | `SaveSnapshotFailure` received | Nothing automatic |

> [!NOTE]
> Some journal plugins retry failed writes before they report a failure. Once a failure reaches the actor, Akka.Persistence treats it as final. Check your plugin's documentation for its retry behavior.

## Deleting Events

`DeleteMessages(toSequenceNr)` permanently deletes this actor's events up to and including `toSequenceNr`. The actor receives `DeleteMessagesSuccess` or `DeleteMessagesFailure` when the journal finishes. Passing `long.MaxValue` deletes everything. Passing a number higher than `LastSequenceNr` fails with `DeleteMessagesFailure` and deletes nothing.

Most event-sourced applications never delete events. The ones that do pair it with snapshots: after `SaveSnapshotSuccess`, delete the events the snapshot already covers. Leave a margin of events behind the snapshot rather than deleting right up to it. The snapshot store and the journal aren't updated atomically, and a recovery that loads an older snapshot needs the events after it.

Deleting events doesn't reset the sequence number. The journal keeps reporting the highest number it ever stored, so new events never reuse an old one.

> [!WARNING]
> [Persistence Query](xref:persistence-query) may not return deleted events, depending on how your journal plugin implements deletion. Don't build projections that need events you plan to delete.

## Stopping a Persistent Actor Safely

Don't stop a persistent actor with `PoisonPill`. Akka.NET handles `PoisonPill` itself as soon as it reaches the front of the mailbox, even while the actor is stashing commands behind a pending `Persist`. The actor stops with those commands unprocessed and its pending handlers never run.

Send it an ordinary message instead, and stop from the handler:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/EventSourcing/EventSourcingDocSpecs.cs?name=es-safe-shutdown)]

When this actor receives `"a"`, `"b"`, and then `Shutdown`, the last two wait in the internal stash while `"a"` is persisted. It replies `handled-a` and `handled-b` before it processes `Shutdown` and stops. Under Cluster.Sharding, set the same message as the hand-off stop message (`ShardOptions.HandOffStopMessage` in Akka.Hosting, which defaults to `PoisonPill`) and use it when you passivate entities.

## Replay Filter

A replay filter guards recovery against a corrupted event stream, such as two copies of the same actor having written different events with the same sequence numbers. It inspects the sequence number and writer ID of each replayed event and acts on the conflicts it finds. Configure it per journal plugin under `akka.persistence.journal.<plugin-id>.replay-filter`. For Akka.Persistence.Sql, whose plugin ID is `sql`:

```hocon
akka.persistence.journal.sql.replay-filter {
  # repair-by-discard-old: drop events from the older writer and log a warning (default)
  # fail: fail the recovery and log an error
  # warn: log a warning and replay the events unchanged
  # off: disable the filter
  mode = repair-by-discard-old

  # number of events the filter looks ahead to detect conflicts
  window-size = 100

  # number of old writer IDs to remember
  max-old-writers = 10

  # log every replayed event at debug level
  debug = off
}
```

These are the defaults every journal inherits. The filter depends on the journal storing each event's writer ID, so check that your plugin does. It repairs some damage after the fact; it doesn't stop two writers from sharing a `PersistenceId` in the first place.

## Further Reading

1. [Akka.Persistence Overview](xref:persistence-architecture), for journals, snapshot stores, defaults, and Akka.Hosting setup.
2. [Snapshots](xref:snapshots) and [Event Adapters](xref:event-adapters).
3. [Persistence Testing](xref:persistence-testing), for testing persistent actors and injecting journal failures.
4. [Cluster.Sharding](xref:cluster-sharding), for running one persistent actor per entity across a cluster.
5. Sample: ["Akka.NET Event-Sourcing and CQRS with Akka.Persistence"](https://github.com/petabridge/akkadotnet-code-samples/tree/master/src/cqrs/cqrs-sqlserver), a `ReceivePersistentActor` entity with separate command, event and query types, plus Persistence Query projections.
6. Petabridge: ["Best Practices for Designing Akka.NET Domain Events and Commands"](https://petabridge.com/blog/how-to-design-akkadotnet-domain-messages/).
7. Petabridge: ["Migrating from CRUD to CQRS and Event-Sourcing with Akka.Persistence"](https://petabridge.com/blog/crud-to-cqrs-akka-persistence/), which covers async persist handlers and `PersistAll` completion callbacks.
