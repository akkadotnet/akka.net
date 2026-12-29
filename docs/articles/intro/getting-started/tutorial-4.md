---
uid: tutorial-4
title: Part 4. Querying a Group of Devices
---

# Part 4: Querying a Group of Devices

The conversations so far needed little or no state beyond the actors' own data. A device returned a reading or updated one field. The group and manager added and removed dictionary entries.

In this part you'll build something more involved: a query that collects the temperature from every running device in a group. Start by deciding how the query should behave.

The set of devices is dynamic, and any device actor can stop at any moment. The query has to ask every device actor for its current temperature, but while it's running:

* A device actor might stop without replying.
* A new device actor might start, and the query never asked it.

There are several reasonable ways to handle this. What matters is that you pick one. This tutorial picks two guarantees:

* When a query arrives, the group takes a snapshot of its current device actors and asks only those. Device actors that start after the query arrived are ignored.
* If a device actor stops before replying, the query reports that the device isn't available.

Some devices might also take a long time to answer. They could be stuck in an accidental infinite loop, or they could have failed and dropped the request. So the query gets a deadline:

* The query is complete when every device has replied or stopped, or when the deadline passes, whichever comes first.

That gives four states a device can be in, as far as the query is concerned:

* It replied with a temperature: `Temperature`.
* It replied, but has no reading yet: `TemperatureNotAvailable`.
* It stopped before replying: `DeviceNotAvailable`.
* It didn't reply before the deadline: `DeviceTimedOut`.

Here's the query protocol:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial4/DeviceGroup.cs?name=query-protocol)]

`RequestAllTemperatures` carries a `GroupId` so `DeviceManager` can route it to the right group, as you'll see at the end of this part. The reply uses an immutable dictionary, for the reasons covered in part 2.

## Implementing the Query

You could put the query logic in the group actor itself, but it gets messy fast. Each query needs a snapshot of the devices and a timer for its deadline, and a second query can arrive while the first is still running. The group would have to keep all of that state separately for each query, and work out which queries to update whenever a device stops.

There's a simpler approach: create a new actor for each query. It does all the work for that one query and then stops. So far your actors have represented things in the domain, like devices and groups. This one represents a process, a piece of work with a well-defined beginning and end. The group stays simple, and you can test the query on its own. Bootcamp's ["Writing Sagas with Actors, Message Stashing, and IWithTimers"](https://petabridge.com/bootcamp/lessons/unit-1/akkadotnet-sagas/) builds a larger actor in the same style.

The query actor needs four things from the group:

* The snapshot of device actors to ask, with their device IDs.
* The request ID of the query, to put in the final reply.
* The `IActorRef` of the actor that sent the query, which gets the final reply.
* A timeout. Taking it as a parameter keeps the tests fast.

### Enforcing the Deadline With Timers

To enforce the deadline, the query sends itself a message in the future. An actor that implements `IWithTimers` gets a `Timers` property, and `Timers.StartSingleTimer(key, message, delay)` delivers `message` to the actor once `delay` has passed. The query uses a private `CollectionTimeout` message for this. Starting another timer with the same key replaces the first one.

Timers belong to the actor. When the actor stops or restarts, its timers are canceled automatically, so a query that finishes early leaves nothing behind. Calling `ScheduleTellOnce` or `ScheduleTellRepeatedly` inside an actor triggers [AK1004](xref:AK1004), which recommends `IWithTimers` instead.

This is an absolute deadline. It fires a fixed time after the query starts, no matter how many replies arrive in the meantime. `Context.SetReceiveTimeout()`, which part 3 suggested for idle devices, works the other way: it fires after a period with no messages, and every message restarts the clock, so a query whose devices reply slowly but steadily would never time out.

When the query starts, it sends `ReadTemperature` to each device actor and watches each one. If a device stops before replying, the query gets a `Terminated` message right away instead of waiting for the deadline.

Here's the outline of the query actor:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial4/DeviceGroupQueryInProgress.cs?name=query-outline)]

The query sends each device the query's own request ID. A query actor exists for exactly one request, so its request ID already identifies the conversation, and the device echoes it back. If a device reply ever shows up in a log or in dead letters, you can tell which query it belonged to.

### Tracking Replies With Become

Apart from the timer, the query has one piece of changing state: which devices have answered and what they said. You could keep that in mutable fields. Akka.NET gives you another option: change the actor's behavior.

A `ReceiveActor` registers its handlers with `Receive<T>()`. Calling `Become(method)` throws away the current handlers and runs `method` to register new ones. If that method takes parameters, the handlers it registers can use them, so each call to `Become` can install the same handlers with new state.

The query's behavior is a method called `WaitingForReplies`. It takes the replies collected so far and the set of device actors it's still waiting on, and handles three messages:

* A `RespondTemperature` from a device.
* A `Terminated` for a device actor that stopped. The query treats it as a reply of `DeviceNotAvailable`.
* The `CollectionTimeout`. Every device that hasn't replied yet is marked `DeviceTimedOut`, the query sends the results to the requester, and it stops.

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial4/DeviceGroupQuery.cs?name=query-state)]

