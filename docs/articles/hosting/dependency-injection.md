---
uid: hosting-dependency-injection
title: Dependency Injection with Akka.Hosting
---

# Dependency Injection with Akka.Hosting

Most Akka.NET applications have a dependency injection problem that runs in two directions:

1. Actors need things from the `IServiceProvider`: repositories, `IHttpClientFactory`, `IOptions<T>` settings, pricing rules; and
2. The rest of the application needs actors: minimal API endpoints, controllers, SignalR hubs, gRPC services and `BackgroundService`s all want an `IActorRef` to send messages to.

Akka.Hosting solves both with the same `IServiceProvider` the rest of your application already uses. `resolver.Props<T>()` creates actors whose constructor arguments come from the container, and the `ActorRegistry` plus `IRequiredActor<TKey>` hand your top-level actors to anything the container builds.

Here's the shape of it - a generic host that registers a few services, starts two actors through Akka.Hosting, and adds two non-actor consumers:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/DependencyInjectionSamples.cs?name=di-program)]

The rest of this page explains each piece, starting with the actors.

## What Does AddAkka Register?

`AddAkka` puts the following into your `IServiceCollection`, so you never register them yourself:

| Service | Lifetime | What it's for |
|---|---|---|
| `ActorSystem` | Singleton | The `ActorSystem` itself, created on first use and started by Akka.Hosting's `IHostedService`. |
| `ActorRegistry`, `IActorRegistry`, `IReadOnlyActorRegistry` | Singleton | The typed store of top-level `IActorRef`s. |
| `IRequiredActor<TKey>` | Singleton (open generic) | Constructor-injectable handle to one registered actor. |

Akka.Hosting also binds Akka.DependencyInjection's `DependencyResolver` to the root `IServiceProvider` when it creates the `ActorSystem`. That resolver is what `WithActors` hands you as its third parameter, and what `DependencyResolver.For(system)` returns anywhere else.

## Injecting Services Into Actors

Without DI, starting an actor that needs a service means you have to get that service instance yourself at the call site: `Props.Create(() => new PricingActor(pricing))`. With `resolver.Props<T>()`, Akka.NET asks the container for every constructor argument instead.

Here's an actor that needs a stateless pricing service:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/DependencyInjectionSamples.cs?name=di-pricing-actor)]

Nothing in the actor knows about DI. It takes its dependency through the constructor like any other .NET class.

To start it, use the `WithActors` overload that takes a resolver:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/DependencyInjectionSamples.cs?name=di-add-actors)]

`WithActors((system, registry, resolver) => ...)` gives you three things:

1. The `ActorSystem` - needed to start top-level actors;
2. The `IActorRegistry` - where you store the resulting `IActorRef`s under a type key, so non-actor code can get them later; and
3. The `IDependencyResolver` - a thin wrapper around the `IServiceProvider`. `resolver.Props<PricingActor>()` returns a `Props` that builds the actor with `ActivatorUtilities`, resolving every constructor parameter from the container.

The configuration lives in an extension method on `AkkaConfigurationBuilder` rather than inline in `Program.cs`. We recommend this for every group of actors: `Program.cs` calls `AddOrderActors()`, and so does your test, which puts your production actor wiring under test coverage. See [The AkkaConfigurationBuilder](configuration-builder.md) for more on composing configuration this way.

`resolver.Props<T>()` returns ordinary `Props`, so everything you can do with `Props` still works. `resolver.Props<ParserActor>().WithRouter(new RoundRobinPool(5))` gives you a pool of five DI-built routees, for example.

### Passing Your Own Constructor Arguments

