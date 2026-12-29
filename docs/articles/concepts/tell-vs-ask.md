---
uid: tell-vs-ask
title: Tell vs Ask
---

# Tell vs Ask

There are two ways to send a message to an actor. `Tell` is fire-and-forget: it drops the message off and moves on. `Ask` is request-response: it sends the message and hands you a `Task` that completes when the actor replies.

`Tell` should be your default, and between actors it should be almost the only thing you use. `Ask` belongs at the edge of your application, where code that isn't an actor needs an answer from one. Here's why, and what to do instead when one actor needs a reply from another.

## Tell

`Tell` returns as soon as the message is handed off: into the [mailbox](xref:mailboxes) for a local actor, or to the [remoting transport](xref:remote-transports) for a remote one. It doesn't wait for the actor to process the message, and there's no `Task` to await. You also get no confirmation that the message arrived or was processed - delivery is at-most-once (see [Message Delivery Reliability](xref:message-delivery-reliability)).

When you call `Tell` from inside an actor, Akka.NET passes `Self` as the sender. The receiving actor can reply with `Sender.Tell(...)`, and the reply shows up in your mailbox as an ordinary message. From outside an actor there's no sender, so replies go to dead letters unless you pass a sender explicitly.

### Why Doesn't `Tell` Return a `Task`?

It's one of the first questions people ask: if `Tell` is asynchronous, why is it a `void` method? A `Task` returned from `Tell` could only mean one of two things:

1. The message was handed off. `Tell` returning already tells you that, so the `Task` would add overhead to the hottest path in Akka.NET and say nothing new; or
2. The actor finished processing the message. That turns every `Tell` into an `Ask`, and every sender ends up waiting on its receiver.

Senders that don't wait are what let the receiver deal with messages on its own schedule. A busy actor can work through a backlog in batches, an actor that isn't ready yet can stash a message and come back to it, and an actor can crash and restart without any of its senders noticing. ["Why IActorRef.Tell Doesn't Return a Task"](https://petabridge.com/blog/actorref-tell-ask/) goes through the reasoning in depth.

## Ask

`Ask` creates a temporary actor, sends your message with that temporary actor as the sender, and returns a `Task<T>`. The first reply sent to the temporary actor completes the `Task`.

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Concepts/TellVsAskSamples.cs?name=tell-and-ask)]

Always give `Ask` a timeout. The default, `akka.actor.ask-timeout`, is infinite, and so is `TimeSpan.Zero` (analyzer rule [AK2000](xref:AK2000) flags that one). If the target has stopped, doesn't handle the message, or never replies, an `Ask` without a timeout waits forever. With a timeout, the `Task` throws `AskTimeoutException` instead. That only means no reply arrived in time: the request may still have been processed, or be processed later.

### Why Ask Costs More

Every `Ask` creates and registers a temporary actor, allocates a `Task`, starts a timeout timer, and then waits for a full round trip. `Tell` does none of that. The Petabridge blog post linked above puts it at roughly 500,000 messages per second with `Ask` against 7 to 8 million with `Tell`.

The bigger cost is usually the waiting. A caller that awaits each reply before sending the next request can never go faster than one round trip per message.

## Ask Inside an Actor

An actor processes one message at a time. If it awaits an `Ask` inside `ReceiveAsync`, Akka.NET suspends its mailbox until the `Task` completes, so nothing else gets processed in the meantime. Blocking on `.Result` or `.Wait()` has the same effect and ties up a thread-pool thread on top of it. Request-response blocks the actor even when it doesn't block a thread: until the reply arrives, the actor isn't serving anyone else.

That's slow, and it can deadlock. Here are two actors that ask each other for information while handling a message:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Concepts/TellVsAskSamples.cs?name=ask-deadlock)]

`BlockingOrdersActor` asks `BlockingCreditActor` for a credit check and waits. `BlockingCreditActor` then asks `BlockingOrdersActor` for its open order total and waits too. That request sits in the orders actor's mailbox, which stays suspended until the credit check finishes. Neither actor can answer the other. Both `Ask` calls time out inside their `ReceiveAsync` handlers, so both actors crash and get restarted by their [supervisors](xref:supervision), and the customer who placed the order never hears back. Without the timeouts, both actors would wait forever.

The cycle can involve more than two actors, and it's easy to build one by accident as a system grows. An actor that asks itself deadlocks every time.

> [!WARNING]
> A timeout turns a deadlock into a failure you can see. It doesn't fix the design. If two actors need to talk to each other while handling a message, use one of the alternatives below.

