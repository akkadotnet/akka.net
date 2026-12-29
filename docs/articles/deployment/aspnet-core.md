---
uid: aspnet-core-scenario
title: Akka.NET and ASP.NET Core
---

# Akka.NET and ASP.NET Core

An ASP.NET Core request lives for a few milliseconds and keeps nothing once the response is written. Actors live for the life of the process, hold state in memory, and process one message at a time. Most web applications that use Akka.NET put the two together: HTTP endpoints and SignalR hubs at the edge, actors behind them owning the state.

Making that work takes four things:

1. One `ActorSystem` that starts with the web host and stops with it;
2. A way to hand `IActorRef`s to endpoints, controllers and hubs through dependency injection;
3. Request / reply calls that can't hang an HTTP request forever; and
4. A shutdown order that lets in-flight requests finish before the actors stop.

Akka.Hosting does the first, second and fourth for you. This page shows how to set it up in an ASP.NET Core app and how to handle the third.

> [!NOTE]
> Older samples wrap the `ActorSystem` in a hand-written `IHostedService` plus an "actor bridge" interface. Akka.Hosting replaces that pattern. Delete it when you migrate.

## Install

Add Akka.Hosting to your web project:

```shell
dotnet add package Akka.Hosting
```

If the app joins a cluster, add `Akka.Cluster.Hosting` as well. To start from a working project instead, the `akka.cluster.webapi` template creates an ASP.NET Core HTTP API on top of Akka.Cluster.Sharding:

```shell
dotnet new install "Akka.Templates::*"
dotnet new akka.cluster.webapi -n MyWebApp
```

## The Actor

The examples on this page use a small actor that keeps named counters in memory and replies with the current value:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Deployment/AspNetCoreSamples.cs?name=aspnet-counter-actor)]

Nothing in this actor knows about ASP.NET Core. It replies to whoever sent the message, so it works the same for an HTTP endpoint, another actor or a test.

## Register Actors with `WithActors`

Put each actor's startup code in an `AkkaConfigurationBuilder` extension method, the same way you'd write an `IServiceCollection` extension for your own services:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Deployment/AspNetCoreSamples.cs?name=aspnet-actor-registration)]

`WithActors` runs its callback once, after the `ActorSystem` starts. The key line is `registry.Register<CounterActor>(counterActor)`. It puts the `IActorRef` into the `ActorRegistry` under the `CounterActor` type key, which makes it injectable anywhere as `IRequiredActor<CounterActor>`. The key can be any type: an actor class, or an empty marker class when the same actor type is started more than once. Sharded entities and singletons work the same way - `WithShardRegion<TKey>`, `WithShardRegionProxy<TKey>` and `WithSingletonProxy<TKey>` register under `TKey` (see [Cluster Sharding with Akka.Hosting](../hosting/cluster-sharding.md)).

Keeping registration in an extension method also means your tests can call it, which comes up again in the testing section below.

## Start Akka.NET in Program.cs

Call `AddAkka` on the web application's service collection:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Deployment/AspNetCoreSamples.cs?name=aspnet-program)]

`AddAkka` registers three things with the host:

1. The `ActorSystem` as a singleton, so there's exactly one per process and you can inject it wherever you need it;
2. The `ActorRegistry` and `IRequiredActor<T>`; and
3. A hosted service that starts the `ActorSystem`, runs your `WithActors` callbacks and owns shutdown.

ASP.NET Core starts hosted services before Kestrel accepts its first request, and Akka.Hosting's hosted service doesn't finish starting until every `WithActors` callback has run. By the time an endpoint executes, your actors are registered.

Two more lines worth pointing out:

* `WithActorAskTimeout` sets `akka.actor.ask-timeout`, the deadline used by any `Ask` call that doesn't pass its own. The default is `infinite`. Set it as a safety net, then pass an explicit timeout on every `Ask` anyway; and
* `WithActorSystemLivenessCheck` adds an Akka.NET health check to the ASP.NET Core health check service, so `/healthz` reports unhealthy once the `ActorSystem` has terminated. See [Health Checks](../hosting/health-checks.md) for cluster readiness checks.

## Call Actors From Minimal API Endpoints

Endpoints receive `IRequiredActor<CounterActor>` like any other service and use `Ask` to get the actor's reply:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Deployment/AspNetCoreSamples.cs?name=aspnet-minimal-api)]

