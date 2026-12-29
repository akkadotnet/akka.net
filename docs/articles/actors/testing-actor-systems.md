---
uid: testing-actor-systems
title: Testing Actor Systems
---

# Testing Actor Systems

Actors don't give a test much to grab onto. Their state is private, every interaction is a message, and the reply shows up on another thread some time later. You can't call a method and check what it returned.

Akka.TestKit fills that gap. Every test gets its own `ActorSystem`, a `TestActor` that records every message sent to it, and assertions that wait for a message to arrive within a timeout instead of expecting it to be there already.

## Which TestKit Package Do I Need?

Pick the package by how your application starts Akka.NET:

| Your code | Package | Base class |
|---|---|---|
| Starts Akka.NET with Akka.Hosting (`AddAkka`) | `Akka.Hosting.TestKit` (xUnit v3) or `Akka.Hosting.TestKit.Xunit2` (xUnit v2) | `Akka.Hosting.TestKit.TestKit` |
| Creates an `ActorSystem` directly, or tests one actor in isolation | `Akka.TestKit.Xunit` (xUnit v3) or `Akka.TestKit.Xunit2` (xUnit v2) | `Akka.TestKit.Xunit.TestKit` or `Akka.TestKit.Xunit2.TestKit` |

Don't reference the `Akka.TestKit` package on its own: it's the framework-neutral base that the packages above build on. NUnit and MSTest integrations live in their own repositories, [Akka.TestKit.NUnit](https://github.com/akkadotnet/Akka.TestKit.NUnit) and [Akka.TestKit.MSTest](https://github.com/akkadotnet/Akka.TestKit.MSTest).

Persistent actors, streams and multi-node cluster tests have their own testing tools: see [Persistence Testing](xref:persistence-testing), [Testing Streams](xref:streams-testing) and [Multi-Node Testing](xref:multi-node-testing).

### Choosing Between xUnit 3 and xUnit 2

Every Akka.NET TestKit package that depends on xUnit follows one naming rule: a package ending in `.Xunit2` is built on xUnit 2, and the package without that suffix is built on xUnit 3.

| xUnit 3 | xUnit 2 |
|---|---|
| `Akka.TestKit.Xunit` | `Akka.TestKit.Xunit2` |
| `Akka.Hosting.TestKit` | `Akka.Hosting.TestKit.Xunit2` |
| `Akka.Persistence.TestKit.Xunit` | `Akka.Persistence.TestKit.Xunit2` |
| `Akka.Persistence.TCK` | `Akka.Persistence.TCK.Xunit2` |
| `Akka.Remote.TestKit` | `Akka.Remote.TestKit.Xunit2` |
| `Akka.Cluster.TestKit` | `Akka.Cluster.TestKit.Xunit2` |
| `Akka.MultiNode.TestAdapter` | `Akka.MultiNode.TestAdapter.Xunit2` |

Use the xUnit 3 packages for new test projects. Akka.NET's own test suites run on xUnit 3, and only the xUnit 3 TestKit shuts its `ActorSystem` down without blocking a thread and gives you `InitializeAsync` and `DisposeAsync` methods to override (see [Async Setup and Teardown](#async-setup-and-teardown)). Stay on `.Xunit2` when an existing suite can't move to xUnit 3 yet.

The packages have these requirements:

1. `Akka.TestKit.Xunit` depends on `xunit.v3.extensibility.core` and `xunit.v3.assert` 3.2.2 or later, so reference `xunit.v3` 3.2.2 or later in your test project. xUnit 3 test projects build as executables (`<OutputType>Exe</OutputType>`) and run on .NET 8 or later, or .NET Framework 4.7.2 or later; and
2. `Akka.TestKit.Xunit2` depends on `xunit` 2.8.1 or later.

Keep every Akka.NET package in a project, TestKit packages included, on the same Akka.NET version.

> [!WARNING]
> Akka.NET v1.5.64 moved `Akka.Cluster.TestKit` and `Akka.MultiNode.TestAdapter` from xUnit 2 to xUnit 3 under the same package names. If you upgrade one of them past 1.5.63 and your test project still references xUnit 2, switch to the `.Xunit2` package of the same name, or move the project to xUnit 3.

### What Happened to FluentAssertions?

No Akka.NET TestKit package references FluentAssertions, starting with v1.5.64. Before that, the TestKit pulled FluentAssertions into your test project transitively, so tests could call `.Should()` without referencing it. After the upgrade those calls stop compiling.

Use plain xUnit assertions, the way the samples on this page do. Most calls convert one-for-one: `result.Should().Be(expected)` becomes `Assert.Equal(expected, result)`, and `obj.Should().BeOfType<Foo>()` becomes `Assert.IsType<Foo>(obj)`. Watch the argument order. xUnit puts the expected value first, and a swapped pair still passes but prints a misleading failure message. If you'd rather keep FluentAssertions, add your own package reference to it and check its license terms: versions 8.0 and later need a paid license for commercial use.

## Testing Apps That Use Akka.Hosting

If your application configures Akka.NET with `AddAkka`, use Akka.Hosting.TestKit. Each test builds a real `IHost` and runs the same `AkkaConfigurationBuilder` extension methods your application runs in production, so the test covers your production configuration instead of a hand-built copy of it.

You override `ConfigureAkka` to call those extension methods, override `ConfigureServices` for anything else your actors need from dependency injection, and fetch actors from `ActorRegistry`. The Hosting TestKit derives from the same `TestKitBase` as Akka.TestKit, so the `TestActor`, `TestProbe`, `ExpectMsgAsync`, `EventFilter` and everything else on this page work the same way there.

Setup and samples are on the [Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md) page. The rest of this page uses `Akka.TestKit.Xunit`, because most of what it covers is about testing individual actors and their conversations.

## Writing Your First Test

Add the package to your xUnit test project:

```shell
dotnet add package Akka.TestKit.Xunit
```

Here's an actor that replies to a `Greet` message, and a test for it:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Testkit/TestingActorSystemsSpecs.cs?name=first-test)]

A few things worth pointing out here:

1. Deriving from `TestKit` gives every test its own `ActorSystem`, exposed as `Sys`. xUnit creates a new instance of the test class for each test method, and the TestKit shuts the `ActorSystem` down when that instance is disposed, so actors from one test never see another test's messages;
2. Passing the `ITestOutputHelper` to the base constructor sends Akka.NET's log output to xUnit, so log lines show up next to the test that produced them;
3. The `TestActor` is the implicit sender of any `Tell` made from the test method, so the greeter's reply goes to the `TestActor`'s queue; and
4. `ExpectMsgAsync<Greeting>()` waits up to 3 seconds for the next message in that queue, fails if nothing arrives or the message isn't a `Greeting`, and returns the message so you can check it with plain xUnit assertions.

### Why Use the Async Assertions?

Every assertion on this page has an async and a synchronous form: `ExpectMsgAsync` and `ExpectMsg`, `ExpectNoMsgAsync` and `ExpectNoMsg`, `AwaitAssertAsync` and `AwaitAssert`, `FishForMessageAsync` and `FishForMessage`, and so on. Use the async ones, and make your test methods `async Task`.

The short reason: the synchronous forms block a thread for as long as they wait. Under the covers each one calls its async twin and then blocks on the result with `GetAwaiter().GetResult()`. A blocked test thread is a thread pool thread your actors can't use, and Akka.NET's default dispatcher runs actors on that same thread pool. Run a few hundred tests in parallel on a busy build agent and the waiting tests starve the actors they're waiting on, so messages show up late and `ExpectMsg` times out on code that works. The async forms give the thread back while they wait.

Two things to watch when you convert a suite:

1. Always `await` the call. An `ExpectMsgAsync` you don't await never fails the test, so a broken actor passes; and
2. The async assertions take an optional `CancellationToken`, which abandons a wait early. The timeout is still what fails the test.

The rest of the API maps the same way: `WithinAsync`, `ExpectOneAsync` on `EventFilter`, `ChildActorOfAsync` and `WatchAsync` all replace their blocking versions.

## Configuring the Test ActorSystem

Pass a `Config` to the base constructor to change settings for one test class:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Testkit/TestingActorSystemsSpecs.cs?name=custom-config)]

