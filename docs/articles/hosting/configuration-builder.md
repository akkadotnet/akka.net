---
uid: hosting-configuration-builder
title: The AkkaConfigurationBuilder API
---

# The AkkaConfigurationBuilder API

Every Akka.NET service answers the same questions at startup. Which address does this node listen on? Which cluster does it join? Which actors start first, and in what order? Which serializer handles which message? With Akka.Hosting you answer all of them in one place: the `AkkaConfigurationBuilder` that `AddAkka` gives you.

`AkkaConfigurationBuilder` is Akka.NET's equivalent of `IServiceCollection`: you configure it with strongly-typed extension methods, and it builds the `ActorSystem` when the host starts. Under the covers, each method writes HOCON or a `Setup` object, so you get the same settings without writing HOCON yourself.

This page covers the builder's own API and how it combines with any HOCON you still have. The module pages cover their own extension methods, such as [`WithRemoting`](remoting.md). For reading settings from `appsettings.json` and environment variables, see [Microsoft.Extensions.Configuration Integration](configuration.md).

## What the Builder Does

Here's the shape of a typical clustered service:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ConfigurationSamples.cs?name=program-shape)]

Nothing inside the `AddAkka` delegate runs when you call `AddAkka`. Akka.Hosting runs it once, as the host starts, and each `With*` call adds HOCON or a `Setup` to the builder in the order you make it. Then `AkkaHostedService`, the hosted service `AddAkka` registers:

1. Creates the `ActorSystem` from that combined configuration, with the host's `ILoggerFactory` and a DI resolver over the `IServiceProvider` already wired in;
2. Runs your `WithActors` delegates in order, then your `AddStartup` delegates in order, waiting for each to finish before starting the next; and
3. Ties the `ActorSystem` to the host's lifetime: stopping the host runs `CoordinatedShutdown`, and if the `ActorSystem` terminates first, Akka.Hosting stops the host.

Because the delegate runs at startup, the `AddAkka(name, (builder, serviceProvider) => ...)` overload can resolve services, such as `IOptions<T>` settings, before it configures anything. [Lifecycle and Shutdown](lifecycle.md) covers the startup sequence and the failures that hang or crash it.

## Package Your Setup as Extension Methods

Put each part of your setup in an extension method on `AkkaConfigurationBuilder`, the same way you group service registrations into `AddXyz` methods on `IServiceCollection`. The reason: your `Program.cs` and your tests call the same method, which puts your production configuration under test coverage.

Here's the extension method the program above calls:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ConfigurationSamples.cs?name=custom-extension-methods)]

`WithActors` hands your delegate 3 things:

1. The `ActorSystem`, for creating top-level actors;
2. The `IActorRegistry`, where `registry.Register<OrderActor>(orders)` stores the `IActorRef` under the key type `OrderActor`, so other code can get it later with `Get<OrderActor>()`, `GetAsync<OrderActor>()` or by taking an `IRequiredActor<OrderActor>` in its constructor; and
3. The `IDependencyResolver`, whose `Props<T>()` creates actors that take constructor dependencies from the `IServiceProvider`.

The 2-argument form `WithActors((system, registry) => ...)` works when you don't need the resolver, and an `async` delegate makes the host wait for its `Task`. [Dependency Injection with Akka.Hosting](dependency-injection.md) covers the registry and `IRequiredActor<T>` in depth.

A test built on Akka.Hosting.TestKit calls the same extension method:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ConfigurationSamples.cs?name=extension-method-test)]

The `AddStartup` delegate in this test runs after every `WithActors` delegate has finished, so it can `await registry.GetAsync<OrderActor>()` and send the first message. Use `AddStartup` for work that needs all of your actors to exist: kicking off a job, sending an initial command or logging that the service is ready. Keep it short. The host doesn't finish starting until every startup task completes, and an exception thrown from one stops the application. See [Testing with Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md) for more on writing these tests.

## Adding HOCON With AddHocon and AddHoconFile

Most settings have a typed option. A few don't, such as custom dispatchers, mailboxes and router deployment settings, and an existing application may already have a `.conf` file you aren't ready to rewrite. For those, the builder takes HOCON directly:

* `AddHocon(Config hocon, HoconAddMode addMode)` adds a `Config`. A string works too, because `Config` converts implicitly from a HOCON string;
* `AddHocon(IConfiguration configuration, HoconAddMode addMode, bool normalizeKeys = true)` converts an `IConfiguration` section into HOCON. [Microsoft.Extensions.Configuration Integration](configuration.md#feeding-iconfiguration-into-hocon) covers the conversion rules; and
* `AddHoconFile(string hoconFilePath, HoconAddMode addMode)` reads and parses a HOCON file.

Here's a dispatcher definition, which has no typed equivalent:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ConfigurationSamples.cs?name=add-hocon-string)]

Actors opt in with `Props.WithDispatcher("reporting-dispatcher")`. See [Dispatchers](../actors/dispatchers.md) for the settings themselves.

### Choosing a HoconAddMode

Every `AddHocon` and `AddHoconFile` overload makes you pass a `HoconAddMode`. There is no default. The mode decides what happens when the new HOCON sets a key that's already set:

| Mode | What It Does | Use It For |
|---|---|---|
| `Prepend` | Puts the new HOCON in front. Its values win over everything added *before* this call. | Settings that must override what's already there. |
| `Append` | Puts the new HOCON behind, as a fallback. It only fills in keys nobody has set. | Defaults, and an existing `.conf` file during a migration. |
| `Replace` | Throws away all HOCON added before this call, including what earlier `With*` calls wrote and the Akka.Streams defaults `AddAkka` appends. Only HOCON added after it is merged on top. | Rarely. Loading one complete `.conf` file that should be the whole configuration. In every other case, use `Prepend`. |

Order matters as much as mode. A `Prepend` only beats what was added before it, and the typed `With*` methods prepend their own HOCON. `AddAkka` also appends Akka.Streams' defaults before your delegate runs. This test shows the rules:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ConfigurationSamples.cs?name=hocon-add-mode-test)]

And this one shows how HOCON and typed calls interact:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ConfigurationSamples.cs?name=typed-vs-hocon-test)]

Two rules cover nearly every case:

1. Load HOCON you're migrating away from with `Append`. Every typed `With*` call then wins, wherever you put it; and
2. To override something, use `Prepend` and make it the last call in `AddAkka`.

Both tests build the configuration without starting an `ActorSystem`. You can check your own builder the same way: create an `AkkaConfigurationBuilder` over a `new ServiceCollection()`, call your extension methods, and read `builder.Configuration.Value`.

### Loading a HOCON File

`AddHoconFile` keeps an existing `.conf` file working while you move its settings to typed options one at a time:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ConfigurationSamples.cs?name=add-hocon-file)]

`AddHoconFile` resolves a relative path against the process's current working directory, not the folder your application lives in. Those are the same under `dotnet run` from the output folder, but a Windows Service starts in `C:\Windows\System32`, and the call throws `FileNotFoundException` at startup. Build the path from `AppContext.BaseDirectory`, as above, and make sure the file is copied to the output folder:

```xml
<ItemGroup>
  <None Update="akka.conf" CopyToOutputDirectory="PreserveNewest" />
</ItemGroup>
```

## Registering Serializers With WithCustomSerializer

Messages that cross the network or go into a journal need a serializer. In HOCON that means an entry under `akka.actor.serializers` plus `serialization-bindings` keyed by assembly-qualified type names, and a renamed type breaks the binding without a compiler error. `WithCustomSerializer` takes real `Type` objects instead.

Here's a serializer for an order event:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ConfigurationSamples.cs?name=custom-serializer)]

And the registration:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ConfigurationSamples.cs?name=with-custom-serializer)]

The 3 arguments:

1. `serializerIdentifier` == the serializer's name, the key it gets under `akka.actor.serializers`. The numeric id that goes on the wire is the serializer's own `Identifier` property;
2. `boundTypes` == the message types this serializer handles. A binding covers subtypes too, so binding a marker interface covers every message that implements it; and
3. `serializerFactory` == a function that creates the serializer from the `ExtendedActorSystem` once the system starts.

A test confirms the binding and the round trip:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ConfigurationSamples.cs?name=custom-serializer-test)]

