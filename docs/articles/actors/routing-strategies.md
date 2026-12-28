---
uid: routing-strategies
title: Routing Strategies
---

# Routing Strategies

A [router](xref:routers) decides which routee gets each message using its routing strategy. This page covers each strategy Akka.NET ships with: what it does, when to use it, how to configure it in code and HOCON, and how it behaves when things go wrong.

The short version: start with round robin. Switch only when you can name the problem it causes.

Every example routes to a worker that replies to `Sender`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/RoutingStrategiesSamples.cs?name=routing-worker)]

## Settings Every Router Shares

These keys go in a router's `akka.actor.deployment` section. The defaults come from `akka.actor.deployment.default` in Akka.NET's reference configuration:

| Setting | Default | Applies to |
|---|---|---|
| `router` | `from-code` | All routers. Names the strategy, such as `round-robin-pool` |
| `nr-of-instances` | `1` | Pools. Ignored when `routees.paths` is set |
| `routees.paths` | `[]` | Groups. Takes precedence over `nr-of-instances` |
| `within` | `5 s` | Scatter-gather and tail-chopping routers |
| `virtual-nodes-factor` | `10` | Consistent hashing routers |
| `resizer` | `enabled = off` | Pools. See [Resizable Pools](xref:routers#resizable-pools) |
| `pool-dispatcher` | none | Pools. Inline dispatcher settings for the routees |

## Round Robin

`RoundRobinPool` and `RoundRobinGroup` send each message to the next routee in turn.

![Round Robin Router](/images/RoundRobinRouter.png)

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/RoutingStrategiesSamples.cs?name=round-robin)]

```hocon
akka.actor.deployment {
  /workers {
    router = round-robin-pool   # or round-robin-group with routees.paths
    nr-of-instances = 5
  }
}
```

Use round robin when messages take roughly the same time to process. It balances by message count, not by load: if one message takes 10 seconds, the messages queued behind it on that routee wait 10 seconds while the other routees sit idle.

## Random

`RandomPool` and `RandomGroup` send each message to a randomly chosen routee.

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/RoutingStrategiesSamples.cs?name=random)]

HOCON names: `random-pool`, `random-group`.

Random is rarely a better choice than round robin. Over many messages it spreads load about as evenly, and over a few messages it can send several in a row to the same routee.

## Smallest Mailbox

`SmallestMailboxPool` sends each message to the routee with the fewest messages waiting. There's no group version.

![SmallestMailbox Router](/images/SmallestMailbox.png)

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/RoutingStrategiesSamples.cs?name=smallest-mailbox)]

HOCON name: `smallest-mailbox-pool`.

For each message the router:

1. Picks the first routee whose mailbox is empty;
2. Otherwise picks the routee with the fewest queued messages; and
3. Falls back to round robin when it can't see any routee's mailbox, for example when every routee is remote.

Use smallest mailbox when processing times vary a lot. Two caveats:

* It counts queued messages, not the one in progress. A routee that's 30 seconds into a slow message with nothing queued looks idle and wins the next message.
* It reads every routee's mailbox count for every message, so routing costs grow with pool size.

## Consistent Hashing

`ConsistentHashingPool` and `ConsistentHashingGroup` hash a key from each message and send messages with the same key to the same routee, as long as the set of routees doesn't change.

![ConsistentHash Router](/images/ConsistentHashRouter.png)

Use consistent hashing when messages for one key must be processed in order, but different keys can be processed in parallel. For example, commands for one account go to one routee, so two withdrawals from the same account never race each other, while other accounts are handled by other routees.

The router finds the key in one of three ways, tried in this order:

1. A hash mapping delegate on the router. Senders don't need to know about hashing:

   [!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/RoutingStrategiesSamples.cs?name=consistent-hashing-mapping)]

2. The message implements `IConsistentHashable` and carries its own key:

   [!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/RoutingStrategiesSamples.cs?name=consistent-hashing-hashable)]

3. The sender wraps the message in a `ConsistentHashableEnvelope`. The routee receives the inner message:

   [!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/RoutingStrategiesSamples.cs?name=consistent-hashing-envelope)]

If the mapping returns `null` and the message has no key, the router logs a warning and the message goes to dead letters.

```hocon
akka.actor.deployment {
  /accounts {
    router = consistent-hashing-pool   # or consistent-hashing-group
    nr-of-instances = 5
    virtual-nodes-factor = 10
  }
}
```

A few things worth knowing:

* Keys that are strings, byte arrays, `Guid`s or numeric primitives are hashed directly. Any other key type is serialized with its configured serializer first, and if that fails the message is dropped with a warning. Use strings or numbers.
* `virtual-nodes-factor` is the number of points each routee gets on the hash ring. More points spread keys more evenly. The default of 10 is fine for most pools. In code, use `WithVirtualNodesFactor(int)`.
* Adding or removing a routee moves some keys to different routees. That's what the "consistent" part limits, but it doesn't prevent it. If routees keep per-key state, use [Akka.Cluster.Sharding](xref:cluster-sharding), which moves the entity with its key.

## Broadcast

`BroadcastPool` and `BroadcastGroup` send every message to every routee.

![Broadcast Router](/images/BroadcastRouter.png)

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/RoutingStrategiesSamples.cs?name=broadcast)]

HOCON names: `broadcast-pool`, `broadcast-group`.

Use it when every routee needs the same message, such as a cache invalidation sent to a set of replicas. If you only occasionally need to reach every routee of another router, wrap that one message in `Broadcast` instead. See [Broadcast](xref:routers#broadcast).

## Scatter-Gather First Completed

`ScatterGatherFirstCompletedPool` and `ScatterGatherFirstCompletedGroup` send each message to every routee, forward the first reply to the original sender and discard the rest.

![ScatterGatherFirstCompleted Router](/images/ScatterGatherFirstCompletedRouter.png)

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/RoutingStrategiesSamples.cs?name=scatter-gather)]

```hocon
akka.actor.deployment {
  /lookup {
    router = scatter-gather-pool   # or scatter-gather-group
    nr-of-instances = 5
    within = 2s
  }
}
```

Use it when any routee can answer and you want the fastest answer, such as querying several replicas of the same data.

* Every message costs N units of work for N routees.
* The first reply wins even if it's a failure. If one routee answers fast with a `Status.Failure`, the caller gets that failure, not a later success.
* If no routee answers within `within`, the caller gets a `Status.Failure` holding an `AskTimeoutException`. Always pass `within` explicitly in code.

## Tail Chopping

`TailChoppingPool` and `TailChoppingGroup` send the message to one randomly chosen routee. If no reply arrives within `interval`, they also send it to a second routee, then a third, until one answers or every routee has been tried. The first reply goes to the original sender.

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/RoutingStrategiesSamples.cs?name=tail-chopping)]

```hocon
akka.actor.deployment {
  /lookup {
    router = tail-chopping-pool   # or tail-chopping-group
    nr-of-instances = 5
    within = 2s
    tail-chopping-router.interval = 50ms
  }
}
```

Use tail chopping to cut tail latency: most requests are answered by the first routee, and only slow ones cost extra work. It's a cheaper version of scatter-gather. The idea is described in Peter Bailis's ["Doing Redundant Work to Speed Up Distributed Queries"](http://www.bailis.org/blog/doing-redundant-work-to-speed-up-distributed-queries/).

`within` is the timeout for each attempt. The first attempt starts first, so if nobody has answered `within` after the message was routed, the caller gets a `Status.Failure` holding an `AskTimeoutException`. Set both `within` and `interval`.

## Replies Through Ask-Based Routers

Scatter-gather and tail-chopping routers use `Ask` internally. Two things follow from that:

1. Routees must reply to `Sender`. A routee that replies to some other actor, or doesn't reply, causes a timeout; and
2. If the original sender is itself using `Ask`, give it a timeout longer than the router's `within`. Otherwise the caller's `Ask` times out first and the router's `Status.Failure` goes to dead letters.

## Clustered and Custom Routers

Every strategy here also works across an Akka.NET cluster, with routees added and removed as nodes join and leave. See [Akka.Cluster Routing](xref:cluster-routing). For routing by CPU and memory use on each node, see the adaptive load-balancing routers in [Akka.Cluster.Metrics](xref:cluster-metrics).

You can write your own strategy by deriving from `RoutingLogic` and `Pool` or `Group`. Routing logic runs on the sender's thread, concurrently, so it must be thread-safe. Before you write one, check whether a plain parent actor that decides where to send each message would do the job. It usually will.

## Further Reading

1. For the guided version, see Bootcamp: ["Akka.Hosting, Routers, and Dependency Injection"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting/).
2. [Routers](xref:routers)
3. [Akka.Cluster Routing](xref:cluster-routing)
4. [Akka.Cluster.Sharding](xref:cluster-sharding)
5. ["Akka.Cluster.Sharding: Distribute and Rebalance .NET Entities"](https://petabridge.com/blog/distributing-state-with-cluster-sharding/), for when routees need to own per-key state.