The TestKit layers your config over its own reference config, so you only set the keys you're changing. These are the settings the TestKit reads:

| Setting | Default | What it controls |
|---|---|---|
| `akka.test.single-expect-default` | `3s` | How long `ExpectMsgAsync`, `FishForMessageAsync`, `AwaitAssertAsync` and the other assertions wait when you don't pass a timeout and aren't inside `WithinAsync` |
| `akka.test.expect-no-message-default` | `3s` | How long `ExpectNoMsgAsync()` waits when you don't pass a duration and aren't inside `WithinAsync`. Lower it if your suite calls `ExpectNoMsgAsync()` often, because every call waits the full value |
| `akka.test.timefactor` | `1.0` | Multiplier applied to TestKit timeouts, for slow build servers |
| `akka.test.default-timeout` | `5s` | Timeout for `TestLatch`, `TestBarrier` and `TestActorRef`'s internal lookups |
| `akka.test.testkit.debug` | `off` | Logs each `ExpectNoMsgAsync` and `AwaitConditionAsync` wait at Debug level. Only visible with `akka.loglevel = DEBUG` |
| `akka.loggers` | `["Akka.TestKit.TestEventListener, Akka.TestKit"]` | The logger that feeds `EventFilter` |

The [Akka.TestKit configuration reference](../configuration/modules/akka.testkit.md) shows the whole reference config. It also contains `akka.test.filter-leeway` and `akka.test.startup-timeout`, but the TestKit doesn't use either one, so changing them has no effect. Since v1.5.77 the matching `TestKitSettings.TestEventFilterLeeway` and `TestKitStartupTimeout` properties are marked `[Obsolete]`. With Akka.Hosting.TestKit, override the `Config` property for HOCON-only settings like these.