Some constructor arguments don't come from the container: an entity id, a customer number, a parent's `IActorRef`. Pass those straight to `resolver.Props<T>(args)`. Akka.NET matches the arguments you pass to constructor parameters by type and resolves everything else from the `IServiceProvider`. The [cluster sharding example](#dependency-injection-with-cluster-sharding-and-singletons) below does exactly that with the entity id.

### Child Actors

`WithActors` only runs for top-level actors. Inside an actor, get the same resolver from the `ActorSystem` and use it to create DI-built children: `DependencyResolver.For(Context.System).Props<ReceiptPrinterActor>()`.

### What Happens When an Actor Restarts?

Akka.NET calls the container again every time the actor restarts. A restarted actor gets fresh instances of its transient dependencies, and the same instances of its singletons.

Akka.NET never disposes anything it injected. That's a deliberate design decision: an actor can live for months, so Akka.NET can't know when a dependency's lifetime should end. This has a consequence you'll see in production. Every transient `IDisposable` resolved from the root `IServiceProvider` is held by the root container until the application shuts down. Inject one into an actor that's created often, such as a sharded entity or a frequently restarted worker, and memory grows with every instance. Inject singletons, stateless services and factories directly; get anything disposable from a scope.

## Scoped Services Inside Actors

.NET developers usually learn DI through ASP.NET Core, where scoped services make sense: an HTTP request lasts a few milliseconds, ASP.NET Core opens a scope when it starts and disposes everything in that scope when it ends. A `DbContext` lives exactly as long as the request that uses it.

Actors don't have that boundary. An actor's lifetime is unbounded - it can run for the whole life of the process - so there's no natural point at which Akka.NET could dispose a scope for you. Holding a scoped service for the actor's lifetime is the same lifetime mismatch as injecting a scoped service into a singleton, and Microsoft's DI guidelines warn against that for the same reason.

What goes wrong if you inject a scoped service, such as a `DbContext`, straight into an actor's constructor:

1. In the Development environment, `Host.CreateApplicationBuilder` turns on scope validation, so resolving a scoped service from the root provider throws an `InvalidOperationException` and the actor fails to start; and
2. In Production, scope validation is off, so the scoped service silently becomes a singleton for that actor. One `DbContext` serves every message for months, its change tracker grows without limit, it returns stale data, and it's never disposed.

Instead, create a scope for each unit of work and dispose it as soon as that work is done:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/DependencyInjectionSamples.cs?name=di-scoped-actor)]

A few things worth pointing out here:

* `IServiceScopeFactory` is a singleton, so the actor can hold it safely. `IServiceProvider` works too; the scope factory states the intent more clearly.
* The scope lives inside the `using` block, so the repository and everything it depends on are disposed before the actor replies. One message, one scope, the same way ASP.NET Core does one request, one scope.
* `IPricingService` is a stateless singleton, so it stays a plain constructor parameter. Only the unit-of-work service needs the scope.
* If the work runs in a detached `Task` that you `PipeTo` the actor, create and dispose the scope inside that task's method. A scope disposed by the message handler before the task finishes leaves the task with disposed services.

If you use Entity Framework Core, `AddDbContextFactory<T>` registers `IDbContextFactory<T>` as a singleton by default. Inject the factory and create a `DbContext` per message with `using var db = factory.CreateDbContext();`. That's the same pattern without the general-purpose scope.

## Using Actors From Non-Actor Code

To make an actor available to the rest of the application, register its `IActorRef` with the `ActorRegistry` when you start it. That's the `registry.Register<OrderWriterActor>(orderWriter)` call in `AddOrderActors` above.

The type parameter is only a key. Using the actor's own class is the common choice, but any type works. Use a marker type when there's no actor class to use, such as a shard region or a singleton proxy, or when you register two actors built from the same class. `Register<TKey>` throws a `DuplicateActorRegistryException` if the key is already taken; `TryRegister<TKey>` returns `false` instead, and both take `overwrite: true` when you mean to replace an entry.

> [!NOTE]
> Use a class, not a struct, as the type key. `IRequiredActor<TKey>` is resolved through an open-generic DI registration, and under Native AOT Microsoft.Extensions.DependencyInjection can't build it for a value-type key, so a struct key fails at runtime there.

Once an actor is registered, any class the container builds can take an `IRequiredActor<TKey>` in its constructor:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/DependencyInjectionSamples.cs?name=di-required-actor)]

You don't register `IRequiredActor<OrderWriterActor>` anywhere. `AddAkka` registers `IRequiredActor<>` as an open generic, so registering the actor with the `ActorRegistry` is all it takes. The same handle works as a minimal API endpoint parameter, in a controller, SignalR hub or gRPC service constructor, and in the constructor of another actor built with `resolver.Props<T>()`.

You can also inject `ActorRegistry` (or the read-only `IReadOnlyActorRegistry`) and call `Get<TKey>()`, `TryGet<TKey>(out var actor)` or `GetAsync<TKey>()` yourself. Code that has an `ActorSystem` but no container can use `ActorRegistry.For(system)`.

