---
uid: persistence-testing
title: Persistence Testing
---
# Persistence TestKit

The in-memory journal never fails, and production journals do. A write times out, a database restarts in the middle of recovery, a snapshot store becomes unreachable. Your persistent actors need to handle all of those, and a test against the in-memory journal can't show you whether they do.

The Persistence TestKit replaces the journal and snapshot store with `TestJournal` and `TestSnapshotStore`. Both behave like their in-memory counterparts until a test tells them to fail, reject, or slow down, so you can write a test for each failure your actor has to survive.

## Do I Need the Persistence TestKit?

Use the in-memory journal from [Configuring Akka.Persistence With Akka.Hosting](xref:hosting-persistence#testing-with-the-in-memory-journal) when you're testing what your actor does when everything works, including recovery after a restart.

Use the Persistence TestKit when you need to test what happens when:

1. A write fails, and the persistent actor stops;
2. A write is rejected, and the actor carries on without that event;
3. Recovery fails, because an event can't be replayed or the snapshot store can't be reached; or
4. The database is unreachable or hung, and you want to see how supervision, request timeouts and retries behave.

## Install

`Akka.Hosting.TestKit` includes the Persistence TestKit:

```shell
dotnet add package Akka.Hosting.TestKit
```

If your tests don't use Akka.Hosting, install `Akka.Persistence.TestKit.Xunit` for xUnit v3 or `Akka.Persistence.TestKit.Xunit2` for xUnit v2 instead. Each has a `PersistenceTestKit` base class in the `Akka.Persistence.TestKit` namespace with the same methods as the Akka.Hosting version described on this page.

## Writing a Test

Derive your test class from `Akka.Hosting.TestKit.PersistenceTestKit`. Its `ConfigureAkka` installs `TestJournal` and `TestSnapshotStore` as the default journal and snapshot store, and sets up the `Journal` and `Snapshots` properties that control them.

The tests on this page use this persistent actor, which tracks the stock level of one SKU and replies with the new level after each change is persisted:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/Testing/PersistenceTestKitSamples.cs?name=stock-actor)]

### Write Failures

A write failure means the journal couldn't confirm the write. This test makes every write fail and checks that the actor stops:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/Testing/PersistenceTestKitSamples.cs?name=write-failure-test)]

`WithJournalWrite` applies a behavior to the journal, runs the delegate, and then resets the journal to `Pass`, even if the delegate throws. A failed write calls `OnPersistFailure`, and the persistent actor always stops afterwards, because it can't know whether the event was stored. Restart it with a `BackoffSupervisor`, as shown in [Simulating Connection Failures](#simulating-connection-failures).

### Write Rejections

A rejection means the journal refused the event before storing it, usually because it couldn't be serialized. The actor keeps running:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/Testing/PersistenceTestKitSamples.cs?name=write-rejection-test)]

The rejected event's persist handler never runs, so the actor doesn't update its state and doesn't reply. `OnPersistRejected` is called instead, and it logs an error unless you override it. The `GetStock` sent right after `AddStock` is answered only after the rejection, because a persistent actor stashes new commands until the pending `Persist` completes or fails.

### Recovery Failures

This test stores an event, then fails the replay when a new incarnation of the actor starts:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/Testing/PersistenceTestKitSamples.cs?name=recovery-failure-test)]

A recovery failure calls `OnRecoveryFailure`, and the actor stops. Note that the recovery behavior runs once per replayed event. An actor with no stored events replays nothing, so `WithJournalRecovery(recovery => recovery.Fail(), ...)` doesn't fail its recovery at all. To fail recovery whether or not there are events, use a connection failure.

## Journal and Snapshot Store Behaviors

There are two ways to set a behavior:

1. The `With*` methods (`WithJournalWrite`, `WithJournalRecovery`, `WithSnapshotSave`, `WithSnapshotLoad` and `WithSnapshotDelete`) apply a behavior only while their delegate runs; and
2. The `Journal` and `Snapshots` properties set a behavior that stays in place until you change it, for example `await Journal.OnWrite.Fail()`. Call `Pass()` on the same property to turn it off.