> [!WARNING]
> If a test config sets `akka.loggers`, keep `Akka.TestKit.TestEventListener, Akka.TestKit` in the list. Without it nothing feeds log events to `EventFilter`, and every `EventFilter` assertion times out.

When a test fails and you need to see everything the actors did, pass `TestKit.FullDebugConfig` to the base constructor. It sets `akka.loglevel = DEBUG`, turns on dead letter logging and turns on the `akka.actor.debug` flags for received messages, lifecycle events, FSM transitions and unhandled messages. To turn on only some of them:

```hocon
akka {
  loglevel = DEBUG
  actor.debug {
    lifecycle = on    # actor start, restart and stop
    autoreceive = on  # PoisonPill, Kill and other automatically handled messages
    unhandled = on    # messages no handler matched
  }
}
```

## Async Setup and Teardown

Some tests need asynchronous work before they start, such as loading data into an actor and waiting for it to confirm. Others need it afterward, such as asking an actor to save its state while the `ActorSystem` is still running. A constructor can't `await`, and neither can `Dispose`.

`Akka.TestKit.Xunit.TestKit` implements xUnit 3's `IAsyncLifetime`, so you override `InitializeAsync` and `DisposeAsync` and call the base method from each:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Testkit/TestKitLifecycleSpecs.cs?name=async-lifecycle)]

Three things to note:

1. xUnit runs `InitializeAsync` after the constructor and before the test method, then runs `DisposeAsync` after the test method. `Sys` keeps running inside `DisposeAsync` until you call `base.DisposeAsync()`;
2. `base.DisposeAsync()` runs your `AfterAll` and `Dispose(bool)` overrides, then shuts `Sys` down. The `try` / `finally` makes sure the shutdown happens even when your own teardown throws; and
3. The class doesn't list `IAsyncLifetime` itself. The base class already implements it, and re-listing it breaks shutdown, as [Fixing CS0114 After Upgrading to v1.5.72](#fixing-cs0114-after-upgrading-to-v1572) explains.

### How the TestKit Shuts Down the ActorSystem

xUnit 3 calls `DisposeAsync` instead of `Dispose` on any class that implements both, so every `Akka.TestKit.Xunit` test ends in `ShutdownAsync`. It calls `Terminate()` on the `ActorSystem` and waits for termination without blocking a thread. `Akka.TestKit.Xunit2` has no async disposal: it shuts the system down from `Dispose` with the blocking `Shutdown`, under the same rules:

