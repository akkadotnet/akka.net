---
uid: hosting-lifecycle
title: Akka.Hosting Lifecycle and Shutdown
---

# Lifecycle and Shutdown

An `ActorSystem` and the .NET generic host each have their own idea of when the application is running, and when they disagree you get one of two failures. Either the host stops while the `ActorSystem` keeps running, so the process hangs on exit or a cluster node disappears without leaving the cluster. Or the `ActorSystem` terminates, for example because the split brain resolver downed this node, and the host keeps running a process with no actors in it that still reports itself as healthy.

Akka.Hosting ties the two lifecycles together through `AkkaHostedService`, the `IHostedService` that `AddAkka` registers for you. This page covers what it does when the host starts and stops, the order your startup code runs in, and the startup mistakes that hang or crash an application.

## What Happens When the Host Starts

The generic host starts its hosted services one at a time, in the order they were registered. `AddAkka` registers `AkkaHostedService` at the point where you call it. When the host reaches it, `AkkaHostedService.StartAsync` does 4 things:

1. Gets the `ActorSystem` from the `IServiceProvider`. The `ActorSystem` is created the first time anything resolves it, with your HOCON, `Setup`s, serializers, the host's `ILoggerFactory` and the DI resolver already applied. Usually `AkkaHostedService` is the first to resolve it. If another service takes an `ActorSystem` in its constructor, the `ActorSystem` is created when the host constructs that service. Either way, no actors exist yet;
2. Runs every `WithActors` delegate, in the order you added them, and waits for each one to finish before starting the next;
3. Runs every `AddStartup` delegate, in the order you added them, after all of the `WithActors` delegates have finished; and
4. Starts watching `ActorSystem.WhenTerminated`, so it can stop the host if the `ActorSystem` dies first (see [When the ActorSystem Terminates First](#when-the-actorsystem-terminates-first)).

Only then does `StartAsync` return and the host move on to the next hosted service.

If anything in steps 1-3 throws, `AkkaHostedService` logs the exception at `Critical` level, also writes it straight to the console in case logging isn't configured, runs `CoordinatedShutdown` if the `ActorSystem` was created, and rethrows. The host fails to start and the process exits with that exception. A startup failure is never silent.

The delegate you pass to `AddAkka` runs earlier than all of this: when the host constructs `AkkaHostedService`, because its constructor takes the finished `AkkaConfigurationBuilder`. An exception thrown inside that delegate, such as an invalid seed node address, still stops the host, but it surfaces as an ordinary host startup exception rather than through the `Critical` log entry above.

### Startup Ordering

Because each delegate finishes before the next one starts, later delegates can rely on everything earlier ones registered. Here's a setup that loads an inventory before anything else can use it:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/QuickStartSamples.cs?name=lifecycle-startup-order)]

What each step does:

1. The first `WithActors` delegate is `async`, so it binds to the `ActorStarter` overload and the host waits for its `Task`. It starts the inventory actor, registers it, and holds up startup until the actor confirms its data is loaded. The `Ask` carries a 10-second timeout, for reasons covered [below](#ask-without-a-timeout);
2. The second delegate creates `OrdersActor` through `resolver.Props<OrdersActor>()`. `OrdersActor` takes an `IRequiredActor<InventoryActor>` in its constructor and reads its `ActorRef` property right away. That's safe because the first delegate already registered the inventory actor; and
3. `AddStartup` runs after every `WithActors` delegate, so it's the place for work that needs all of your actors to exist, such as sending the first message or registering `CoordinatedShutdown` tasks.

The order is the order of your calls inside `AddAkka`, across all of your extension methods. Module methods such as `WithShardRegion` and `WithSingleton` start their actors through `WithActors` too, so they take their place in the same sequence. If one of your actors needs a shard region proxy in its constructor, call `WithShardRegionProxy` before the `WithActors` that creates it.

The Akka.Hosting.TestKit runs the same sequence before each test, so a test can check that startup produced a working system:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/QuickStartSamples.cs?name=lifecycle-startup-test)]

### Hosted Services That Use Actors

Registration order also decides how your own hosted services line up with Akka.NET:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/QuickStartSamples.cs?name=lifecycle-program)]

* A hosted service registered after `AddAkka` starts once every `WithActors` and `AddStartup` delegate has finished. The host stops hosted services in reverse order, so it also stops before the `ActorSystem` shuts down. This is where services that use actors belong; and
* A hosted service registered before `AddAkka` starts before any of your actors exist, and keeps running after the `ActorSystem` has terminated during shutdown.

