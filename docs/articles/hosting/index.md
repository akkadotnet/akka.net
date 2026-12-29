---
uid: akka-hosting
title: Akka.Hosting
---

# Akka.Hosting

Every Akka.NET application has to get the same few things right. It needs exactly one `ActorSystem`. Its top-level actors have to exist before anything sends them messages. The rest of the application (controllers, hosted services, gRPC handlers) needs references to those actors. Akka.NET's logs should land in the same place as the rest of your application's logs. And when the process stops, `CoordinatedShutdown` has to run so a cluster node can hand off its shards and leave gracefully.

Doing that by hand means a custom `IHostedService`, a HOCON string, and a bridge class to pass `IActorRef`s around. The bugs that show up are the same in every codebase: an `ActorSystem` that keeps running after the host has stopped, or a host that keeps running after the `ActorSystem` has died.

Akka.Hosting is Akka.NET's integration with `Microsoft.Extensions.Hosting`. You call `AddAkka` on your `IServiceCollection`, configure the `ActorSystem` in C# through the `AkkaConfigurationBuilder`, and the .NET generic host owns the `ActorSystem`'s lifecycle from then on. This is how we recommend every Akka.NET application configures and starts its `ActorSystem`, and it's what [Akka.NET Bootcamp](https://petabridge.com/bootcamp/) teaches.

## What Akka.Hosting Does for You

Akka.Hosting gives you seven things:

1. **Lifecycle management.** A hosted service starts the `ActorSystem` and your actors when the host starts, and runs `CoordinatedShutdown` when the host stops. If the `ActorSystem` terminates first (for example, because the split brain resolver downed this node), the host stops too. See [Lifecycle and Shutdown](lifecycle.md);
2. **Configuration in C#.** Typed extension methods such as `WithRemoting`, `WithClustering`, `WithShardRegion` and `WithJournal` replace HOCON strings, so a typo is a compiler error instead of a setting that's silently ignored;
3. **Dependency injection in both directions.** The `ActorRegistry` and `IRequiredActor<TKey>` let controllers, hosted services and other actors receive `IActorRef`s through constructor injection, and `resolver.Props<TActor>()` injects your services into actors;
4. **Logging.** `ConfigureLoggers` sends Akka.NET's logs to the host's `ILoggerFactory`, so they go wherever the rest of your logs go, OpenTelemetry included;
5. **Configuration binding.** `appsettings.json`, environment variables and `IOptions<T>` work the same way they do in the rest of your app;
6. **Health checks.** Liveness and readiness checks for the `ActorSystem`, Akka.Cluster and Akka.Persistence plug into `Microsoft.Extensions.Diagnostics.HealthChecks`; and
7. **Testing.** Akka.Hosting.TestKit runs your real `AkkaConfigurationBuilder` setup inside a test host, so your production configuration is under test coverage.

## Do I Still Need HOCON?

Rarely. HOCON is still the format Akka.NET reads its settings from, but Akka.Hosting writes it for you: every `With*` method adds settings to the HOCON the `ActorSystem` starts with. You'll still touch HOCON in three cases:

1. A setting has no typed option yet, such as dispatcher tuning, a custom mailbox, or a custom `CoordinatedShutdown` phase. Add it with `AddHocon(config, HoconAddMode.Prepend)` to override defaults, or `HoconAddMode.Append` to supply a fallback;
2. You're migrating an application that already has a `.conf` file. Load it with `AddHoconFile(path, HoconAddMode.Append)` and move settings to typed options one at a time; and
3. You want to know exactly what an option sets, or you're configuring a third-party plugin that ships no Hosting extensions. The [HOCON configuration reference](../configuration/config.md) is the place for that.

[The AkkaConfigurationBuilder](configuration-builder.md#choosing-a-hoconaddmode) covers `AddHocon`, `AddHoconFile` and `HoconAddMode` in detail.

`ActorSystem.Create` is still fine for scratch programs, for learning the actor API, and for code that runs outside a .NET host. Anything you ship should use `AddAkka`.

## Quick Start

By the end of this section you'll have a console application that starts an actor, calls it from an ordinary .NET service, and shuts down cleanly on Ctrl+C, plus a test that covers the same setup.

### Start From a Template

The fastest way to a working project is the `akka.console` template from [Akka.Templates](https://github.com/akkadotnet/akkadotnet-templates):

```shell
dotnet new install "Akka.Templates::*"
dotnet new akka.console -n MyAkkaApp
cd MyAkkaApp
dotnet run
```

The generated `Program.cs` already uses `AddAkka` and `WithActors`. Press Ctrl+C to stop it: the host stops, Akka.Hosting runs `CoordinatedShutdown`, and the process exits. The templates also work as new-project options in Visual Studio, JetBrains Rider and VS Code.

To add Akka.Hosting to an existing application instead, install the package:

```shell
dotnet add package Akka.Hosting
```

### Define an Actor

Here's the actor we'll host. It replies to a `Greet` message with a string:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/QuickStartSamples.cs?name=quickstart-actor)]