1. The wait defaults to 5 seconds multiplied by `akka.test.timefactor`, capped at 10 seconds. When you call `Shutdown` or `ShutdownAsync` yourself, the `duration` argument overrides it;
2. If the system hasn't terminated by then, the TestKit stops the root guardian and logs a warning that includes the tree of actors still running. The test still passes; and
3. Pass `verifySystemShutdown: true` to throw a `TimeoutException` with that tree instead. Use it in a test whose job is to prove that your actors stop cleanly.

When a test creates its own extra `ActorSystem`, the TestKit doesn't know about it. Shut it down yourself from `DisposeAsync`, before you call the base method, with `await ShutdownAsync(otherSystem)`. That overload is `protected`, so you call it from inside your test class. Prefer it to `Shutdown(otherSystem)`: the synchronous version holds a thread pool thread for the whole wait, and on a loaded machine that thread can starve the work the shutdown is waiting on, such as `CoordinatedShutdown` phases and cluster heartbeats.

`AfterAll` and `Dispose(bool)` still work as override points for synchronous cleanup. Both run before the shutdown starts, so don't write code in them that assumes `Sys` has already terminated.

### Fixing CS0114 After Upgrading to v1.5.72

Before v1.5.72, `Akka.TestKit.Xunit.TestKit` didn't implement `IAsyncLifetime`, so test classes that needed async setup added `IAsyncLifetime` to their own base list and declared plain `public ValueTask InitializeAsync()` and `public ValueTask DisposeAsync()` methods. Since v1.5.72 the base class implements both methods as `virtual`. The old declarations now hide the base methods, and the compiler reports CS0114 on each one. That's a warning by default and a build break in projects with `TreatWarningsAsErrors`.

Don't silence the warning with the `new` keyword. A hidden method breaks shutdown either way:

1. If the class still lists `IAsyncLifetime`, xUnit calls your `DisposeAsync` instead of the TestKit's. The `ActorSystem` is never shut down, every test leaks one, along with its threads and any ports it bound, and the rest of the suite slows down until unrelated tests start timing out; and
2. If the class doesn't list it, xUnit calls the TestKit's methods and yours never run.

To fix it, remove `IAsyncLifetime` from the class's base list, add `override` to both methods, call `await base.InitializeAsync()` first thing in yours, and call `await base.DisposeAsync()` last in yours, inside a `finally`. Delete a `DisposeAsync` that only returned a completed `ValueTask`, because the base class does the work now. The sample above shows the finished shape.

## Asserting on Messages

The samples in the rest of this page test an inventory actor. It replies to reservations, takes restocks without replying, logs a warning for bad input and throws on a corrupt record:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Testkit/TestingActorSystemsSpecs.cs?name=inventory-actor)]

This test checks the reply to each reservation, then checks that nothing else arrives:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Testkit/TestingActorSystemsSpecs.cs?name=message-assertions)]

`ExpectMsgAsync<Reserved>(r => r.Remaining == 2)` fails on a `Reserved` with the wrong content, not just on the wrong type. The last line passes a 200 millisecond window to `ExpectNoMsgAsync`. Without an argument it waits the full 3 second default, every time it's called.

Every assertion takes messages off the front of the queue it's watching. These are the ones you'll use:

| Method | Passes when |
|---|---|
| `ExpectMsgAsync<T>()` | The next message is a `T`. Returns it |
| `ExpectMsgAsync(message)` | The next message equals `message` |
| `ExpectMsgAsync<T>(predicate)` | The next message is a `T` and the predicate returns `true` |
| `ExpectMsgAsync<T>(assert)` | The next message is a `T` and the `Action<T>` doesn't throw |
| `ExpectMsgFromAsync<T>(sender)` | The next message is a `T` sent by `sender` |
| `ExpectMsgAnyOfAsync(messages)` | The next message equals one of `messages` |
| `ExpectMsgAllOfAsync(messages)` | The next `messages.Count` messages equal `messages`, in any order. Returns an `IAsyncEnumerable<T>`: enumerate it with `await foreach`, or nothing gets checked |
| `ExpectNoMsgAsync(duration)` | Nothing arrives for `duration` |
| `ExpectTerminatedAsync(actor)` | A `Terminated` message for a watched actor arrives |
| `FishForMessageAsync<T>(predicate)` | A matching message arrives before the timeout. Discards everything before it |
| `ReceiveNAsync(n)` | `n` messages of any type arrive. Returns them |
| `ReceiveWhileAsync(filter)` | Never fails. Collects messages until the filter returns `null`, the time runs out or a message limit is hit |
| `ReceiveOneAsync(max)` | Never fails. Returns the next message, or `null` on timeout |