Every behavior method returns a `Task` that completes once the journal or snapshot store has switched behavior. Always await it, or your test races the change. Each test class instance gets its own `ActorSystem`, so a behavior never carries over into the next test.

Each property controls one kind of operation:

| Property | Runs | Failure |
| --- | --- | --- |
| `Journal.OnWrite` | Once per event written | `Fail*` calls `OnPersistFailure` and stops the actor. `Reject*` calls `OnPersistRejected` and the actor continues. |
| `Journal.OnRecovery` | Once per event replayed | Recovery fails and the actor stops. |
| `Journal.OnConnect` | Once per journal operation, before any event is handled | The whole operation fails: a write batch, a replay, or a read of the highest sequence number. |
| `Snapshots.OnSave` | Once per snapshot save | The actor receives `SaveSnapshotFailure`. |
| `Snapshots.OnLoad` | Once per snapshot load | Recovery fails and the actor stops, unless the snapshot store sets `snapshot-is-optional = true`. |
| `Snapshots.OnDelete` | Once per snapshot delete | The actor receives `DeleteSnapshotFailure` or `DeleteSnapshotsFailure`. |
| `Snapshots.OnConnect` | Before every snapshot store operation | The operation fails as if the matching `OnSave`, `OnLoad` or `OnDelete` behavior had failed. |

These are the built-in behaviors:

1. `Pass` and `PassWithDelay`, which let operations through, immediately or after a delay. `Pass` is the default;
2. `Fail`, `FailIf` and `FailUnless`, which fail every operation, or only those that match a predicate. The predicate receives the persistent representation for `OnWrite` and `OnRecovery`, the persistence id and `SnapshotSelectionCriteria` for snapshot behaviors, and nothing for `OnConnect`;
3. `FailOnType`, on `OnWrite` and `OnRecovery` only, which fails events of one type; and
4. `Reject`, `RejectIf`, `RejectUnless` and `RejectOnType`, on `OnWrite` only, which reject events instead of failing them.

Every `Fail*` and `Reject*` behavior also has a `*WithDelay` form, such as `FailWithDelay`, that waits before it fails. The delay applies to each operation separately, and it must be greater than zero. Before v1.5.77, the generic `RejectOnTypeWithDelay<T>(delay)` failed writes instead of rejecting them. On those versions, call `RejectOnTypeWithDelay(delay, typeof(T))` when you need a delayed rejection.

## Simulating Connection Failures

A real outage doesn't fail one write. When the database is unreachable, every write, every replay and every snapshot load fails, including the reads a persistent actor makes during recovery before it has replayed a single event. The write and recovery behaviors can't simulate that, because they only run when there's an event to write or replay.

Connection behaviors can. `Journal.OnConnect` and `Snapshots.OnConnect` run before every operation, whatever it is and however many events it carries, so they behave like a database that's down or hung. They're available since v1.5.28.

### A Journal Outage That Ends

This test keeps the journal down while the actor starts, checks that a `BackoffSupervisor` keeps restarting it, and then brings the journal back:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/Testing/PersistenceTestKitSamples.cs?name=connection-outage-test)]

`FailIf` takes a predicate that the journal evaluates before every operation, so flipping `_databaseDown` ends the outage without touching the journal again. The first journal operation during recovery reads the highest sequence number, so each incarnation of the actor fails recovery on its first journal call and stops. The supervisor starts a new one after the backoff, and once the predicate returns `false` that incarnation recovers and answers. The predicate counts its calls too, which gives the test a way to wait for at least one restart before it ends the outage.

### A Journal That Hangs

A database that hangs is worse than one that fails, because nothing reports an error. Use a delay with no failure behind it:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/Testing/PersistenceTestKitSamples.cs?name=hung-journal-test)]

While recovery waits on the journal, the actor stashes every command it receives, and anyone asking it a question waits with it. That's why callers should always `Ask` a persistent actor with a timeout. Once the delay ends, recovery completes and the actor answers the stashed request. A real hang that lasts longer than `recovery-event-timeout`, 30 seconds by default, fails recovery and stops the actor.

### A Snapshot Store That's Unreachable

