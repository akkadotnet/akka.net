---
uid: persistence-query
title: Persistence Query
---
# Persistence Query

A persistent actor writes every event to its [journal](xref:storage-plugins), but it only reads those events back during its own recovery. The moment you need events from outside that one actor, to build a read model, feed a report, or publish to another system, you need another way in.

Akka.Persistence.Query is that way in. It defines a set of query interfaces that journal plugins implement, and every query returns its events as an [Akka.Streams](xref:streams-introduction) `Source`, so you can filter, batch and throttle them with ordinary stream stages.

The most common use is the read side of CQRS: persistent actors write events, and projections read those events and write them into tables shaped for the queries your application runs. Persistence Query moves the data. It isn't the read-side database, and user-facing reads should go to the read model, not to the journal.

## Do I Need Persistence Query?

Use it when you need to:

1. Build projections or read models from the events of many persistent actors;
2. Publish events to another system, such as a message broker, and resume where you left off after a restart; or
3. Replay events by tag or across the whole journal for reporting or a backfill.

You don't need it to read one actor's current state while handling a request. Ask the actor. Its state is already in memory, and a query would replay events to rebuild something the actor already has.

## Read Journals

A read journal is the query side of a journal plugin. You get one from the `PersistenceQuery` extension with the read journal's type and its plugin identifier, for example `system.ReadJournalFor<InMemoryReadJournal>(InMemoryReadJournal.Identifier)`. Each plugin ships its read journal in its own package and exposes its identifier as a constant, usually named `Identifier`. `ReadJournalFor` returns the same instance every time you call it with the same identifier.

A plugin doesn't have to implement every query. Each read journal implements the interfaces its database can support efficiently, so check your plugin's documentation, or the interfaces its read journal class implements, before you design around a query.

Write your projections against the query interfaces, such as `ICurrentEventsByTagQuery`, rather than against a plugin's read journal class. That way a test can hand them the in-memory read journal and production can hand them the real one.

## Predefined Queries

Every query comes in two forms. The live form keeps the stream open and emits new events as they're written. The current form emits what's stored when the query starts and then completes.

| Live query | Current query | Returns |
| --- | --- | --- |
| `IPersistenceIdsQuery.PersistenceIds()` | `ICurrentPersistenceIdsQuery.CurrentPersistenceIds()` | Every persistence id in the journal |
| `IEventsByPersistenceIdQuery.EventsByPersistenceId(id, from, to)` | `ICurrentEventsByPersistenceIdQuery.CurrentEventsByPersistenceId(id, from, to)` | One persistent actor's events |
| `IEventsByTagQuery.EventsByTag(tag, offset)` | `ICurrentEventsByTagQuery.CurrentEventsByTag(tag, offset)` | Events with a tag, from any persistent actor |
| `IAllEventsQuery.AllEvents(offset)` | `ICurrentAllEventsQuery.CurrentAllEvents(offset)` | Every event in the journal |

All of them fail the stream if the query against the database fails.

### PersistenceIds

`PersistenceIds` emits each persistence id in the journal, then keeps emitting ids as new persistent actors write their first event. The order isn't defined and can change from one run to the next.

### EventsByPersistenceId

`EventsByPersistenceId` returns one persistent actor's events in the order it persisted them. `from` and `to` are sequence numbers, and both are inclusive. Pass `0` and `long.MaxValue` to read everything. Each `EventEnvelope` carries the event's `SequenceNr`, so a consumer that stores the last sequence number it handled can resume from that number plus one. Deleted events don't come back.

### EventsByTag

`EventsByTag` returns every event with a given tag, whichever persistent actor wrote it. A tag is a string the journal stores next to an event so it can find that event later, usually one tag per aggregate type, such as `order` or `customer`.

Most journals learn about tags from a write event adapter that wraps the event in `Tagged`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/Query/PersistenceQuerySamples.cs?name=order-tagger)]

`AddOrderTagging` registers the adapter on an Akka.Hosting journal builder and binds it to `OrderPlaced`. Keeping the registration in one extension method means the production journal and the in-memory journal in your tests tag events the same way. Events written before you added the adapter have no tag, and the query won't find them.

The order of events from different persistent actors depends on the plugin. SQL plugins order them by a global ordering column, and other databases may only offer a weaker order. Your plugin's documentation should say which.

### AllEvents

`AllEvents` returns every event in the journal, tagged or not. It's the query to use when a projection needs everything, or when you're copying a journal into another system. Ordering works the same way as for `EventsByTag`.

### How Live Queries See New Events

Most plugins, including the in-memory read journal, poll the database for new events every `refresh-interval`. A live query can therefore lag behind the write side by up to that interval, 3 seconds by default in the in-memory read journal. Lower it if you need fresher results and can afford the extra database load.