A message you don't assert on stays in the queue, and the next `ExpectMsgAsync` sees it first. When an actor sends progress or status messages you don't care about, skip them with `FishForMessageAsync`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Testkit/TestingActorSystemsSpecs.cs?name=fish-for-message)]

To drop a kind of message for the rest of the test, call `IgnoreMessages<T>()` or `IgnoreMessages(predicate)` before it arrives. `IgnoreNoMessages()` turns that off again.

## Testing Actors That Talk to Other Actors

Once an actor sends messages to more than one destination, one `TestActor` queue mixes all of them together and you lose track of who got what. Use a `TestProbe` for each collaborator instead. A probe is a lightweight `TestActor` with its own queue and the full set of assertions, and you pass `probe.Ref` wherever the actor under test expects an `IActorRef`.

This checkout actor talks to an inventory actor and a payments actor, then confirms the order to whoever started it:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Testkit/TestingActorSystemsSpecs.cs?name=checkout-actor)]

The test plays both collaborators with probes and steps through the conversation one message at a time:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Testkit/TestingActorSystemsSpecs.cs?name=probes)]

`Reply` sends a message back to the sender of the last message the probe took off its queue, with the probe as the sender. A probe can also send on its own behalf with `Send(actor, message)`, or pass the last message along to another actor with `Forward(actor)`, which keeps the original sender. Naming probes (`CreateTestProbe("inventory")`) puts the name in their actor paths, which makes failure messages and logs much easier to read.

### Stubbing Collaborators With AutoPilot

Stepping through every message is the right test for the conversation itself. Other tests only care about the outcome, and for those you can give a probe an `AutoPilot` that answers every request automatically:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Testkit/TestingActorSystemsSpecs.cs?name=autopilot)]

The `AutoPilot` runs for each message before the probe queues it, so you can still assert on what the probe received afterward. Return `AutoPilot.KeepRunning` to keep the same pilot for the next message, `AutoPilot.NoAutoPilot` to switch it off, or a different `AutoPilot` to change behavior.

### Watching an Actor Stop

Any probe can watch an actor and assert on its `Terminated` message:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Testkit/TestingActorSystemsSpecs.cs?name=probe-watch)]

## Timing Assertions

Every assertion above already has an upper time limit. The tools in this section are for timing that spans several assertions, state you can't observe through a reply, and timers too long to wait for in a test.

### Putting a Deadline on a Block of Assertions

`WithinAsync` gives a group of assertions one shared deadline:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Testkit/TestingActorSystemsSpecs.cs?name=within)]

Inside the block, any assertion you don't give an explicit timeout uses whatever is left of the block's deadline. The block fails if it takes longer than its limit plus a margin of 15% (at least 50 milliseconds), and a block still running 200 milliseconds past its limit fails right away, even though its code keeps running in the background. The `WithinAsync(min, max, ...)` overload also fails if the block finishes faster than `min`, which is how you test that something doesn't happen too early. Blocks can nest, and an inner block can't run past the outer block's deadline.

The deadline belongs to the TestKit or probe you call `WithinAsync` on. A probe's assertions don't see a deadline set on the test class, and the test class doesn't see one set on a probe.

### Waiting for State Changes With AwaitAssert

Some state changes don't produce a reply: a fire-and-forget command, or a change that happens after several hops through other actors. Don't `Thread.Sleep` or `Task.Delay` to give the actor time. Retry the assertion until it passes:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Testkit/TestingActorSystemsSpecs.cs?name=await-assert)]

