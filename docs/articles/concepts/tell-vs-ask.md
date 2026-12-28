---
uid: tell-vs-ask
title: Tell vs Ask
---

# Tell vs Ask

There are two ways to send a message to an actor. `Tell` drops the message in the actor's mailbox and moves on. `Ask` sends the message and gives you a `Task` that completes when the actor replies.

Use `Tell` by default, and between actors use it almost exclusively. Use `Ask` at the edge of your application, where code that isn't an actor needs an answer from one. This page explains why, and what to do inside an actor when you need a reply.

## Tell

`Tell` returns as soon as the message is handed off: into the mailbox for a local actor, or to the remoting transport for a remote one. It doesn't wait for the actor to process the message, and there's no `Task` to await. There's no confirmation that the message arrived or was processed, because delivery is at-most-once (see [Message Delivery Reliability](xref:message-delivery-reliability)).

When you call `Tell` from inside an actor, Akka.NET passes `Self` as the sender. The receiving actor can reply with `Sender.Tell(...)`, and the reply arrives in your mailbox as an ordinary message. From outside an actor there's no sender, so replies go to dead letters unless you pass a sender explicitly.

People often ask why `Tell` doesn't return a `Task`. A `Task` that completes when the message is enqueued wouldn't tell you anything useful. A `Task` that completes when the message is processed would turn every send into a request and a response, and the sender would be stuck waiting on the receiver. Because senders don't wait, a busy actor can work through a backlog at its own pace or stash messages it can't handle yet, and it can restart without its senders noticing. ["Why IActorRef.Tell Doesn't Return a Task"](https://petabridge.com/blog/actorref-tell-ask/) covers the reasoning in depth.

## Ask

`Ask` creates a temporary actor, sends your message with that temporary actor as the sender, and returns a `Task<T>`. The first reply sent to the temporary actor completes the `Task`.

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Concepts/TellVsAskSamples.cs?name=tell-and-ask)]

Always give `Ask` a timeout. The default, `akka.actor.ask-timeout`, is infinite, and so is `TimeSpan.Zero` (analyzer rule [AK2000](xref:AK2000) flags that one). If the target has stopped, doesn't handle the message, or never replies, an `Ask` without a timeout waits forever. With a timeout, the `Task` throws `AskTimeoutException` instead.

### Why Ask Costs More

Every `Ask` creates and registers a temporary actor, allocates a `Task`, starts a timeout timer, and then waits for a full round trip. `Tell` does none of that. The Petabridge blog post linked above puts it at roughly 500,000 messages per second with `Ask` against 7 to 8 million with `Tell`. Your numbers will depend on your hardware and your actors, so treat it as a rough order of magnitude rather than a benchmark.

The bigger cost is often the waiting. A caller that awaits each reply before sending the next request can never go faster than one round trip per message.

## Ask Inside an Actor

An actor processes one message at a time. If it awaits an `Ask` inside `ReceiveAsync`, Akka.NET suspends its mailbox until the `Task` completes, so no other message gets processed in the meantime. If it blocks on `.Result` or `.Wait()` instead, the effect is the same, and it also ties up a thread-pool thread. Either way, the actor stops serving everyone else until the reply arrives.

That's slow, and it can deadlock. Here are two actors that ask each other for information while handling a message:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Concepts/TellVsAskSamples.cs?name=ask-deadlock)]

`BlockingOrdersActor` asks `BlockingCreditActor` for a credit check and waits. `BlockingCreditActor` then asks `BlockingOrdersActor` for its open order total and waits too. That request sits in the orders actor's mailbox, which is suspended until the credit check finishes. Neither actor can answer the other. Both `Ask` calls time out, each inside a `ReceiveAsync` handler, so both actors crash and are restarted by their supervisors, and the customer who placed the order never gets a reply. Without the timeouts, both actors would wait forever.

The cycle can be longer than two actors, and it's easy to create by accident as a system grows. An actor that asks itself deadlocks every time.