Recovery loads a snapshot before it replays any events, even for an actor that has never saved one:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/Testing/PersistenceTestKitSamples.cs?name=snapshot-connection-test)]

With the default `snapshot-is-optional = false`, a failed snapshot load fails recovery and stops the actor, so an outage of the snapshot store alone takes your persistent actors down. If your actors never delete events, you can set `snapshot-is-optional = true` and they'll replay every event instead.

### Connection Interceptors

Each `OnConnect` method installs an `IConnectionInterceptor` built from the classes in `ConnectionInterceptors`:

| Interceptor | What it does | Used by |
| --- | --- | --- |
| `Noop` | Lets the operation through. | `Pass` |
| `Failure` | Throws a `TestConnectionException`. | `Fail` |
| `Delay(delay, next)` | Waits for `delay`, then runs `next`. | `PassWithDelay`, `FailWithDelay` |
| `CancelableDelay(delay, next, token)` | Waits for `delay` or until `token` is canceled, then runs `next`. | Nothing built in. Use it to end a hang from the test. |
| `OnCondition(predicate, next, negate)` | Runs `next` only when `predicate` returns `true`, or `false` if `negate` is set. | `FailIf`, `FailUnless` |

Combine them and pass the result to `SetInterceptorAsync`, as the hung journal test does with `CancelableDelay` and `Noop`. Failures injected through `OnConnect` count against the journal's or snapshot store's circuit breaker the same way real database errors do.

## Custom Interceptors

When the built-in behaviors aren't enough, implement the interceptor interface for the operation you want to control and install it with `SetInterceptorAsync`:

1. `IJournalInterceptor` for `Journal.OnWrite` and `Journal.OnRecovery`, called with each `IPersistentRepresentation`;
2. `ISnapshotStoreInterceptor` for `Snapshots.OnSave`, `OnLoad` and `OnDelete`, called with the persistence id and `SnapshotSelectionCriteria`; and
3. `IConnectionInterceptor` for `Journal.OnConnect` and `Snapshots.OnConnect`, called with no arguments.

Return normally to let the operation through, and throw to fail it. To reject a write instead of failing it, throw `TestJournalRejectionException`.

An interceptor that lets every write through is also a way to see exactly what your actor persists. This one records each event:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/Testing/PersistenceTestKitSamples.cs?name=recording-interceptor)]

This test uses it to check that the actor skips the write when a command doesn't change anything:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/Testing/PersistenceTestKitSamples.cs?name=custom-interceptor-test)]

Installing an interceptor replaces the one that was there before, so the recorder takes the place of `Pass` until the test sets something else. Interceptors run inside the journal, not on the test's thread, so keep anything they record in a thread-safe collection.

## What Goes Wrong

### Behaviors Have No Effect

Your actors are writing to a different journal. Either the test also calls `WithInMemoryJournal`, `WithInMemorySnapshotStore` or a production plugin's `With*` method, all of which take priority over the TestKit's configuration, or it overrides `ConfigureAkka` without calling `base.ConfigureAkka(builder, provider)` first. Remove the extra storage setup and call the base method.

### A Recovery Failure Test Passes Without Failing Anything

The actor had no events to replay, so `OnRecovery` never ran. Write events before you restart the actor, or use `Journal.OnConnect` instead.

### The Next Step in a Test Sees the Failure Too

A behavior set through `Journal` or `Snapshots` stays in place until you change it. Call `Pass()` when that part of the test is over, or use the `With*` methods, which reset the behavior for you.

## Further Reading

1. For the guided version, see Bootcamp: ["Integration Testing with Akka.Hosting.TestKit"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting-testkit/)
2. [Testing with Akka.Hosting.TestKit](xref:akka-hosting-testkit)
3. [Event Sourcing](xref:persistent-actors), which explains what each persistence failure does to a persistent actor.
4. [Configuring Akka.Persistence With Akka.Hosting](xref:hosting-persistence)
5. [Supervision](xref:supervision), for `BackoffSupervisor` and other delayed restarts.
6. [Health Checks](xref:hosting-health-checks), for reporting journal and snapshot store health.
7. [Persistence Query](xref:persistence-query), including the in-memory read journal for testing projections.
