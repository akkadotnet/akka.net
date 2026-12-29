---
uid: receive-actor-api
title: Actor API
---
# Actor API: ReceiveActor and UntypedActor

An actor is a class that owns some state and changes it only in response to messages, processed one at a time. This page covers the API you use to write one: defining the class, creating instances, sending and receiving messages, the lifecycle hooks, stopping actors, and changing behavior at runtime. For the ideas behind the API, read [What is an Actor?](xref:actors) and [Supervision and Monitoring](xref:supervision) first.

## ReceiveActor or UntypedActor?

Akka.NET has two base classes for writing actors. They differ only in how a message reaches your code:

* `UntypedActor` passes every message to a single `OnReceive(object message)` method, and you dispatch on the message type with a C# `switch`; and
* `ReceiveActor` has you register a typed handler per message type with `Receive<T>` in the constructor.

`ReceiveActor` derives from `UntypedActor`, so everything else on this page (lifecycle hooks, `Sender`, `Context`, stashing, supervision) works the same in both. Pick one style per codebase and stay with it.

`ReceiveActor` exists because early versions of C# had no pattern matching. With a modern `switch`, `UntypedActor` is just as readable, has fewer moving parts, and posts higher throughput in benchmarks on .NET 7 and later, where Dynamic PGO optimizes its dispatch better. `ReceiveActor` is still a good fit if you prefer typed handlers with predicates. Where the code differs between the two, the samples below have a tab for each.

## Defining an Actor

Start with the messages. They're the actor's public API, so define them first as immutable `record` types. Keeping commands, which change state, apart from queries, which only read it, makes the protocol easy to scan:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/ActorApi/DefiningActors.cs?name=message-protocol)]

[Messages](xref:designing-messages) must be immutable. A local `Tell` hands the receiver the same object reference the sender holds, so a mutable message is shared state between two actors running on different threads. Akka.NET can't enforce this for you: use records with read-only properties, and `IReadOnlyList<T>` or System.Collections.Immutable for collections.

Here's an actor that handles those messages, in each style:

### [ReceiveActor](#tab/receiveactor)

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/ActorApi/DefiningActors.cs?name=receive-actor)]

Each `Receive<T>` call registers a handler. You can only call the `Receive` methods inside the constructor or inside `Become` (see [Become/Unbecome](#becomeunbecome)). Anywhere else, they throw `InvalidOperationException`.

### [UntypedActor](#tab/untypedactor)

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/ActorApi/DefiningActors.cs?name=untyped-actor)]

The `default` branch matters. Always pass messages you don't handle to `Unhandled`: that's how unexpected messages get logged, and how an unhandled `Terminated` stops the actor (see [Unhandled Messages](#unhandled-messages)).

---

Inside any actor you have:

* `Self` - this actor's own `IActorRef`;
* `Sender` - the `IActorRef` that sent the message currently being processed;
* `Context` - the `IActorContext`, which creates and stops children, watches other actors, switches behavior, and exposes `Context.System`, `Context.Parent` and `Context.GetChildren()`; and
* `SupervisorStrategy()` - override it to decide what happens when one of this actor's children fails. See [Fault Tolerance](xref:fault-tolerance).

Only touch an actor's fields from inside its message handlers and lifecycle hooks. Public methods called by other code, `ContinueWith` callbacks, event handlers and `System.Threading.Timer` callbacks all run on other threads, concurrently with the actor, and reintroduce the race conditions actors are supposed to remove. Bring results back into the actor as messages instead, with [PipeTo](#pipeto) or a [timer](xref:schedulers).

## Creating Actors

You never call an actor's constructor yourself; doing so throws `ActorInitializationException` (the analyzer rule [AK1000](xref:AK1000) catches it at compile time). Akka.NET creates the instance from a `Props` and hands you an `IActorRef`, the only handle you get to the actor.

### Props

`Props` is the recipe for an actor: which class to create, which constructor arguments to pass, and deployment options such as the [dispatcher](xref:dispatchers) or mailbox. It's immutable, so you can share and reuse it. Use one of two forms:

* `Props.Create<MyActor>()` for a parameterless constructor; and
* `Props.Create(() => new MyActor(arg1, arg2))` for a constructor with arguments.

Akka.NET doesn't run that lambda. It reads the constructor and evaluates the arguments once, when you create the `Props`, then reuses those argument values for every instance it builds, including after each restart. Don't pass anything that must be fresh per instance, such as a database connection created inline. The actor's `PostStop` would dispose it, and the restarted instance would get the disposed object back. Create such resources inside the actor, or inject a factory.

Put a static factory method next to the constructor so callers can't get the arguments wrong:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/ActorApi/DefiningActors.cs?name=props-factory)]

If the actor needs services from your dependency injection container, use `resolver.Props<T>()` from Akka.DependencyInjection instead. See [Dependency Injection with Akka.Hosting](../hosting/dependency-injection.md).

### Top-Level Actors With Akka.Hosting

In an application, the `ActorSystem` comes from Akka.Hosting, and you create your top-level actors in `WithActors`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/ActorApi/ActorApiHosting.cs?name=hosting-create-actors)]

