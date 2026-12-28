---
uid: akka-hosting-testkit
title: Testing with Akka.Hosting.TestKit
---

# Testing with Akka.Hosting.TestKit

A lot of the bugs in an Akka.NET application aren't in any actor's message handlers. They're in the wiring: an actor that never got registered in the `ActorRegistry`, a constructor dependency nobody added to the `IServiceCollection`, a journal pointed at the wrong plugin, two top-level actors started in the wrong order. A test that creates an actor with `Sys.ActorOf` and a hand-written HOCON string can't catch any of those, because it never runs the code that does the wiring.

Akka.Hosting.TestKit is the Akka.TestKit running inside a real `Microsoft.Extensions.Hosting` host. Each test gets its own `IHost`, a real `IServiceProvider`, and an `ActorSystem` started by `AddAkka` and configured by the same `AkkaConfigurationBuilder` extension methods your application calls in `Program.cs`. You keep `TestActor`, `TestProbe`, `ExpectMsgAsync` and the rest of the TestKit API, but the actors under test start the same way they start in production. That's how your production configuration gets under test coverage.

## When Should You Use It?

Use Akka.Hosting.TestKit when either of these is true:

1. Your application configures Akka.NET with `AddAkka`, and you want tests that run that configuration; or
2. The actors under test receive services or other actors through dependency injection (`resolver.Props<TActor>()`, `IRequiredActor<TKey>`).

That describes most Akka.NET applications. The plain [Akka.TestKit](../actors/testing-actor-systems.md) is still the better fit for testing one actor in isolation with no host, no DI and no registry, such as an actor in a library or a pure state machine. Both TestKits share the same assertion API, so moving a test from one to the other is mostly a change of base class.

## Install

Pick the package that matches your xUnit version:

| Package | Test Framework |
| --- | --- |
| `Akka.Hosting.TestKit` | xUnit v3 |
| `Akka.Hosting.TestKit.Xunit2` | xUnit 2 |

```shell
dotnet add package Akka.Hosting.TestKit
```

Both packages contain the same `Akka.Hosting.TestKit.TestKit` and `Akka.Hosting.TestKit.PersistenceTestKit` base classes. There's no NUnit or MSTest version. Keep the TestKit on the same version as your `Akka` and `Akka.Hosting` packages.

None of the Akka.NET TestKit packages reference FluentAssertions, and the samples on this page use plain xUnit assertions. If your tests call `.Should()` because an older TestKit pulled FluentAssertions in transitively, either add your own reference to it or switch those calls to `Assert.*`.

## The Application Under Test

The samples on this page test a small pricing service. `PricingActor` looks up a price through an injected `IPriceService`, replies with a `PriceQuote`, and tells `PriceAuditActor` about every lookup. The audit actor writes each lookup to an injected `IPriceAuditLog`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/TestKitSamples.cs?name=pricing-actors)]

Each piece of Akka.NET setup lives in its own `AkkaConfigurationBuilder` extension method:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/TestKitSamples.cs?name=production-config)]

`Program.cs` composes those methods with the real services:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/TestKitSamples.cs?name=production-host)]

Two things to note. First, `AddPricingInfrastructure` reads a settings object that can turn clustering off, which is what lets a test run the same actor configuration as a single local node. Second, the audit actor and the pricing actor have separate extension methods, so a test can start one without the other. Small extension methods that each configure one thing are what make Akka.Hosting setups testable. A single `AddEverything` method forces every test to start everything.

## Writing a Test

A test class inherits from `Akka.Hosting.TestKit.TestKit` and overrides up to two configuration methods:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/TestKitSamples.cs?name=first-spec)]

Here's what each part does:

1. The constructor passes xUnit's `ITestOutputHelper` to the base class. The TestKit sends Akka.NET's logs and everything written through `Microsoft.Extensions.Logging` to the test output, so a failing test shows you what the actors were doing;
2. `ConfigureServices` is optional. It registers services in the test host's `IServiceCollection`, exactly like the `ConfigureServices` call in `Program.cs`. This test registers `PricingSettings` with clustering turned off, plus fakes for both services;
3. `ConfigureAkka` is `abstract`, so every test class implements it. It receives the `AkkaConfigurationBuilder` and the test host's `IServiceProvider`, and here it calls the same three extension methods as production; and
4. The test gets `PricingActor` from the `ActorRegistry`, sends it a message with a `TestProbe` as the sender, and asserts on the reply.

If someone renames the registry key in `AddPricingActors`, or adds a constructor parameter to `PricingActor` without registering the service behind it, this test fails. A test that built `PricingActor` by hand wouldn't notice either change.

## How the Host Starts and Stops