> [!WARNING]
> A timeout turns a deadlock into a failure you can see, but it doesn't fix the design. If two actors need to talk to each other while handling a message, use one of the alternatives below.

## When Ask Is the Right Tool

`Ask` fits where the caller isn't an actor and needs an answer before it can continue: an ASP.NET Core endpoint that has to return a response, a hosted service, a console application, or a test. In an Akka.Hosting application, inject the actor as `IRequiredActor<T>` and `Ask` it:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Concepts/TellVsAskSamples.cs?name=ask-at-the-edge)]

`GetAsync` waits until the actor has been registered, so the service works even if it's called while the host is still starting. Pass the caller's `CancellationToken` to `Ask` as well, so an abandoned HTTP request or a host shutdown stops the wait. As a safety net, `WithActorAskTimeout(TimeSpan)` on the `AkkaConfigurationBuilder` sets a default for any `Ask` that doesn't specify a timeout.

For complete ASP.NET Core examples, see [ASP.NET Core](xref:aspnet-core-scenario). For what can go wrong with `Ask` during startup, see [Akka.Hosting Lifecycle and Shutdown](xref:hosting-lifecycle#ask-without-a-timeout).

## Alternatives Inside Actors

### Reply to `Sender`

The simplest alternative is to `Tell` the request and handle the reply as another message. The receiver replies to `Sender`, which is the requesting actor:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Concepts/TellVsAskSamples.cs?name=reply-to-sender)]

`OrdersActor` records who placed each order, sends the credit request, and goes back to its mailbox. While the credit check is in flight it can accept more orders, answer queries, or handle a reply to an earlier request. When `CreditReserved` or `CreditDenied` arrives, it looks up the order by ID and tells the original requester. A timer started with `IWithTimers` rejects the order if no decision arrives in time, so `_pending` can't grow forever, and a late reply finds nothing to complete and is ignored.

The order ID in every message is what ties a reply to its request. [Designing Messages](xref:designing-messages#correlate-requests-and-replies) covers correlation IDs in more detail.

### PipeTo

Sometimes the thing you need to call only offers request and response: a `Task`-returning API, or an actor whose protocol you don't control. Start the `Task`, then use `PipeTo` to deliver the result as a message instead of awaiting it:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Concepts/TellVsAskSamples.cs?name=ask-pipe-to)]

The handler returns immediately, so `ShippingActor` keeps processing messages and several quotes can be in flight at once. If the `Ask` times out or fails, the requester gets a `Status.Failure`. `Sender` is safe here because it's read when `PipeTo` is called, not when the `Task` completes. See [PipeTo](xref:receive-actor-api#pipeto) in the Actor API reference for more.

### Per-Request Worker Actors

When one request needs answers from several actors, or goes through several steps, give each request its own short-lived child actor:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Concepts/TellVsAskSamples.cs?name=per-request-worker)]

`QuoteActor` stays simple: it creates a `QuoteWorker` for each request and moves on. The worker sends both requests at once, collects the replies as they arrive, answers the original sender, and stops itself. The receive timeout makes sure a worker whose replies never arrive still answers and stops, instead of living forever.

Each worker holds the state for one request, so there's no dictionary of pending requests to clean up, and one slow request can't hold up the others.

## Further Reading

1. [Actor API: Sending Messages](xref:receive-actor-api#sending-messages)
2. [Designing Messages](xref:designing-messages)
3. [Common Beginner Mistakes](xref:common-mistakes)
4. ["Why IActorRef.Tell Doesn't Return a Task"](https://petabridge.com/blog/actorref-tell-ask/)
5. ["Async / Await vs. PipeTo&lt;T&gt; in Akka.NET Actors"](https://petabridge.com/blog/async-await-vs-pipeto/)
6. Bootcamp: ["Effective Actor Messaging"](https://petabridge.com/bootcamp/lessons/unit-0/effective-actor-messaging/)