## When Ask Is the Right Tool

None of this means "never use `Ask`" - it just shouldn't be the default. `Ask` fits where the caller isn't an actor and can't continue without an answer: an ASP.NET Core endpoint that has to return a response, a hosted service, a console application, or a test. That code already runs on `Task`s, so `Ask` slots right in. In an [Akka.Hosting](xref:akka-hosting) application, inject the actor as `IRequiredActor<T>` and `Ask` it:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Concepts/TellVsAskSamples.cs?name=ask-at-the-edge)]

`GetAsync` waits until the actor has been registered, so the service works even if it's called while the host is still starting. Pass the caller's `CancellationToken` to `Ask` as well, so an abandoned HTTP request or a host shutdown stops the wait. As a backstop, `WithActorAskTimeout(TimeSpan)` on the `AkkaConfigurationBuilder` sets a default for any `Ask` that doesn't specify a timeout.

For complete ASP.NET Core examples, see [ASP.NET Core](xref:aspnet-core-scenario). For what can go wrong with `Ask` during startup, see [Akka.Hosting Lifecycle and Shutdown](xref:hosting-lifecycle#ask-without-a-timeout).

## Alternatives Inside Actors

### Reply to `Sender`

The simplest option is to `Tell` the request and handle the reply as just another message. The receiver replies to `Sender`, which is the requesting actor:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Concepts/TellVsAskSamples.cs?name=reply-to-sender)]

`OrdersActor` records who placed each order, sends the credit request, and goes back to its mailbox. While the credit check is in flight it can take more orders or handle the reply to an earlier one. When `CreditReserved` or `CreditDenied` arrives, it looks the order up by ID and tells whoever asked. A retried `PlaceOrder` for a pending order doesn't start a second credit check, and `CreditActor` never reserves credit twice for one order ID.

The [timer](xref:schedulers) started with `IWithTimers` covers the case where no decision comes back in time, so `_pending` can't grow forever. A timeout doesn't say what happened, though: the credit may have been reserved and the reply lost or late. So `OrdersActor` answers `OrderUnconfirmed`, not `OrderRejected`, and the client can safely place the same order again: `CreditActor` recognizes the order ID and gives the same answer without reserving twice. If the client never retries, the credit stays reserved, so a real application would also expire or cancel reservations nobody confirmed.

The order ID in every message is what ties a reply to its request. [Designing Messages](xref:designing-messages#correlate-requests-and-replies) covers correlation IDs in more detail.

### PipeTo

Sometimes the thing you need to call only does request-response: a `Task`-returning API, or an actor whose protocol you don't control. Start the `Task`, then use `PipeTo` to deliver its result as a message instead of awaiting it:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Concepts/TellVsAskSamples.cs?name=ask-pipe-to)]

The handler returns immediately, so `ShippingActor` keeps processing messages and can have several quotes in flight at once. The `Task` becomes one more source of messages for the actor. If the `Ask` times out or fails, the requester gets a `Status.Failure`. `Sender` is safe here because it's read when `PipeTo` is called, not when the `Task` completes. See [PipeTo](xref:receive-actor-api#pipeto) in the Actor API reference for more.

### Per-Request Worker Actors

When one request needs answers from several actors, or goes through several steps, give each request its own short-lived child actor:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Concepts/TellVsAskSamples.cs?name=per-request-worker)]

`QuoteActor` stays simple: it creates a `QuoteWorker` for each request and moves on. The worker sends both requests at once, collects the replies as they arrive, answers the original sender, and stops itself. If the replies don't all arrive before the deadline, a single timer makes the worker answer anyway and stop, instead of living forever. It's a timer rather than `ReceiveTimeout`, which starts over with every message the actor receives.

Each worker holds the state for exactly one request, so there's no dictionary of pending requests to clean up, and one slow request can't hold up the others.

## Further Reading

1. For the guided version, see Bootcamp: ["Effective Actor Messaging"](https://petabridge.com/bootcamp/lessons/unit-0/effective-actor-messaging/)
2. [Actor API: Sending Messages](xref:receive-actor-api#sending-messages)
3. [Designing Messages](xref:designing-messages)
4. [Common Beginner Mistakes](xref:common-mistakes)
5. ["Why IActorRef.Tell Doesn't Return a Task"](https://petabridge.com/blog/actorref-tell-ask/)
6. ["Async / Await vs. PipeTo&lt;T&gt; in Akka.NET Actors"](https://petabridge.com/blog/async-await-vs-pipeto/)
