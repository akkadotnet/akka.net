---
uid: async-and-long-running-work
title: Async/Await, PipeTo and Long-Running Work
---

# Async/Await, PipeTo and Long-Running Work

Sooner or later your actors will call something that returns a `Task`, such as a database or an HTTP API. Akka.NET gives you two ways to consume it. You can `await` it inside the handler, or you can start it and have `PipeTo` deliver the result back to the actor as a message. Both are safe. The difference is what happens to the actor's mailbox while the `Task` runs, and that decides which one you want.

This page compares the two, then covers jobs that run for minutes instead of milliseconds. For the API basics, see [Async Handlers](xref:receive-actor-api#async-handlers) and [PipeTo](xref:receive-actor-api#pipeto) in the Actor API.

## Awaiting Inside a Handler

Use `ReceiveAsync<T>` in a `ReceiveActor`, or `RunTask` in an `UntypedActor`, to `await` inside a handler:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/Patterns/AsyncSamples.cs?name=receive-async)]

While the handler awaits, Akka.NET suspends the actor's mailbox. A `Ping` that shows up during the stock lookup sits there until the lookup finishes and the handler returns. System messages still get processed, so a stop request takes effect in the middle of the `await`. A child's failure is the exception: Akka.NET holds it until the handler returns.

The suspension is deliberate, and it buys you a lot. No other message runs during the `await`, so the actor's state can't change underneath it, and replies go out in the order the requests came in. If the `Task` throws, the actor fails exactly as it would if a synchronous handler threw, and its supervisor decides what happens next.

The price is flow control. The actor finishes one message before it looks at the next, so ten lookups at 100 ms each take a full second, and everything queued behind them waits that long too.

## PipeTo: Keep the Mailbox Moving

`PipeTo` turns the result of a `Task` into a message. The handler starts the lookup, attaches `PipeTo` and returns right away:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/Patterns/AsyncSamples.cs?name=pipe-to)]

The actor keeps processing messages while the lookup runs, and it can have as many lookups in flight as it likes. Because the result comes back as a message, the `StockLookedUp` handler is the safe place to update state, such as the `_lastKnown` cache.

In exchange, three things are now your job:

1. Capture `Sender` before you start the `Task`. By the time it completes, the actor has moved on to other messages and `Sender` points at someone else. The sample copies it into `replyTo` and carries it in the result message;
2. The `success` and `failure` functions may run outside the actor, on whichever thread completes the `Task`. Give them only values you captured before the `Task` started, never `Sender`, `Self`, `Context` or the actor's fields; and
3. Results arrive in completion order, not request order. If order matters, put enough in the result message to sort it out.

Without a `failure` function, a faulted `Task` shows up as a `Status.Failure`, which doesn't say which request failed. Mapping the failure to your own message, like `StockLookupFailed` in the sample, keeps that context.

## Choosing Between Them

| | `ReceiveAsync` / `RunTask` | `PipeTo` |
| --- | --- | --- |
| Other messages while the `Task` runs | Wait in the mailbox | Are processed |
| Order of results | Same as the requests | Completion order |
| State changes during the wait | Can't happen | Can happen, so apply the result in its own handler |
| A faulted `Task` | Fails the actor, and supervision handles it | Arrives as a message |
| Several slow calls at once | One at a time | All in flight together |

Use `await` when each step depends on the one before it, such as fetching from a web service and then writing the result to a database. That's much easier to follow in one async method than spread across several `PipeTo` handlers. It's also the right choice when replies have to go out in order, or when the calls are short and simple code matters more than throughput. If one actor can't keep up, the fix is usually more actors, such as one per entity or a [router](xref:routers), not a different pattern.

Use `PipeTo` when the actor has to stay responsive while it waits: to answer status queries, to accept a cancellation, or to keep serving other entities. It's also the better choice when the calls are independent and slow, because they can all run at once.