By default, a type with no binding falls back to the `System.Object` serializer, which is JSON. Call `WithStrictSerialization()` to turn that fallback off. Akka.NET then throws a `SerializationException` for any type without an explicit binding, which catches a missing registration in your tests before it reaches production and stops arbitrary types from being deserialized. Available since v1.5.66. See [Serialization](../serialization/serialization.md) for choosing a serialization format.

## Adding Setup Objects With AddSetup

`Setup` objects are the programmatic side of `ActorSystem` configuration: they carry things HOCON can't, such as delegates and object instances. Most of the time you never touch them, because the extension methods add the ones they need. `WithCustomSerializer` builds a `SerializationSetup`, for example, and TLS options build a `DotNettySslSetup`.

Call `AddSetup(setup)` when you have a `Setup` that no extension method creates for you, such as one from a third-party library, or when you're moving code that built an `ActorSystemSetup` by hand. Four things to know:

1. A `BootstrapSetup` isn't kept as-is. Its `Config` is merged in front of the existing HOCON, like `Prepend`, and its `ActorRefProvider`, if set, replaces the current provider;
2. A `DependencyResolverSetup` is ignored. Akka.Hosting always creates its own from the host's `IServiceProvider`;
3. A `SerializationSetup` is combined with your `WithCustomSerializer` registrations, which win for any type both bind; and
4. Every other `Setup` is passed to the `ActorSystem` unchanged.

## Other Builder Methods

* `WithActorAskTimeout(TimeSpan timeout)` sets `akka.actor.ask-timeout` for `Ask(message)` and calls that pass a `null` timeout. The default is infinite. `Ask(message, token)` ignores this setting.
* `WithActorRefProvider(ProviderSelection provider)` picks local, remote or cluster mode directly. You rarely need it, because `WithRemoting` and `WithClustering` select their provider. To force local mode in a test host, call it with `ProviderSelection.Local.Instance` after those calls, since `WithClustering` replaces a local provider set before it.
* `WithExtensions(params Type[] extensions)` and `WithExtension<T>()` start Akka.NET extensions, such as `DistributedPubSubExtensionProvider`, when the `ActorSystem` starts, instead of the first time something uses them.
* `ConfigureLoggers(...)` sets the log level and loggers. See [Logging with Microsoft.Extensions.Logging](logging.md).
* `WithHealthCheck(...)` and `WithActorSystemLivenessCheck()` register health checks. See [Health Checks](health-checks.md).

## HOCON to Akka.Hosting

If you're moving an application off HOCON, this table maps the settings people set most often to the builder calls that replace them.