A few things to note here.

The `Ask` call in `AskCounterAsync` passes both a timeout and a `CancellationToken`, and they cover different failures:

1. The timeout covers the actor never answering - it crashed and restarted while processing the message, the message went to dead letters, or the actor is busy with a long backlog. When it expires, `Ask` throws `AskTimeoutException`, and the endpoint turns that into a 503 so the caller can retry; and
2. The `CancellationToken` that minimal APIs inject is `HttpContext.RequestAborted`. If the client disconnects, `Ask` throws `TaskCanceledException` and stops waiting. There's nobody left to send a response to.

Without the timeout, a single lost reply holds the request open until the client gives up, and the `Ask` stays registered until then. Under load those pile up.

If the reply arrives after the timeout fires, Akka.NET drops it as a dead letter. That's harmless, but it shows up in your logs, and a steady stream of them means the timeout is shorter than the actor's real response time.

An actor can also fail an `Ask` on purpose. Replying with `Status.Failure(exception)` makes the awaiting `Ask` throw that exception, which is a clean way to report a domain error such as "counter not found" without inventing a reply type for it. Replying with a message of the wrong type makes `Ask` throw `ArgumentException`.

Use `Ask` when the HTTP response needs the actor's answer. When it doesn't, such as a command you only need to accept, `Tell` the actor and return `202 Accepted`. `Tell` doesn't create a temporary actor or a timer, and the endpoint returns immediately.

## Call Actors From Controllers

Controllers get the actor through constructor injection:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Deployment/AspNetCoreSamples.cs?name=aspnet-controller)]

Reading `IRequiredActor<T>.ActorRef` in the constructor is fine here because ASP.NET Core creates controllers per request, after startup. Add a `CancellationToken` parameter to each action and MVC binds it to `RequestAborted`, the same as minimal APIs. Razor Pages `PageModel`s and SignalR hubs take `IRequiredActor<T>` the same way.

## Push Updates From Actors to Browsers with SignalR

Actors already know the moment their state changes, so they're a good source for real-time updates. The tool for sending to a SignalR hub from outside the hub is `IHubContext<THub>`, and since it's a singleton you can inject it into a long-lived actor:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Deployment/AspNetCoreSamples.cs?name=aspnet-signalr-actor)]

`resolver.Props<CounterNotifierActor>()` builds `Props` that create the actor through the ASP.NET Core `IServiceProvider`, so `IHubContext<CounterHub>` gets filled in automatically. If the actor restarts, the new instance is resolved from the container again. Wire it up in `Program.cs` next to the hub:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Deployment/AspNetCoreSamples.cs?name=aspnet-signalr-program)]

Only inject singletons into actors this way. An actor can live for the life of the process, so a scoped service such as an EF Core `DbContext` would outlive its scope. Inject `IServiceScopeFactory` or `IDbContextFactory<T>` and create a scope per unit of work instead. [Dependency Injection](xref:dependency-injection) covers this in detail.

## Test Endpoints with Akka.Hosting.TestKit

Because the actor registration lives in an extension method, a test can run exactly the configuration `Program.cs` runs and call the endpoint handlers directly, without starting Kestrel:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Deployment/AspNetCoreSamples.cs?name=aspnet-testing)]

`ConfigureAkka` calls the same `WithCounterActor` method as the web app, and `Host.Services` resolves `IRequiredActor<CounterActor>` from the test host's container. This is how your production actor configuration gets under test coverage. See [Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md) for probes and replacing actors with fakes.

## How Shutdown Works

You don't write any shutdown code. When the host stops - SIGTERM from Kubernetes or systemd, Ctrl+C, or a call to `IHostApplicationLifetime.StopApplication()` - ASP.NET Core stops its hosted services in reverse start order. Kestrel stops accepting connections and drains in-flight requests first, then Akka.Hosting runs [Coordinated Shutdown](xref:coordinated-shutdown) with `CoordinatedShutdown.ClrExitReason`. That stops your actors, leaves the cluster if there is one, hands off shards and terminates the `ActorSystem`.