`AwaitAssertAsync` runs the assertion every 100 milliseconds until it stops throwing. If it's still failing when time runs out, the last exception fails the test. The time limit is the `duration` argument, or the remaining `WithinAsync` time, or `akka.test.single-expect-default`. `AwaitConditionAsync` does the same with a `Func<bool>`, and `AwaitConditionNoThrowAsync` returns `false` instead of failing.

### Slow Build Servers and the Time Factor

Timeouts that pass on your workstation fail on a loaded build agent. Set `akka.test.timefactor` in your CI configuration instead of loosening individual tests:

```hocon
akka.test.timefactor = 3.0
```

The TestKit multiplies its own timeouts by that factor: the timeouts on `ExpectMsgAsync`, `ExpectNoMsgAsync(TimeSpan)`, `WithinAsync`, `AwaitAssertAsync`, `AwaitConditionAsync` and `EventFilter`, plus the defaults in the configuration table above. It doesn't touch `Ask` timeouts, `Task.Delay`, the `max` argument of `ReceiveOneAsync`, or `ExpectNoMsgAsync(int milliseconds)`. Wrap those in `Dilated(...)` yourself, as the `Ask` call in the `AwaitAssertAsync` sample does.

### Controlling Time With TestScheduler

An actor that releases a reservation after 15 minutes needs a test that doesn't take 15 minutes. Use `TestScheduler`: it replaces the `ActorSystem`'s scheduler with a virtual clock that only moves when you call `Advance`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Testkit/TestingActorSystemsSpecs.cs?name=test-scheduler)]

Three things to know about it:

1. It affects everything that schedules through `Sys.Scheduler`, which includes `IWithTimers` timers. The TestKit's own assertion timeouts keep using the real clock;
2. Wait for proof that the actor scheduled its timer before you call `Advance`. The sample waits for the `ReservationHeld` acknowledgement. Without it, `Advance` can run before the actor schedules anything, and the timer then starts counting from the already-advanced clock; and
3. `TestConfigs.TestSchedulerConfig` is the HOCON that swaps it in, and you can layer your own settings over it. The [configuration reference](../configuration/modules/akka.testkit.md) shows its contents.

## Asserting on Log Output With EventFilter

A failure inside an actor never reaches your test, because the actor's supervisor handles it. The supervisor does log it, though, and so do your own actors when something's wrong. `EventFilter` asserts on those log events:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Testkit/TestingActorSystemsSpecs.cs?name=event-filter)]

Here's how it works:

1. You build a filter with `Debug`, `Info`, `Warning`, `Error`, `Exception<T>`, `DeadLetter<T>` or `Custom(predicate)`. The text filters match on `message`, `start`, `contains` or a `Regex`, and can be narrowed to one log `source`;
2. `ExpectOneAsync(action)` or `ExpectAsync(count, action)` runs your action, then waits until the matching events have been logged. The wait uses the explicit `timeout` argument if you pass one, otherwise the remaining `WithinAsync` time, otherwise `akka.test.single-expect-default`. It returns as soon as the expected count arrives, and fails if more matching events than expected have arrived by then;
3. `ExpectAsync(0, action)` asserts that nothing matches, so it always waits out the full timeout; and
4. Matched events are swallowed while the filter is active, so expected errors don't clutter the test output. To silence expected noise without asserting on it, use `MuteAsync`.

`EventFilter` depends on the `TestEventListener` logger that the TestKit configures by default, as described in [Configuring the Test ActorSystem](#configuring-the-test-actorsystem).

## Testing Restarts With IntentionalRestart

A restart throws away the actor instance and everything it held in memory, then creates a fresh instance whose `PostRestart` calls `PreStart` again by default. If your actor rebuilds its state from a database or another actor at startup, you want a test proving that it does, and you don't want to add a "throw now" message to production code just to get one.

Send the actor `IntentionalRestart.Instance` instead. It's a built-in message, available since v1.5.38, that every actor handles automatically: when the actor processes it, it throws an `IntentionalActorRestartException`, and its supervisor handles that like any other failure. Here's a session actor that loads its cart from a store at startup, and a test that restarts it:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Testkit/TestKitLifecycleSpecs.cs?name=intentional-restart)]

