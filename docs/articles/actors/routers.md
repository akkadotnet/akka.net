---
uid: routers
title: Routers
---

# Routers

An actor processes one message at a time. That's what makes its state safe, and it's also what makes it a bottleneck when the work is slow and stateless: parsing documents, resizing images, calling an HTTP API. You want five or fifty copies of that actor working in parallel, and you don't want every sender to track which copy is free.

A router is an `IActorRef` that forwards each message it receives to one or more other actors, called routees, according to a routing strategy. Senders talk to the router as if it were a single actor.

## Do You Need a Router?

Use a router when all 3 of these are true:

1. Any routee can handle any message, because the routees are stateless or hold only read-only state;
2. One actor can't keep up, and running more copies in parallel fixes that; and
3. You're happy to push messages at the routees without them asking for work.

Don't use a router when:

* Each message belongs to an entity with its own state, such as a customer, order or device. Use [Akka.Cluster.Sharding](xref:cluster-sharding). A consistent hashing router can pin a key to one routee, but when the number of routees changes the keys move to other routees and the state doesn't go with them.
* Routees need to control how much work they take on. Routers don't apply backpressure: a slow routee's [mailbox](xref:mailboxes) keeps growing. Use [Akka.Streams](xref:streams-introduction) or have workers pull work from a coordinator.
* Routing depends on business logic, such as "send VIP customers to this actor". Write a plain parent actor that decides where each message goes.

## Pools vs. Groups

Every router is one of two kinds:

| | Pool | Group |
|---|---|---|
| Who creates the routees | The router creates them from one `Props` | You create them, anywhere |
| How the router finds them | They're its children | By actor path, through `ActorSelection` |
| Who supervises them | The router | Their own parents |
| Typical use | Parallel, stateless workers in one process | Routing to actors that already exist, often on other nodes |

Use a pool for local parallelism. Use a group when the routees have a life of their own, such as actors started elsewhere in your application or on other nodes of an [Akka.Cluster](xref:cluster-routing).

## Creating a Router With Akka.Hosting

All of the examples on this page route to this worker. It holds no state, so any instance can count the words in any document:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/RoutersSamples.cs?name=routers-worker)]

With [Akka.Hosting](../hosting/index.md), create the router inside `WithActors` and register it in the `ActorRegistry`. Any class resolved from [dependency injection](../hosting/dependency-injection.md) can then take an `IRequiredActor<WordCountWorker>`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/RoutersSamples.cs?name=routers-hosting)]

Two things to note:

1. `WithRouter(new RoundRobinPool(5))` is the only line that makes this a router. Without it you'd get a single `WordCountWorker`, and the registration and the callers wouldn't change; and
2. `resolver.Props<WordCountWorker>()` creates the routees through `IServiceProvider`, so their constructor dependencies are injected. `Props.Create(() => new WordCountWorker())` works too when the routees have no dependencies.

Add the extension method to the `ActorSystem` at startup:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/RoutersSamples.cs?name=routers-hosting-startup)]

### Creating a Pool Inside an Actor

When only one actor sends work to the pool, make the pool that actor's child. The pool is then stopped and restarted along with its parent:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/RoutersSamples.cs?name=routers-pool-in-actor)]

### Creating a Group

A group takes the paths of actors that already exist. The router doesn't create, watch or stop them:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/RoutersSamples.cs?name=routers-group)]

### Defining a Router in HOCON

You can also describe the router in an `akka.actor.deployment` section and create the actor with `FromConfig.Instance`. Use this when operations staff need to change the pool size or strategy without a rebuild. Akka.Hosting has no typed option for deployment sections, so pass the [HOCON](xref:hocon) through `AddHocon`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/RoutersSamples.cs?name=routers-hosting-hocon)]

The deployment key is the actor's path under `/user`: `/word-counters` for a top-level actor, `/indexer/word-counters` for a child of `indexer`. A group lists its routees under `routees.paths`:

```hocon
akka.actor.deployment {
  /word-counters {
    router = round-robin-group
    routees.paths = ["/user/counter-1", "/user/counter-2", "/user/counter-3"]
  }
}
```

The rules for combining HOCON and code:

1. HOCON only applies when the `Props` already have a router, either `FromConfig.Instance` or any pool or group. If the `Props` have no router, the deployment section is ignored and you get one plain actor. The `RouterMisconfiguration` debug option in the sample above logs a warning when that happens;
2. When both code and HOCON define a router for the same path, the HOCON settings win; and
3. `FromConfig.Instance` with no matching deployment section fails actor creation with a `ConfigurationException` ("Configuration missing for router").