The TestKit builds a new host for every test method, not one per test class. xUnit creates a new instance of the test class for each test, and the TestKit's `InitializeAsync` (it implements xUnit's `IAsyncLifetime`) does the following before your test body runs:

1. Creates a `HostBuilder` and calls `ConfigureHostConfiguration`, `ConfigureAppConfiguration`, `ConfigureHostBuilder` and `ConfigureServices`;
2. Calls `AddAkka` with the TestKit's default HOCON and the log level you passed to the constructor;
3. Registers a forwarder to the TestKit's `TestActor` in the `ActorRegistry` under the `TestProbe` key, before any of your actors start;
4. Calls your `ConfigureAkka`;
5. Starts the host, which runs every `WithActors` delegate and then every `AddStartup` delegate, one at a time in the order you added them; and
6. Calls `BeforeTestStart`.

When the test finishes, `DisposeAsync` calls `AfterAllAsync`, shuts down the `ActorSystem` and stops the host. Every test starts with a fresh `ActorSystem`, a fresh `ActorRegistry`, fresh DI singletons and, with the in-memory journal, an empty journal. Nothing leaks between tests unless you put it in a `static`.

The constructor parameters control the host:

| Parameter | Default | What It Does |
| --- | --- | --- |
| `actorSystemName` | `"test"` | The name of the `ActorSystem`. |
| `output` | `null` | xUnit's `ITestOutputHelper`. When it's set, logs go to the test output. |
| `startupTimeout` | 30 seconds | How long the host and its startup delegates get before the test fails with a `TimeoutException`. |
| `logLevel` | `LogLevel.Information` | The minimum `Microsoft.Extensions.Logging` level, also applied to Akka.NET's own log level. |

These are the members you can override:

| Member | Override It To |
| --- | --- |
| `ConfigureAkka` | Configure the `ActorSystem` and start actors. Required. |
| `ConfigureServices` | Register services and fakes. |
| `ConfigureAppConfiguration` | Add `IConfiguration` sources, such as in-memory values for settings bound with `IOptions<T>`. |
| `ConfigureHostConfiguration` | Set host-level configuration, such as the environment name. |
| `ConfigureHostBuilder` | Change anything else on the `IHostBuilder`. |
| `ConfigureLogging` | Add logging providers or filters. Only called when `output` is set. |
| `Config` | Supply extra HOCON that takes precedence over the TestKit's defaults, such as a longer `akka.test.single-expect-default`. |
| `BeforeTestStart` | Run async setup after the host has started and before the test body. |
| `AfterAllAsync` | Run async cleanup before the host stops. It gets 5 seconds. |

## Getting Actors From the ActorRegistry

The actors declared in `ConfigureAkka` are started by the host, not by the test, so the test doesn't hold an `IActorRef` to them. It gets them the same way the rest of the application does: from the `ActorRegistry`, which the TestKit exposes as its `ActorRegistry` property.

Because the TestKit waits for every `WithActors` and `AddStartup` delegate before the test body runs, anything those delegates registered is already in the registry. You have two ways to read it:

* `await ActorRegistry.GetAsync<TKey>()` waits until the key is registered. Use it for actors that might be registered after startup, such as one registered from inside another actor. It waits forever if the key never shows up; and
* `ActorRegistry.Get<TKey>()` returns immediately and throws `MissingActorRegistryEntryException` if the key isn't there. For actors registered in `WithActors`, it fails faster when the wiring is wrong.

You can still create actors with `Sys.ActorOf` inside a test. That's the right call when the actor isn't part of your application's top-level setup, as in the persistence samples below. When the actor is part of that setup, get it from the registry, otherwise you're back to testing a configuration that production doesn't use.

## Replacing Dependencies in Tests

Integration tests still need to control what's at the edges: an HTTP API you don't want to call, a database you don't want to depend on, or a downstream actor whose behavior isn't what this test is about. The TestKit lets you replace either kind of dependency without touching the code under test.

### Register Fake Services in ConfigureServices

The test host uses the real `Microsoft.Extensions.DependencyInjection` container, so a fake is just another registration. The fakes for the pricing samples are plain classes, with no mocking library involved:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/TestKitSamples.cs?name=test-doubles)]

`PricingActorSpecs` registers them with `services.AddSingleton<IPriceService>(_prices)`. Because the test registers an instance it already holds, the test and the actors share the same object, and the test can inspect the fake afterwards.

If your application registers its services in a shared `IServiceCollection` extension method, call that method in `ConfigureServices` and then register the fakes after it. When a service type is registered more than once, the container resolves the last registration.

### Register the TestActor in Place of a Dependency Actor

Actors that depend on other actors through `IRequiredActor<TKey>` read them from the `ActorRegistry`, so you replace an actor by registering something else under its key. The TestKit registers a forwarder to its `TestActor` under the `TestProbe` key before any of your `WithActors` delegates run, and that forwarder keeps the original sender of every message it passes along. Register the same reference under the key of the actor you're replacing:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/TestKitSamples.cs?name=replace-actor)]

