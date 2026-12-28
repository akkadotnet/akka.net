---
uid: async-and-long-running-work
title: Async/Await, PipeTo and Long-Running Work
---

# Async/Await, PipeTo and Long-Running Work

Actors call databases, HTTP APIs and other services that return a `Task`. Akka.NET gives you two ways to consume one: `await` it inside the handler, or start it and have the result sent back to the actor with `PipeTo`. Both are safe. They differ in what happens to the actor's mailbox while the `Task` runs, and that difference decides which one you want.

This page compares the two, then covers work that runs for minutes rather than milliseconds. For the API basics, see [Async Handlers](xref:receive-actor-api#async-handlers) and [PipeTo](xref:receive-actor-api#pipeto) in the Actor API.

## Awaiting Inside a Handler

Use `ReceiveAsync<T>` in a `ReceiveActor`, or `RunTask` in an `UntypedActor`, to `await` inside a handler:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/Patterns/AsyncSamples.cs?name=receive-async)]

While the handler awaits, Akka.NET suspends the actor's mailbox. A `Ping` that arrives during the stock lookup waits until the lookup finishes and the handler returns. System messages, such as a stop request or a child's failure, are still processed.

This gives you strong guarantees. The actor's state can't change underneath the `await`, because no other message runs in the meantime. Replies go out in the same order the requests came in. If the `Task` throws, the actor fails just as it would if a synchronous handler threw, and its supervisor decides what happens next.

The cost is throughput. The actor handles one message from start to finish before it looks at the next one, so ten lookups that take 100 ms each take a full second, and anything queued behind them waits that long too.

## PipeTo: Keep the Mailbox Moving

`PipeTo` starts the `Task` and returns from the handler right away. When the `Task` completes, its result arrives in a mailbox as an ordinary message:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/Patterns/AsyncSamples.cs?name=pipe-to)]

The actor keeps processing other messages while the lookup runs, and it can have many lookups in flight at once. Because the result comes back as a message, the handler for `StockLookedUp` is the safe place to update state, such as the `_lastKnown` cache.

That freedom comes with three obligations:

1. Capture `Sender` before you start the `Task`. By the time the `Task` completes, the actor has processed other messages and `Sender` refers to someone else. The sample copies it into `replyTo` and carries it inside the result message;
2. The `success` and `failure` functions run on a thread pool thread after the `Task` completes, outside the actor. They may only use values captured before the `Task` started. They must not read `Sender`, `Self`, `Context` or the actor's fields; and
3. Results arrive in completion order, not request order. If order matters, put enough information in the result message to sort it out.

Without a `failure` function, a faulted `Task` arrives as a `Status.Failure` message, which doesn't say which request failed. Mapping the failure to your own message, as the sample does with `StockLookupFailed`, keeps that context.

## Choosing Between Them

| | `ReceiveAsync` / `RunTask` | `PipeTo` |
| --- | --- | --- |
| Other messages while the `Task` runs | Wait in the mailbox | Are processed |
| Order of results | Same as the requests | Completion order |
| State changes during the wait | Can't happen | Can happen, so apply the result in its own handler |
| A faulted `Task` | Fails the actor, and supervision handles it | Arrives as a message |
| Several slow calls at once | One at a time | All in flight together |

Use `await` when each step depends on the one before it, when the order of replies matters, or when the calls are short and you value the simpler code. If you need more throughput, add more actors, such as one per entity or a [router](xref:routers), instead of switching patterns.

Use `PipeTo` when the actor has to stay responsive while it waits: to answer status queries, accept a cancellation, or keep serving other entities. It's also the better choice when the calls are independent and slow.