It works in the other direction too. If the `ActorSystem` terminates on its own, for example because this node was downed by the split brain resolver, Akka.Hosting calls `StopApplication()` so the web app doesn't keep serving requests with no actors behind them. It also sets `Environment.ExitCode` to the shutdown reason's exit code, 3 for a downed node, so your orchestrator sees a failed process and restarts it. Before v1.5.77 it set `-1` when the node was downed or removed from the cluster.

The timeouts that matter during shutdown:

| Setting | Default | What it controls |
|---|---|---|
| `akka.coordinated-shutdown.default-phase-timeout` | 5 s | How long each Coordinated Shutdown phase may take before it's skipped |
| `HostOptions.ShutdownTimeout` | 30 s | How long the .NET host waits for hosted services to stop |
| Kubernetes `terminationGracePeriodSeconds` | 30 s | How long Kubernetes waits after SIGTERM before it kills the container |

If a node needs longer than 30 seconds to leave the cluster and hand off its shards, raise the host timeout and the grace period together. Otherwise the process is killed mid-shutdown and the rest of the cluster has to detect it as unreachable instead.

See [Akka.Hosting Lifecycle](../hosting/lifecycle.md) for the full startup and shutdown sequence.

## What Goes Wrong in Production

These are the problems people actually hit when they run Akka.NET inside ASP.NET Core.

### Requests That Hang Until the Client Times Out

The cause is an `Ask` with no timeout. With `akka.actor.ask-timeout = infinite`, a reply that never comes keeps the request open indefinitely. Pass an explicit timeout on every `Ask` and set `WithActorAskTimeout` as a backstop.

### `MissingActorRegistryEntryException` From a Background Service

`IRequiredActor<T>.ActorRef` throws this when the actor isn't registered yet. Endpoints and controllers never see it, but your own `IHostedService` or `BackgroundService` can, because it may start before Akka.Hosting has run your `WithActors` callbacks. In a hosted service, call `await requiredActor.GetAsync(stoppingToken)` instead. It waits for the registration.

### More Than One `ActorSystem` in the Process

Creating an `ActorSystem` in a controller, a scoped service or a static field alongside `AddAkka` gives you two sets of actors that can't see each other, two thread pools and, with remoting, two network listeners. `AddAkka` already registers one `ActorSystem` per process. Inject that one.

### Blocking on `Ask`

Calling `.Result` or `.Wait()` on an `Ask` ties up a thread pool thread for as long as the actor takes to answer. Under load that starves Kestrel of threads and every request slows down. Always `await` it.

## Further Reading

1. For the guided version, see Bootcamp: ["Akka.Hosting, Routers, and Dependency Injection"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting/)
2. Bootcamp: ["Integration Testing with Akka.Hosting.TestKit"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting-testkit/)
3. [Akka.Hosting](../hosting/index.md)
4. [Dependency Injection with Akka.Hosting](../hosting/dependency-injection.md)
5. [Health Checks](../hosting/health-checks.md)
6. [Cluster Sharding with Akka.Hosting](../hosting/cluster-sharding.md)
7. [Coordinated Shutdown](xref:coordinated-shutdown)
8. [Headless Services](xref:headless-service), for running Akka.NET without a web front end
9. [Akka.AspNetCore.MinimalApi example](https://github.com/akkadotnet/akka.net/tree/v1.5/src/examples/AspNetCore/Akka.AspNetCore.MinimalApi): a complete, runnable app that uses these patterns - a cart service with a child actor per cart, `IRequiredActor<T>` endpoints, `Ask` timeouts mapped to 504 responses and health checks
10. ["SQL Sharding" sample](https://github.com/petabridge/akkadotnet-code-samples/tree/master/src/clustering/sharding-sqlserver): a Razor Pages app that injects a sharding proxy and cluster singleton proxies with `IRequiredActor<T>`
11. ["Akka.Cluster.WebApi" template](https://github.com/akkadotnet/akkadotnet-templates/blob/dev/docs/WebApiTemplate.md): the `akka.cluster.webapi` starter project
12. ["Akka.NET, ASP.NET Core, Hosted Services, and Dependency Injection"](https://petabridge.com/blog/akkadotnet-hosting-aspnet/)
13. ["Why IActorRef.Tell Doesn't Return a Task"](https://petabridge.com/blog/actorref-tell-ask/)
14. ["Using Akka.NET and ASP.NET Core Together"](https://www.youtube.com/watch?v=PM0tF1UTgPM) (video)
