---
uid: schedulers
title: Scheduling Future and Recurring Messages
---

# Scheduling Future and Recurring Messages

Actors often need to do something later. Give up on a request that never got a reply. Retry it. Flush a buffer every five seconds. Shut down after 30 minutes without use.

Akka.NET handles all of these the same way: it sends the actor a message at the right time. The delayed work runs as ordinary message processing, one message at a time, so it needs no locks and can't race the actor's other work.

## Which Tool Should You Use?

| You want to... | Use |
|---|---|
| Send yourself a message after a delay or on an interval, from inside an actor | [`IWithTimers`](#iwithtimers-timers-owned-by-an-actor) |
| React when an actor hasn't received a message for a while | [`ReceiveTimeout`](#receivetimeout-stopping-idle-actors) |
| Send a message to a different actor later, or schedule from code that isn't an actor | [`ActorSystem.Scheduler`](#ischeduler-scheduling-from-anywhere) |
| Wake up an actor that has stopped, fire at a specific date and time, or survive a process restart | [Akka.Reminders](#durable-scheduling-with-akkareminders) |

Everything except Akka.Reminders lives in memory. When the process exits, pending timers are gone.

## IWithTimers: Timers Owned by an Actor

`IWithTimers` gives an actor a set of named timers that send messages to the actor itself. Akka.NET cancels them for you when the actor stops, which is why we recommend it for any scheduling inside an actor.

This actor buffers sensor readings and writes them downstream every few seconds:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/SchedulersSamples.cs?name=timers-periodic)]

A few things worth pointing out here:

1. Implement `IWithTimers` with an auto-property. Akka.NET assigns `Timers` in the `ActorBase` constructor, so it's ready to use in your constructor and in `PreStart`;
2. Every timer has a key, which can be any object. Starting a timer with a key that's already running cancels the old timer and replaces it. That's how the batcher pushes its next flush back after flushing a full buffer early;
3. `StartPeriodicTimer(key, message, interval)` first fires after one `interval`. Pass an `initialDelay` as well to fire sooner; and
4. Timers are cancelled when the actor stops and when it restarts. By default `PostRestart` calls `PreStart`, so timers started in `PreStart` are started again after a restart.

### Timeouts and Retries

`StartSingleTimer` fires once. It's the standard way to put a deadline on a request to another actor or service:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/SchedulersSamples.cs?name=timers-single)]

Each retry starts a new timer with the same key, which replaces the previous one. When the quote arrives the actor stops, and stopping cancels the pending timeout.

### Cancelling and Checking Timers

`ITimerScheduler` has three more methods:

* `Timers.Cancel(key)` cancels one timer;
* `Timers.CancelAll()` cancels every timer the actor owns; and
* `Timers.IsTimerActive(key)` tells you whether a timer is still pending. A single timer stops being active once its message is delivered.

Once you cancel or replace a timer, its message is never delivered, even if it was already sitting in the mailbox. Akka.NET tags each timer message and discards the ones from cancelled or replaced timers. `IScheduler` can't do that: once a scheduled message is in a mailbox, cancelling doesn't remove it.

### What Can Go Wrong With Timers

1. `Timers` isn't thread-safe. Only call it while the actor is processing a message, never from a `Task` continuation or a callback running on another thread. Use `PipeTo` to get the result back into the actor first.
2. Periodic timers don't wait for the actor. A periodic timer keeps sending on schedule even while the actor is busy, so an actor that takes longer than the interval to process each tick ends up with several ticks queued. If the work can run long, use a single timer and start the next one when the work finishes.
3. Timer messages reset `ReceiveTimeout`. A periodic timer with a shorter interval than the actor's receive timeout means the receive timeout never fires. Make the timer's message implement `INotInfluenceReceiveTimeout` if it shouldn't count as activity.
4. Timers only send to the actor that owns them. To send to another actor later, use `IScheduler`.

## ReceiveTimeout: Stopping Idle Actors

Some actors should only live while they're in use: a shopping cart, a user session, a connection handler. `ReceiveTimeout` tells an actor when it hasn't received a message for a given time:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/SchedulersSamples.cs?name=receive-timeout)]

How it behaves:

1. It's a sliding window. Each message the actor processes resets it, except messages that implement `INotInfluenceReceiveTimeout`;
2. When the window expires, the actor receives a `ReceiveTimeout` message. If the actor doesn't stop or turn the timeout off, it receives another `ReceiveTimeout` after each further idle period;
3. Call `Context.SetReceiveTimeout(null)` to turn it off, or call it again with a new duration at any time; and
4. It's cancelled when the actor stops.

Use `INotInfluenceReceiveTimeout` for traffic that shouldn't count as use, like health checks and metrics polling. Otherwise a monitoring probe every 10 seconds keeps every cart alive forever.

If the actor is a sharded entity, you may not need this at all: [Akka.Cluster.Sharding](xref:cluster-sharding) passivates idle entities on its own, after 120 seconds by default (`akka.cluster.sharding.passivate-idle-entity-after`).

## IScheduler: Scheduling From Anywhere

