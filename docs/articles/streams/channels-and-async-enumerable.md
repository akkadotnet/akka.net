---
uid: streams-channels-async-enumerable
title: Channels and IAsyncEnumerable
---

# Channels and IAsyncEnumerable

Most .NET code that produces or consumes data doesn't know anything about Akka.Streams. ASP.NET Core endpoints, `BackgroundService` workers, gRPC streaming calls, and EF Core queries hand you a `Channel<T>` or an `IAsyncEnumerable<T>`, and they expect one back. Akka.Streams ships adapters for both in the core `Akka.Streams` package, so you can put a stream in the middle of that code without writing a custom stage or giving up backpressure.

The short version: a bounded channel or a pull-based async iterator on either side of a stream keeps backpressure working end to end. A slow stream makes channel writers wait, and a slow consumer slows the stream down.

## Which API Do I Need?

| You have | You want | Use |
|---|---|---|
| A `ChannelReader<T>` someone else writes to | A `Source` | `ChannelSource.FromReader(reader)` or `Source.ChannelReader(reader)` |
| Code that wants to write into a stream, possibly from several threads | A `Source` | `Source.Channel<T>(bufferSize)` or `ChannelSource.Create<T>(bufferSize)`, which materializes a `ChannelWriter<T>` |
| A stream | A `ChannelReader<T>` to hand to other code | `ChannelSink.AsReader<T>(bufferSize)` or `Sink.ChannelReader<T>(bufferSize, singleReader)` |
| A stream and an existing `ChannelWriter<T>` | A `Sink` | `ChannelSink.FromWriter(writer, isOwner)` or `Sink.FromWriter(writer, isOwner)` |
| An `IAsyncEnumerable<T>` | A `Source` | `Source.From(() => asyncEnumerable)` |
| A `Source` | An `IAsyncEnumerable<T>` for `await foreach` | `source.RunAsAsyncEnumerable(materializer)` or `RunAsAsyncEnumerableBuffer(materializer, minBuffer, maxBuffer)` |

Each pair in the table is the same stage under two names, so pick whichever reads better in your code.

## Reading a Channel Into a Stream

`ChannelSource.FromReader` turns a `ChannelReader<T>` into a `Source<T, NotUsed>`. Here a bounded channel collects sensor readings that the stream averages in batches of 10:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Streams/ChannelsAndAsyncEnumerableDocTests.cs?name=channel-source-from-reader)]

The source reads one element per unit of downstream demand. It never drains the channel ahead of the stream, so with `BoundedChannelFullMode.Wait` a slow stream fills the channel and `WriteAsync` waits. That's backpressure crossing from Akka.Streams into ordinary async code.

Completing the writer completes the stream after the buffered elements are read. Completing it with an exception, `writer.Complete(ex)`, fails the stream with that exception.

### Letting Several Producers Write Into a Stream

When the producers live outside the stream, `Source.Channel<T>` creates the channel for you and materializes its `ChannelWriter<T>`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Streams/ChannelsAndAsyncEnumerableDocTests.cs?name=source-channel-materialized-writer)]

The channel is bounded to `bufferSize` and has a single reader, the stream. By default it accepts any number of concurrent writers (`singleWriter: false`) and makes them wait when it's full (`fullMode: BoundedChannelFullMode.Wait`).

Use `Source.Channel` when several threads produce into the same stream; use [`Source.Queue`](xref:streams-integration#sourcequeue) when one caller at a time offers elements and needs a per-element result. `Source.Queue` in backpressure mode allows a single pending offer: a second `OfferAsync` while the first is still waiting fails with an `IllegalStateException`. A channel writer just queues up.

## Writing a Stream Into a Channel

`ChannelSink.AsReader<T>` creates a bounded channel, writes the stream into it, and materializes the `ChannelReader<T>`. This is the simplest way to hand stream output to code that wants a reader:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Streams/ChannelsAndAsyncEnumerableDocTests.cs?name=channel-sink-as-reader)]

The stream owns that channel. It completes the channel when the stream completes and faults it when the stream fails, so `ReadAllAsync` throws the stream's exception. The sink only pulls its next element after the previous write succeeded, so with the default `BoundedChannelFullMode.Wait` a slow reader backpressures the whole stream.

### Writing to a Channel You Already Have: `isOwner`

`ChannelSink.FromWriter(writer, isOwner)` writes into a channel created elsewhere. The `isOwner` flag decides who completes it.

With `isOwner: true` the stream completes the channel when it finishes, or completes it with the stream's exception when it fails:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Streams/ChannelsAndAsyncEnumerableDocTests.cs?name=channel-sink-owner)]

With `isOwner: false` the stream leaves the channel open whether it completes or fails. Use it when the channel outlives the stream or has other producers:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Streams/ChannelsAndAsyncEnumerableDocTests.cs?name=channel-sink-shared)]

Three things to know about `FromWriter`:

1. Its materialized value is `NotUsed`, so there's no task to await. If you need to know that every element has been written, use `isOwner: true` (or `AsReader`) and await `reader.Completion`;
2. With `isOwner: false` the channel never hears about a stream failure. Readers keep waiting for elements that won't come, so add `WatchTermination` upstream of the sink if you need to log or react to failures; and
3. If other code completes the channel while the stream is still writing, the sink stops and cancels its upstream. The stream completes, it doesn't fail.

## Turning an IAsyncEnumerable Into a Source

