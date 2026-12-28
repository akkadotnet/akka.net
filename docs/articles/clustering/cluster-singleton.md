---
uid: cluster-singleton
title: Cluster Singleton
---

# Cluster Singleton

Some jobs must be done by exactly one actor in the whole cluster. Two copies of a job scheduler would run every job twice. Two consumers on a queue that has to be read in order would break the ordering. Two actors handing out sequence numbers would hand out duplicates.

A cluster singleton is an actor that Akka.Cluster keeps running on exactly one node at a time. If that node leaves or dies, the singleton starts again on another node. Every other node talks to it through a proxy that always knows where it currently lives.

## When Should You Use a Cluster Singleton?

Use a singleton when any of these are true:

1. One authority has to make cluster-wide decisions, such as a scheduler that decides which node runs each job;
2. An external system only allows one consumer or one connection, such as an ordered queue or a rate-limited API; or
3. A coordinator hands out work and tracks who's doing it, while the work itself runs elsewhere.

Don't use a singleton as your first design choice. Every message it handles goes through one actor on one node, so it caps your throughput and it's unavailable while it moves. Use something else when:

* You have many independent pieces of state (users, orders, devices). Use [Cluster Sharding](xref:cluster-sharding), which spreads them across every node;
* You need a fixed number of always-running workers. Use [Sharded Daemon Process](xref:sharded-daemon-process); or
* Every node needs a copy of the same data. Use [Distributed Data](xref:distributed-data) or [Distributed Publish-Subscribe](xref:distributed-publish-subscribe).

## How It Works

Two actors do the work: a manager that decides where the singleton runs, and a proxy that delivers messages to it.

### Singleton Manager

The `ClusterSingletonManager` runs on every node that is allowed to host the singleton: all nodes, or all nodes with a given role. Only the manager on the oldest `Up` member creates the singleton, as a child actor from the `Props` you supply. The others wait.

The oldest member stays the oldest until it leaves the cluster, so the singleton doesn't move around while the cluster is stable. Members in `WeaklyUp` status never host it.

When the oldest node leaves gracefully, its manager sends the singleton a termination message, waits for it to stop, and hands over to the manager on the next-oldest node, which starts a new instance. When the oldest node crashes instead, there's no hand-over: the new oldest node waits until the crashed node has been downed and removed, plus a safety margin, before it starts the singleton. That wait is what keeps two copies from running at the same time.

### Singleton Proxy

The `ClusterSingletonProxy` runs on every node that needs to talk to the singleton. It tracks the oldest member, finds the singleton there with an `Identify` message (retried every second until it gets an answer), and forwards everything you send it.

While the singleton is moving, the proxy buffers messages and delivers them once it finds the new instance. The buffer holds 1,000 messages by default. When it's full, the proxy drops the oldest message to make room and only logs it at `Debug` level.

## Setting Up a Singleton With Akka.Hosting

The singleton APIs are in Akka.Cluster.Tools, which Akka.Cluster.Hosting already references:

```shell
dotnet add package Akka.Cluster.Hosting
```

Any actor can be a singleton. This one hands out job ids that must be unique across the cluster, which is only true if there's one instance of it:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Clustering/ClusterSingletonSample.cs?name=singleton-actor)]

On each node that may host the singleton, call `WithSingleton`. It starts the manager and, by default, a proxy that it registers in the `ActorRegistry`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Clustering/ClusterSingletonSample.cs?name=with-singleton)]

Three things to note:

* `singletonName` names the manager actor (`/user/job-ids`) and the singleton under it (`/user/job-ids/job-ids`). Every node must use the same name;
* `Role = "backend"` limits the singleton to nodes with that role. The node has to declare the role in `ClusterOptions.Roles`, or the manager fails at startup with an `ArgumentException` ("doesn't have the role"); and
* `TerminationMessage` is what the manager sends the singleton before a hand-over. The default is `PoisonPill`, which is fine unless the actor has to release something first. `JobIdAllocator` handles `StopAllocator` and stops itself.