The test adds an item that was never saved, restarts the actor, and checks that the cart matches the store again. That proves the new instance loaded its state from the store instead of keeping the old instance's memory.

Four things to know about `IntentionalRestart`:

1. It goes through the mailbox like any other message, so the actor processes everything sent before it first. Your `Receive` handlers never see it;
2. The supervisor decides what happens. The default supervisor strategy restarts the actor, which is the difference from `Kill`: `Kill` throws an `ActorKilledException`, which the default strategy turns into a stop. A custom decider that stops on unknown exceptions stops the actor instead;
3. The supervisor logs the failure at Error level with the message "Intentional actor restart". Wrap the `Tell` in `EventFilter.Exception<IntentionalActorRestartException>().ExpectOneAsync(...)`, as the sample does, to assert on the log and keep it out of the test output; and
4. Akka.Remote serializes it, so you can restart an actor on another node in a multi-node test.

To check what the actor does during the restart itself, rather than afterward, have its `PreRestart` and `PostRestart` overrides report to a probe and assert on what the probe receives.

## Testing Parent-Child Relationships

A child that reports to `Context.Parent` only works under a real parent, and a parent that creates its own children can't be tested without them. Both are fixable with small changes to how the actors are wired together. These samples use a worker that reports back when a job is done, in two versions:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Testkit/TestingActorSystemsSpecs.cs?name=worker-actors)]

### Pass the Child the Actor It Reports To

The cheapest fix is to stop reaching for `Context.Parent` and take the actor to report to as a constructor argument. In production the parent passes `Self`; in a test you pass a probe:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Testkit/TestingActorSystemsSpecs.cs?name=inject-parent)]

### Make a Probe the Real Parent

When you can't change the child, have a probe spawn it with `ChildActorOfAsync`. The probe becomes the child's actual parent, so `Context.Parent` points at the probe:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Testkit/TestingActorSystemsSpecs.cs?name=probe-as-parent)]

`ChildActorOfAsync` reads the new child's `IActorRef` off the probe's own queue, so call it before anything else sends that probe a message.

### Give the Parent a Child Factory

To test a parent without its real children, pass it a factory that creates them. Production code passes a factory that spawns the real child:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Testkit/TestingActorSystemsSpecs.cs?name=child-factory)]

The test passes a factory that returns a probe instead:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Testkit/TestingActorSystemsSpecs.cs?name=child-factory-test)]

Use the injected reference for new code, because it costs one constructor argument. Use `ChildActorOfAsync` for children you can't change, and the factory when the parent's own logic is what you're testing.

## Synchronous Testing With TestActorRef

Prefer the message-based tests above. `TestActorRef` and `TestFSMRef` reach inside an actor and run it on the calling thread, which ties your tests to the actor's implementation instead of its behavior. Better still, keep business rules in plain methods on your state types and test those with no TestKit at all, so the actor tests only have to cover the messaging.

When you do need to look inside, `ActorOfAsTestActorRef<T>` creates the actor on the `CallingThreadDispatcher` and gives you the actor instance:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Testkit/TestingActorSystemsSpecs.cs?name=test-actor-ref)]

Two things to note:

1. A message sent with `Tell` is processed before `Tell` returns, as long as the actor is idle, so `UnderlyingActor.Count` is already updated on the next line. Supervision and restarts still work for messages sent this way; and
2. `Receive(message)` skips the mailbox and supervision and calls the actor's message handler directly, so an exception lands in your test. `ReceiveAsync` does the same for `ReceiveAsync` handlers. Don't call either while messages sent with `Tell` are still in flight, because the two can run inside the actor at the same time.

The synchronous behavior only holds while every actor involved runs on the `CallingThreadDispatcher`. Timers, `PipeTo`, `await` inside a handler and actors on other dispatchers all complete on other threads, and at that point you're writing an asynchronous test again with the tools above.

### Testing FSM Actors With TestFSMRef

For an actor built on `FSM<TState, TData>`, `ActorOfAsTestFSMRef` adds access to the state machine on top of everything `TestActorRef` does:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Testkit/TestingActorSystemsSpecs.cs?name=test-fsm-ref)]

