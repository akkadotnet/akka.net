---
uid: actor-sagas
title: Coordinating Work with Saga Actors
---

# Coordinating Work with Saga Actors

Some requests take more than one actor to answer. A price quote needs a reply from every supplier. An order check needs inventory, pricing and shipping. Something has to send out the requests, track who has answered, decide when to give up, and put the answer together.

Give that job to an actor that exists for one request only. It's often called a saga or a process manager. It starts when the request arrives, coordinates the other actors, reports the result, and then stops. Each request gets its own state, so there's no dictionary of in-progress requests to keep tidy in a long-lived actor, and a problem with one request can't affect the others.

This page builds a saga that asks several suppliers for a price, waits until a fixed deadline, and returns the best quote it received, even if some suppliers never answered.

## The Messages

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/Patterns/SagaSamples.cs?name=saga-messages)]

The result doesn't only carry the best price. It also says what happened with each supplier, so the caller can tell "nobody quoted" from "two suppliers didn't answer in time".

## The Saga Actor

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/Patterns/SagaSamples.cs?name=saga-actor)]

The saga has two behaviors. `WaitingForRequest` waits for the request that starts the job. `Collecting` gathers replies until every supplier has answered or the deadline passes. The sections below go through each part.

### Tracking Progress With a Status Enum

Each supplier has a `SupplierStatus`: `Pending` when the request goes out, then `Quoted`, `Declined` or `TimedOut`. The saga is done when no supplier is `Pending`.

An enum makes the state easy to check and easy to report. `GetQuoteProgress` returns a snapshot of it at any point, and the final `QuoteResult` includes it. The `IsPending` check also protects the saga from duplicate replies and replies for a different quote ID: they don't match any handler and go to `Unhandled`, which logs them.

### An Absolute Deadline With IWithTimers

When the request arrives, the saga starts one timer with `Timers.StartSingleTimer`. It fires once, at a fixed time after the job started, no matter how many replies arrive before then.

Use `IWithTimers` here, not `Context.System.Scheduler`. Timers belong to the actor: when the saga stops early because every supplier answered, Akka.NET cancels the pending deadline for you, and it discards a timer message that was already in the mailbox. A message scheduled with `ScheduleTellOnce` stays scheduled until it fires, and the saga would have to keep the `ICancelable` and cancel it in `PostStop` itself. Analyzer rule [AK1004](xref:AK1004) warns about that pattern. [Scheduling Future and Recurring Messages](xref:schedulers) covers timers in detail.

### Why Not ReceiveTimeout?

`Context.SetReceiveTimeout` looks similar but measures something else. It's a sliding window that restarts every time the actor processes a message. If each supplier replies just before the window closes, a saga with a two-second receive timeout can run for six seconds with three suppliers, or for a minute with thirty. The caller wanted an answer in two seconds.

Use a single timer for a deadline: "finish by this time". Use `ReceiveTimeout` for idleness: "stop if nothing happens for a while", as in [passivating idle children](xref:modeling-hierarchies#passivating-idle-children).

### Stashing Messages That Arrive Early

Akka.NET keeps messages in order only between one sender and one receiver. Messages from different senders have no order relative to each other. If a client learns the saga's `IActorRef` and sends `GetQuoteProgress`, that query can reach the saga before the `RequestQuote` from its parent does.

The saga can't answer yet, because it doesn't know its suppliers' statuses. Rather than drop the query, `WaitingForRequest` stashes every message except `RequestQuote`. When the request arrives, the saga switches to `Collecting` with `Become` and calls `Stash.UnstashAll()`, which puts the stashed messages back at the front of the mailbox in their original order. The query is then answered as if it had arrived on time.

The stash is unbounded by default. A saga only stashes during its short startup, but if it could wait a long time for its first message, set a capacity as described in [Stash](xref:receive-actor-api#stash).

### Finishing: Partial Results, Then Stop

When the deadline fires, the saga marks every supplier that's still `Pending` as `TimedOut` and completes with whatever it has. Waiting longer is what the deadline exists to prevent, and a partial answer on time is usually more useful to the caller than a complete one that's late.

`Complete` sends the result and calls `Context.Stop(Self)`. The job is finished and nothing else needs this actor. Stopping cancels its timers, and any reply that arrives afterwards goes to dead letters.

## Starting One Saga per Request

A parent creates a saga for each request. That's the [child-per-entity pattern](xref:modeling-hierarchies), where the entity is the request:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/Patterns/SagaSamples.cs?name=saga-parent)]

* The saga is named after the request ID, which makes it easy to find in logs. A retry of a request that's still in progress reaches the running saga and is ignored, instead of throwing `InvalidActorNameException`;
* `Forward` passes the request on with the client as `Sender`, so the saga replies straight to the client; and
* The parent's supervisor strategy stops a saga that throws. With the default strategy, a failed saga would restart, lose its progress and go back to waiting for a `RequestQuote` that never comes. Stopping it leaves the client's own timeout, such as an `Ask` timeout, to handle the missing reply.

## Testing the Saga

`TestProbe`s make good stand-ins for the suppliers. Each one can check the request it received and reply, or stay silent to simulate a supplier that never answers:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/Patterns/SagaSamples.cs?name=saga-test)]

The file also tests that the saga finishes early when every supplier answers, and that a query sent before the request is stashed and answered.

## In Memory or Persisted?

The quote saga keeps its state in memory. If the process crashes mid-quote, the saga is gone, and the client's request times out. That's fine here: asking for a quote has no side effects, so the client can ask again.

Keep a saga in memory when the work is safe to repeat: read-only queries, calls that are idempotent, or jobs the caller will retry.

Persist the saga when it causes side effects that must not be repeated or forgotten halfway through, such as charging a card, reserving stock or shipping an order. Make it a [persistent actor](xref:persistent-actors) that persists an event for every step it completes, so that after a crash it recovers its state and carries on from where it stopped. Two things change when you do:

* An in-memory timer doesn't survive a restart. Persist the deadline as an absolute time, and when the saga recovers, start a timer for whatever time is left. If the saga has to wake up even when nothing sends it a message, use Akka.Reminders, described in [Durable Scheduling](xref:schedulers#durable-scheduling-with-akkareminders); and
* If a step can't be skipped, a fire-and-forget `Tell` to the participant may not be enough. [Reliable Message Delivery](xref:reliable-delivery) can redeliver until the participant confirms it.

## Further Reading

1. For the guided version, see Bootcamp: ["Writing Sagas with Actors, Message Stashing, and IWithTimers"](https://petabridge.com/bootcamp/lessons/unit-1/akkadotnet-sagas/)
2. [Scheduling Future and Recurring Messages](xref:schedulers)
3. [Actor API](xref:receive-actor-api), for `Become`, `Stash` and lifecycle hooks
4. [Modeling Actor Hierarchies and Child-per-Entity](xref:modeling-hierarchies)
5. [Finite State Machines](xref:fsm), for sagas with many states and per-state timeouts
6. [Event Sourcing with Akka.Persistence Actors](xref:persistent-actors)
7. ["Real World Akka.NET Clustering: Process Managers and Long-Running Operations"](https://petabridge.com/blog/akkadotnet-clusters-sagas/)