### Register It at Startup

Actors are started through `WithActors`. Put each group of actors in its own extension method on `AkkaConfigurationBuilder`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/QuickStartSamples.cs?name=quickstart-extension)]

Two things to note:

1. `WithActors` runs exactly once, after the `ActorSystem` has started and before the host finishes starting; and
2. `registry.Register<GreeterActor>(greeter)` stores the `IActorRef` in the `ActorRegistry` under the key `GreeterActor`. Any type works as a key. Using the actor's own type is the common convention, and an empty marker type works well when one actor class backs several registrations.

Why an extension method? It's the `AkkaConfigurationBuilder` equivalent of the `AddXyz` methods you already write for `IServiceCollection`. Your `Program.cs` and your tests call the same method, which is how your production configuration ends up under test coverage.

### Configure the Host

Now wire it into a generic host:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/QuickStartSamples.cs?name=quickstart-program)]

In a real `Program.cs` you'd finish with `await BuildHost(args).RunAsync();`. `AddAkka` registers 4 things with the `IServiceCollection`:

1. The `ActorSystem` itself, as a singleton;
2. The `ActorRegistry`, also available as `IActorRegistry` and `IReadOnlyActorRegistry`;
3. `IRequiredActor<TKey>`, for injecting registered actors; and
4. The hosted service that starts and stops all of it.

ASP.NET Core works the same way: call `builder.Services.AddAkka(...)` on the `WebApplicationBuilder`, and add an `IRequiredActor<GreeterActor>` parameter to any minimal API handler, controller or Razor page that needs the actor. [ASP.NET Core](../deployment/aspnet-core.md) walks through it.

### Call the Actor From .NET Code

`GreetingService` is a plain `BackgroundService`. It gets the greeter through constructor injection:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/QuickStartSamples.cs?name=quickstart-hosted-service)]

`IRequiredActor<TKey>` gives you two ways to get the `IActorRef`:

* `ActorRef` reads the registry right away and throws `MissingActorRegistryEntryException` if the actor isn't registered yet. Use it in code that runs after startup, such as an HTTP request handler or an actor constructor; and
* `GetAsync` waits until the actor is registered. Use it in any code that can run while the host is still starting, such as a `BackgroundService`. Pass a `CancellationToken`, because `GetAsync` waits forever for a key that's never registered.

The `Ask` call carries a 3-second timeout. Akka.NET's default ask timeout is infinite, so an `Ask` with no timeout and no cancellation token waits forever if the reply never comes.

### Test It

Install the TestKit that matches your xUnit version. `Akka.Hosting.TestKit` targets xUnit v3, and `Akka.Hosting.TestKit.Xunit2` targets xUnit 2:

```shell
dotnet add package Akka.Hosting.TestKit
```

The test calls the same `AddGreeterActor` extension method the host uses:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/QuickStartSamples.cs?name=quickstart-test)]

The TestKit builds a real host with `AddAkka`, runs your `ConfigureAkka` method, and waits for every `WithActors` delegate to finish before the test body runs. If someone breaks the greeter's registration, this test fails before it reaches production. [Testing with Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md) covers probes, persistence and the rest of the TestKit.

## Packages

All Akka.Hosting packages ship from the akka.net repository with the same version number as Akka.NET itself. Keep them on the same version as your `Akka` package.