The test leaves out `AddPriceAuditActor` and registers the forwarder as `PriceAuditActor` instead. Every `PriceLookedUp` that `PricingActor` sends to its audit dependency lands in the test class's `TestActor`, where `ExpectMsgAsync` can assert on it. The reply goes to a separate `TestProbe`, so the two message streams don't mix.

Messages sent to the forwarder during host startup, for example from an actor's `PreStart`, are buffered and delivered once the test begins, so they aren't lost.

## Async Assertions

Everything in an actor test is asynchronous: you send a message now and assert on something that happens later, on another thread. Use the `Async` versions of the TestKit's assertions and `await` them. Don't block a test on `.Result`, `.Wait()` or `Thread.Sleep`; a sleep is either too short on a slow build agent or wastes time on a fast one.

| Method | Use It When |
| --- | --- |
| `ExpectMsgAsync<T>()` | The next message must be a `T`. It returns the message so you can assert on its fields. |
| `FishForMessageAsync<T>(predicate)` | Other messages may arrive first. It skips messages until one matches. |
| `ExpectNoMsgAsync(duration)` | Nothing may arrive within `duration`. |
| `ExpectTerminatedAsync(actor)` | The actor must stop. Call `WatchAsync(actor)` first. |
| `AwaitAssertAsync(assertion)` | The effect isn't a message. It retries the assertion every 100 milliseconds until it passes or times out. |

Each method works on the test class itself, where it asserts against `TestActor`, and on every `TestProbe` you create. An expectation waits 3 seconds by default (`akka.test.single-expect-default`). Pass a timeout to change one call, or override `Config` to change the default for a test class.

`AwaitAssertAsync` is for side effects. The audit log write in the pricing service never produces a message the test can expect, so the test polls the fake until the entry shows up:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/TestKitSamples.cs?name=await-assert)]

Once you have the message or the state, assert on it with ordinary xUnit assertions. Watch the argument order: `Assert.Equal` takes the expected value first. Swap the arguments and the test still passes when it should, but the failure message reports the values backwards the first time it fails.

## Running Tests as a Single Local Node

Don't let tests start your production remoting and clustering configuration. A test that calls `WithRemoting` binds a real TCP port, so two test classes running at once (or a test and a copy of the application on your machine) fight over the same port, and the loser fails during startup. A test that calls `WithClustering` with real seed nodes tries to join a cluster that isn't there.

The pricing samples avoid both with a settings flag. `AddPricingInfrastructure` only calls `WithRemoting` and `WithClustering` when `PricingSettings.UseClustering` is `true`, and the test registers `PricingSettings` with it set to `false`. Every other extension method runs unchanged, so the tests still cover the actor setup that production uses. Behavior that only exists across several nodes, such as split brain resolution or shards moving between nodes, belongs in [multi-node tests](multi-node-testing.md).

## Testing Persistent Actors

The persistence samples use a shopping cart actor that persists an `ItemAdded` event for every item and rebuilds its list from those events during recovery:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/TestKitSamples.cs?name=cart-actor)]

### Use the In-Memory Journal

Your production code configures a real journal through its plugin's Hosting package (see [Persistence with Akka.Hosting](../hosting/persistence.md)). In a test, call `WithInMemoryJournal` and `WithInMemorySnapshotStore` from Akka.Persistence.Hosting in place of that call:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/TestKitSamples.cs?name=persistence-in-memory)]

The in-memory journal lives inside the test's `ActorSystem`, so it's empty when each test starts and gone when it ends. Stopping the cart and starting a new instance with the same `PersistenceId` proves the events were written and that recovery replays them in order.

Akka.Persistence already defaults to the in-memory journal, but its default snapshot store is the local file system store, which writes snapshot files to disk. Call `WithInMemorySnapshotStore` so tests don't leave files behind or read snapshots left over from an earlier run.

If production picks its journal from configuration, use the same settings-object approach as the clustering flag: one extension method that calls the real plugin's `With*` method in production and the in-memory methods when a setting says so.

### Inject Journal Failures With PersistenceTestKit

The in-memory journal never fails, so it can't tell you what your actor does when the database is down. `Akka.Hosting.TestKit.PersistenceTestKit` replaces the journal and snapshot store with Akka.Persistence.TestKit's `TestJournal` and `TestSnapshotStore`. They behave like in-memory stores until you tell them to fail:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/TestKitSamples.cs?name=persistence-failure)]