`ActorSystem.Scheduler` is the scheduler that timers and receive timeouts are built on. Use it directly when you need to send a message to another actor later, or when the code doing the scheduling isn't an actor. This hosted service sends a report request every 15 minutes:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/SchedulersSamples.cs?name=scheduler-hosted-service)]

The methods you'll use:

| Method | Returns | Does |
|---|---|---|
| `ScheduleTellOnceCancelable(delay, receiver, message, sender)` | `ICancelable` | Sends one message after `delay` |
| `ScheduleTellRepeatedlyCancelable(initialDelay, interval, receiver, message, sender)` | `ICancelable` | Sends a message after `initialDelay`, then every `interval` |
| `ScheduleTellOnce` / `ScheduleTellRepeatedly` | `void` | The same, for work you never need to cancel. Overloads also accept an `ICancelable` you create |

None of them return a `Task`. Keep the `ICancelable` and call `Cancel()` when the work should stop, because nothing cancels it for you. If you use `Context.System.Scheduler` inside an actor, cancel in `PostStop`, or the scheduler keeps sending to a dead actor and filling the dead-letter log. Inside an actor, `IWithTimers` does this for you.

`Scheduler.Advanced` can also run an `Action` delegate after a delay. Avoid it. The delegate runs inside the scheduler's tick loop, so a slow delegate delays every other timer in the `ActorSystem`. A delegate that touches an actor's fields also breaks the actor's single-threaded guarantee. Schedule a message instead and do the work when the actor receives it.

Scheduling after the `ActorSystem` has shut down throws a `SchedulerException`.

## How Accurate Is the Scheduler?

Accurate to tens of milliseconds, not to the millisecond. The default scheduler is a hashed wheel timer: it ticks every `tick-duration` (10ms by default) and runs everything that's due or overdue on that tick. A timer fires on the first tick after it's due, and the message then waits behind whatever is already in the recipient's mailbox. The scheduler is built to handle very large numbers of short timers, like receive timeouts and request deadlines, cheaply. It isn't built for precise timing or for timers that run for days.

When the `ActorSystem` terminates, the scheduler runs every pending task that hasn't been cancelled, once, right away. A message scheduled for an hour from now can arrive during shutdown. Most recipients have already stopped by then, so those messages show up as dead letters.

The scheduler's settings live in HOCON. Akka.Hosting has no typed option for them, so set them with `AddHocon` if you need to:

```hocon
akka.scheduler {
  tick-duration = 10ms     # how often the wheel advances
  ticks-per-wheel = 512    # buckets per wheel - must be a power of two
  shutdown-timeout = 5s    # how long termination waits for the scheduler to stop
  implementation = "Akka.Actor.HashedWheelTimerScheduler"
}
```

Leave these at their defaults unless you've measured a problem. A longer `tick-duration` makes timers less accurate and makes shutdown take longer.

## Testing Timers Without Waiting

A test that waits 30 real seconds for a timeout is slow and flaky. Akka.TestKit ships a `TestScheduler` that only moves forward when your test calls `Advance`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/SchedulersSamples.cs?name=timers-test)]

The test waits for each `FetchQuote` before calling `Advance`. That matters: `Advance` only fires timers that already exist, so advancing before the actor has started its timer does nothing. Wait for a message that proves the timer is running, or round-trip an `Identify` message, before you advance the clock.

The same setting works with [Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md): override its `Config` property and return the `akka.scheduler.implementation` line above.

## Durable Scheduling With Akka.Reminders

`IWithTimers` and `IScheduler` can't help when:

1. The actor that should receive the message has stopped, and something needs to start it again;
2. The work is due at a specific date and time, not after an interval; or
3. The schedule has to survive a process restart or deployment, and you need to know each reminder was delivered.

Akka.Reminders covers those cases. It stores reminders in SQL Server, PostgreSQL, MySQL or SQLite, delivers them to sharded entities (starting the entity if needed), and retries delivery with backoff until the recipient acknowledges it or the attempt limit is reached. It's configured through Akka.Hosting. See the [Akka.Reminders README](https://github.com/akkadotnet/akka.net/blob/v1.5/src/contrib/reminders/Akka.Reminders/README.md) for setup.

## Further Reading

1. For the guided version, see Bootcamp: ["Writing Sagas with Actors, Message Stashing, and IWithTimers"](https://petabridge.com/bootcamp/lessons/unit-1/akkadotnet-sagas/) and ["Behavior Switching and Receive Timeouts"](https://petabridge.com/bootcamp/lessons/unit-1/behavior-switching/).
2. [Actor API](xref:receive-actor-api)
3. [Akka.Cluster.Sharding](xref:cluster-sharding)
4. [Testing with Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md)
5. ["SQL Sharding" sample](https://github.com/petabridge/akkadotnet-code-samples/tree/master/src/clustering/sharding-sqlserver), which uses keyed single timers to retry requests.
6. ["Akka.Reminders: a Reliable, High-Speed, Durable, Distributed Scheduler for .NET"](https://petabridge.com/blog/akka-reminders-v1/)
7. ["Building a Distributed Job Scheduler with Akka.NET"](https://petabridge.com/blog/akkadotnet-distributed-job-scheduler/)
8. [Coordinating Work with Saga Actors](xref:actor-sagas), which uses a single timer as the deadline for a job that spans several actors