`Source.From(Func<IAsyncEnumerable<T>>)` wraps an async iterator. It takes a factory instead of the enumerable itself because every materialization needs its own enumeration:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Streams/ChannelsAndAsyncEnumerableDocTests.cs?name=async-enumerable-source)]

Here's how the source behaves:

1. It calls `MoveNextAsync` once per downstream pull, so the iterator never runs ahead of the stream;
2. It passes a `CancellationToken` to `GetAsyncEnumerator` and cancels it when the stage stops, whether downstream cancelled (`Take` in the sample), a kill switch fired, or the stream failed. Mark the iterator's token parameter with `[EnumeratorCancellation]` to receive it;
3. An exception thrown by the iterator fails the stream with that exception, not an `AggregateException`; and
4. When the stage stops, it waits for any in-flight `MoveNextAsync` to finish before it calls `DisposeAsync`, because `IAsyncEnumerator<T>` doesn't allow the two to overlap.

> [!WARNING]
> Honor the cancellation token. An iterator that ignores it and blocks forever inside `MoveNextAsync` is never disposed, and whatever it holds (a database connection, an HTTP response) stays open after the stream has stopped.

## Consuming a Stream With `await foreach`

`RunAsAsyncEnumerable` goes the other way: it exposes a `Source` as an `IAsyncEnumerable<T>`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Streams/ChannelsAndAsyncEnumerableDocTests.cs?name=run-as-async-enumerable)]

Nothing runs when you call `RunAsAsyncEnumerable`. Every `await foreach` materializes the stream again, so enumerating twice runs the source twice. That's fine for `Source.From(list)` and surprising for a source with side effects, such as one reading from a channel, which only yields what's left.

Under the covers the enumerator reads from a `Sink.Queue`, which buffers ahead of your loop. By default it uses the materializer's input buffer settings (`akka.stream.materializer.initial-input-buffer-size = 4` and `max-input-buffer-size = 16`). To set the buffer explicitly, use `RunAsAsyncEnumerableBuffer`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Streams/ChannelsAndAsyncEnumerableDocTests.cs?name=run-as-async-enumerable-buffer)]

Its `minBuffer` and `maxBuffer` parameters default to 4 and 16. A smaller buffer means less work done ahead of a consumer that might stop early; a larger one smooths out a consumer that reads in bursts.

### Cancellation, Disposal and Failure

1. Leaving the loop early (`break`, `return`, or an exception in the loop body) disposes the enumerator, which shuts the stream down through a kill switch;
2. If the token passed to `WithCancellation` is cancelled between elements, the next `MoveNextAsync` throws `OperationCanceledException`. If it fires while the loop is waiting for the next element, the stream completes and the loop can end without throwing. Check `token.IsCancellationRequested` after the loop if you need to tell a cancelled run from a finished one;
3. If the stream fails, `await foreach` rethrows the stream's exception; and
4. If the materializer was shut down before enumeration starts, `await foreach` throws an `IllegalStateException`.

## Running Channel Pipelines in an Akka.Hosting Application

A common shape is an ASP.NET Core application where endpoints write work into a channel and a stream processes it in the background. Register the channel as a singleton and read it from a `BackgroundService` that gets the `ActorSystem` from dependency injection:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Streams/ChannelsAndAsyncEnumerableDocTests.cs?name=channel-hosted-service)]

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Streams/ChannelsAndAsyncEnumerableDocTests.cs?name=channel-hosted-registration)]

`stoppingToken.AsFlow<Order>(cancelGracefully: true)` completes the stream when the host shuts down, so `GroupedWithin` flushes its last partial batch instead of dropping it. `_system.Materializer()` returns the `ActorSystem`'s shared materializer, so it's cheap to call. Don't call `Shutdown()` on it, because that stops it for every user.

## What Goes Wrong in Production

1. Unbounded channels have no backpressure. `Channel.CreateUnbounded<T>()` never makes a writer wait, so a stream that falls behind turns into memory growth. Use a bounded channel with `BoundedChannelFullMode.Wait` unless dropping or unlimited buffering is what you want;
2. `DropOldest`, `DropNewest` and `DropWrite` drop silently. Every write succeeds, so neither the producer nor the stream sees an error. This applies to the `fullMode` parameter on `Source.Channel` and `ChannelSink.AsReader` too;
3. Stopping a stream doesn't complete the channel it reads from. When a stream built on `ChannelSource.FromReader` or `Source.Channel` is cancelled or fails, producers calling `WriteAsync` on a full bounded channel wait forever. Pass a `CancellationToken` to `WriteAsync`, or complete the writer yourself when the stream terminates; and
4. A channel shared with other readers splits its elements. `ChannelSource.FromReader` competes with any other reader of the same `ChannelReader<T>`, and each element goes to exactly one of them. Use a [`BroadcastHub`](xref:streams-dynamic-handling#using-the-broadcasthub) if every consumer needs every element.

## Further Reading

1. [Integration](xref:streams-integration) covers `Source.Queue`, `Source.ActorRef` and sending stream elements to actors.
2. [Dynamic Stream Handling](xref:streams-dynamic-handling) covers kill switches, `CancellationToken.AsFlow`, and the hubs.
3. [Buffers and Working With Rate](xref:streams-buffers) explains how stage buffers interact with backpressure.
4. [Akka.Hosting](xref:akka-hosting) shows how to set up the `ActorSystem` in a .NET application.
5. ["Introduction to Akka.Streams"](https://petabridge.com/blog/introduction-akkadotnet-streams/) introduces sources, flows, sinks and backpressure.