The tests in [AsyncSamples.cs](https://github.com/akkadotnet/akka.net/blob/v1.5/src/core/Akka.Docs.Tests/Actors/Patterns/AsyncSamples.cs) show the difference. With `ReceiveAsync`, a `Ping` sent during a pending lookup isn't answered until the lookup completes. With `PipeTo`, the `Pong` comes back while the lookup is still running.

## Capturing Sender and Self

`Sender`, `Self` and `Context` describe the message the actor is processing right now. Code that runs later, outside the actor, can't count on them:

* Copy `Sender` and `Self` into locals before you start a `Task`, and use only the locals inside `PipeTo` functions, `ContinueWith` callbacks and any other lambda that runs later. Analyzer rule [AK1005](xref:AK1005) warns when `Sender` or `Self` shows up inside a lambda passed to an asynchronous method;
* Inside `ReceiveAsync`, the code after each `await` runs back inside the actor, so `Self`, `Context` and `Sender` still refer to the current message. Capture `Sender` before the first `await` anyway, as `AwaitingStockActor` does, so the code stays correct if it ever moves to `PipeTo`;
* Don't call `ConfigureAwait(false)` in the handler body. The code after it runs outside the actor, as [Async Handlers](xref:receive-actor-api#async-handlers) explains. Libraries you call can use it all they want; and
* Never pass an `async` lambda to a plain `Receive<T>`. It compiles to `async void`, so the actor moves on at the first `await` and exceptions escape supervision. Analyzer rule [AK2003](xref:AK2003) reports this as an error.

## Never Block on a Task

`.Result`, `.Wait()` and `.GetAwaiter().GetResult()` turn an asynchronous call into a blocked thread. Inside an actor, that's by default a .NET thread pool thread, shared with the other actors and with the rest of your process. While it's blocked, your actor can't process anything, system messages included, so it won't even stop when asked. Block enough actors at once and the pool runs short of threads: actors and tasks that have nothing to do with the slow call stall too. And if the `Task` needs a reply from the blocked actor to finish, such as an `Ask` to `Self`, it never finishes.

Use `await` or `PipeTo`. The thread pool is usually the right place for actors to run. If you're stuck with a library that only has a blocking API and it's starving everything else, give the actors that call it a [dispatcher](xref:dispatchers) with its own threads, a `ForkJoinDispatcher` or `PinnedDispatcher`. A custom dispatcher of type `Dispatcher` isn't enough, because by default it uses the same thread pool.

## Long-Running Work

Some jobs take minutes, such as an export or a sync of a whole mailbox from a third-party API. Await one of those in a handler and the mailbox stays suspended for the entire run, so the actor can't report progress or accept the message that cancels the job. Everything else sent to it piles up behind the job.

Instead, run the job as a `Task` the actor owns, and talk to it through messages. The actor coordinates the job and the `Task` does the work:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/Patterns/AsyncSamples.cs?name=long-running)]

Here's how the pieces fit together:

1. The actor owns a `CancellationTokenSource` for the current run. `CancelExport` requests cancellation, and `PostStop` does the same when the actor stops or restarts. The actor keeps the run active until `ExportFinished` arrives, so a writer that is still cleaning up cannot overlap another export. When the actor stops, the task disposes the token source after the work exits;
2. `Task.Run` starts the job on the thread pool, because an async method you call directly runs on your thread (here, the actor's) until its first `await` that doesn't complete right away;
3. `RunExportAsync` is `static` and gets everything it needs as arguments, including a copy of `Self`, so it can't touch the actor's fields even by accident;
4. Progress travels as messages. Each finished page sends an `ExportProgress` to the actor, which updates `_pagesDone` in its own handler. A `GetExportStatus` query gets its answer straight away, because the mailbox never stops;
5. Every run gets a new `Guid`. The actor only applies progress or completion messages whose ID matches the current run. A counter that resets on restart could mistake a late message from the old instance for a message from the new run;
6. The `catch` filter `when (token.IsCancellationRequested)` separates the cancellation you asked for from an `OperationCanceledException` thrown for some other reason. Leave it off and an HTTP client timeout further down gets reported as a clean cancellation; and
7. A second `StartExport` while a run is active gets an `ExportRejected` reply. Clients retry, so the same `StartExport` can arrive twice, and two runs writing the same report is rarely what anyone wants.

Cancellation is cooperative. Pass the token down to the calls that do the real work, and let them finish any cleanup. `PostStop` requests cancellation without waiting for the task. If multiple actor instances can use the same output, use a writer that coordinates access across those instances or write each run to its own output.

The `AsyncWorkSpecs` tests check progress and cancellation on actor stop. They also hold the writer in its cancellation cleanup and check that a new export is rejected until cleanup finishes.

### Handing the Work to a Child Actor

The other option is a child worker actor per job. The worker awaits the job in a `ReceiveAsync` handler and sends progress to its parent, which stays responsive because its own mailbox never waits. To cancel the job, the parent calls `Context.Stop(worker)`.

Stopping the worker doesn't stop its `Task`. `Context.Stop` sends a system message, so the worker processes it in the middle of the `await` and stops, but the `Task` it was awaiting keeps going. (A `PoisonPill` is an ordinary message, so it would wait until the job finished.) The handler is abandoned at that `await`, so its own cleanup never runs, `finally` blocks and `using` disposal included. Give the worker its own `CancellationTokenSource`, and in `PostStop` cancel it and release anything else the job holds.

A child worker is the better fit when the job has its own state, needs its own supervision or would benefit from retries: a failure restarts or stops the worker and leaves the parent alone. When the job is a single async method, the `Task.Run` version above is less code.

## Further Reading

1. For the guided version, see Bootcamp: ["Actors and Async / Await"](https://petabridge.com/bootcamp/lessons/unit-1/async-await-actors/)
2. [Actor API](xref:receive-actor-api)
3. [Dispatchers](xref:dispatchers)
4. ["Async / Await vs. PipeTo&lt;T&gt; in Akka.NET Actors"](https://petabridge.com/blog/async-await-vs-pipeto/)
5. ["Managing Long-Running Tasks Inside Akka.NET Actors"](https://petabridge.com/blog/akkadotnet-long-running-tasks/), with the runnable [long-running-tasks sample](https://github.com/petabridge/akkadotnet-code-samples/tree/master/src/async/long-running-tasks), which runs its import as an Akka.Streams pipeline
6. [Coordinating Work with Saga Actors](xref:actor-sagas)
