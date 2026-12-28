---
uid: streams-quickstart
title: Akka.Streams Quickstart
---

# Akka.Streams Quickstart

Say you have a file with a few million orders in it, and every order has to go to an API that allows 20 calls per second. A `foreach` loop that awaits each call is slow and does one thing at a time. `Task.WhenAll` over the whole file blows straight past the rate limit and holds every order in memory at once. Akka.Streams sits between those two: you describe the pipeline once, with explicit limits on rate and concurrency, and memory stays flat no matter how big the input gets.

By the end of this page you'll have a pipeline that reads a CSV file line by line, parses orders, calls a rate-limited API with at most 4 requests in flight, writes the confirmations to a file, plus tests that cover it.

## Install Akka.Streams

```shell
dotnet add package Akka.Streams
```

Keep Akka.Streams on the same version as the rest of your `Akka.*` packages. If your application uses Akka.Hosting, you don't need anything streams-specific from it: Akka.Streams loads its own defaults the first time you run a stream.

## Getting an `ActorSystem`

Akka.Streams runs every stream on actors, so each method that starts a stream needs an `ActorSystem`. In an application configured with Akka.Hosting, `AddAkka` already registers the `ActorSystem` in the service container. Take it as a constructor dependency in whatever class builds your streams, the same way you'd take an `ILogger<T>`. See [Akka.Hosting](../hosting/index.md) and [Dependency Injection with Akka.Hosting](../hosting/dependency-injection.md) for that setup.

In tests and scratch console apps, a TestKit's `Sys` or `ActorSystem.Create` works too. The samples on this page use the TestKit.

## Your First Stream

A stream starts at a `Source`, passes through stages that transform elements, and ends at a sink. Here `system` is your `ActorSystem`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Streams/QuickstartDocTests.cs?name=quickstart-hello)]

Running it prints:

```text
1 x 1 = 1
2 x 2 = 4
3 x 3 = 9
4 x 4 = 16
5 x 5 = 25
```

Three things to note:

1. `Source<int, NotUsed>` takes two type parameters. The first is the element type. The second is the materialized value: what running the stream hands back besides the elements, such as a `Task` that completes when a file is closed. `NotUsed` means there's nothing extra;
2. `numbers` and `squares` are blueprints. Declaring them does no work, and you can run the same blueprint as many times as you like, each run independent of the others; and
3. Methods whose names start with `Run` (`RunForeach`, `RunWith`, `Run`) are the ones that start a stream. `RunForeach` returns a `Task` that completes when the last element has been handled.

## A Realistic Pipeline: Importing Orders

Now for the problem from the top of the page. The orders and the API they go to look like this:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Streams/QuickstartDocTests.cs?name=quickstart-order)]

The importer reads the file, parses each line, calls the API, and writes one confirmation per order:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Streams/QuickstartDocTests.cs?name=quickstart-pipeline)]

Reading it top to bottom:

1. `FileIO.FromFile` reads the file in 8 KB chunks (the default `chunkSize`) on Akka.Streams' blocking I/O dispatcher, so file reads don't tie up your actors' threads;
2. `Framing.Delimiter` turns those chunks into one `ByteString` per line. `maximumFrameLength` caps how much it buffers while looking for a newline, and `allowTruncation: true` emits a last line that has no trailing newline instead of failing;
3. `Select` and `Where` work like `Enumerable.Select` and `Enumerable.Where`: decode, trim the `\r` that Windows line endings leave behind, skip the header and blank lines, parse, and drop orders with no total;
4. `Throttle(20, TimeSpan.FromSeconds(1), 20, ThrottleMode.Shaping)` lets at most 20 orders per second through, with bursts of up to 20 after an idle period. `ThrottleMode.Shaping` waits for the next slot. `ThrottleMode.Enforcing` fails the stream instead, which is rarely what you want;
5. `SelectAsync(4, ...)` runs up to 4 API calls at once and emits the results in the order the orders arrived. Use `SelectAsyncUnordered` when order doesn't matter and you'd rather not wait on a slow call; and
6. `FileIO.ToFile` writes the confirmations. It truncates an existing file by default. Its materialized value is a `Task<IOResult>` that completes once the file is closed, and `Keep.Right` keeps that task instead of the source's.

`CreatePipeline` returns an `IRunnableGraph<Task<IOResult>>`, a complete blueprint with no open ends. `ImportAsync` is where it runs:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Streams/QuickstartDocTests.cs?name=quickstart-run)]

With the sample's 8-line file (a header, a blank line, one order with a zero total, and 6 real orders) that prints:

```text
Wrote 78 bytes, success: True
A-1,accepted
A-3,accepted
A-4,accepted
A-5,accepted
A-6,accepted
A-7,accepted
```

## Backpressure: Why Memory Stays Flat

Every stage asks the stage upstream of it for more elements only when it has room for them. Elements flow down and demand flows up. When the API slows down, `SelectAsync` stops asking for orders once 4 calls are in flight, `Throttle` stops asking the parser, the parser stops asking `Framing.Delimiter`, and `FileIO.FromFile` stops reading the file. The buffers between asynchronous stages are small: at most 16 elements by default (`akka.stream.materializer.max-input-buffer-size`). That's why a 10 GB file runs in the same memory as a 10 KB file, and you didn't write any code to get it. Every built-in stage backpressures this way.

