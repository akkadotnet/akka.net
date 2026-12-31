---
uid: streams-substreams
title: Working with Substreams
---

# Working with Substreams

Some streams need to be processed in groups: the readings of each sensor, the orders of each customer, or the lines below each
heading. `GroupBy`, `SplitWhen` and `SplitAfter` divide a stream into *substreams* for this.

They return a `SubFlow`. Operators that you add to a `SubFlow` run separately in every substream, with their own state. When
you are done, you merge the substreams back into one stream, or connect each of them to a sink.

## Grouping by Key

`GroupBy` opens a substream for every key. The examples on this page use readings from sensors:

[!code-csharp[Reading](../../../src/core/Akka.Docs.Tests/Streams/SubstreamDocTests.cs?name=reading)]

This finds the highest reading of each sensor:

[!code-csharp[GroupBy](../../../src/core/Akka.Docs.Tests/Streams/SubstreamDocTests.cs?name=group-by)]

`Sum` emits its result when its stream completes. The substreams of `GroupBy` stay open until the whole stream completes, so this
works for a stream that ends. `Sum` also fails if a substream has no elements, for example because a filter dropped them all; use
`Aggregate` with a start value if that can happen. For a stream that doesn't, use an operator that emits along the way, such as `Scan` or `GroupedWithin`.

`maxSubstreams` limits the number of keys. The stream fails with a `TooManySubstreamsOpenException` when there are more.

## Splitting in Order

`SplitWhen` and `SplitAfter` start a new substream when a predicate returns `true`. With `SplitWhen`, the matching element is the
first one of the new substream. With `SplitAfter`, it is the last one of the current substream. This collects the
lines below each heading:

[!code-csharp[SplitWhen](../../../src/core/Akka.Docs.Tests/Streams/SubstreamDocTests.cs?name=split-when)]

## Leaving the Substreams

| Method | Use it when |
|--------|-------------|
| `MergeToSource` | the substreams were created from a `Source` |
| `MergeToFlow` | the substreams were created from a `Flow` |
| `To` | each substream should end in its own copy of a sink |

The merge methods emit elements from the substreams as they arrive, so elements of different substreams can change places. The order
within a substream stays the same.

