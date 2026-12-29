---
uid: tutorial-1
title: Part 1. Top-level Architecture
---

# Part 1: Top Level Architecture

The hardest part of starting an Akka.NET system is the first actor. What should it be? Where does it live? What does it do? Fortunately these questions have established answers.

In this part you'll look at how Akka.NET organizes actors into a tree and what the tree gives you: names, lifecycle management and failure handling. Then you'll map the IoT system onto a tree and start the application on Akka.Hosting.

## The Actor Hierarchy

Every actor has a parent. When an actor creates another actor it becomes that actor's parent, so actors always form a tree.

Akka.NET creates three actors at the top of the tree when the `ActorSystem` starts:

* `/` is the root guardian. It's the ancestor of every actor in the system, and the last one to stop when the system shuts down.
* `/user` is the user guardian, the parent of every top-level actor you create. "User" here means user space - the actors written by people who use Akka.NET. It has nothing to do with the users of your application.
* `/system` is the system guardian. Akka.NET's own internal actors, such as its loggers, live under it.

They're called guardians because they supervise everything below them. An actor that fails hands the failure to its parent, and a failure nobody else handles ends up with a guardian. [Supervision](#supervision) below shows how that works.

![box diagram of the architecture](/images/actor_top_tree.png)

An actor you create directly on the `ActorSystem` with `system.ActorOf()` becomes a child of `/user`. These are top-level actors: they sit at the top of the part of the tree you own, not the whole tree. An actor creates its own children with `Context.ActorOf()`. In the diagram, `system.ActorOf()` creates `/user/someActor`, and `someActor` calls `Context.ActorOf()` to create `/user/someActor/someChild`.

> [!WARNING]
> Inside an actor, `Context.System.ActorOf()` doesn't create a child. It creates another top-level actor under `/user`, which isn't supervised by the actor that created it and doesn't stop when that actor stops. Use `Context.ActorOf()` to create children. The Akka.NET analyzers flag this mistake as [AK1008](xref:AK1008).

## Actor References and Paths

The quickest way to see the tree is to print some `IActorRef`s.

The experiments on this page are small scratch programs that create their own `ActorSystem` with `ActorSystem.Create`. That's fine for experiments and for learning the actor API. The real application uses Akka.Hosting, which you'll set up at the end of this page.

The snippets leave out `using` directives. Besides the ones the project templates import for you, the tutorial needs `Akka.Actor`, `Akka.Hosting`, `Akka.Event` (for `Context.GetLogger()`) and, from Part 3 on, `System.Collections.Immutable`.

Here's an actor that creates a child when it receives `"printit"` and prints the child's reference:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial1/ActorHierarchyExperiments.cs?name=print-refs)]

And a program that creates it as a top-level actor:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial1/ActorHierarchyExperiments.cs?name=print-refs2)]

It prints:

```text
First: [akka://testSystem/user/first-actor#2130035163]
Second: [akka://testSystem/user/first-actor/second-actor#1751355476]
```

An actor reference reads like a URL, and each piece of it is the actor's position in the tree:

* `akka://` is the protocol.
* `testSystem` is the name of the `ActorSystem`. Once you turn on remoting, the address also includes a host name and port, so actors in other processes can reach this one.
* `/user/first-actor` is the top-level actor, a child of the user guardian.
* `/user/first-actor/second-actor` is its child, created with `Context.ActorOf()`.
* `#2130035163` is a unique ID for this incarnation of the actor. If an actor stops and you create a new one at the same path, the new one gets a different ID, so references to the old one don't reach it.

## Actor Lifecycle

Children share their parent's lifecycle. Actors start when they're created and run until they're stopped, and when an actor stops it stops all of its children first, which stop their children, all the way down. That makes cleanup simple: stop a parent and everything below it goes away, along with any resources those actors hold (sockets, file handles and so on).

An actor usually stops itself with `Context.Stop(Self)`, either because it has finished its job or because it received a message asking it to stop. A parent can stop one of its children with `Context.Stop(child)`. Don't stop actors you don't own this way - send them a message instead.

These are the two lifecycle hooks you'll override most often:

* `PreStart()` runs after the actor is created and before it processes its first message.
* `PostStop()` runs after the actor has stopped. It won't process any more messages.

Here's an experiment that uses both:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial1/ActorHierarchyExperiments.cs?name=start-stop)]

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial1/ActorHierarchyExperiments.cs?name=start-stop2)]

The output:

```text
first started
second started
second stopped
first stopped
```

When `first` stops, it stops `second` and waits for it before running its own `PostStop()`. Children always finish stopping before their parent does.

[The actor lifecycle](xref:receive-actor-api#actor-lifecycle) section of the actor API reference lists every hook.

### Stop or PoisonPill?

Both experiments use `GracefulStop`, which sends a stop message to an actor and returns a `Task` that completes once the actor has stopped. The second experiment passes its own `"stop"` message, and the actor calls `Context.Stop(Self)` when it gets it. The first uses the default, `PoisonPill`.

The two built-in ways to stop differ in what happens to messages that are already waiting:

* `Context.Stop()` stops the actor right after its current message. Anything still in its mailbox goes to dead letters.
* `PoisonPill` is an ordinary message, so it waits in the mailbox behind everything sent before it. The actor processes those messages first, then stops. That's why `"printit"` still gets handled in the first experiment.

[Stopping Actors](xref:receive-actor-api#stopping-actors) covers both, plus `Kill`.

## Supervision

Parents and children are also linked by failure. Every actor has a supervisor (its parent), and any actor with children is a supervisor itself. When an actor throws an exception while processing a message, Akka.NET suspends the actor and asks its parent what to do. The parent's supervisor strategy decides whether to resume the child, restart it, stop it, or escalate the failure to its own parent. The default strategy restarts the child for most exceptions.

Here's an experiment that makes a child fail:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial1/ActorHierarchyExperiments.cs?name=supervise)]

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial1/ActorHierarchyExperiments.cs?name=supervise2)]

