---
uid: streams-context-propagation
title: Context Propagation with SourceWithContext and FlowWithContext
---

# Context Propagation with SourceWithContext and FlowWithContext

A stream that reads from a message broker has to remember where each message came from. When the stream finishes processing a message, it commits that message's offset (or acknowledges its delivery tag, or deletes its queue receipt) so a restart picks up where it left off. The processing steps in between don't care about offsets, though. They parse, filter, enrich and save. If every step has to accept and return `(message, offset)` tuples, the bookkeeping leaks into all of them, and one step that forgets to pass the offset along breaks the commit.

`SourceWithContext` and `FlowWithContext` solve this. They carry a context value next to each element, and their operators transform the element while passing the context through unchanged. At the end of the pipeline you get the element and its context back together, ready to commit.

> [!NOTE]
> `SourceWithContext` and `FlowWithContext` are [may change](xref:may-change) APIs: their signatures can still change in a minor release.

## When Should You Use Context Propagation?

Use it when each element carries a value that you need after processing but that the processing steps shouldn't touch:

1. A broker offset, delivery tag or receipt handle that you commit or acknowledge once the element is processed, which gives you at-least-once processing;
2. A correlation id or request id that the final step needs, for example to reply to the right caller; and
3. The position in a file or change feed that you checkpoint after writing results.

If you only need OpenTelemetry trace context, you don't need this: once stream tracing is enabled, Akka.Streams carries trace context through stages for you. See [Stream Tracing with OpenTelemetry](xref:streams-tracing).

## Creating a SourceWithContext

The most common starting point is a source of messages that already contain their own context. `AsSourceWithContext` takes a function that extracts the context from each element:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Streams/ContextPropagationDocTests.cs?name=context-as-source-with-context)]

The element is still the whole `BrokerMessage`. The offset now also rides alongside it, so later steps can replace the element with something else entirely and the offset survives.

If a client hands you `(element, context)` pairs already, wrap them with `SourceWithContext.FromTuples`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Streams/ContextPropagationDocTests.cs?name=context-from-tuples)]

## Writing Reusable Steps With FlowWithContext

`FlowWithContext.Create<TIn, TCtx>()` starts an empty flow that passes elements and their context through. Add operators to it the same way you would to a `Flow`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Streams/ContextPropagationDocTests.cs?name=context-flow-with-context)]

`ParseOrders` never mentions offsets. It works with any `long` context, and you can attach it to a `SourceWithContext` with `Via`, the same way you'd attach a `Flow` to a `Source`. If you already have a plain `Flow` whose output element includes the context, `AsFlowWithContext` turns it into a `FlowWithContext` from two functions: one that builds the flow's input from an element and its context, and one that extracts the context from the flow's output.

## Committing After Processing

Here's the whole pipeline. It resumes after the last committed offset, parses and saves each order, and commits the highest offset of every batch of 50:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Streams/ContextPropagationDocTests.cs?name=context-commit-pipeline)]

Two things to note.

1. `Grouped(50)` turns 50 elements into one list and their 50 offsets into a matching list. `SelectContext` then replaces the list of offsets with its last one, so each batch commits once. Committing every element works too, but it costs one round trip to the broker or database per message; and
2. `AsSource()` ends context propagation and gives you a plain `Source<(element, context), TMat>`. The commit step runs only after an order has been saved, because it's downstream of `SaveAsync`. That ordering is what makes this at-least-once.

At-least-once means duplicates. If the process crashes after saving orders but before committing their batch, a restart resumes from the previous commit and processes those orders again. Make the processing step idempotent, as `SaveAsync` is here, because it overwrites the same row for the same order id.

## How Operators Treat the Context

The context-aware operators cover the common transformations. Each one decides what happens to the context:

| Operator | Context |
|---|---|
| `Select`, `SelectAsync` | Passed through unchanged. `SelectAsync` preserves element order, so contexts stay in order too. |
| `Where`, `WhereNot`, `Collect` | A filtered-out element takes its context with it. |
| `SelectConcat`, `StatefulSelectConcat` | Every output element gets the context of the input element it came from. |
| `Grouped`, `Sliding` | The output element is a list, and the context becomes the matching list of contexts. |
| `SelectContext` | Transforms the context and leaves the element alone. |

Filtering is the case to watch. When `ParseOrders` drops a heartbeat message, that message's offset never reaches the commit step. That's fine for brokers where committing offset `N` also covers everything before it, which is how Kafka and Event Hubs offsets work. It isn't fine for per-message acknowledgements, such as RabbitMQ delivery tags or Azure Service Bus locks: a filtered message is never acknowledged and gets redelivered later. For those brokers, don't filter. Map unwanted messages to a "skip" value instead so they still reach the acknowledgement step.

The same goes for `SelectConcat`. One input element that produces three outputs means three commits of the same offset. If the commit step isn't idempotent, collapse them first.

## Operators Without a Context Variant

Only a subset of the `Flow` operators has a context-aware version. For everything else, use `Via` with a regular flow over `(element, context)` tuples. You become responsible for keeping each element paired with the right context. For example, `GroupedWithin` batches by size *or* time, which a live consumer needs so a quiet topic still commits:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Streams/ContextPropagationDocTests.cs?name=context-escape-hatch)]

Operators that keep elements and their order intact, such as `Throttle` or `Buffer` with `OverflowStrategy.Backpressure`, work on tuples without any extra code. Avoid unordered operators such as `SelectAsyncUnordered` and `MergeSubstreams` in a commit pipeline. If offset 12 is committed before offset 11 has been processed and the process crashes, offset 11 is lost.

## Further Reading

1. [Integration](xref:streams-integration) covers getting data into streams from actors, queues and external services.
2. [Channels and IAsyncEnumerable](xref:streams-channels-async-enumerable) covers bridging streams to `System.Threading.Channels` and `IAsyncEnumerable<T>`.
3. [Error Handling in Streams](xref:error-handling) explains restarting a failed pipeline, which is where at-least-once processing pays off.
4. [Akka.Streams.Kafka](https://github.com/akkadotnet/Akka.Streams.Kafka) is the Akka.NET Kafka connector, with committable sources for at-least-once consumers.