The tests in [AsyncSamples.cs](https://github.com/akkadotnet/akka.net/blob/v1.5/src/core/Akka.Docs.Tests/Actors/Patterns/AsyncSamples.cs) show the difference. With `ReceiveAsync`, a `Ping` sent during a pending lookup isn't answered until the lookup completes. With `PipeTo`, the `Pong` comes back while the lookup is still pending.

## Capturing Sender and Self

`Sender`, `Self` and `Context` describe the message the actor is processing right now. Code that runs later, outside the actor, can't rely on them:

* Copy `Sender` and `Self` into local variables before you start a `Task`, and use only the locals inside `PipeTo` functions, `ContinueWith` callbacks and any other lambda that runs later. Analyzer rule [AK1005](xref:AK1005) warns when `Sender` or `Self` is used inside a lambda passed to an asynchronous method;
* Inside `ReceiveAsync`, the code after each `await` runs back inside the actor, so `Self` and `Context` are safe to use. `Sender` usually still points to the original sender, but not always: if a child fails while the handler is waiting, processing that failure changes `Sender` to the failed child. Capture it before the first `await`, as the `AwaitingStockActor` sample does;
* Don't call `ConfigureAwait(false)` in the handler body. The code after it runs outside the actor, as [Async Handlers](xref:receive-actor-api#async-handlers) explains. Libraries you call can use it freely; and
* Never pass an `async` lambda to a plain `Receive<T>`. It compiles to `async void`, so the actor moves on at the first `await` and exceptions escape supervision. Analyzer rule [AK2003](xref:AK2003) reports this as an error.

## Never Block on a Task

`.Result`, `.Wait()` and `.GetAwaiter().GetResult()` turn an asynchronous call into a blocked thread. Inside an actor, that's a dispatcher thread, shared with every other actor on the same [dispatcher](xref:dispatchers). While it's blocked, your actor can't process anything, including system messages such as a stop request. Block enough actors at once and the dispatcher runs out of threads, so actors that have nothing to do with the slow call stop processing messages too. If the `Task` needs a reply from the blocked actor to finish, such as an `Ask` to `Self`, it never finishes.

Use `await` or `PipeTo`. If you have to call a library that only offers a blocking API, give the actors that call it their own dispatcher, so the blocking stays away from everything else.

## Long-Running Work

Some work takes minutes, such as an export or a batch import. Awaiting it in a handler would suspend the actor's mailbox for the whole time. It couldn't report progress, and it couldn't accept the message that cancels the job.

Run the work as a detached `Task`, owned by the actor, and talk to it through messages:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/Patterns/AsyncSamples.cs?name=long-running)]

How it fits together:

1. The actor owns a `CancellationTokenSource` for the current run. `CancelExport` cancels it, and so does `PostStop`. `PostStop` matters most, because actors often stop without being asked: their parent stops, a supervisor restarts them (the default `PreRestart` calls `PostStop`), the `ActorSystem` shuts down, or Cluster Sharding moves them to another node. Without the cancellation, the `Task` keeps running and sends its results to dead letters;
2. `RunExportAsync` is `static` and receives everything it needs as arguments, including a copy of `Self`. It has no way to touch the actor's fields, even by accident;
3. Progress travels as messages. Each finished page sends an `ExportProgress` to the actor, which updates `_pagesDone` in its own handler. A `GetExportStatus` query is answered from that state immediately, because the mailbox never stops;
4. Every run has an ID. Progress and completion messages from a run that was cancelled carry an old ID, and the actor ignores them;
5. The `catch` filter `when (token.IsCancellationRequested)` tells a cancellation you asked for apart from an `OperationCanceledException` thrown for another reason, such as an HTTP client timeout further down; and
6. A second `StartExport` while a run is active gets an `ExportRejected` reply. Messages can be delivered twice, and two runs writing the same report is rarely what anyone wants.

Cancellation is cooperative. The `Task` stops at its next token check or the next `await` that accepts the token, so pass the token all the way down to the calls that do the actual work.

The `AsyncWorkSpecs` test starts an export, checks the reported progress while the work is blocked, and stops the actor. It then confirms that the token the work was waiting on was cancelled.

### Handing the Work to a Child Actor

The other option is a child worker actor for each job. The worker awaits the work in a `ReceiveAsync` handler and sends progress to its parent, which stays responsive because its own mailbox never waits. To cancel the job, the parent calls `Context.Stop(worker)`.

Stopping the worker doesn't stop its `Task`. `Context.Stop` sends a system message, so the worker processes it during the `await` and stops, but the `Task` it was awaiting keeps running. (A `PoisonPill` is an ordinary message, so it would wait until the job finished.) The worker still needs to own a `CancellationTokenSource` and cancel it in `PostStop`.

A child worker is the better choice when the job has its own state, needs its own supervision, or would benefit from retries. A failure restarts or stops the worker without touching the parent. When the job is a single async method, the detached `Task` above is less code.

## Further Reading

1. For the guided version, see Bootcamp: ["Actors and Async / Await"](https://petabridge.com/bootcamp/lessons/unit-1/async-await-actors/)
2. [Actor API](xref:receive-actor-api)
3. [Dispatchers](xref:dispatchers)
4. ["Async / Await vs. PipeTo&lt;T&gt; in Akka.NET Actors"](https://petabridge.com/blog/async-await-vs-pipeto/)
5. ["Managing Long-Running Tasks Inside Akka.NET Actors"](https://petabridge.com/blog/akkadotnet-long-running-tasks/), with the runnable [long-running-tasks sample](https://github.com/petabridge/akkadotnet-code-samples/tree/master/src/async/long-running-tasks), which runs its import as an Akka.Streams pipeline
6. [Coordinating Work with Saga Actors](xref:actor-sagas)