`system.ActorOf` creates a top-level actor: a child of the `/user` guardian that lives until you stop it or the `ActorSystem` shuts down. Registering it in the `ActorRegistry` lets the rest of your application inject it as `IRequiredActor<T>`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/ActorApi/ActorApiHosting.cs?name=hosting-required-actor)]

From an `IHostedService` that starts alongside Akka.NET, the actor may not be registered yet when your service starts. Call `await counter.GetAsync(cancellationToken)` there instead of reading `ActorRef`. See [Akka.Hosting](../hosting/index.md) for the full setup.

Outside of a host, such as a small console tool, `ActorSystem.Create("MyActorSystem")` gives you an `ActorSystem` directly and `ActorOf` works the same way. Create one `ActorSystem` per process: each one starts its own dispatchers, scheduler and system actors.

### Child Actors

An actor creates children with `Context.ActorOf`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/ActorApi/DefiningActors.cs?name=create-child)]

The parent supervises the child, and stopping the parent stops the child first. Arrange children so that a failure stays contained to the part of the hierarchy that can recover from it. [Actor Systems](xref:actor-systems) explains how to design the hierarchy, and [Modeling Actor Hierarchies and Child-per-Entity](xref:modeling-hierarchies) shows the most common pattern for it.

`ActorOf` returns immediately and the actor starts asynchronously. You can send to the `IActorRef` right away: messages queue until the actor is ready.

Name your actors, because names show up in actor paths and in every log line:

* Names must be unique among siblings. Reusing the name of a live sibling throws `InvalidActorNameException`;
* Names can't be empty or start with `$`, and may contain only ASCII letters, digits and the characters `"-_.*$+:@&=,!~';()`; and
* If you leave the name out, Akka.NET generates one that starts with `$`.

## Sending Messages

### Tell

`Tell` is fire-and-forget. It puts the message in the target's mailbox and returns immediately, without waiting for the message to be processed. Use it for nearly everything: it never blocks and it's the cheapest way to send.

Inside an actor, `target.Tell(message)` passes `Self` as the sender, so the receiver can reply with `Sender.Tell(...)`. Outside an actor there's no sender, so replies go to dead letters. Pass a sender explicitly with `target.Tell(message, replyTo)` when replies should go somewhere else.

`target.Forward(message)` sends a message on but keeps the original `Sender`, so the final recipient replies straight to whoever started the conversation. The child actor sample above uses it.

Messages from one sender to one receiver arrive in the order they were sent. There's no ordering guarantee across different senders, and delivery is at-most-once. See [Message Delivery Reliability](xref:message-delivery-reliability).

### Ask

`Ask` sends a message and returns a `Task` that completes with the first reply. Use it where non-actor code needs an answer from an actor, such as an HTTP endpoint or a test:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/ActorApi/SendingMessages.cs?name=ask-with-timeout)]

Always pass a timeout. The default, `akka.actor.ask-timeout`, is `infinite`, and `TimeSpan.Zero` also means no timeout (analyzer rule [AK2000](xref:AK2000)). An `Ask` without a timeout waits forever when the target has stopped, doesn't handle the message, or its reply is lost on the network, and in a web application that's a request that never completes. When the timeout expires, the task throws `AskTimeoutException`. If you pass a `CancellationToken` and cancel it, the task is canceled instead.

A few more things to know about `Ask`:

* `Ask<T>` casts the reply to `T`. A reply of any other type faults the task with `ArgumentException`;
* Messages sent with `Ask` get no priority. They wait in the mailbox behind everything already queued;
* Each `Ask` creates a temporary actor to receive the reply, so it costs more than `Tell`. Between actors, prefer `Tell` and handle the reply as an ordinary message; and
* If the request message must carry the reply address, use `Ask<T>(replyTo => new MyRequest(replyTo), timeout, cancellationToken)`.

An actor that throws while handling the request doesn't fail the `Ask`. The caller just waits until the timeout. To fail it on purpose, reply with `Status.Failure`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/ActorApi/SendingMessages.cs?name=reply-with-failure)]

The caller's `await` then throws the `DivideByZeroException` itself.

For when to use `Ask` and what to use inside actors instead, see [Tell vs Ask](xref:tell-vs-ask).

### PipeTo

`PipeTo` turns the result of a `Task` into a message. The handler starts the `Task` and returns right away, and when the `Task` completes, its result (or a `Status.Failure`) is sent to the recipient:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/ActorApi/SendingMessages.cs?name=pipe-to)]

Because the handler doesn't wait, the actor keeps processing messages while the lookup runs, and several lookups can be in flight at once. `Sender` is safe to pass here because it's evaluated when `PipeTo` is called. Reading `Sender`, `Self` or the actor's fields inside a callback that runs later isn't safe (analyzer rule [AK1005](xref:AK1005)).

## Receiving Messages

### Handler Order and Predicates

In a `ReceiveActor`, handlers are tried in the order you register them, and the first match wins:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/ActorApi/ReceivingMessages.cs?name=handler-order)]

Sending that actor `"123456"` replies `long: 123456`, `"abc"` replies `short: abc`, and `42` replies `other: 42`. The rules:

* A predicate narrows a handler. It can go before or after the handler delegate, and when it returns `false`, matching moves on to the next handler;
* `ReceiveAny` and `Receive<object>` without a predicate catch every message, so they must come last. Registering a handler after one throws `InvalidOperationException` in the constructor, which means the actor fails to start; and
* `Receive<T>(Func<T, bool>)` lets the handler itself decide: return `false` and matching continues.

In an `UntypedActor`, the `switch` gives you the same thing: cases match in order, `when` clauses act as predicates, and `default` is the catch-all.

### Async Handlers

Use `ReceiveAsync<T>` in a `ReceiveActor`, or `RunTask` in an `UntypedActor`, to `await` inside a handler:

#### [ReceiveActor](#tab/receiveactor)

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/ActorApi/ReceivingMessages.cs?name=receive-async)]

#### [UntypedActor](#tab/untypedactor)

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/ActorApi/ReceivingMessages.cs?name=untyped-run-task)]

---

While the `Task` runs, the actor's mailbox is suspended. No other user message is processed until the handler finishes (system messages such as a stop request still are), so the actor's state can't change underneath the `await` and replies go out in order. The cost is throughput: the actor handles one message at a time end to end, and a slow `await` holds up everything queued behind it. If the work for different messages can overlap, use [PipeTo](#pipeto) instead.

Three failure modes to watch for:

* If the `Task` throws, the actor fails exactly as if a synchronous handler had thrown, and its supervisor decides what happens next;
* Don't use `ConfigureAwait(false)` in the handler body. The code after it runs outside the actor, where `Sender`, `Context` and the actor's state aren't safe to touch. Libraries you call can use it freely; and
* Never pass an `async` lambda to a plain `Receive<T>`. It compiles to `async void`: the handler returns at the first `await`, the actor moves on to the next message, and exceptions escape supervision (analyzer rule [AK2003](xref:AK2003)).

For work that runs for minutes, don't hold the mailbox at all. [Async/Await, PipeTo and Long-Running Work](xref:async-and-long-running-work) shows how, and compares `await` with `PipeTo`.

### Unhandled Messages

A message that matches no handler goes to `Unhandled(message)`. A `ReceiveActor` calls it for you; in an `UntypedActor`, call it from your `default` branch. The default implementation does two things:

1. It publishes an `UnhandledMessage` to the event stream, where the dead letter logger writes it to the log at Info level. By default only the first 10 dead letters are logged, then logging pauses for 5 minutes (`akka.log-dead-letters` and `akka.log-dead-letters-suspend-duration`); and
2. If the message is a `Terminated` for an actor you watch, it throws `DeathPactException`, and the default supervisor strategy stops your actor.

You can override `Unhandled` to add your own handling. Call `base.Unhandled(message)` to keep both behaviors.

## Actor Lifecycle

![Actor lifecycle](/images/actor_lifecycle.png)

An `IActorRef` points to one incarnation of an actor: a path plus a unique ID. A restart replaces the object behind the same `IActorRef`. A stop ends the incarnation for good, and an actor created later at the same path gets a new ID, so old `IActorRef`s don't reach it.

These are the hooks you can override, with what the defaults do:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/ActorApi/Lifecycle.cs?name=lifecycle-hooks)]

### What a Restart Does

When a handler throws, the actor suspends and its parent's supervisor strategy decides whether to resume, restart, stop or escalate. The default strategy restarts the actor for most exceptions and stops it for `ActorInitializationException`, `ActorKilledException` and `DeathPactException`. A restart works like this:

1. `PreRestart` runs on the failed instance. By default it stops all children and calls `PostStop`;
2. Akka.NET builds a new instance from the same `Props`. The constructor runs again, so fields reset and the actor is back on its initial behavior;
3. `PostRestart` runs on the new instance. By default it calls `PreStart`; and
4. The actor resumes with the next message in its mailbox.

The message that caused the failure is dropped, not retried. The rest of the mailbox survives the restart, and so do stashed messages, which go back into the mailbox. If a message needs retries, catch the exception in the handler and retry there, with a limit so a message that always fails doesn't keep the actor busy forever.

### Keeping Children Across Restarts

By default a restart stops all children and `PreStart` creates them again, so every `IActorRef` other actors held for those children stops working. To keep them, override both restart hooks:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/ActorApi/Lifecycle.cs?name=keep-children-on-restart)]

The children still restart along with their parent, but they keep their `IActorRef`s.

If an actor can't get everything it needs through its constructor, start it in a "waiting" behavior that stashes everything except an initialization message, then switch behavior when that message arrives. [Become/Unbecome](#becomeunbecome) and [Stash](#stash) below cover both halves.

## Lifecycle Monitoring (DeathWatch)

To find out when another actor stops, watch it:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/ActorApi/Lifecycle.cs?name=deathwatch)]

After `Context.Watch(target)`, you get a `Terminated` message when the target stops for good. Restarts don't count. Some details:

* You get `Terminated` even if the target was already dead when you called `Watch`;
* An unhandled `Terminated` throws `DeathPactException` and stops the watcher, which suits actors that can't work without the one they watch;
* `Context.Unwatch(target)` stops the notification, including a `Terminated` already sitting in the mailbox;
* `Context.WatchWith(target, message)` delivers your own message in place of `Terminated`; and
* Watching works across the network, and also fires when the node hosting the target is lost. See [Remote DeathWatch](xref:remote-deathwatch).

## Stopping Actors

There are three ways to stop an actor, depending on when it should stop:

| You want the actor to stop | Use | What happens to queued messages |
|---|---|---|
| Right after its current message | `Context.Stop(actorRef)` | Sent to dead letters |
| After the messages already queued | `actorRef.Tell(PoisonPill.Instance)` | Processed first, since `PoisonPill` queues like any other message |
| As a failure its supervisor handles | `actorRef.Tell(Kill.Instance)` | The actor throws `ActorKilledException`, and the default supervisor strategy stops it |

An actor stops its children or itself through `Context`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/ActorApi/Lifecycle.cs?name=stopping)]

Code outside the actor sends a message:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/ActorApi/Lifecycle.cs?name=poison-pill-and-kill)]

Stopping is asynchronous, and `Stop` returns before the actor is gone. The actor finishes its current message, stops all of its children and waits for each one to terminate, then runs `PostStop`, sends its remaining messages to dead letters, and notifies its watchers and parent. A child stuck in a long-running handler holds up its parent's stop until that handler returns.

The stopped actor's name stays reserved until its parent processes the termination. If you create a replacement with the same name right after calling `Stop`, you'll get `InvalidActorNameException`. Watch the old actor and create the replacement when `Terminated` arrives.

To shut down the whole `ActorSystem` cleanly, use [Coordinated Shutdown](xref:coordinated-shutdown). Akka.Hosting runs it for you when the host stops.

### GracefulStop

`GracefulStop` sends a stop message, waits for the actor to terminate, and tells you whether it did. Use it to stop actors in a specific order:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/ActorApi/Lifecycle.cs?name=graceful-stop)]

It sends `PoisonPill` by default, or the message you pass as a third argument if the actor has its own shutdown protocol. The task returns `true` once the actor has terminated, after its `PostStop` has run, and `false` if the timeout expires first. It doesn't throw on timeout.

Call `GracefulStop` from outside the actor, such as shutdown code or tests. An actor that awaits `Self.GracefulStop()` inside `ReceiveAsync` deadlocks, because its stop message is stuck behind the handler that's waiting for it (analyzer rule [AK1002](xref:AK1002)).

## Become/Unbecome

Many actors move through states: a connection is disconnected or connected, an order is open, paid or shipped. Tracking that with flags means every handler starts with the same `if` checks. `Become` swaps the actor's entire set of handlers instead:

### [ReceiveActor](#tab/receiveactor)

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/ActorApi/Behaviors.cs?name=become-receive)]

### [UntypedActor](#tab/untypedactor)

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/ActorApi/Behaviors.cs?name=become-untyped)]

---

`Become` replaces the current behavior, starting with the next message. The actor stays in the new behavior until it calls `Become` again or restarts. A restart always returns it to the initial behavior, because the constructor runs again.

`BecomeStacked` pushes a behavior on top of the current one, and `UnbecomeStacked` pops it to return to whatever was active before:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/ActorApi/Behaviors.cs?name=become-stacked)]

Every `BecomeStacked` needs a matching `UnbecomeStacked`, or the stack grows with each push and leaks memory. Use plain `Become` unless you specifically need "go back to the previous behavior". For state machines with many states, data per state and state timeouts, see [Finite State Machines](xref:fsm).

## Stash

Sometimes a message arrives that the actor can't handle yet: it isn't connected, or it's still waiting for its initialization data. Dropping the message loses it. The stash holds on to it until the actor is ready:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/ActorApi/Behaviors.cs?name=stash)]

* Implement `IWithStash` and its `Stash` property, and Akka.NET assigns the property when it creates the actor. It works the same on an `UntypedActor`, or you can derive from `UntypedActorWithStash`;
* `Stash.Stash()` saves the current message. `Stash.UnstashAll()` puts every stashed message back at the front of the mailbox, in its original order and with its original `Sender`. `Stash.Unstash()` returns only the oldest one;
* Stashing the same message twice throws `IllegalActorStateException`;
* Stashed messages survive a restart, because they go back into the mailbox before the new instance starts. When the actor stops, they go to dead letters; and
* `IWithStash` asks for a deque-based mailbox automatically. See [Mailboxes](xref:mailboxes) if you configure mailboxes yourself.

The stash is unbounded by default (`stash-capacity = -1`), so an actor that keeps stashing and never calls `UnstashAll` grows until the process runs out of memory. Set a limit with `Props.WithStashCapacity`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/ActorApi/Behaviors.cs?name=stash-capacity)]

or in the actor's deployment configuration:

```hocon
akka.actor.deployment {
  /buffering {
    stash-capacity = 100
  }
}
```

A `Stash()` call beyond the limit throws `StashOverflowException` inside the handler, and the actor's supervisor handles it like any other failure. `Stash.Count`, `Stash.Capacity` and `Stash.IsFull` let you check before you stash. Actors that implement `IWithUnboundedStash` ignore the capacity setting.

## Finding Actors by Path

Pass `IActorRef`s around instead of looking actors up: through constructor arguments, inside messages, or with `IRequiredActor<T>`. An `IActorRef` is cheap to send, works across the network, and can be watched.

When all you have is a path, such as on first contact with a remote `ActorSystem`, use an `ActorSelection`:

* `Context.ActorSelection("/user/orders/order-42")` starts from the root, and `Context.ActorSelection("../sibling")` starts from the current actor;
* Path elements can contain wildcards, so `Context.ActorSelection("/user/workers/*").Tell(message)` sends to every match; and
* A remote path includes the address: `akka.tcp://MyActorSystem@10.0.0.5:4053/user/orders`.

