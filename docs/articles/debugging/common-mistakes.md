---
uid: common-mistakes
title: Common Beginner Mistakes
---

# Common Beginner Mistakes

Most people who are new to Akka.NET run into the same handful of mistakes. Each section below starts with the symptom you'll see, then covers why it happens and how to fix it.

Several of these mistakes have an analyzer rule. [Akka.Analyzers](xref:akka-analyzers) ships with the `Akka` package and reports them when you compile, so check your build warnings first. For problems specific to starting an Akka.Hosting application, see [What Goes Wrong at Startup](xref:hosting-lifecycle#what-goes-wrong-at-startup).

* [Creating an Actor With `new`](#creating-an-actor-with-new)
* [Creating Children With `Context.System.ActorOf`](#creating-children-with-contextsystemactorof)
* [Child Actors That Never Stop](#child-actors-that-never-stop)
* [Tracking Children Without `Context.Watch`](#tracking-children-without-contextwatch)
* [Mutable Messages](#mutable-messages)
* [Using `Ask` Between Actors](#using-ask-between-actors)
* [Blocking Inside an Actor](#blocking-inside-an-actor)
* [Passing an `async` Lambda to `Receive`](#passing-an-async-lambda-to-receive)
* [Reading `Sender` or `Self` in a Callback](#reading-sender-or-self-in-a-callback)
* [Using the Scheduler Instead of `IWithTimers`](#using-the-scheduler-instead-of-iwithtimers)
* [Expecting a Restart to Keep State](#expecting-a-restart-to-keep-state)
* [Reading `IRequiredActor<T>.ActorRef` Too Early](#reading-irequiredactortactorref-too-early)
* [Logging With `Console.WriteLine`](#logging-with-consolewriteline)
* [Looking Up Actors by Path](#looking-up-actors-by-path)

## Creating an Actor With `new`

You'll see a compile error, or at runtime an `ActorInitializationException` that says not to create actors with `new`.

An actor isn't usable as a plain object. It needs a mailbox, a parent to supervise it, and a context that Akka.NET sets up before the constructor runs, and the only handle anyone else gets is its `IActorRef`. So you never call the constructor yourself. You give Akka.NET a `Props` that says how to build the actor, and Akka.NET calls the constructor, including again after a restart:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Debugging/CommonMistakesSamples.cs?name=props-and-children)]

Analyzer rule: [AK1000](xref:AK1000).

## Creating Children With `Context.System.ActorOf`

The actor you meant to create as a child shows up at `/user/<name>` instead of under its parent. It keeps running after the parent stops, the parent's supervisor strategy doesn't apply to it, and two parents creating a child with the same name collide with an `InvalidActorNameException`.

`Context.System.ActorOf` creates a top-level actor, a child of the `/user` guardian, no matter where you call it from. Use `Context.ActorOf`, as in the sample above, to create a child of the current actor.

Analyzer rule: [AK1008](xref:AK1008).

## Child Actors That Never Stop

Memory use grows steadily, and a memory dump shows thousands of actors for users, sessions or orders that finished long ago.

Actors aren't garbage collected. An actor lives until something stops it, even if nothing holds its `IActorRef` any more. A parent that creates a child per entity and never stops them keeps every one of them forever.

Give each child a way to stop. A receive timeout is the usual way to notice that a child is idle, but if a parent forwards messages to it, don't call `Context.Stop(Self)` when the timeout fires. Messages already in the child's mailbox are lost, and so are any the parent forwards before it learns that the child has stopped. Have the child ask its parent to stop it instead:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Debugging/CommonMistakesSamples.cs?name=passivate-idle-child)]

The parent sends the child a `PoisonPill`, holds new messages until the child has terminated, and then delivers them to a new child. That code is in the next section.

If your entities are spread across a cluster, [Cluster Sharding](xref:cluster-sharding) does this handoff for you, and passivates idle entities automatically unless remember-entities is on.

## Tracking Children Without `Context.Watch`

The parent keeps forwarding messages to a child that has stopped. The messages go to dead letters, which are logged at INFO level ("Message ... was not delivered"). By default Akka.NET logs only 10 of them (`akka.log-dead-letters`) and then stops for five minutes, so you can lose far more than the log shows.

A parent that keeps its children in a dictionary only knows a child has stopped if it watches the child. Without `Context.Watch`, the dictionary keeps the `IActorRef` of a stopped child, and everything sent to it goes to dead letters.

Watch each child when you create it, and remove it when its `Terminated` message arrives:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Debugging/CommonMistakesSamples.cs?name=watch-tracked-children)]

Because the parent only removes a session after `Terminated`, it never tries to create a new child while the old one with the same name is still stopping. The `_stopping` buffer is the parent's half of the handoff above. If you don't need a dictionary at all, `Context.Child(name)` looks a child up by name and returns `ActorRefs.Nobody` when there's no such child. See [Lifecycle Monitoring (DeathWatch)](xref:receive-actor-api#lifecycle-monitoring-deathwatch).

## Mutable Messages

Values change after you've sent them. Bugs appear only under load, can't be reproduced in a debugger, and behave differently once the actors run on different nodes.

A local `Tell` passes a reference, not a copy. A message with public setters or a `List<T>` property becomes shared state between every actor that holds it:

```csharp
// DON'T
public class OrderPlaced
{
    public string OrderId { get; set; }
    public List<string> Skus { get; set; }
}
```

If you catch yourself adding a `lock` inside an actor, a message like this is usually the reason. Use records and immutable collections, and copy any mutable collection the caller hands you:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Debugging/CommonMistakesSamples.cs?name=immutable-message)]

[Designing Messages](xref:designing-messages#make-messages-immutable) explains this in more detail.

## Using `Ask` Between Actors

Throughput is far lower than you expected, `AskTimeoutException`s appear under load, or two actors stop responding until both time out.

`Ask` is much more expensive than `Tell`, and an actor that awaits one can't process anything else until the reply arrives. Two actors that ask each other deadlock.

Between actors, `Tell` the request and handle the reply as a message. If you have to call something that only supports request and response, pipe the result back instead of awaiting it:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Concepts/TellVsAskSamples.cs?name=ask-pipe-to)]

[Tell vs Ask](xref:tell-vs-ask) walks through the deadlock and the alternatives. Analyzer rule [AK2000](xref:AK2000) catches one related mistake: an `Ask` with a `TimeSpan.Zero` timeout, which waits forever.

## Blocking Inside an Actor

Everything slows down at once. Actors that have nothing to do with each other stop responding, `Ask` calls time out across the application, and the thread pool keeps adding threads.

The default dispatcher runs actors on the .NET thread pool, the same one ASP.NET Core and your `Task`s use. A handler that calls `.Result`, `.Wait()`, `Thread.Sleep` or synchronous I/O holds a pool thread for the whole time it waits, and the pool adds threads slowly. Block enough pool threads and actors stall along with the rest of the application. The blocked actor can't process anything else either, system messages included.

Start the work as a `Task` and use `PipeTo` to turn the result into a message:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/ActorApi/SendingMessages.cs?name=pipe-to)]

If the actor has to finish one message before it starts the next, use `ReceiveAsync` and `await`, which suspends the actor's mailbox without holding a thread. Blocking in a constructor or `PreStart` has its own consequences, covered in [Blocking in an Actor's Constructor](xref:hosting-lifecycle#blocking-in-an-actors-constructor).

## Passing an `async` Lambda to `Receive`

Messages get processed out of order or at the same time, replies go missing, and you may see `NotSupportedException: There is no active ActorContext`.

`Receive<T>` takes an `Action<T>`, so an `async` lambda becomes an `async void` method. The handler returns at its first `await`, and the actor moves on to the next message while the rest of the handler is still running. When the rest does run, it's outside the actor, so `Sender`, `Self` and `Context` aren't available. An exception thrown there never reaches the actor's supervisor: it's an unhandled exception on a thread pool thread, and on .NET that crashes the whole process.

Use `ReceiveAsync<T>` for handlers that `await`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Debugging/CommonMistakesSamples.cs?name=receive-async)]

Analyzer rules: [AK2003](xref:AK2003) for `ReceiveActor`, [AK2004](xref:AK2004) for the actor DSL, and [AK2005](xref:AK2005) for `Command` in `ReceivePersistentActor`.

## Reading `Sender` or `Self` in a Callback

A reply goes to the wrong actor or to dead letters, or the callback throws `NotSupportedException: There is no active ActorContext`.

`Sender` belongs to the message the actor is processing right now. A callback that runs later, after a third-party library has resumed on another thread, can run while the actor is on a different message, or outside the actor entirely. `Sender` then points to someone else, or can't be read at all.

Read `Sender` and `Self` into local variables while you're still handling the message, and use those in the callback:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Debugging/CommonMistakesSamples.cs?name=capture-sender)]

`task.PipeTo(Sender)` is safe without a local, because `Sender` is read when `PipeTo` is called.

Analyzer rule: [AK1005](xref:AK1005).

## Using the Scheduler Instead of `IWithTimers`

Scheduled messages keep arriving after the actor restarted, so ticks double up. After the actor stops, they pile up in dead letters, and memory use creeps up in actors that restart often.

`Context.System.Scheduler.ScheduleTellRepeatedly` and `ScheduleTellOnce` aren't tied to the actor's lifecycle. Each restart starts another timer, and nothing cancels the old ones unless you do it yourself.

Implement `IWithTimers` and use its `Timers` property. Akka.NET cancels those timers when the actor stops or restarts, and starting a timer with a key that's already in use replaces the old one:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Debugging/CommonMistakesSamples.cs?name=with-timers)]

Don't start timers in `PreRestart`. Akka.NET cancels the actor's timers just before `PreRestart` runs, so a timer started there is never canceled: the new instance discards its messages, and a periodic one keeps firing in the background. Start timers in `PreStart` or `PostRestart` instead.

Analyzer rules: [AK1004](xref:AK1004) for the raw scheduler calls, and [AK1007](xref:AK1007) for timers started in `PreRestart`. [Scheduling Future and Recurring Messages](xref:schedulers) covers timers in full.

## Expecting a Restart to Keep State

After an exception, the actor's counters are back to zero, its cache is empty, and the message that caused the failure is gone.

A restart throws away the failed actor instance and builds a new one from the same `Props`. The constructor runs again, so every field starts over, and the default `PreRestart` also stops all of the actor's children. That's on purpose: the failure may have left the old state inconsistent. The message that caused the failure isn't retried.

Don't throw for failures you expect. If bad input or a failed call to another service is part of normal operation, handle it in the handler and reply, so the actor keeps its state:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Debugging/CommonMistakesSamples.cs?name=handle-expected-failures)]

Let unexpected exceptions crash the actor, since that's what restarts are for. State that has to survive restarts, and process crashes too, belongs in [Akka.Persistence](xref:persistent-actors) or a database. [What a Restart Does](xref:receive-actor-api#what-a-restart-does) describes the full restart sequence.

## Reading `IRequiredActor<T>.ActorRef` Too Early

The host fails to start with a `MissingActorRegistryEntryException`.

`IRequiredActor<T>.ActorRef` throws if the actor hasn't been registered yet. That happens when a hosted service reads it before Akka.Hosting has run your `WithActors` delegates.

In hosted services and other code that can run during startup, call `GetAsync` instead. It waits until the actor is registered:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Concepts/TellVsAskSamples.cs?name=ask-at-the-edge)]

[Reading `ActorRef` Too Early](xref:hosting-lifecycle#reading-actorref-too-early) lists the situations where this comes up.

## Logging With `Console.WriteLine`

Log lines are missing from your log store in production, don't say which actor wrote them, and come out interleaved. Under heavy logging, actors slow down.

`Console.WriteLine` is synchronous and takes a lock on the console, so every actor that logs waits its turn on a dispatcher thread. Its output has no log level, so you can't filter it, and it never reaches the `ILogger` your host is configured with.

Use `ILoggingAdapter`. Akka.NET writes log events asynchronously, includes the actor's path, and drops events below the configured level before formatting them:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Debugging/CommonMistakesSamples.cs?name=logging-adapter)]

With Akka.Hosting, call `ConfigureLoggers(logging => logging.AddLoggerFactory())` to send these events to the host's `ILoggerFactory`. See [Akka.Hosting Logging](xref:hosting-logging) and [Semantic Logging](xref:semantic-logging).

## Looking Up Actors by Path

Code is full of `ActorSelection` strings like `"/user/orders/validator"`, and it breaks whenever the hierarchy changes.

It's a habit carried over from HTTP APIs, where a URI is the only handle you get. An actor path is an address, and hard-coding it couples every caller to where the target lives. Each send through an `ActorSelection` also has to resolve the path again. Actors give you a better handle: the `IActorRef`.

Pass `IActorRef`s around instead: in the constructor through `Props`, inside messages, or through the `ActorRegistry` in an Akka.Hosting application. Keep `ActorSelection` for the rare case where you only know the path, such as the first contact with an actor on another node. [Finding Actors by Path](xref:receive-actor-api#finding-actors-by-path) shows how to turn a path into an `IActorRef` once.

## Further Reading

1. [Akka.Analyzers](xref:akka-analyzers) and the full list of rules
2. [Tell vs Ask](xref:tell-vs-ask)
3. [Designing Messages](xref:designing-messages)
4. [Actor API: ReceiveActor and UntypedActor](xref:receive-actor-api)
5. [Akka.Hosting Lifecycle and Shutdown](xref:hosting-lifecycle)
6. ["Top 7 Akka.NET Stumbling Blocks"](https://petabridge.com/blog/top-7-akkadotnet-stumbling-blocks/)