## Offsets

A projection that starts from the beginning every time it restarts reprocesses every event the journal holds. Offsets prevent that. An offset is a position in a query's stream of events. Every `EventEnvelope` carries the `Offset` of its event, and `EventsByTag`, `AllEvents` and their current forms take an `Offset` that says where to start.

`Offset` has four types, and each has a factory method:

| Type | Factory | Meaning |
| --- | --- | --- |
| `NoOffset` | `Offset.NoOffset()` | Start from the beginning. Every plugin supports it. |
| `Sequence` | `Offset.Sequence(long)` | A position in an ordered sequence, such as a SQL ordering column. Used by SQL plugins and the in-memory read journal. |
| `TimeBasedUuid` | `Offset.TimeBasedUuid(Guid)` | A position expressed as a version-1, time-based UUID, for journals that order events by time. |
| `FromEnd` | `Offset.FromEnd(int)` | Start `count` events before the end of the stream. A query input only. Available since v1.5.70. |

Here's how to create each one:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/Query/PersistenceQuerySamples.cs?name=offset-factories)]

You don't normally construct a `Sequence` or `TimeBasedUuid` yourself. You copy the one from the last `EventEnvelope` you handled, store it, and pass it back later. The type a plugin uses is part of that plugin's contract, so the offset you store from one plugin means nothing to another.

### Resuming a Projection

Offsets are exclusive: a query that starts from an envelope's offset returns the events *after* that envelope, never the envelope itself. The persistence query TCK checks this, so plugins that pass it behave the same way.

This projection keeps a running revenue total and remembers the offset of the last event it handled:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/Query/PersistenceQuerySamples.cs?name=resumable-projection)]

Each call to `CatchUpAsync` reads the events written since the previous call and nothing else. In production, store `LastOffset` in the read-side database in the same transaction as the totals it produced. If the two are written separately and the process crashes in between, the projection either skips events or applies them twice when it restarts.

### Reading the Last N Events With FromEnd

Some consumers only care about recent history: a dashboard that shows the latest orders, or a tool that tails the end of a journal. Reading the entire tag to throw most of it away is wasteful. `Offset.FromEnd(count)` starts the query `count` events before the end instead:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/Query/PersistenceQuerySamples.cs?name=recent-orders)]

A few things to know about `FromEnd`:

1. The plugin resolves it once, when the stream is materialized. It counts the events that match the query and starts at `max(0, matching - count)`. For `EventsByTag` it counts that tag's events, and for `AllEvents` it counts every event;
2. A live query emits the last `count` events and then keeps streaming new ones like any other live query. A current query emits the last `count` and completes;
3. If fewer than `count` events match, you get all of them. On an empty journal a current query completes without emitting anything;
4. `count` must be greater than zero, or the constructor throws an `ArgumentException`; and
5. It's an input only. Envelopes never carry a `FromEnd` offset, so store the `Sequence` from the last envelope you handled, not the `FromEnd` you started with. `FromEnd` can't be compared with other offsets either, and `CompareTo` throws an `InvalidOperationException` if you try.

`EventsByPersistenceId` doesn't take an `Offset`. To read the end of one actor's history, pass a `from` sequence number instead.

The in-memory read journal supports `FromEnd`. Other plugins support it once they implement it, and one that doesn't will reject the query: the in-memory read journal, for example, throws an `ArgumentException` for any offset type it doesn't recognize. Check your plugin's release notes before you rely on it.

### Supporting FromEnd in a Read Journal Plugin

If you maintain a read journal plugin, resolve `FromEnd` into a concrete start position when the query is materialized: count the events that match the query, per tag for `EventsByTag` and in total for `AllEvents`, then start your normal forward read at `max(0, matching - count)`. Reject `FromEnd` with an `ArgumentException` if your database has no global ordering to count against.

Akka.Persistence.TCK includes `FromEndOffsetSpec`, an opt-in spec that checks `EventsByTag`, `CurrentEventsByTag`, `AllEvents` and `CurrentAllEvents` with `FromEnd`, using events from several persistent actors where some events have no tag. That fixture catches a plugin that counts the whole journal for a by-tag query. Inherit from it only if your plugin supports `FromEnd`. Its tests are virtual, so you can override the ones for queries your plugin doesn't implement, but each live query you support also needs its current form. Bind the TCK's `ColorFruitTagger` to `System.String` and set `ReadJournal` in your constructor. The in-memory read journal's spec is a complete example:

[!code-csharp[Main](../../../src/contrib/persistence/Akka.Persistence.Query.InMemory.Tests/InMemoryFromEndOffsetSpec.cs)]

## Building Projections

