# Akka.NET with ASP.NET Core Minimal APIs

A small shopping cart API that shows the recommended way to run Akka.NET inside an ASP.NET Core application, using [Akka.Hosting](https://getakka.net/articles/hosting/index.html).

Each cart is its own actor. Requests for the same cart are processed one at a time by that actor, so there are no locks and no lost updates, while different carts are handled in parallel.

## What It Shows

* `Program.cs` - `builder.Services.AddAkka(...)` starts the `ActorSystem` with the web host. There's no `Startup` class and no custom `IHostedService`, and stopping the host (Ctrl+C) runs `CoordinatedShutdown` for you.
* `Carts/CartManagerActor.cs` - one top-level actor, started with `WithActors` and stored in the `ActorRegistry`. It creates a `CartActor` child per cart id on demand and forwards each message to it.
* `Carts/CartActor.cs` - receives `IPricingService` and `TimeProvider` from the ASP.NET Core `IServiceProvider` through `DependencyResolver.Props<CartActor>(cartId)`, alongside the cart id the manager passes in.
* `CartEndpoints.cs` - minimal API endpoints that take `IRequiredActor<CartManagerActor>` as a parameter and call `Ask<T>` with an explicit timeout and the request's `CancellationToken`. The default `akka.actor.ask-timeout` is infinite, so always pass a timeout.
* `AskTimeoutExceptionHandler.cs` - turns an `AskTimeoutException` from any endpoint into a 504 problem response.
* Logging and health checks - `ConfigureLoggers` sends Akka.NET logs to Microsoft.Extensions.Logging, and `WithActorSystemLivenessCheck` adds an `ActorSystem` health check that `MapHealthChecks("/healthz")` serves.

Cart state lives in memory, so it's lost when the process stops or a cart actor restarts. In production you'd persist it with Akka.Persistence and, across several nodes, distribute the carts with Akka.Cluster.Sharding instead of a single parent actor.

## Running It

From this directory:

```console
dotnet run --urls http://localhost:5000
```

Then, in another terminal:

```console
# add items to a cart - the cart actor is created on the first write
curl -X POST http://localhost:5000/carts/alice/items -H "Content-Type: application/json" -d "{\"sku\":\"akka-mug\",\"quantity\":2}"
curl -X POST http://localhost:5000/carts/alice/items -H "Content-Type: application/json" -d "{\"sku\":\"akka-hoodie\",\"quantity\":1}"

# read the cart back
curl http://localhost:5000/carts/alice

# an unknown SKU is rejected by the cart actor with a 422 problem response
curl -X POST http://localhost:5000/carts/alice/items -H "Content-Type: application/json" -d "{\"sku\":\"nope\",\"quantity\":1}"

# health check, including the ActorSystem liveness check
curl http://localhost:5000/healthz
```

The catalog has three SKUs: `akka-mug`, `akka-hoodie` and `akka-stickers`.

## Further Reading

* [Akka.Hosting](https://getakka.net/articles/hosting/index.html)
* [Dependency Injection with Akka.Hosting](https://getakka.net/articles/hosting/dependency-injection.html)
* [Logging with Akka.Hosting](https://getakka.net/articles/hosting/logging.html)
* [Health Checks with Akka.Hosting](https://getakka.net/articles/hosting/health-checks.html)
* [Akka.NET and ASP.NET Core](https://getakka.net/articles/deployment/aspnet-core.html)