The `router` value names the strategy: `round-robin-pool`, `random-group`, `consistent-hashing-pool` and so on. See [Routing Strategies](xref:routing-strategies) for the full list.

## What Happens When a Routee Fails?

A group router doesn't supervise its routees, so a failing routee is handled by its own parent. Path-based routees aren't watched either: if one stops, the group keeps sending to its path and those messages go to dead letters.

A pool router is the parent of its routees, so it supervises them. By default a pool uses `SupervisorStrategy.DefaultStrategy`, the same strategy every actor gets:

1. Most exceptions restart the routee that threw. The other routees aren't affected and the routee keeps its place in the pool;
2. `ActorInitializationException`, `ActorKilledException` and `DeathPactException` stop the routee instead; and
3. A stopped routee is removed from the pool and isn't replaced. When the last routee is removed, the pool stops itself, unless it has a resizer.

That third rule is the one that surprises people. If a routee's constructor throws, Akka.NET stops it, and the pool quietly gets smaller. A pool of 5 can become a pool of 1 without any error reaching the senders.

To handle failures differently, give the pool its own strategy:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/RoutersSamples.cs?name=routers-supervision)]

`Directive.Resume` skips the message that failed and keeps the routee running. `Directive.Escalate` sends the failure to the pool's parent. If that parent restarts the pool, all of the routees are restarted with it. See [Supervision](xref:supervision) for the full set of directives.

## Routing Strategies

The strategy decides which routee gets each message. Pick the first row that fits:

| Strategy | Pool | Group | Use it when |
|---|---|---|---|
| Round robin | `RoundRobinPool` | `RoundRobinGroup` | Messages take about the same time to process. This is the default choice |
| Random | `RandomPool` | `RandomGroup` | Rarely better than round robin. Load evens out only over many messages |
| Smallest mailbox | `SmallestMailboxPool` | none | Processing times vary a lot and the routees are local |
| Consistent hashing | `ConsistentHashingPool` | `ConsistentHashingGroup` | Messages with the same key should go to the same routee |
| Broadcast | `BroadcastPool` | `BroadcastGroup` | Every routee needs every message |
| Scatter-gather first completed | `ScatterGatherFirstCompletedPool` | `ScatterGatherFirstCompletedGroup` | You ask every routee and take the fastest answer |
| Tail chopping | `TailChoppingPool` | `TailChoppingGroup` | You ask one routee and try another if it's slow |

[Routing Strategies](xref:routing-strategies) covers each one in detail, with its HOCON settings and failure modes. Akka.Cluster.Metrics adds an adaptive load-balancing router that routes by CPU and memory use on each node: see [Akka.Cluster.Metrics](xref:cluster-metrics).

## Resizable Pools

A fixed-size pool is sized for one load level. A resizer adds routees when all of them are busy and removes routees when most of them are idle.

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/RoutersSamples.cs?name=routers-resizer)]

The same resizer in HOCON. Only `enabled = on` is required, and everything else falls back to the defaults below:

```hocon
akka.actor.deployment {
  /word-counters {
    router = round-robin-pool
    resizer {
      enabled = on
      lower-bound = 2
      upper-bound = 10
    }
  }
}
```

| Setting | Default | What it does |
|---|---|---|
| `enabled` | `off` | Turns the resizer on |
| `lower-bound` | `1` | The fewest routees the pool keeps |
| `upper-bound` | `10` | The most routees the pool creates |
| `pressure-threshold` | `1` | When a routee counts as busy. `0`: it's processing a message. `1`: it's processing a message and has more waiting. `N`: it has at least `N` messages waiting |
| `rampup-rate` | `0.2` | Grow by 20% of the current size, rounded up, when every routee is busy |
| `backoff-threshold` | `0.3` | Shrink when fewer than 30% of routees are busy. `0` or less never shrinks |
| `backoff-rate` | `0.1` | Shrink by 10% of the current size, rounded up |
| `messages-per-resize` | `10` | How many messages to route between resize checks |

Two things to know before you turn this on:

1. A `pressure-threshold` above 1 reads every routee's mailbox count on each resize check, which costs more than the default check of whether a routee is busy; and
2. A pool with a resizer doesn't stop itself when its last routee stops.