### Should You Use ActorRef or GetAsync?

It depends on whether the caller can run before Akka.NET has finished starting.

Akka.Hosting starts the `ActorSystem` and runs your `WithActors` callbacks inside its own `IHostedService`. A hosted service registered before `AddAkka` starts before it, and a `BackgroundService`'s `ExecuteAsync` begins running as soon as that service starts. Either one can ask for an actor that isn't in the registry yet.

* `IRequiredActor<TKey>.ActorRef` checks the registry once. If the actor isn't registered, it throws a `MissingActorRegistryEntryException`. Once it succeeds, it caches the `IActorRef`.
* `IRequiredActor<TKey>.GetAsync(cancellationToken)` waits until the actor is registered, then returns and caches it.

Use `GetAsync` in hosted services and anything else that runs during startup:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/DependencyInjectionSamples.cs?name=di-hosted-service)]

`ActorRef` is fine in request handlers. Akka.Hosting's hosted service doesn't finish starting until every `WithActors` callback has run, and a `WebApplication` starts accepting requests only after the other hosted services have started. By the time a request arrives, your actors are registered.

## Dependency Injection with Cluster Sharding and Singletons

Sharded entity actors are the most common place you'll mix your own constructor arguments with injected ones. Each entity needs its entity id, and usually some services too. The `WithShardRegion<TKey>` overload with a resolver gives you the same three parameters as `WithActors`, and returns a function from entity id to `Props`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/DependencyInjectionSamples.cs?name=di-sharding)]

Two things to note:

1. `entityId => resolver.Props<CustomerActor>(entityId)` passes the entity id explicitly. `ActivatorUtilities` matches it to the `string customerId` parameter, and `IRequiredActor<OrderWriterActor>` comes from the container; and
2. The shard region is registered under `CustomerRegion`, a marker type, so endpoints take an `IRequiredActor<CustomerRegion>` and send messages to the region.

Use the `IMessageExtractor` overloads. The `WithShardRegion` overloads that take `ExtractEntityId` and `ExtractShardId` delegates are obsolete.

`WithSingleton<TKey>` has the same resolver overload: `WithSingleton<TKey>(singletonName, (system, registry, resolver) => resolver.Props<T>(), options)`. Both need `WithRemoting` and `WithClustering` configured first. For everything else about sharding and singletons, see [Cluster Sharding and Singletons with Akka.Hosting](cluster-sharding.md) and [Akka.Cluster.Sharding](../clustering/cluster-sharding.md).

## Testing Actors That Use DI

Akka.Hosting.TestKit runs a real `IHost`, so your test registers services the same way `Program.cs` does and calls the same `AkkaConfigurationBuilder` extension method:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/DependencyInjectionSamples.cs?name=di-test)]

Swap real services for fakes in `ConfigureServices`, and get actors from the `ActorRegistry` the same way production code does. This is how the wiring in `AddOrderActors`, including which services each actor needs, gets tested on every build. See [Testing with Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md) for the rest of the TestKit.

## Without Akka.Hosting

Akka.Hosting configures Akka.DependencyInjection for you. If you create the `ActorSystem` yourself, you can set up the same `DependencyResolver` with `DependencyResolverSetup`; see [Dependency Injection Support in Akka.NET](../actors/dependency-injection.md). The old `Akka.DI.*` packages (`Akka.DI.Core`, `Akka.DI.AutoFac` and the rest) have been removed; use Akka.DependencyInjection instead.

## Further Reading

1. For the guided version, see Bootcamp: ["Akka.Hosting, Routers, and Dependency Injection"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting/).
2. [The AkkaConfigurationBuilder](configuration-builder.md)
3. [Testing with Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md)
4. [Cluster Sharding and Singletons with Akka.Hosting](cluster-sharding.md)
5. [Dependency Injection Support in Akka.NET](../actors/dependency-injection.md)
6. ["Akka.NET, ASP.NET Core, Hosted Services, and Dependency Injection"](https://petabridge.com/blog/akkadotnet-hosting-aspnet/)
7. ["Everything You Wanted to Know about Dependency Injection and Akka.NET"](https://www.youtube.com/watch?v=XNIVS5hBTUk) (video)
8. ["What Happens When Akka.NET Actors Restart"](https://petabridge.com/blog/akkadotnet-actors-restart/)