The output, with the stack trace shortened:

```text
supervised actor created
supervised actor started
supervised actor fails now
supervised actor stopped
supervised actor created
supervised actor started
supervised actor got ping
[ERROR][12/28/2026 20:59:47.843Z][Thread 0006][akka://testSystem/user/supervising-actor/supervised-actor] I failed!
Cause: System.Exception: I failed!
   at Tutorials.Tutorial1.SupervisedActor...
```

The `[ERROR]` line is Akka.NET logging the exception that the supervisor handled. Logging is asynchronous, so that line can show up anywhere in the output.

Here's what happened during the restart:

1. `PreRestart()` ran on the failed instance. By default it stops all of the actor's children and then calls `PostStop()`, which printed "stopped".
2. Akka.NET created a new instance from the same `Props`. The constructor ran again, so every field went back to its initial value.
3. `PostRestart()` ran on the new instance. By default it calls `PreStart()`, which printed "started".
4. The actor carried on with the next message in its mailbox, the `"ping"`.

Your actor class is only one part of an actor. The `IActorRef` points at the infrastructure Akka.NET built around it (the mailbox, the `Props` it was created from, and so on), and a restart only swaps out the instance of your class. In practice, that means:

* The `IActorRef` survives a restart. `SupervisingActor` kept using the same `_child` reference, and the `"ping"` it sent after the failure reached the new instance.
* The message that caused the failure is dropped, not retried. "fails now" appears only once.
* A restart stops the actor's children, because that's what the default `PreRestart()` does. Restarting a parent replaces its whole subtree. Part 3 comes back to this.

`PreStart()` itself can't tell whether it's running for the first time or after a restart. If you need to know, override `PostRestart()`. Most of the time you don't, because the point of a restart is to put the actor back in a known-good starting state.

[Supervision](xref:supervision) explains the strategies in depth, and ["What Happens When Akka.NET Actors Restart"](https://petabridge.com/blog/akkadotnet-actors-restart/) walks through what an actor keeps and loses when it restarts.

## The First Actor

To map the IoT system onto actors, redraw the architecture diagram as a tree:

![actor tree diagram of the architecture](/images/arch_tree_diagram.png)

Each component manages the lifecycle of its sub-components, and no sub-component outlives the component that contains it. That's how the actor hierarchy already behaves. You also want each component to handle failures in its sub-components, which is what supervision does. So "contained in" in the architecture becomes "child of" in the actor tree.

The diagram puts an `IoTSupervisor` above everything else, so the application has a single top-level actor. With Akka.Hosting you don't need that extra layer. The user guardian already supervises every top-level actor, so `DeviceManager` and `DashboardManager` can each be top-level actors in their own right. You register your top-level actors in the `ActorRegistry` through `WithActors`, and the rest of the application looks them up there.

This tutorial builds the device side of the system, so the only top-level actor is `DeviceManager`. For now it just logs when it starts and stops, and Part 3 fills it in:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial1/DeviceManager.cs?name=device-manager-stub)]

> [!NOTE]
> Inside actors, log through the `ILoggingAdapter` you get from `Context.GetLogger()`, not `Console.WriteLine()` or an injected `ILogger<T>`. Every log event then carries the actor's path, and Akka.Hosting can route the events to the host's `ILoggerFactory`. See [Logging with Microsoft.Extensions.Logging](xref:hosting-logging).

## Starting the Application With Akka.Hosting

Top-level actors are created in a `WithActors` callback. Put it in an extension method on `AkkaConfigurationBuilder`, which is to Akka.Hosting what `IServiceCollection` is to dependency injection - the same `AddXyz` pattern you already use for ASP.NET Core services:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial1/IotHost.cs?name=iot-actors)]

The extension method matters once you start writing tests. Your application and your tests call the same method, which puts your production configuration under test coverage, and part 3 does just that.

`WithActors` runs once, after the `ActorSystem` has started and before the host finishes starting. `registry.Register<DeviceManager>(deviceManager)` stores the reference under the key `DeviceManager`. Any service, controller or actor that needs it can then take an `IRequiredActor<DeviceManager>` through dependency injection.

Now build the host:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial1/IotHost.cs?name=iot-app)]

Then run it. Delete the template's `Worker.cs`, which the tutorial doesn't use, and replace everything in `Program.cs` with:

```csharp
await IotHost.BuildHost(args).RunAsync();
```

`ConfigureLoggers(logging => logging.AddLoggerFactory())` sends Akka.NET's log events to the host's logging, so `DeviceManager started` shows up next to the host's own startup messages. `Host.CreateApplicationBuilder` registers the console logger along with the other defaults. A bare `new HostBuilder()` registers no logging providers at all, and your log output disappears.

Press Ctrl+C to stop the application. The host stops, Akka.Hosting runs `CoordinatedShutdown`, `DeviceManager` logs that it stopped, and the process exits. [Akka.Hosting](xref:akka-hosting) explains what `AddAkka` registers, and [Lifecycle and Shutdown](xref:hosting-lifecycle) covers startup order and shutdown in detail.

## What Is Next?

In the next parts you'll grow the application step by step:

1. Build the actor that represents a device.
2. Build the device groups, and turn `DeviceManager` into the component that creates and tracks them.
3. Query every device in a group, and call the actors from a hosted service.