## Messages Routers Handle Themselves

Most messages go to a routee. A few are handled differently.

### Broadcast

Wrap a message in `Broadcast` to send it to every routee, whatever the strategy:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/RoutersSamples.cs?name=routers-broadcast)]

The router unwraps the message, so each routee receives a `CountWords`, not a `Broadcast`.

### PoisonPill and Kill

`PoisonPill` and `Kill` sent to a router are handled by the router itself, not forwarded. Stopping a pool stops its routees too, because they're its children. Each routee finishes the message it's processing and then stops, and anything left in its mailbox goes to dead letters.

To let the routees finish their queued work first, broadcast the `PoisonPill` instead:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/RoutersSamples.cs?name=routers-graceful-stop)]

> [!WARNING]
> `Broadcast(PoisonPill.Instance)` and `Broadcast(Kill.Instance)` stop every routee, including a group's routees, which the router doesn't own. Broadcasting a `PoisonPill` to a group stops actors that other parts of your application may still be using.

See [Stopping Actors](xref:receive-actor-api#stopping-actors) for how `PoisonPill` and `Kill` differ.

### Management Messages

These messages change or inspect the routee list:

| Message | Effect |
|---|---|
| `GetRoutees.Instance` | The router replies with a `Routees` message listing its current routees |
| `AddRoutee` | Adds a routee, for example `new AddRoutee(Routee.FromActorRef(actor))` |
| `RemoveRoutee` | Removes a routee. A pool also stops the removed child |
| `AdjustPoolSize` | Adds (positive number) or removes (negative number) pool routees |

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/RoutersSamples.cs?name=routers-management)]

Management messages go through the router actor's mailbox, so they're processed in the order you send them.

## Why Routers Aren't a Bottleneck

A router looks like an actor, but ordinary messages never wait in the router actor's mailbox. The routing logic runs inside the router's `IActorRef`, on the thread of whoever called `Tell`, and the message goes straight into the chosen routee's mailbox. Only management messages, `PoisonPill` and `Kill` go through the router actor.

This has two consequences:

1. Many senders can route through one router concurrently without queueing behind each other; and
2. [Message order](xref:message-delivery-reliability) is kept only between one sender and one routee. Two messages from the same sender can go to different routees and be processed in either order.

## What Goes Wrong in Production

1. Mailboxes grow without limit. A router keeps pushing even when routees fall behind. You'll see memory climb and latency rise across the whole pool. Add more routees, a resizer, or switch to a pull-based design with backpressure.
2. The pool shrinks without anyone noticing. Routees that stop, for example from a constructor exception, aren't replaced. Check `GetRoutees` in a [health check](../hosting/health-checks.md), or keep constructors free of I/O.
3. Group paths go nowhere. A typo in `routees.paths` or a routee that stopped sends messages to dead letters without an exception. Watch the dead-letter log.
4. Keys move. Resizing a consistent hashing pool, or a node joining a clustered group, remaps some keys to other routees. Anything a routee cached for those keys is lost. Use [Cluster Sharding](xref:cluster-sharding) when routees own state.
5. Ask-based routers don't get answers. Scatter-gather and tail-chopping routers wait for a reply, so routees must reply to `Sender`. If they don't, the caller gets a `Status.Failure` with an `AskTimeoutException` when `within` expires.

## Testing Routers

Test the routee on its own first: a pool's routees are ordinary actors created from `Props`. To test that the router is wired up correctly, start it with the same extension method production uses and use [Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md):

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/RoutersSamples.cs?name=routers-hosting-test)]

## Further Reading

1. For the guided version, see Bootcamp: ["Akka.Hosting, Routers, and Dependency Injection"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting/).
2. [Routing Strategies](xref:routing-strategies)
3. [Akka.Cluster Routing](xref:cluster-routing)
4. [Akka.Cluster.Sharding](xref:cluster-sharding)
5. [Supervision](xref:supervision)
6. [Akka.Hosting](../hosting/index.md)
7. ["Cluster Client" sample](https://github.com/petabridge/akkadotnet-code-samples/tree/master/src/clustering/cluster-client), which runs a clustered `RoundRobinPool` of workers.
8. ["What Happens When Akka.NET Actors Restart"](https://petabridge.com/blog/akkadotnet-actors-restart/)
9. ["How Akka.NET Actors Process Messages"](https://petabridge.com/blog/how-akkadotnet-actors-process-messages/)
