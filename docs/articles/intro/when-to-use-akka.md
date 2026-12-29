---
uid: when-to-use-akka
title: When should you use Akka.NET?
---

# When Should You Use Akka.NET?

Akka.NET is a toolkit, not a platform you have to move into. The same actors run inside a desktop app, a single web service, or a 50-node cluster, so the size of your application isn't a good test for whether Akka.NET fits. The kind of problem you have is.

[Actors](../concepts/actors.md) are good at four kinds of problems, and many systems have more than one of them. Ask yourself:

1. [Would one writer per entity simplify your system?](#one-writer-per-entity)
2. [Do you need to react to state changes in real time?](#reacting-to-state-changes-in-real-time)
3. [Are you ingesting a stream of events from the real world?](#processing-streams-of-events)
4. [Do you have parallel work that needs coordinating?](#coordinating-parallel-work)

If you answered yes to any of them, the sections below show what actors do for that problem. If you answered no to all four, Akka.NET probably isn't the right tool, and [When Not to Use Akka.NET](#when-not-to-use-akkanet) covers what to use instead.

"Does it need to run on more than one machine?" isn't on the list. That question changes how you deploy an Akka.NET application, not whether you should use one.

## One Writer per Entity

Shopping carts, user sessions, game lobbies, in-flight payments, and digital twins are all entities: things with their own identity and state that many requests want to change.

Without actors, each entity usually lives in a database row. Every request handler, background job, and message consumer that touches it loads the row, changes it, and writes it back. That's coordination through the database, and it comes with optimistic concurrency exceptions, retry loops, row locks, and the occasional lost update when two writers race.

With actors, each entity gets exactly one actor that owns its state. Every change is a message to that actor, and the actor handles its messages one at a time, in order. Two changes can't race, the state sits in memory next to the code that uses it, and there's nothing to lock.

Many entities also move through distinct states. An order goes from open to paid to fulfilling to completed. Actors model that directly with [behavior switching](../actors/receive-actor-api.md#becomeunbecome), where each state has its own message handlers:

```csharp
public sealed class OrderActor : ReceiveActor
{
    private readonly List<string> _items = new();

    public OrderActor() => Become(Open);

    private void Open()
    {
        Receive<AddItem>(add => _items.Add(add.Sku));
        Receive<Checkout>(_ => Become(Paid));
    }

    private void Paid() => Receive<StartFulfillment>(_ => Become(Fulfilling));

    private void Fulfilling() => Receive<Delivered>(_ => Become(Completed));

    private void Completed() { }
}
```

An order that's already being fulfilled has no handler for `AddItem`, so there's no `if` statement to forget: the message goes unhandled, and you add a handler that replies with a rejection if the caller needs one. The whole state machine is one class you can read from top to bottom and test without a database.

When the state has to survive a restart, [Akka.Persistence](../persistence/event-sourcing.md) journals the events that changed it and replays them on startup. When there are more entities than one machine can hold, [Cluster Sharding](../clustering/cluster-sharding.md) spreads them across a cluster and routes each message to the node that owns its entity, and a [split brain resolver](../clustering/split-brain-resolver.md) keeps it at one actor per entity when nodes fail.

## Reacting to State Changes in Real Time

In a database-driven system, finding out that something changed means polling, or adding change data capture. That's fine for a nightly report and hopeless for safety monitoring, dynamic pricing, telephony, or games. Nobody would build a multiplayer game where the server takes two seconds to notice you moved.

In an [actor system](../concepts/actor-systems.md), the actor's in-memory state is the source of truth, and it can only change while the actor processes a message. So the actor knows the moment something changes and can act on it right away: push the update to browsers over SignalR, WebSockets, or Server-Sent Events, raise an alarm, or tell other actors. [Akka.NET and ASP.NET Core](../deployment/aspnet-core.md) shows how to wire actors into a web application. The actor reads that state like any other field, so it doesn't need a database query to decide how to react.

That's different from the "event-driven" systems built on a message bus, where each handler still has to ask the database what an event means. An actor reacts with the state already in hand.

## Processing Streams of Events

Sensor readings, telemetry, clicks, market data, and Kafka topics usually arrive as one big mixed stream, but each event in it is about one specific thing: this sensor, this ticker, this customer.

So split the stream by entity and hand each event to the actor that owns it. [Akka.Streams](../streams/introduction.md) does the plumbing, with connectors for Kafka, RabbitMQ, Azure Service Bus, and more through [Alpakka](https://github.com/akkadotnet/Alpakka) and [Akka.Streams.Kafka](https://github.com/akkadotnet/Akka.Streams.Kafka). Hand events to your actors with `SelectAsync` and `Ask`, or with `Sink.ActorRefWithAck` (see [Integrating with Actors](../streams/integration.md#integrating-with-actors)), and when your actors get busy, backpressure slows down how fast the stream reads instead of letting an in-memory queue grow until the process falls over. A plain `Tell` gives you no backpressure.

## Coordinating Parallel Work

A web crawler is the classic example. Fetch a page, find its links, skip the ones you've already seen, send the new ones out to be fetched, and know when there's nothing left to do. With `Parallel.ForEach` or `Task.WhenAll`, the bookkeeping gets messy fast, and when one fetch throws, you have to decide what restarts, with what state, and who decides.

With actors, one coordinator keeps track of every page it has seen and hands new pages to a pool of crawler actors, often behind a [router](../actors/routers.md). Only the coordinator touches that bookkeeping, so it needs no locks, and it can tell exactly when the crawl is done.

The same shape shows up all over web applications: rate limiting per caller, routing live updates to each connected client, and many writers competing for the same resource.

## Putting It Together

Most real systems have more than one of these problems. AI agents have all four. An agent session is a state machine (which tool calls are still running?), it streams tokens to and from a model, it has to stop the moment a user interrupts, and it coordinates every tool call and sub-agent it starts. Make each session an actor, and the tokens become messages in its mailbox, its states become behaviors, and each tool call becomes a child actor it can watch, cancel, or restart.

## How Actors Compare to the Alternatives

Actors aren't the only way to handle concurrency in .NET, and they work well alongside the others:

| If you're using | It's good at | Where actors help |
| --- | --- | --- |
| `lock`, `ConcurrentDictionary`, `Interlocked` | Small amounts of shared state | Larger state that's hard to keep correct with locks |
| `System.Threading.Channels` | Handing work from producers to consumers | Supervision, lifecycles, timers, and addressing across processes, which you'd otherwise build yourself |
| Rx.NET or R3 | Composing event streams | Long-lived state and state machines |
| RabbitMQ, Azure Service Bus, or Kafka | Moving durable work between services | Stateful handlers that don't query the database for every message |
| A database | Storing state and running queries | Coordinating many writers to the same state |

Akka.NET applications use databases, queues, and channels too. The question is where your live, stateful logic belongs.

## When Not to Use Akka.NET

You probably don't need actors if:

* **Simple CRUD gets the job done.** A content site or line-of-business app with no live updates is fine with a database.
* **Your background jobs don't need coordination.** A nightly file import is a job for something like Hangfire. That changes once jobs need backpressure or depend on each other.
* **Your concurrency has no state.** A CLI that calls a few APIs in parallel only needs `async`/`await` and `Task.WhenAll`.
* **Your services pass messages but keep no state.** If every handler does its work and writes to a database, a message bus with MassTransit or NServiceBus on top is the right tool. Actors start to matter once those messages are about entities whose state you have to track.

## Start Local, Grow Your Way There

You don't have to adopt all of Akka.NET at once. Start with plain actors and Akka.Streams inside the process you already run: together they solve every problem on this page. When you need more, add modules. Cluster Sharding spreads entities across machines, and Akka.Persistence makes them durable. Your domain logic and message types carry over, though each step asks something of you: persistence means recording events from a persistent actor, and clustering means [serializable messages](../serialization/serialization.md) and an entity ID to route by. At every size, [supervision](../concepts/supervision.md) keeps a failure as small as the actor it happened in.

The first step can be small. Pick one of these problems in a system you already have, solve it with a handful of actors, and see whether the code gets simpler.

**Next step:** take [Akka.NET Bootcamp](https://petabridge.com/bootcamp/), a free, self-paced course that builds one application across 13 lessons. For a longer evaluation, with a sample desktop system monitor built on Akka.NET and a comparison with Microsoft Orleans, read [When and When Not to Use Akka.NET](https://petabridge.com/blog/when-to-use-akkadotnet/) on the Petabridge blog. Akka.NET is open source under the Apache 2.0 license, and you can see who runs it in production in [Akka.NET Users and Use Cases](akka-users.md).