Use `IRequiredActor<TKey>.GetAsync` in hosted services either way. It returns immediately once the actor is registered, and it keeps working if someone reorders the registrations or turns on `HostOptions.ServicesStartConcurrently`, which starts every hosted service at once and removes the ordering guarantee entirely.

## What Happens When the Host Stops

The host stops when it gets Ctrl+C or `SIGTERM` (which is what `docker stop` and Kubernetes send), when a Windows service is stopped, or when your code calls `IHostApplicationLifetime.StopApplication()`. It calls `StopAsync` on each hosted service in reverse registration order.

`AkkaHostedService.StopAsync` runs `CoordinatedShutdown` with `CoordinatedShutdown.ClrExitReason` and waits for it to finish. `CoordinatedShutdown` works through its phases in order: your services stop taking work, Cluster Sharding hands off this node's shards, the node leaves the cluster, and finally the `ActorSystem` terminates. Once `StopAsync` returns, the host finishes stopping and the process exits. You don't write any of this yourself.

### How Long Shutdown Takes

`AkkaHostedService` doesn't pass the host's cancellation token to `CoordinatedShutdown`. The phase timeouts in `akka.coordinated-shutdown.phases` decide how long Akka.NET waits:

* Most phases time out after 5 seconds (`default-phase-timeout`);
* `cluster-sharding-shutdown-region`, `cluster-exiting` and `actor-system-terminate` time out after 10 seconds each; and
* A phase only waits for its full timeout when one of its tasks doesn't finish. A clean cluster leave usually takes a few seconds, but the worst case across all of the default phases is 75 seconds.

Platforms don't wait forever. Kubernetes kills a pod with `SIGKILL` once `terminationGracePeriodSeconds` (30 seconds by default) has passed. A node that's killed in the middle of leaving never finishes leaving: the rest of the cluster has to notice it's unreachable and wait for the split brain resolver to down it, roughly 25 seconds with default settings, before its shards and singletons move somewhere else.

If your shutdown needs more time than that, raise both limits:

1. Set `HostOptions.ShutdownTimeout` (30 seconds by default) to at least as long as your shutdown needs. The `Configure<HostOptions>` call in the sample above sets it to 60 seconds; and
2. Set your platform's grace period, such as Kubernetes' `terminationGracePeriodSeconds`, a few seconds longer than that.

### Running Your Own Code During Shutdown

Use `CoordinatedShutdown` tasks for cleanup that involves actors. They run on every shutdown path, in a fixed order relative to shard hand-off and cluster leave. `IHostApplicationLifetime.ApplicationStopping` callbacks don't: when the `ActorSystem` terminates first (see the next section), the host only starts stopping after your actors are already gone. Register them from `AddStartup`, where both the `ActorSystem` and your registered actors are available:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/QuickStartSamples.cs?name=lifecycle-shutdown-task)]

`PhaseServiceStop` runs before any of the cluster phases, so the orders actor finishes the messages already in its mailbox while the node is still a full cluster member. If a task throws or runs past its phase's timeout, `CoordinatedShutdown` logs it and moves on to the next phase. [Coordinated Shutdown](../actors/coordinated-shutdown.md) lists every phase and how to add your own.

## When the ActorSystem Terminates First

The other direction matters just as much. `AkkaHostedService` waits on `ActorSystem.WhenTerminated`, and when the `ActorSystem` terminates it calls `IHostApplicationLifetime.StopApplication()`. The host then shuts down normally and stops your other hosted services. The `ActorSystem` can terminate on its own when:

1. The split brain resolver downs this node during a network partition;
2. Another node or a management tool tells this node to leave the cluster; or
3. Your code runs `CoordinatedShutdown.Get(system).Run(...)` or calls `ActorSystem.Terminate()`.

`AkkaHostedService` also sets `Environment.ExitCode` to the shutdown reason's exit code (since v1.5.77), so the process exits with a failure code: 3 when this node was downed, 4 when it gave up joining the cluster, and the other codes listed under [Exit Codes](../actors/coordinated-shutdown.md#exit-codes). A process supervisor such as Kubernetes, systemd or Windows service recovery can then restart the process, and it joins the cluster again as a new node. A reason whose exit code is 0 leaves `Environment.ExitCode` alone. That covers a node that left the cluster, and a normal host shutdown, which runs `CoordinatedShutdown` with `ClrExitReason` first. Before v1.5.77, `AkkaHostedService` set -1 (255 on Linux) for `ClusterDowningReason` and `ClusterLeavingReason` only. If your `Main` method returns an `int`, that value replaces `Environment.ExitCode`, so return `Environment.ExitCode` or use a `void` / `Task` `Main`.