| Package | Use It For |
| --- | --- |
| `Akka.Hosting` | `AddAkka`, `AkkaConfigurationBuilder`, the `ActorRegistry`, logging, serialization and health checks. Every application needs it. |
| `Akka.Remote.Hosting` | `WithRemoting`: hostnames, ports and TLS for Akka.Remote. |
| `Akka.Cluster.Hosting` | `WithClustering` and the split brain resolver, plus Cluster Sharding, Cluster Singleton, Distributed Pub/Sub, Distributed Data and Cluster Client. |
| `Akka.Persistence.Hosting` | `WithJournal`, `WithSnapshot`, event adapters, and in-memory stores for tests. Every persistence plugin's Hosting package builds on it. |
| `Akka.Hosting.TestKit` | Testing `AddAkka`-configured applications with xUnit v3. |
| `Akka.Hosting.TestKit.Xunit2` | The same TestKit for xUnit 2. |
| `Akka.Hosting.Maui` | `AddAkkaMaui`, which starts the `ActorSystem` in .NET MAUI apps. See [.NET MAUI](#net-maui). |

Plugins outside this repository ship their own `AkkaConfigurationBuilder` extensions. Akka.Persistence.Sql.Hosting is the recommended SQL persistence plugin, and Akka.Management and the Akka.Discovery plugins include Hosting support in their main packages. See [Persistence with Akka.Hosting](persistence.md) and [Akka.Management](../discovery/akka-management.md).

## .NET MAUI

`AddAkka` starts the `ActorSystem` from an `IHostedService`, and .NET MAUI never starts those ([dotnet/maui#2244](https://github.com/dotnet/maui/issues/2244)). Inside a MAUI app `AddAkka` therefore throws a `PlatformNotSupportedException`. Install `Akka.Hosting.Maui` and call `AddAkkaMaui` instead. It takes the same configuration delegate and starts the `ActorSystem` while `MauiAppBuilder.Build()` runs, so every `WithActors` callback has run before the first page is created:

```csharp
using Akka.Hosting;
using Akka.Hosting.Maui;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder.UseMauiApp<App>();

        builder.Services.AddAkkaMaui("MyActorSystem", configurationBuilder =>
        {
            configurationBuilder.WithActors((system, registry) =>
            {
                registry.Register<MyActor>(system.ActorOf(Props.Create(() => new MyActor()), "my-actor"));
            });
        });

        return builder.Build();
    }
}
```

`Build()` blocks the UI thread until startup has finished, and the `WithActors` callbacks run on another thread. A callback can use `await`, but it must not touch the UI.

> [!WARNING]
> Don't make a startup callback wait for work sent to the UI thread, for example with `MainThread.InvokeOnMainThreadAsync`. That work can't run until `Build()` returns, so the app hangs at startup.

Create actors that use the [`akka.actor.synchronized-dispatcher`](../actors/dispatchers.md#synchronizeddispatcher) after `Build()`, on the UI thread, for example when your first page is created. Creating one in `WithActors` throws. `Akka.Hosting.Maui` 1.5.8 allowed it, so move that code when you upgrade.

The `ActorSystem` is created once and nothing restarts it:

* Run `CoordinatedShutdown` only when the app is exiting for good. Don't run it when the app sleeps or stops, or when a window is destroyed. The app can come back from all of those, and its actors would be dead.
* `Akka.Hosting.Maui` doesn't handle sleep and resume. If your actors need to know about them, send them a message from your app's lifecycle events.
* If the `ActorSystem` terminates, the app keeps running without actors. `Akka.Hosting.Maui` 1.5.8 quit the app instead. Watch `ActorSystem.WhenTerminated` if your app has to react.

Disposing the `MauiApp` terminates the `ActorSystem`, and `CoordinatedShutdown` also runs on process exit by default. Mobile platforms can kill an app without doing either, so don't depend on a clean stop. If you dispose the app on the UI thread, stop actors that use the synchronized dispatcher first, or it blocks for about 10 seconds.

`src/aot/Akka.Maui.AOT.App` in the Akka.NET repository is a complete app that uses `AddAkkaMaui` under Native AOT.

## In This Section

* [Lifecycle and Shutdown](lifecycle.md): what happens when the host starts and stops, startup ordering, and the startup mistakes that hang or crash an application.
* [The AkkaConfigurationBuilder](configuration-builder.md): `WithActors`, `AddStartup`, serializers, and composing setup from your own extension methods.
* [Configuration](configuration.md): `appsettings.json`, environment variables, `IOptions<T>`, and HOCON interop.
* [Dependency Injection](dependency-injection.md): the `ActorRegistry`, `IRequiredActor<TKey>`, and injecting services into actors.
* [Logging](logging.md): routing Akka.NET logs through `Microsoft.Extensions.Logging`.
* [Remoting](remoting.md): `WithRemoting`, public hostnames, and TLS.
* [Clustering](clustering.md): `WithClustering`, seed nodes, roles, and the split brain resolver.
* [Cluster Sharding and Singletons](cluster-sharding.md): `WithShardRegion`, `WithSingleton`, and their proxies.
* [Persistence](persistence.md): journals, snapshot stores, plugins, and in-memory stores for tests.
* [Health Checks](health-checks.md): liveness and readiness probes for Kubernetes and load balancers.
* [OpenTelemetry](opentelemetry.md): correlating Akka.NET logs with distributed traces.
* [Testing with Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md): integration tests that run your real configuration.

## Further Reading

1. For the guided version, see Bootcamp: ["Using Akka.Templates to Create New Projects"](https://petabridge.com/bootcamp/lessons/unit-1/akka-templates/) and ["Akka.Hosting, Routers, and Dependency Injection"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting/)
2. [Lifecycle and Shutdown](lifecycle.md)
3. [ASP.NET Core](../deployment/aspnet-core.md)
4. [Coordinated Shutdown](../actors/coordinated-shutdown.md)
5. ["Akka.NET, ASP.NET Core, Hosted Services, and Dependency Injection"](https://petabridge.com/blog/akkadotnet-hosting-aspnet/)
6. ["Run Local Akka.NET Clusters with Aspire"](https://petabridge.com/blog/akkadotnet-aspire/)
7. ["Using Akka.NET and ASP.NET Core Together"](https://www.youtube.com/watch?v=PM0tF1UTgPM) (video)
8. ["Building Headless Akka.NET Services"](https://www.youtube.com/watch?v=EMFALLo0OJ0) (video)
