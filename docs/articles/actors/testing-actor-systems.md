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

Every assertion on this page has an async and a synchronous form, such as `ExpectMsgAsync` and `ExpectMsg`. Use the async ones: the synchronous versions block a thread while they wait on the async implementation.

## Configuring the Test ActorSystem

Pass a `Config` to the base constructor to change settings for one test class:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Testkit/TestingActorSystemsSpecs.cs?name=custom-config)]

The TestKit layers your config over its own reference config, so you only set the keys you're changing. These are the defaults you'll touch most:

| Setting | Default | What it controls |
|---|---|---|
| `akka.test.single-expect-default` | `3s` | How long `ExpectMsgAsync`, `FishForMessageAsync`, `AwaitAssertAsync` and the other assertions wait when you don't pass a timeout and aren't inside `WithinAsync` |
| `akka.test.expect-no-message-default` | `3s` | How long `ExpectNoMsgAsync()` waits when you don't pass a duration |
| `akka.test.timefactor` | `1.0` | Multiplier applied to TestKit timeouts, for slow build servers |
| `akka.test.default-timeout` | `5s` | Timeout for `TestLatch`, `TestBarrier` and `TestActorRef`'s internal lookups |
| `akka.loggers` | `["Akka.TestKit.TestEventListener, Akka.TestKit"]` | The logger that feeds `EventFilter` |

The full list is in the [Akka.TestKit configuration reference](../configuration/modules/akka.testkit.md). With Akka.Hosting.TestKit, override the `Config` property for HOCON-only settings like these.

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

Most flaky actor tests come down to one of five mistakes:

1. Timeouts sized for a fast workstation. Raise `akka.test.timefactor` on CI and use `Dilated` for timeouts the TestKit doesn't scale, instead of shrinking or hard-coding waits;
2. Sleeping instead of waiting. `Thread.Sleep(500)` is too long on a fast machine and too short on a slow one. Use `ExpectMsgAsync` when there's a reply and `AwaitAssertAsync` when there isn't;
3. Leftover messages. A message from an earlier step that nobody asserted on is still at the front of the queue. Give each collaborator its own probe, skip noise with `FishForMessageAsync` or `IgnoreMessages`, or assert on it;
4. Assuming an order that isn't guaranteed. Messages from one sender to one receiver arrive in the order they were sent. Messages from two different actors don't have any order relative to each other, so assert on them with `ExpectMsgAllOfAsync`; and
5. State shared between tests. Each test gets a fresh `ActorSystem`, but static fields, files and databases don't reset themselves.

## Further Reading

1. For the guided version, see Bootcamp: ["Testing Actors with Akka.TestKit"](https://petabridge.com/bootcamp/lessons/unit-1/unit-testing-akkadotnet/), then ["Integration Testing with Akka.Hosting.TestKit"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting-testkit/).
2. [Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md)
3. [Akka.Hosting](../hosting/index.md)
4. [Persistence Testing](xref:persistence-testing)
5. [Testing Streams](xref:streams-testing)
6. [Multi-Node Testing](xref:multi-node-testing)
7. [Fault Tolerance](xref:fault-tolerance)
8. [Akka.TestKit Configuration Reference](../configuration/modules/akka.testkit.md)
9. The [long-running tasks sample](https://github.com/petabridge/akkadotnet-code-samples/tree/master/src/async/long-running-tasks), which tests a batch-import actor with Akka.Hosting.TestKit and `AwaitConditionAsync`.
10. ["Akka.NET v1.5: No Hocon, No Lighthouse, No Problem"](https://petabridge.com/blog/akkadotnet-1.5-no-hocon-no-lighthouse-no-problem/), on putting your production Akka.Hosting configuration under test.
11. ["Don't Build Your Own Bespoke Company Frameworks on Top of Akka.NET"](https://petabridge.com/blog/akkadotnet-application-management-best-practices/), on keeping business rules in pure functions so actor tests stay small.
12. ["Why We Removed FluentAssertions from Akka.NET"](https://petabridge.com/blog/why-akkadotnet-remove-fluentassertions/), including a mapping from FluentAssertions calls to xUnit assertions.