The first two cases share a method, `ReceivedResponse`. It records the reply and removes the device from the set it's waiting on. If that was the last device, it sends the results to the requester and stops. Otherwise it calls `Become` with the updated collections and waits for more.

A device could reply and then stop before the query finishes. Its `Terminated` must not overwrite the reply that already arrived. `Context.Unwatch(deviceActor)` prevents that: once you stop watching an actor, you won't get its `Terminated`, even one that's already in the mailbox. Calling it more than once is harmless.

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial4/DeviceGroupQuery.cs?name=query-collect-reply)]

What does `Become` buy you over two mutable fields? In an actor this small, not much. It pays off when an actor has several states, each with its own data. Fields are visible in every state, so it's hard to tell which ones matter when. With `Become`, each state's data lives in that state's parameters, and all of that complexity stays inside the actor - whoever sent the query never sees it. Because the collections are immutable, each call to `Become` hands the new behavior its own values, and no earlier state can change them. Rewriting the query with mutable fields is still a good exercise. ["Akka.NET Actors' Hidden Super Power: Behavior Switching"](https://petabridge.com/blog/akka-actor-behavior-switching/) goes further.

Here's the finished query actor:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial4/DeviceGroupQuery.cs?name=query-full)]

## Testing the Query

The query takes its device actors as a parameter, so the tests can pass in `TestProbe`s and make them behave like working, empty, stopped or silent devices. These are isolated actor tests, so they use the plain TestKit.

The first test covers two devices that both report a temperature:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial4/DeviceGroupQuerySpec.cs?name=query-test-normal)]

Sometimes a device has no reading yet:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial4/DeviceGroupQuerySpec.cs?name=query-test-no-reading)]

Sometimes a device stops before it answers. Stopping a `TestProbe` with a `PoisonPill` stands in for a device actor that stops:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial4/DeviceGroupQuerySpec.cs?name=query-test-stopped)]

A device that answers and then stops should keep its reading, not turn into `DeviceNotAvailable`. In this test `device1` answers and stops while the query is still waiting on `device2`, so the query receives `device1`'s `Terminated` before it finishes. Without the `Unwatch` call, this test fails:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial4/DeviceGroupQuerySpec.cs?name=query-test-stopped-later)]

The last case is a device that never answers. A one-second timeout keeps the test fast:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial4/DeviceGroupQuerySpec.cs?name=query-test-timeout)]

## Adding the Query Capability to the Group

The query actor does the hard work, so adding the query to the group is short. The group creates a query actor with the right parameters and moves on:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial4/DeviceGroup.cs?name=query-added)]

When the group has no devices, it answers right away, since there's nothing to query. Otherwise, two parts of the handler need explaining. The first is the snapshot:

> [!WARNING]
> Never hand an actor's mutable state to another actor. The group builds the query's `Props` while it processes the request, but the query reads the device list later, on its own thread, while the group keeps adding and removing devices. Passing the group's own dictionary would be a data race, and it would break the snapshot guarantee too, because the query would see devices added after it started and could lose track of devices it's still waiting on. `ToImmutableDictionary()` gives the query its own copy that nothing else can change.

The second is the requester:

> [!NOTE]
> `Sender` is only valid while an actor processes the current message. The query actor runs later, and inside it `Sender` refers to whoever sent the query its current message, usually a device. So the group reads `Sender` now and passes it to the query's constructor as the requester. Reading `Sender` too late is a common mistake, and the analyzers catch a related form of it: reading `Sender` inside an async callback ([AK1005](xref:AK1005)).

Keeping the query's temporary state in its own actor keeps the group simple. The group delegates the work to a child and doesn't have to track anything that isn't part of its own job. Any number of queries can run at the same time, each in its own actor. Reading a device actor is fast here, but if each read had to reach a remote sensor over the network, running queries in parallel would make a big difference to throughput.

`DeviceManager` routes queries to the right group, using the request's `GroupId`. A group that doesn't exist has no devices, so the manager answers for it with an empty result:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial4/DeviceManager.cs?name=device-manager-query)]

Because the manager forwards the request, the group sees the original asker as `Sender`, and the query actor replies straight to it.

A final test checks that the pieces work together, this time through a real group:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial4/DeviceGroupSpec.cs?name=group-query-integration-test)]

## Calling the Actors From .NET Code

The last step is the one every real application needs: reaching the actors from ordinary .NET code. This `BackgroundService` asks the `DeviceManager` for a group's temperatures every ten seconds and logs the result:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial4/IotHost.cs?name=temperature-report-service)]

The service gets the `DeviceManager` through `IRequiredActor<DeviceManager>`, the key you registered in `AddIotActors()`. `IRequiredActor<T>` gives you the `IActorRef` in two ways:

* `ActorRef` reads the registry immediately, and throws if the actor isn't registered yet. Use it in code that runs after startup, such as an HTTP request handler.
* `GetAsync()` waits for the registration. It returns at once if the actor is already registered, and it keeps working if someone reorders the registrations or turns on `ServicesStartConcurrently`. The service passes its stopping token so it can't wait forever.

The service uses `Ask`, because it isn't an actor and needs the reply. The `Ask` timeout is longer than the group's 3-second query deadline. The query always replies once its deadline passes, so an `AskTimeoutException` means something bigger went wrong, and the service logs it and tries again on the next round. Each request also gets its own request ID.

Register the service with the host:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial4/IotHost.cs?name=iot-app)]

Run the application, and the service logs a report every ten seconds:

```text
info: TemperatureReportService[0]
      Temperatures for group home: []
```

The list is empty because nothing registers devices yet. That's the job of the networking layer this tutorial leaves out. The hosted test below plays that role: it registers two devices through the `DeviceManager` it gets from the `ActorRegistry`, records a reading, and makes the same `Ask` call the service makes. It replaces the `DeviceManagerSpec` from part 3:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial4/DeviceManagerSpec.cs?name=hosted-query-test)]

## What Is Next?

You've built a complete, tested component on Akka.Hosting: an actor hierarchy that registers devices, tracks their readings and answers queries across a whole group, plus a .NET service that calls into it. From here:

* [Akka.Hosting](xref:akka-hosting) covers configuration, dependency injection, logging and the rest of the hosting integration, including how to add remoting, clustering and persistence.
* [Testing with Akka.Hosting.TestKit](xref:akka-hosting-testkit) and [Testing Actor Systems](xref:testing-actor-systems) go deeper on testing.
* [When Should You Use Akka.NET?](xref:when-to-use-akka) helps you decide where actors fit in your own systems.
* [Akka.NET Bootcamp](https://petabridge.com/bootcamp/) is a free, guided course that builds a larger application with the same tools.