A selection is resolved again for every message you send through it, and a message with no matching actor goes to dead letters. A selection can't be watched, so resolve it to an `IActorRef` first:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/ActorApi/FindingActors.cs?name=resolve-one)]

`ResolveOne` sends an `Identify` message, which every actor answers automatically with an `ActorIdentity`. Inside an actor, you can send `Identify` yourself and handle the `ActorIdentity` reply as an ordinary message. [Actor References, Paths and Addresses](xref:addressing) explains paths in detail.

## Timers and Receive Timeouts

To send an actor a message later or on a schedule, implement `IWithTimers` and use its `Timers` property. Timers are canceled automatically when the actor stops. To get a message after a period with no traffic, call `Context.SetReceiveTimeout`. [Scheduling Future and Recurring Messages](xref:schedulers) covers both.

## Testing Actors

Test your actors with the same Akka.Hosting configuration your application uses. See [Testing with Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md) for that, and [Testing Actor Systems](xref:testing-actor-systems) for `TestProbe`, `ExpectMsgAsync` and the rest of Akka.TestKit.

## Further Reading

1. For the guided version, see Bootcamp: ["Our First Akka.NET Application"](https://petabridge.com/bootcamp/lessons/unit-0/first-akkadotnet-app/) and ["Effective Actor Messaging"](https://petabridge.com/bootcamp/lessons/unit-0/effective-actor-messaging/)
2. Bootcamp: ["Behavior Switching and Receive Timeouts"](https://petabridge.com/bootcamp/lessons/unit-1/behavior-switching/)
3. Bootcamp: ["Working with Child Actors"](https://petabridge.com/bootcamp/lessons/unit-1/child-actors/)
4. Bootcamp: ["Actors and Async / Await"](https://petabridge.com/bootcamp/lessons/unit-1/async-await-actors/)
5. Bootcamp: ["Writing Sagas with Actors, Message Stashing, and IWithTimers"](https://petabridge.com/bootcamp/lessons/unit-1/akkadotnet-sagas/)
6. [Supervision and Monitoring](xref:supervision) and [Fault Tolerance](xref:fault-tolerance)
7. [Akka.Hosting](../hosting/index.md)
8. [Scheduling Future and Recurring Messages](xref:schedulers)
9. [Finite State Machines](xref:fsm)
10. ["Why IActorRef.Tell Doesn't Return a Task"](https://petabridge.com/blog/actorref-tell-ask/)
11. ["How Akka.NET Actors Process Messages"](https://petabridge.com/blog/how-akkadotnet-actors-process-messages/)
12. ["Async / Await vs. PipeTo&lt;T&gt; in Akka.NET Actors"](https://petabridge.com/blog/async-await-vs-pipeto/)
13. ["Managing Long-Running Tasks Inside Akka.NET Actors"](https://petabridge.com/blog/akkadotnet-long-running-tasks/), with the runnable [long-running-tasks sample](https://github.com/petabridge/akkadotnet-code-samples/tree/master/src/async/long-running-tasks)
14. ["Akka.NET Actors' Hidden Super Power: Behavior Switching"](https://petabridge.com/blog/akka-actor-behavior-switching/)
15. [".NET 7.0's Performance Improvements with Dynamic PGO are Incredible"](https://petabridge.com/blog/dotnet7-pgo-performance-improvements/), which compares `UntypedActor` and `ReceiveActor` throughput
