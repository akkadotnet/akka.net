---
uid: actor-sagas
title: Coordinating Work with Saga Actors
---

# Coordinating Work with Saga Actors

Some requests take more than one actor to answer. A price quote needs a reply from every supplier, and an order check needs inventory, pricing and shipping. Something has to send out the requests, keep track of who has answered, decide when to give up, and put the answer together.

Give that job to an actor that exists for one request only. Some people call it a saga, others a process manager, and the two terms mean the same thing here: a small state machine that runs one workflow. It starts when the request arrives, directs the other actors, reports the result and stops. It doesn't do the actual work itself. Each request gets its own state, so there's no dictionary of in-progress requests to keep tidy in a long-lived actor, and a problem with one request can't affect the others.

This page builds a saga that asks several suppliers for a price, waits until a fixed deadline, and returns the best quote it received, even if some suppliers never answered.

## The Messages

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/Patterns/SagaSamples.cs?name=saga-messages)]

Along with the best price, the result says what happened with each supplier, so the caller can tell "nobody quoted" from "two suppliers didn't answer in time".

## The Saga Actor

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/Patterns/SagaSamples.cs?name=saga-actor)]

The saga has two behaviors. `WaitingForRequest` waits for the request that starts the job, and `Collecting` gathers replies until every supplier has answered or the deadline passes. The rest of this section takes the pieces one at a time.

### Tracking Progress With a Status Enum

Each supplier has a `SupplierStatus`: `Pending` when the request goes out, then `Quoted`, `Declined` or `TimedOut`. The saga is done when no supplier is `Pending`.

An enum makes the state easy to check and easy to report. `GetQuoteProgress` returns a snapshot of it at any point, and the final `QuoteResult` includes it. The `IsPending` check also protects the saga from duplicate replies and replies for a different quote ID: they match no handler, so they go to `Unhandled`, which logs them.

### An Absolute Deadline With IWithTimers

When the request arrives, the saga starts one timer with `Timers.StartSingleTimer`. It fires once, at a fixed time after the job started, however many replies arrive before then.

Use `IWithTimers` here instead of `Context.System.Scheduler`. Timers belong to the actor: when the saga stops early because every supplier answered, Akka.NET cancels the pending deadline for you, and it discards a timer message that was already in the mailbox. A message scheduled with `ScheduleTellOnce` stays scheduled until it fires, and the saga would have to keep the `ICancelable` and cancel it in `PostStop` itself. Analyzer rule [AK1004](xref:AK1004) warns about that pattern. [Scheduling Future and Recurring Messages](xref:schedulers) covers timers in detail.

### Why Not ReceiveTimeout?

`Context.SetReceiveTimeout` looks similar, but it measures something else: a sliding window that restarts every time the actor processes a message. If each supplier replies just before the window closes, a saga with a two-second receive timeout can run for six seconds with three suppliers, or for a minute with thirty. The caller wanted an answer in two seconds.

Use a single timer for a deadline: "finish by this time". Use `ReceiveTimeout` for idleness: "stop if nothing happens for a while", as in [passivating idle children](xref:modeling-hierarchies#passivating-idle-children).

### Stashing Messages That Arrive Early

In this sample the parent creates the saga and sends it `RequestQuote` in the same handler, so nothing can get there first. That changes when one actor creates the saga and a different one starts it, for example a coordinator that creates the saga and hands its `IActorRef` to both the client and a dashboard. Akka.NET only keeps messages in order between one sender and one receiver, so the dashboard's `GetQuoteProgress` can reach the saga before the client's `RequestQuote` does.

The saga can't answer that query yet, because it doesn't know its suppliers' statuses. Rather than drop it, `WaitingForRequest` stashes every message except `RequestQuote`. When the request arrives, the saga switches to `Collecting` with `Become` and calls `Stash.UnstashAll()`, which puts the stashed messages back at the front of the mailbox in their original order. Anything in the stash is older than what's still in the mailbox, so the query gets answered as if it had arrived on time.

The stash is unbounded by default. A saga only stashes during its short startup, but if it could wait a long time for its first message, set a capacity as described in [Stash](xref:receive-actor-api#stash).

### Finishing: Partial Results, Then Stop

When the deadline fires, the saga marks every supplier that's still `Pending` as `TimedOut` and completes with whatever it has. Waiting longer is exactly what the deadline is there to prevent, and a partial answer on time is usually more useful to the caller than a complete one that's late.

`Complete` sends the result and calls `Context.Stop(Self)`. The job is finished and nothing else needs this actor. Stopping cancels its timers, and any reply that shows up afterwards goes to dead letters.

## Starting One Saga per Request

A parent creates a saga for each request. That's the [child-per-entity pattern](xref:modeling-hierarchies), where the entity is the request:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/Patterns/SagaSamples.cs?name=saga-parent)]

* The saga is named after the request ID, which makes it easy to find in logs. A retry of a request that's still in progress goes to the running saga instead of throwing `InvalidActorNameException`. The saga doesn't start over: it adds the retry's `Sender` to the list of clients waiting for the result, so every `Ask` gets an answer, even though each one comes from its own temporary actor. A retry that arrives just as the saga stops is lost, so the client still needs its own timeout;
* `Forward` passes the request on with the client as `Sender`, so the saga replies straight to the client; and
* The parent's supervisor strategy stops a saga that throws. With the default strategy, a failed saga would restart, lose its progress and go back to waiting for a `RequestQuote` that never comes. Stopping it leaves the client's own timeout, such as an `Ask` timeout, to deal with the missing reply.

## Testing the Saga

`TestProbe`s make good stand-ins for the suppliers. Each one can check the request it received and reply, or stay silent to simulate a supplier that never answers:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/Patterns/SagaSamples.cs?name=saga-test)]

The file also tests that the saga finishes early when every supplier answers, that a retried `Ask` gets the same result as the original, and that a query sent before the request is stashed and answered.

## In Memory or Persisted?

The quote saga keeps its state in memory. If the process crashes mid-quote, the saga is gone and the client's request times out. That's fine here: asking for a quote has no side effects, so the client can just ask again.

Keep a saga in memory when the work is safe to repeat: read-only queries, calls that are idempotent, or jobs the caller will retry.

Persist the saga when it causes side effects that must not be forgotten halfway through, such as charging a card, reserving stock or shipping an order. Make it a [persistent actor](xref:persistent-actors) that persists an event for every step it completes, so that after a crash it recovers its state and carries on from where it stopped.

Persisting doesn't stop a step from running twice. If the process crashes after a step happens but before its event is saved, the recovered saga runs the step again, and redelivering a message can repeat it too. Make every step idempotent, or have the participant deduplicate requests on an ID that stays the same across retries, such as the saga's ID plus the step name.

Two more things change when you persist a saga:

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