`StateName` and `StateData` read the current state. `SetState` and `SetStateData` put the actor into a state without replaying the messages that lead there, and `SetTimer`, `CancelTimer` and `IsTimerActive` work on named FSM timers. None of these synchronize with the actor, which is safe on the calling thread but not once a timer fires on the scheduler's thread. See [Finite State Machines](xref:fsm) for the FSM API itself.

### Using the CallingThreadDispatcher Directly

`TestActorRef` picks the `CallingThreadDispatcher` for you. You can put any actor on it with `Props.Create<MyActor>().WithDispatcher(CallingThreadDispatcher.Id)`. It runs the actor's mailbox on whichever thread sent the message. If the actor is already busy, for example because it sent a message to itself, the message goes into its mailbox and the thread that's already running the actor processes it next. The `TestActor` and every `TestProbe` run on this dispatcher too.

## Why Is My Actor Test Flaky?

Most flaky actor tests come down to one of seven mistakes:

1. Timeouts sized for a fast workstation. Raise `akka.test.timefactor` on CI and use `Dilated` for timeouts the TestKit doesn't scale, instead of shrinking or hard-coding waits;
2. Sleeping instead of waiting. `Thread.Sleep(500)` is too long on a fast machine and too short on a slow one. Use `ExpectMsgAsync` when there's a reply and `AwaitAssertAsync` when there isn't;
3. Leftover messages. A message from an earlier step that nobody asserted on is still at the front of the queue. Give each collaborator its own probe, skip noise with `FishForMessageAsync` or `IgnoreMessages`, or assert on it;
4. Assuming an order that isn't guaranteed. Messages from one sender to one receiver arrive in the order they were sent. Messages from two different actors don't have any order relative to each other, so assert on them with `ExpectMsgAllOfAsync`;
5. State shared between tests. Each test gets a fresh `ActorSystem`, but static fields, files and databases don't reset themselves;
6. Blocking assertions. Synchronous `ExpectMsg` and `AwaitAssert` calls hold thread pool threads that the actors under test need, which only hurts when many tests run in parallel. Switch to the async forms, as [Why Use the Async Assertions?](#why-use-the-async-assertions) describes; and
7. Leaked `ActorSystem`s. A `DisposeAsync` override that never calls `base.DisposeAsync()` leaves every test's `ActorSystem` running, and the suite gets slower with each test until unrelated tests time out. See [Fixing CS0114 After Upgrading to v1.5.72](#fixing-cs0114-after-upgrading-to-v1572).

## Further Reading

1. For the guided version, see Bootcamp: ["Testing Actors with Akka.TestKit"](https://petabridge.com/bootcamp/lessons/unit-1/unit-testing-akkadotnet/), then ["Integration Testing with Akka.Hosting.TestKit"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting-testkit/).
2. [Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md)
3. [Akka.Hosting](../hosting/index.md)
4. [Persistence Testing](xref:persistence-testing)
5. [Testing Streams](xref:streams-testing)
6. [Multi-Node Testing](xref:multi-node-testing)
7. [Fault Tolerance](xref:fault-tolerance)
8. [Akka.TestKit Configuration Reference](../configuration/modules/akka.testkit.md)
9. [Akka.NET v1.5 Upgrade Advisories](xref:akkadotnet-v15-upgrade-advisories)
10. The [long-running tasks sample](https://github.com/petabridge/akkadotnet-code-samples/tree/master/src/async/long-running-tasks), which tests a batch-import actor with Akka.Hosting.TestKit and `AwaitConditionAsync`.
11. ["Akka.NET v1.5: No Hocon, No Lighthouse, No Problem"](https://petabridge.com/blog/akkadotnet-1.5-no-hocon-no-lighthouse-no-problem/), on putting your production Akka.Hosting configuration under test.
12. ["Don't Build Your Own Bespoke Company Frameworks on Top of Akka.NET"](https://petabridge.com/blog/akkadotnet-application-management-best-practices/), on keeping business rules in pure functions so actor tests stay small.
13. ["Why We Removed FluentAssertions from Akka.NET"](https://petabridge.com/blog/why-akkadotnet-remove-fluentassertions/), including a mapping from FluentAssertions calls to xUnit assertions.