Nodes that only need to send messages to the singleton call `WithSingletonProxy` instead. Use the same name and the same role, so the proxy looks for the singleton on the right nodes:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Clustering/ClusterSingletonSample.cs?name=with-singleton-proxy)]

To use the singleton from your own services, inject `IRequiredActor<JobIdAllocator>`. Both `WithSingleton` and `WithSingletonProxy` register the proxy under that key:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Clustering/ClusterSingletonSample.cs?name=required-actor)]

The `Ask` timeout matters here. While the singleton is moving, the proxy holds the request in its buffer, and your caller waits. Pick a timeout your callers can live with, and treat a timeout as "try again", not as "this failed for good".

For a complete application built around a singleton, see the `rabbitmq-backpressure` sample in "[Akka.NET Code Samples](https://github.com/petabridge/akkadotnet-code-samples/tree/master/src/reliability/rabbitmq-backpressure)", which uses one to keep a single consumer on a RabbitMQ queue.

## Setting Up a Singleton Without Akka.Hosting

If you create the `ActorSystem` yourself, start the manager and proxy as top-level actors on each node:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Clustering/ClusterSingletonSample.cs?name=manager-proxy-props)]

The proxy finds the singleton at `singletonManagerPath` plus the singleton name, so the names on both sides have to match. If you leave out `WithSingletonName`, both sides use the default name `"singleton"`.

## Testing a Singleton

A singleton is an ordinary actor. The manager and proxy only decide where it runs, so you can test its behavior with the TestKit and no cluster at all:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Clustering/ClusterSingletonSample.cs?name=singleton-actor-test)]

To test the code that uses `IRequiredActor<JobIdAllocator>`, register a plain actor under that key in an Akka.Hosting.TestKit test. See [Testing with Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md).

## What Goes Wrong in Production?

Most singleton problems show up as timeouts on the callers' side. Here's what causes them and what to do about each.

### The Singleton Is Unavailable While It Moves

There's always a gap between the old instance stopping and the new one starting:

* On a graceful leave, such as a deploy, the gap is the time it takes the singleton to stop plus one hand-over round trip, usually a few seconds;
* On a crash, the gap with default settings is about 45 seconds: about 5 seconds for the failure detector to mark the node unreachable, 20 seconds of `stable-after` before the [Split Brain Resolver](xref:split-brain-resolver) downs it, and a 20-second removal margin before the singleton starts elsewhere; and
* The singleton moves every time the oldest node leaves, so a rolling deploy moves it at least once.

During the gap, the proxy buffers up to 1,000 messages, and anything beyond that is dropped. Size the buffer for your traffic, and give callers timeouts and retries.

### State and In-Flight Messages Are Lost on a Move

The new instance starts from scratch. In the sample above, `JobIdAllocator` would start counting from 1 again and hand out duplicate ids. If the singleton's state matters, make it a persistent actor so it recovers its state on the new node. See [Persistent Actors](xref:persistent-actors).

Messages that were in the old instance's mailbox when its node crashed are gone. If that isn't acceptable, have the singleton acknowledge each message and have senders retry until they get the acknowledgement, or use [Reliable Delivery](xref:reliable-delivery).

### The Singleton Becomes a Bottleneck

One actor processes one message at a time, on one node, for the whole cluster. You'll see it as rising `Ask` timeouts and a growing mailbox on the singleton's node, and it gets worse as you add nodes. Keep the singleton to decisions and coordination, and push the actual work out to workers or to [Cluster Sharding](xref:cluster-sharding).

### Two Singletons Run at Once

With the default configuration this shouldn't happen. The [Split Brain Resolver](xref:split-brain-resolver) downs one side of a network partition, and the removal margin gives the losing side time to stop its singleton before the winning side starts one. It does happen if you disable the downing provider, or if you lower `stable-after` or `down-removal-margin` below the time it takes a partitioned node to shut down.

For singletons where a duplicate would corrupt data, add a [lease](xref:lease). The manager has to acquire the lease before it starts the singleton, and if the lease is lost it stops the singleton and tries to acquire the lease again. In Akka.Hosting, set `ClusterSingletonOptions.LeaseImplementation` to a lease option from one of the coordination packages, such as Akka.Coordination.Azure or Akka.Coordination.KubernetesApi.