`WithJournalWrite` applies a behavior for the duration of the delegate and then resets the journal to `Pass`. The same pattern exists for `WithJournalRecovery`, `WithSnapshotSave`, `WithSnapshotLoad` and `WithSnapshotDelete`, and the `Journal` and `Snapshots` properties let you set behaviors directly. `Fail` triggers `OnPersistFailure`, which always stops the persistent actor. `Reject` triggers `OnPersistRejected`, and the actor keeps running. [Persistence Testing](../persistence/persistence-testing.md) lists every behavior the test journal supports.

Two rules for `PersistenceTestKit`:

1. If you override `ConfigureAkka`, call `base.ConfigureAkka(builder, provider)` first. The base implementation installs the test journal and sets up the `Journal` and `Snapshots` properties; and
2. Don't call `WithInMemoryJournal`, `WithInMemorySnapshotStore` or your production plugin's `With*` method in the same test class. Those methods make their plugin the default with a higher priority than the TestKit's configuration, so your actors write to that plugin and failure injection silently does nothing.

## Implicit Senders

A `Tell` from the test body with no explicit sender uses `TestActor` as the sender, so replies arrive at `TestActor` and the test class's own `ExpectMsgAsync` sees them. Implement `INoImplicitSender` on the test class to turn that off; sender-less messages then go out with no sender, and replies go to dead letters.

The samples on this page pass the sender explicitly, either `TestActor` or a `TestProbe`, and we recommend you do the same. It makes it obvious where each reply goes and keeps two message streams from landing in the same place.

In `Akka.Hosting.TestKit.Xunit2`, the implicit sender also flows with the execution context through `await`, `Task.Run` and `ConfigureAwait(false)`. A running actor's own context always takes precedence over the test sender, and suppressing execution context flow stops the test sender from reaching background work.

## What Goes Wrong

### The Test Hangs on ActorRegistry.GetAsync

The key was never registered: the test didn't call the extension method that registers it, or the actor was registered under a different key type. `GetAsync` waits for the key indefinitely, and xUnit has no default test timeout, so the test never finishes. Use `ActorRegistry.Get<TKey>()` for actors registered in `WithActors`, which throws `MissingActorRegistryEntryException` straight away, or pass `GetAsync` a `CancellationToken` that times out.

### TimeoutException Before the Test Body Runs

The message is "Host failed to start within 30 seconds" or "Akka.NET failed to initialize within 30 seconds". A `WithActors` or `AddStartup` delegate is stuck. The usual cause is a delegate that awaits `GetAsync` for an actor that a later delegate registers: delegates run one at a time, in order, so the later one never gets to run. An `Ask` with no timeout to an actor that never replies does the same thing. Fix the ordering first. Raise `startupTimeout` only when startup is slow for a legitimate reason, such as a real database container.

### DuplicateActorRegistryException

The test registered a key that one of the production extension methods also registers. Leave that extension method out of the test's `ConfigureAkka`, as `PricingActorAuditSpecs` does with `AddPriceAuditActor`.

### MissingActorRegistryEntryException From IRequiredActor

An actor read `IRequiredActor<TKey>.ActorRef` before `TKey` was registered. In the test this usually means the test left out, or reordered, the extension method that registers the dependency. Call the dependency's extension method first, or read `ActorRef` when handling a message instead of in the constructor, as `PricingActor` does.

### Tests Pass Alone but Fail Together

Something outlives the test's host: a `static` field, a port, a file, or a database that isn't reset between tests. The TestKit gives every test a fresh `ActorSystem` and service provider, but it can't reset state it doesn't own. Run each test as a single local node, keep persistence in memory, and keep fakes in instance fields rather than statics.

## Further Reading

1. For the guided version, see Bootcamp: ["Integration Testing with Akka.Hosting.TestKit"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting-testkit/)
2. [Akka.Hosting](../hosting/index.md)
3. [Dependency Injection](../hosting/dependency-injection.md)
4. [Persistence Testing](../persistence/persistence-testing.md)
5. [Testing Actor Systems](../actors/testing-actor-systems.md)
6. [Multi-Node Testing Distributed Akka.NET Applications](multi-node-testing.md)
7. ["Akka.NET v1.5: No Hocon, No Lighthouse, No Problem"](https://petabridge.com/blog/akkadotnet-1.5-no-hocon-no-lighthouse-no-problem/)
8. ["Why We Removed FluentAssertions from Akka.NET"](https://petabridge.com/blog/why-akkadotnet-remove-fluentassertions/)
9. ["How to Test Akka.NET Applications Pt 1: How to Make Actors Easily Testable"](https://www.youtube.com/watch?v=55pms0f9wBY) (video)
10. ["How to Test Akka.NET Applications Pt 2: Writing Akka.NET Unit & Integration Tests with Akka.TestKit"](https://www.youtube.com/watch?v=1Ek07lDCa5Y) (video)