A projection reads events from a query, transforms them, and writes the result somewhere else. Because the query is an Akka.Streams `Source`, the usual [stream stages](xref:streams-builtin-stages) do the work:

1. `Select` converts each event into the read side's types;
2. `Grouped` or `GroupedWithin` batches writes, so the read-side database sees one insert per batch instead of one per event; and
3. `SelectAsync` calls an asynchronous API, such as a database driver, with a parallelism you choose. Use a parallelism of 1 when the order of writes matters.

Three things go wrong with long-running projections in production:

1. The database behind a live query fails, and the stream fails with it. Run the query inside `RestartSource.OnFailuresWithBackoff` and restart it from the stored offset, so a database restart doesn't leave the projection stopped;
2. The projection crashes after writing a batch but before storing its offset, then replays that batch when it restarts. Store the offset atomically with the data, or make the writes idempotent so a replay is harmless; and
3. Thousands of live `EventsByPersistenceId` queries, one per entity, each poll the database every refresh interval. Use one `EventsByTag` or `AllEvents` query per projection instead.

## In-Memory Read Journal for Tests

A projection's logic needs tests, but you don't want those tests to depend on a database. The Akka.Persistence.Query.InMemory package provides `InMemoryReadJournal`, which reads from the in-memory journal and implements all eight predefined queries. Its identifier is `akka.persistence.query.journal.inmem`. It's available since v1.5.1.

```shell
dotnet add package Akka.Persistence.Query.InMemory
```

Set up the in-memory journal with Akka.Hosting, as described in [Testing With the In-Memory Journal](xref:hosting-persistence#testing-with-the-in-memory-journal), then get the read journal from the test's `ActorSystem`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/Query/PersistenceQuerySamples.cs?name=in-memory-read-journal-setup)]

There's no read journal configuration to add. `ReadJournalFor` loads the read journal's defaults, and by default it reads from whichever journal is the default, which `WithInMemoryJournal` sets up. The read journal also works with the Persistence TestKit's `TestJournal`, which is an in-memory journal underneath.

This test writes orders through a persistent actor and checks that the projection from [Resuming a Projection](#resuming-a-projection) picks up only the new events on its second run:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/Query/PersistenceQuerySamples.cs?name=projection-test)]

And this one checks the `FromEnd` query from earlier:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Persistence/Query/PersistenceQuerySamples.cs?name=from-end-test)]

`RecentOrders.Stream` is a live query, so the test takes the two events it expects and lets `Take` cancel the stream.

The in-memory read journal has limits you should know about:

1. Live queries poll every `refresh-interval`, 3 seconds by default. A test that writes an event and then waits for a live query to see it can take that long, so lower the interval in tests that depend on it, or use the current queries, which see every acknowledged write;
2. Events never leave memory and are never serialized, so these tests can't catch a [serialization](xref:serialization) problem or a plugin's ordering rules. Keep at least one integration test against your real plugin; and
3. Offsets are `Sequence` positions in the journal's memory. They're only meaningful within one `ActorSystem`, so don't store them anywhere that outlives the test.

## Configuration Reference

Each read journal reads its settings from the [HOCON](xref:hocon) path that matches its identifier. These are the in-memory read journal's settings and their defaults:

```hocon
akka.persistence.query.journal.inmem {
  class = "Akka.Persistence.Query.InMemory.InMemoryReadJournalProvider, Akka.Persistence.Query.InMemory"

  # the write journal to read from; empty means akka.persistence.journal.plugin
  write-plugin = ""

  # how often live queries poll for new events
  refresh-interval = 3s

  # how many events to fetch per replay and buffer until downstream asks for them
  max-buffer-size = 100
}
```

To shorten the polling interval in tests, add the setting with `AddHocon`, for example `builder.AddHocon("akka.persistence.query.journal.inmem.refresh-interval = 200ms", HoconAddMode.Prepend)`. Other plugins use their own paths and settings, so check their documentation.

## Further Reading

1. [Event Sourcing](xref:persistent-actors)
2. [Event Adapters](xref:event-adapters), for tagging and for separating your domain model from your storage model.
3. [Configuring Akka.Persistence With Akka.Hosting](xref:hosting-persistence)
4. [Persistence Testing](xref:persistence-testing)
5. [Akka.Streams Basics](xref:streams-basics)
6. Sample: ["Akka.NET Event-Sourcing and CQRS with Akka.Persistence"](https://github.com/petabridge/akkadotnet-code-samples/tree/master/src/cqrs/cqrs-sqlserver), which builds projections with Persistence Query.
7. Petabridge: ["Scaling Akka.Persistence.Query to 100k+ Concurrent Queries for Large-Scale CQRS"](https://petabridge.com/blog/largescale-cqrs-akkadotnet-v1.5/)