To stop the application from your own code, call `IHostApplicationLifetime.StopApplication()` or run `CoordinatedShutdown`. Both paths end with the same full shutdown. Leave `akka.coordinated-shutdown.exit-clr` off (the default): the host already ends the process once every hosted service has stopped, and an `Environment.Exit` call from inside `CoordinatedShutdown` cuts that sequence short.

## What Goes Wrong at Startup

### Blocking in an Actor's Constructor

`ActorOf` returns right away. The actor's constructor and `PreStart` run later, on a thread-pool thread owned by the dispatcher. Two failures come from doing slow work there:

1. Blocking calls such as `.Result`, `.Wait()` or synchronous I/O hold a thread-pool thread for as long as they take. Start enough of those actors at once and you starve the thread pool, which slows down every actor and the host's own startup with them; and
2. If the constructor or `PreStart` throws, the default supervisor strategy stops the actor (`ActorInitializationException` maps to `Stop`). Its `IActorRef` is still sitting in the `ActorRegistry`, so every message sent to it goes to dead letters while the application looks healthy.

Do the slow work asynchronously and deliver the result as a message:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/QuickStartSamples.cs?name=lifecycle-inventory-actor)]

`PreStart` starts the load and pipes the result back to the actor's own mailbox, so no thread is blocked. Until the stock arrives, the actor stashes everything it receives. If the load fails, the `Status.Failure` handler throws from inside a message handler. Unlike a constructor failure, that restarts the actor, and the restart runs `PreStart` again to retry the load. The default strategy restarts without any delay, so if the dependency can be down for a while, put the actor behind a `BackoffSupervisor` to space out the retries. Pair this with the `async` `WithActors` delegate from [Startup Ordering](#startup-ordering) when the host shouldn't finish starting until the data is there.

### Ask Without a Timeout

Akka.NET's default ask timeout (`akka.actor.ask-timeout`) is infinite. An `Ask` with no timeout and no cancellation token, awaited inside a `WithActors` or `AddStartup` delegate, waits forever if the reply never comes. `StartAsync` never returns, so the host never finishes starting, hosted services registered after `AddAkka` never start, and nothing is logged.

Always pass a timeout to `Ask` during startup. With one, a missing reply becomes an `AskTimeoutException`, which `AkkaHostedService` logs before stopping the application. To give every `Ask` without an explicit timeout a default, call `WithActorAskTimeout(TimeSpan)` on the `AkkaConfigurationBuilder`.

### Reading `ActorRef` Too Early

`IRequiredActor<TKey>.ActorRef` throws `MissingActorRegistryEntryException` when the actor isn't registered yet. You'll see it from a hosted service registered before `AddAkka`, from any hosted service when `ServicesStartConcurrently` is on, or from an actor whose constructor needs an actor that a later `WithActors` call creates. Use `GetAsync` with a `CancellationToken` in hosted services, and order your `WithActors` calls so dependencies come first.

### Registering the Same Key Twice

`ActorRegistry.Register<TKey>` throws `DuplicateActorRegistryException` if the key already has an actor, which fails startup. It usually means two extension methods use the same key, or one extension method got called twice. Give each registration its own key; an empty marker type per registration works well.

## Further Reading

1. For the guided version, see Bootcamp: ["Akka.Hosting, Routers, and Dependency Injection"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting/)
2. [Akka.Hosting Overview](index.md)
3. [Coordinated Shutdown](../actors/coordinated-shutdown.md)
4. [Split Brain Resolver](../clustering/split-brain-resolver.md)
5. [Health Checks](health-checks.md)
6. [Testing with Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md)
7. ["Self-Healing Akka.NET Clusters"](https://petabridge.com/blog/akkadotnet-cluster-split-brain-resolver/)
8. ["Akka.NET, ASP.NET Core, Hosted Services, and Dependency Injection"](https://petabridge.com/blog/akkadotnet-hosting-aspnet/)
9. ["Building Headless Akka.NET Services"](https://www.youtube.com/watch?v=EMFALLo0OJ0) (video)