## Reusable Pieces

Because stages are values, you can pull pieces of a pipeline out and reuse them. A `Flow` is a stage with one input and one output, and a `Sink` is a stage with only an input:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Streams/QuickstartDocTests.cs?name=quickstart-reusable-pieces)]

`ParseOrders` is a `Flow<ByteString, Order, NotUsed>`: bytes in, orders out. `LinesToFile` returns a `Sink<string, Task<IOResult>>`, and `Keep.Right` is how it keeps the file sink's `Task<IOResult>` as its own materialized value. The importer's pipeline shrinks to this:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Streams/QuickstartDocTests.cs?name=quickstart-composed)]

The bigger payoff is testing. You can feed `ParseOrders` from memory and check its output without touching the disk:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Streams/QuickstartDocTests.cs?name=quickstart-parse-test)]

## Running Streams Inside Actors

When an actor owns a stream, the stream should stop when the actor does. Use `Context.Materializer()` for that:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Streams/QuickstartDocTests.cs?name=quickstart-actor)]

Two things to note:

1. `Context.Materializer()` creates a materializer whose stream actors are children of this actor. When the actor stops or restarts, those children stop, so a crashed actor doesn't leave an import running in the background; and
2. Don't await the stream inside `Receive`. That blocks the mailbox until the import finishes. `PipeTo` delivers the `IOResult` to the original sender when the task completes, or a `Status.Failure` if the stream failed, and the actor stays free to handle other messages meanwhile.

To cancel a running stream from the actor, add a `KillSwitch` to the pipeline. The long-running tasks sample linked below does exactly that.

## What Goes Wrong in Production

1. A single exception fails the whole stream. By default every stage stops the stream on an unhandled exception, so one malformed row ends the import. Here the task from `FileIO.ToFile` faults with an `AbruptIOTerminationException`, and its `IoResult` property tells you how many bytes were written first. A failure inside the file sink itself, such as a full disk, completes the task with `WasSuccessful == false` instead. Filter or handle bad input in the pipeline, or see [Error Handling in Streams](xref:error-handling) for supervision strategies, `Recover`, and restarting stages;
2. Nobody observes the task. `RunForeach`, `RunWith`, and `Run` return immediately. If you discard the returned `Task`, a failed stream fails silently. Always await it, or `PipeTo` it to an actor;
3. Blocking calls inside `Select`. Calling `.Result` or `.Wait()` in a stage blocks the dispatcher thread the stream runs on, and the stream handles one element at a time while it waits. Return the `Task` from `SelectAsync` instead; and
4. Calling `Shutdown()` on `system.Materializer()`. Without custom settings, `system.Materializer()` returns one materializer that the whole `ActorSystem` shares, so shutting it down stops every stream that uses it. `Dispose()` on that shared instance is ignored from v1.5.74 on, but on earlier 1.5 versions a `using` block around it did the same damage. Pass the `ActorSystem` to the `Run` methods, as this page does, and you never handle a materializer yourself.

When a pipeline is slow and you can't tell which stage is the bottleneck, [Stream Tracing with OpenTelemetry](xref:streams-tracing) shows every stage as a span.

## Further Reading

1. [Basics and Working with Flows](xref:streams-basics) covers materialization, materialized values, and backpressure in depth.
2. [Overview of Built-in Stages and Their Semantics](xref:streams-builtin-stages) lists every stage and when it emits, backpressures, and completes.
3. [Buffers and Working with Rate](xref:streams-buffers) explains buffer sizes, `Throttle`, and how to cope with a fast producer.
4. [Error Handling in Streams](xref:error-handling)
5. [Integration](xref:streams-integration) shows how to connect streams to actors in both directions.
6. [Working with Streaming IO](xref:streams-io)
7. [Testing Streams](xref:streams-testing)
8. [Stream Tracing with OpenTelemetry](xref:streams-tracing)
9. [Akka.Hosting](../hosting/index.md)
10. ["Long-Running Tasks in Akka.NET Actors" sample](https://github.com/petabridge/akkadotnet-code-samples/tree/master/src/async/long-running-tasks) runs an Akka.Streams import inside an actor, with progress queries and cancellation through a `SharedKillSwitch`.
11. ["Introduction to Akka.Streams"](https://petabridge.com/blog/introduction-akkadotnet-streams/)
12. ["Why and When to Use Akka.Streams"](https://petabridge.com/blog/why-akkadotnet-streams/)
13. ["Solving Major Database Contention Problems with Throttling and Akka.NET Streams"](https://petabridge.com/blog/db-contention-akka-streams/)
14. ["Managing Long-Running Tasks Inside Akka.NET Actors"](https://petabridge.com/blog/akkadotnet-long-running-tasks/)
15. ["Visualize Your Akka.Streams Graphs with OpenTelemetry"](https://petabridge.com/blog/akkadotnet-streams-opentelemetry-tracing/)