They take an optional `parallelism`, which limits how many substreams run at the same time. After `SplitWhen`, a
`parallelism` of 1 keeps the original order. After `GroupBy`, a limit can stop the stream; see
[Common Mistakes](#common-mistakes).

`To` returns a graph that is ready to run:

[!code-csharp[To](../../../src/core/Akka.Docs.Tests/Streams/SubstreamDocTests.cs?name=to-sink)]

> [!NOTE]
> `MergeSubstreams` and `Via` also work on a `SubFlow`, but return an `IFlow` that has to be cast before you can add more operators.
> `MergeToSource`, `MergeToFlow` and `ViaSubFlow` don't need a cast.

## Batching Requests in Partitions

A common use of substreams is to turn many small requests into a few large ones. In this example, many callers each look up one
row by its id. Running one query for each caller would be slow, so the stream collects their requests and loads many rows at once.

Each request carries a `TaskCompletionSource`, which is used to answer the caller:

[!code-csharp[LookupRequest](../../../src/core/Akka.Docs.Tests/Streams/SubstreamDocTests.cs?name=batch-request)]

[!code-csharp[BatchingLookup](../../../src/core/Akka.Docs.Tests/Streams/SubstreamDocTests.cs?name=batch-loader)]

How it works:

* **`GroupBy` creates a fixed number of partitions**, not a substream for every id. This limits the number of queries that run at the
  same time to four.
* **`Batch` adapts to the load.** If no query is running, a request is passed on immediately. While a query is running, new requests
  are collected into the next batch.
* **`SelectAsync(1, ...)`** runs one query at a time in each partition. While it is busy, it creates the backpressure that makes
  `Batch` collect requests.
* **The bounded channel** makes callers wait when requests arrive faster than they can be answered.

Two details matter, because a caller that never gets an answer waits forever:

* **Answer every request in the batch**, including those that the query returned no row for.
* **Catch exceptions inside the stage** and pass them to the callers of that batch. An exception that leaves the stage stops the
  stream, and every later caller waits for an answer that never comes.

## Reusing Processing Steps

You can write the steps for a substream as a normal `Flow` and connect it with `ViaSubFlow`:

[!code-csharp[ViaSubFlow](../../../src/core/Akka.Docs.Tests/Streams/SubstreamDocTests.cs?name=via-sub-flow)]

Every substream gets its own copy of the flow, so the changes of one sensor are never mixed with those of another. The flow
knows nothing about the grouping, so you can test it by itself:

[!code-csharp[Testing the flow](../../../src/core/Akka.Docs.Tests/Streams/SubstreamDocTests.cs?name=via-sub-flow-test)]

## Grouping Inside a Substream

`GroupBy`, `SplitWhen` and `SplitAfter` are not available on a `SubFlow`. To group the elements of a substream again, build the inner
grouping as a `Flow` that ends in `MergeToFlow`, and connect it with `ViaSubFlow`:

[!code-csharp[Nested grouping](../../../src/core/Akka.Docs.Tests/Streams/SubstreamDocTests.cs?name=nested)]

## Getting a Result From Each Substream

Substreams start while the stream is running, long after `Run` has returned its materialized value. A stream can also have any number of
them. Their materialized values therefore can't become part of the materialized value of the stream.

For this reason, `WatchTermination` and the operators whose names end in `Materialized` throw a `NotImplementedException` when you
call them on a `SubFlow`. Use them in a `Flow` instead, and handle the value in the function that you pass to them:

[!code-csharp[A result per substream](../../../src/core/Akka.Docs.Tests/Streams/SubstreamDocTests.cs?name=per-substream)]

The function runs once for each substream. It can run for several substreams at the same time, so anything it shares between them has to
be thread-safe.

## Handling Failures

If one substream fails, the merged stream fails too, and that stops all other substreams. To end only the failed substream, recover
inside it:

[!code-csharp[Recovering a substream](../../../src/core/Akka.Docs.Tests/Streams/SubstreamDocTests.cs?name=recover)]

A substream that has ended is not opened again by default. Later elements with the same key are dropped, so this fits when the rest of a
group is useless after a failure. To skip only the element that failed, use a
[supervision strategy](xref:error-handling) instead.

## Common Mistakes

### Negative Keys From GetHashCode

`id.GetHashCode() % 4` looks like it gives four keys, but it can give seven. `GetHashCode` can return a negative number, and the
remainder is then negative as well, from -3 to 3. `GroupBy(4, ...)` fails when the fifth key arrives. Because .NET randomizes the hash codes
of strings, this can happen in one run and not in the next.

Clear the sign bit first:

```csharp
.GroupBy(4, id => (id.GetHashCode() & int.MaxValue) % 4)
```

### Limiting the Merge After GroupBy

```csharp
// can stop forever
source.GroupBy(100, r => r.Sensor).MergeToSource(parallelism: 10)
```

If there are more than ten sensors, the substreams of the others wait until one of the first ten completes. `GroupBy` can't pass on their
elements, so it stops reading, and the first ten never complete. Leave out `parallelism` after `GroupBy`, or make sure that it is not lower
than the number of keys.

### An Endless Number of Keys

By default, `GroupBy` remembers the key of every substream, even after it has ended. A key like a session or request id therefore reaches
`maxSubstreams` sooner or later, and without a limit it uses more and more memory. Group by a fixed number of partitions instead, as in
[Batching Requests in Partitions](#batching-requests-in-partitions).

On a `Flow`, `GroupBy` also has an `allowClosedSubstreamRecreation` parameter, which forgets a key when its substream ends. Elements that
arrive while a substream is closing can get lost.

## See Also

* [Nesting and flattening stages](xref:streams-builtin-stages#nesting-and-flattening-stages) lists when each operator emits, backpressures
  and completes.
* The [Streams Cookbook](xref:streams-cookbook) has recipes for counting words and for putting an element into several groups.