| HOCON | Akka.Hosting | Package |
|---|---|---|
| `akka.actor.provider = remote` | `WithRemoting(...)` sets it for you | Akka.Remote.Hosting |
| `akka.actor.provider = cluster` | `WithClustering(...)` sets it for you | Akka.Cluster.Hosting |
| `akka.remote.dot-netty.tcp.hostname` / `port` | `WithRemoting(hostname, port)` or `RemoteOptions.HostName` / `Port` | Akka.Remote.Hosting |
| `akka.remote.dot-netty.tcp.public-hostname` / `public-port` | `WithRemoting(publicHostname: ..., publicPort: ...)` or `RemoteOptions.PublicHostName` / `PublicPort` | Akka.Remote.Hosting |
| `akka.remote.dot-netty.tcp.enable-ssl` and `ssl { }` | `RemoteOptions.EnableSsl` and `RemoteOptions.Ssl` (see [Rotating TLS Certificates](../remoting/certificate-rotation.md)) | Akka.Remote.Hosting |
| `akka.cluster.seed-nodes` | `ClusterOptions.SeedNodes` (a `string[]` of addresses) | Akka.Cluster.Hosting |
| `akka.cluster.roles` | `ClusterOptions.Roles` | Akka.Cluster.Hosting |
| `akka.cluster.min-nr-of-members` | `ClusterOptions.MinimumNumberOfMembers` | Akka.Cluster.Hosting |
| `akka.cluster.role.<role>.min-nr-of-members` | `ClusterOptions.MinimumNumberOfMembersPerRole` | Akka.Cluster.Hosting |
| `akka.cluster.downing-provider-class` and `split-brain-resolver.active-strategy` | `ClusterOptions.SplitBrainResolver = new KeepMajorityOption()`, or `StaticQuorumOption`, `KeepOldestOption`, `LeaseMajorityOption` (see [Split Brain Resolver](../clustering/split-brain-resolver.md)) | Akka.Cluster.Hosting |
| `akka.persistence.journal.plugin` and the journal's own section | `WithJournal(journalOptions)` with `IsDefaultPlugin = true`, using the `JournalOptions` class from your plugin's `.Hosting` package; `WithInMemoryJournal()` for tests | Akka.Persistence.Hosting |
| `akka.persistence.snapshot-store.plugin` and the store's own section | `WithSnapshot(snapshotOptions)`, or `WithJournalAndSnapshot(...)` for both; `WithInMemorySnapshotStore()` for tests | Akka.Persistence.Hosting |
| `akka.loggers` | `ConfigureLoggers(setup => { setup.ClearLoggers(); setup.AddLoggerFactory(); })` | Akka.Hosting |
| `akka.loglevel` | `ConfigureLoggers(setup => setup.LogLevel = LogLevel.InfoLevel)` | Akka.Hosting |
| `akka.log-config-on-start` | `ConfigureLoggers(setup => setup.LogConfigOnStart = true)` | Akka.Hosting |
| `akka.actor.serializers` and `akka.actor.serialization-bindings` | `WithCustomSerializer(name, types, factory)` | Akka.Hosting |
| `akka.actor.serialization-settings.allow-unregistered-types = off` | `WithStrictSerialization()` | Akka.Hosting |
| `akka.actor.ask-timeout` | `WithActorAskTimeout(TimeSpan)` | Akka.Hosting |
| `akka.extensions` | `WithExtensions(typeof(...))` or `WithExtension<T>()` | Akka.Hosting |

Anything not in the table, and anything a plugin only documents in HOCON, can go through `AddHocon` until a typed option exists.

## What Can Go Wrong

### A HOCON Setting Has No Effect

Either something added later overrode it, or the key is misspelled. Akka.NET ignores HOCON keys it doesn't recognize, so a typo produces no error. Check the mode and the order of your calls against [Choosing a HoconAddMode](#choosing-a-hoconaddmode), then look at what the `ActorSystem` actually received: set `LogConfigOnStart = true` inside `ConfigureLoggers` and the full configuration is logged at startup, or read `Sys.Settings.Config` in a test.

### The Application Exits at Startup

A bad value in the builder fails at startup, not at the first message. For example, `WithClustering` parses every entry in `ClusterOptions.SeedNodes` while it builds the HOCON, so a seed node written as `OrdersSystem@orders-1:8081`, without its `akka.tcp://` prefix, throws a `UriFormatException` and the host fails to start with it. Malformed HOCON fails the same way. Fix the value the exception names.

Exceptions thrown later, while the `ActorSystem` or your actors start, are logged by Akka.Hosting as `Unable to start AkkaHostedService - shutting down application` at `Critical` level before the host stops. [Lifecycle and Shutdown](lifecycle.md#what-goes-wrong-at-startup) covers those failures.

### AddHoconFile Throws FileNotFoundException

The path is relative and the process started in a different working directory, or the file isn't in the output folder. See [Loading a HOCON File](#loading-a-hocon-file).

## Further Reading

1. For the guided version, see Bootcamp: ["Akka.Hosting, Routers, and Dependency Injection"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting/)
2. [Microsoft.Extensions.Configuration Integration](configuration.md)
3. [Dependency Injection with Akka.Hosting](dependency-injection.md)
4. [Lifecycle and Shutdown](lifecycle.md)
5. [Testing with Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md)
6. [Configuration](../configuration/config.md), the HOCON reference
7. ["Akka.NET v1.5: No Hocon, No Lighthouse, No Problem"](https://petabridge.com/blog/akkadotnet-1.5-no-hocon-no-lighthouse-no-problem/)
8. ["Don't Build Your Own Bespoke Company Frameworks on Top of Akka.NET"](https://petabridge.com/blog/akkadotnet-application-management-best-practices/)