### The Singleton Never Moves

If no downing provider is configured, nothing ever removes a crashed node, and the new oldest node waits for that removal forever. The singleton stays down. Keep the Split Brain Resolver, which is the default.

### The Proxy Never Finds the Singleton

If the proxy's name or role doesn't match the manager's, or no node with the role is running, the proxy keeps looking and buffers your messages. After 30 seconds it logs a warning: "ClusterSingletonProxy failed to find an associated singleton named [...] in role [...]". Check that both sides use the same `singletonName` and `Role`.

## Configuration Defaults

These are the defaults from Akka.Cluster.Tools' `reference.conf`, with the Akka.Hosting option that overrides each one. `ClusterSingletonOptions` applies to both the manager and the proxy.

| Setting | Default | Akka.Hosting |
|---|---|---|
| `akka.cluster.singleton.singleton-name` | `"singleton"` | `singletonName` argument |
| `akka.cluster.singleton.role` | `""` (all nodes) | `Role` |
| `akka.cluster.singleton.hand-over-retry-interval` | `1s` | HOCON only |
| `akka.cluster.singleton.min-number-of-hand-over-retries` | `15` | HOCON only |
| `akka.cluster.singleton.use-lease` | `""` (no lease) | `LeaseImplementation` |
| `akka.cluster.singleton.lease-retry-interval` | `5s` | `LeaseRetryInterval` |
| `akka.cluster.singleton-proxy.singleton-identification-interval` | `1s` | `SingletonIdentificationInterval` |
| `akka.cluster.singleton-proxy.buffer-size` | `1000` (`0` disables buffering) | `BufferSize` |
| `akka.cluster.singleton-proxy.log-singleton-identification-failure` | `true` | `LogSingletonIdentificationFailure` |
| `akka.cluster.singleton-proxy.singleton-identification-failure-period` | `30s` | `SingletonIdentificationFailurePeriod` |

The removal margin, the wait before a singleton restarts after a crash, comes from `akka.cluster.down-removal-margin`. It's `off` by default, in which case the Split Brain Resolver's `stable-after` (20 seconds) is used. `consider-app-version` is still listed in `reference.conf` but no longer has any effect.

## Migrating From ClusterSingleton.Init

`ClusterSingleton.Get(system).Init(...)` is obsolete since v1.5.32 and will be removed in v1.6. Use `WithSingleton` or the `ClusterSingletonManager` and `ClusterSingletonProxy` props shown above.

`Init` named its manager actor `singletonManager` plus the singleton name. If you're migrating a running cluster with a rolling upgrade, keep that name, so old and new nodes manage the same singleton:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Clustering/ClusterSingletonSample.cs?name=migrate-from-init)]

Nodes that only use the proxy need the same manager name: pass `singletonManagerPath: "/user/singletonManagerjob-ids"` to `WithSingletonProxy`. The [v1.5.32 upgrade advisory](xref:akkadotnet-v15-upgrade-advisories#upgrading-to-akkanet-v1532) has the equivalent change without Akka.Hosting.

## Further Reading

1. For the guided version of registering actors with Akka.Hosting and injecting them with `IRequiredActor<T>`, see Bootcamp: "[Akka.Hosting, Routers, and Dependency Injection](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting/)".
2. [Akka.Cluster Overview](xref:cluster-overview)
3. [Akka.Cluster with Akka.Hosting](../hosting/clustering.md)
4. [Split Brain Resolver](xref:split-brain-resolver)
5. [Cluster Sharding](xref:cluster-sharding)
6. [Sharded Daemon Process](xref:sharded-daemon-process)
7. [Lease](xref:lease)
8. [Reliable Delivery](xref:reliable-delivery)
9. "[Building a Distributed Job Scheduler with Akka.NET](https://petabridge.com/blog/akkadotnet-distributed-job-scheduler/)"
10. "[Self-Healing Akka.NET Clusters](https://petabridge.com/blog/akkadotnet-cluster-split-brain-resolver/)"
