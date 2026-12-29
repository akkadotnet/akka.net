---
uid: tutorial-3
title: Part 3. Device Groups and Manager
---

# Part 3: Device Groups and Manager

In this part you'll fit the device actors into a component that manages them. When a new device comes online, no actor represents it yet. The device manager has to create a device actor in the right group, or hand back the one that already exists.

The tutorial has no networking layer, so you'll build the API that such a layer would call. In a finished system, connecting a device would look like this:

1. The device connects to the system over some protocol.
2. The component that manages network connections accepts the connection.
3. That component learns the device's ID and the ID of the group it belongs to.
4. It asks the device manager to create a group actor and a device actor for those IDs, or to find the existing ones.
5. The device actor acknowledges the request, and the acknowledgment carries the device actor's `IActorRef`.
6. From then on, the networking component talks to the device actor directly, without going through the manager.

This part covers steps 4 and 5. The device manager component is a tree of actors with three levels:

![device manager tree](/images/device_manager_tree.png)

* `DeviceManager` is the top level and the component's entry point. It looks up or creates group and device actors.
* `DeviceGroup` actors supervise the devices in one group. Part 4 also has them query every device in the group.
* `Device` actors handle everything to do with one physical device, such as storing its readings.

## Choosing the Granularity of Actors

How big should each actor be? It's one of the main design decisions in any actor system. A single actor could keep every group and device in dictionaries. Or groups could be actors that keep their devices' state themselves.

This tutorial uses three levels, for these reasons:

* Groups as separate actors:
  * A bug in one group only affects that group. If one actor held every group's state, a restart would wipe all of it, including the groups that were working fine.
  * Querying all of a group's devices is simpler when the group only holds its own state.
  * Different groups can be queried in parallel, because each group is its own actor.
* Devices as separate actors:
  * A failure in one device actor doesn't affect the other devices.
  * Network connections for different devices can talk to their device actors in parallel, with no single actor in the way.

There's no single right answer, but these guidelines help:

* Start with larger actors. More fine-grained actors than you need cause more problems than they solve.
* Split an actor when doing so lets more work run in parallel.
* Split an actor when it has complex conversations with other actors and needs many states to handle them. Part 4 has a good example.
* Split an actor when it holds too much state to keep in one place.
* Split an actor when it has several unrelated responsibilities that can fail and recover independently.

## The Child-Per-Entity Pattern

`DeviceGroup` and `DeviceManager` both use the child-per-entity pattern. Instead of writing one actor that juggles state for any number of entities, you write an actor that handles exactly one entity and run as many of them as you need. The parent creates a child for each entity ID when the first message for that ID arrives, names the child after the entity, routes later messages for the ID to the same child, and forgets the child when it stops.

Here the entities are devices and groups. The same pattern works for customers, orders, shopping carts or anything else with an ID, and it's what Akka.Cluster.Sharding does across a whole cluster. ["Meet the Top Akka.NET Design Patterns"](https://petabridge.com/blog/top-akkadotnet-design-patterns/) covers it alongside other patterns you'll use often.

> [!WARNING]
> Under the default `PreRestart()`, a restart stops every child. A `DeviceGroup` that restarts loses all of its devices and their readings, and a `DeviceManager` that restarts takes every group and device with it. Handle expected exceptions inside the message handler so the parent never restarts, and keep state that has to survive in [persistence](xref:persistence-architecture).

## The Registration Protocol

First, design the protocol for registering a device and creating the actor responsible for it. `DeviceManager` provides this protocol, because it's the only actor that exists up front: groups and devices are created on demand. Registering a device takes these steps:

1. `DeviceManager` receives a request to track a device in a given group.
2. If the manager already has an actor for that group, it forwards the request to it. Otherwise it creates the group actor first, then forwards the request.
3. The `DeviceGroup` receives the request to track the device.
4. If the group already has an actor for that device, it forwards the request to it. Otherwise it creates the device actor first, then forwards the request.
5. The device actor acknowledges the request to the original sender. The acknowledgment carries the device actor's `IActorRef`, so the sender can message it directly from then on.

The protocol needs two messages, the request and its acknowledgment:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial3/DeviceManager.cs?name=device-manager-msgs)]

`DeviceRegistered` carries the device actor's reference explicitly. An actor that sends the request could read it from `Sender` when the reply arrives, but a caller using `Ask` only gets the message back, so the reference has to be in the message.

These messages have no request ID. Registration usually happens once per device, from the component that connects the system to the network, so there's little use for one. Adding it anyway is a good exercise.

## Add Registration Support to the Device Actor

Build the protocol from the bottom up. A top-down approach works too, but bottom-up lets you test each new piece right away, without mocking the layers that don't exist yet.

The `Device` actor's part in registration is simple: reply to the request with a `DeviceRegistered` that contains `Self`. Assume for now that the layers above preserve the original sender of the request. The next section shows how.

The device also guards against requests with the wrong group or device ID:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial3/Device.cs?name=device-with-register)]

Two new tests cover the happy path and the mismatched IDs:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial3/DeviceSpec.cs?name=device-registration-tests)]

> [!NOTE]
> `ExpectNoMsgAsync()` waits for the time you give it and fails if any message arrives in that window. Every call adds its full wait to the test's run time, so keep these timeouts short, but long enough that a slow message would still be caught.

## Device Group

Next, implement registration at the group level. A group has more to do: it forwards the request to an existing device actor or creates a new one. To find device actors by ID, it keeps a `Dictionary<string, IActorRef>`.

The device has to reply to the original sender, not to the group. That's what `Forward` is for. `Forward` passes the message on and keeps the original sender, while `Tell` from inside an actor always makes the current actor the sender. Like the device, the group ignores requests for other groups:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial3/DeviceGroupInProgress.cs?name=device-group-register)]

As with the device, test the new code. The test checks that two device IDs get two different actors, and records a temperature on each to make sure they respond:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial3/DeviceGroupSpec.cs?name=device-group-test-registration)]

A request for a device that already has an actor should get that existing actor, not a new one:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial3/DeviceGroupSpec.cs?name=device-group-test3)]

### Removing Stopped Devices

Devices come and go, so the group needs a way to remove stopped device actors from its dictionary. Assume that removing a device means stopping its actor. The group needs to find out when that happens, and supervision won't help, because it handles failures, not normal stops.

That's the job of Akka.NET's DeathWatch. An actor can watch any other actor it has an `IActorRef` for, not just its children, and it gets a message when the watched actor stops. With `Context.Watch(actor)` that message is `Terminated`. If the watcher doesn't handle `Terminated`, it fails with a `DeathPactException`, which suits an actor that can't do its job once its collaborator is gone. A group should keep working when one device stops, so it handles the message.

`Terminated` only carries the stopped actor's `IActorRef`, so to find the device ID you'd need a second dictionary from `IActorRef` back to device ID. `Context.WatchWith(actor, message)` avoids that. It delivers a message of your choosing in place of `Terminated`, so the group watches each device with a `DeviceTerminated` message that already contains the device ID:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial3/DeviceGroupInProgress.cs?name=device-group-remove)]

`DeviceTerminated` is a private nested type, because nobody outside the group should ever send it.

You could also drop the dictionary entirely: look children up by name with `Context.Child($"device-{id}")` and check the result with `IsNobody()`. This tutorial keeps the dictionary because the group also needs a list of its device IDs, and in part 4 the group gets children that aren't devices.

### Listing the Devices

There's no way yet to see which devices the group is tracking, so the removal can't be tested. Add a `RequestDeviceList` query that replies with the IDs of the active devices:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial3/DeviceGroup.cs?name=device-group-full)]

The reply holds an immutable copy of the IDs. If the group sent its live `Keys` collection, the receiver would be reading a dictionary that the group keeps changing.

To test removal, the test needs two more things:

* A way to stop a device actor from outside. Any actor stops when it receives the built-in `PoisonPill` message.
* A way to know when the device actor has stopped. A `TestProbe` can use DeathWatch too: `probe.Watch(actor)` watches an actor, and `ExpectTerminatedAsync(actor)` waits for it to stop.

The first test checks that the list contains the right IDs. The second checks that an ID disappears after its device actor stops:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial3/DeviceGroupSpec.cs?name=device-group-list-terminate-test)]

> [!TIP]
> In a system with many devices, actors for devices that have gone quiet still take up memory. A device actor can stop itself after a period of inactivity, which is called passivation. Call `Context.SetReceiveTimeout(TimeSpan.FromMinutes(30))` in the device's constructor, and stop when the `ReceiveTimeout` message arrives. The group's `DeviceTerminated` handler removes it, and the next `RequestTrackDevice` for that ID creates a fresh actor.

## Device Manager

The last piece is the component's entry point. `DeviceManager` works much like `DeviceGroup`, except that it creates group actors instead of device actors:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial3/DeviceManager.cs?name=device-manager-full)]

## Registering the DeviceManager

In part 1 you registered a stub `DeviceManager`. The extension method stays the same, and now it creates the real one:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial3/IotHost.cs?name=register-device-manager)]

Your `Program.cs` doesn't change. It still calls `AddIotActors()`, and every part of the application that needs the manager asks for `IRequiredActor<DeviceManager>`.

## Testing Through the Host

The tests so far create actors directly with `Sys.ActorOf`, because they test one actor in isolation. `DeviceManager` is different: your application gets it from the host, so test it the same way. `Akka.Hosting.TestKit` builds a real `IHost` for each test, with real dependency injection and no mocks, and runs your `AddIotActors()` extension method inside it:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial3/DeviceManagerSpec.cs?name=device-manager-hosted-test)]

Here's how it works:

* `ConfigureAkka` receives the same `AkkaConfigurationBuilder` your `Program.cs` configures, and calls the same extension method. If someone breaks the manager's registration, this test fails. That's what putting your production configuration under test coverage looks like.
* The host starts your actors in the background, so you don't create them in the test body. The TestKit waits for every `WithActors` callback to finish before the test body runs, and `await ActorRegistry.GetAsync<DeviceManager>()` gets the actor from the registry, the same way the rest of the application would.
* Passing `nameof(DeviceManagerSpec)` to the base constructor names the `ActorSystem`, which is why the test can check the device actor's full path: `/user/device-manager/group-home/device-thermostat`, the same tree you designed above.

The TestKit also registers a forwarder to its `TestActor` in the `ActorRegistry`, under the `TestProbe` key. When the actor under test depends on another registered actor, you can register the `TestActor` in that actor's place and assert on the messages it receives. [Testing with Akka.Hosting.TestKit](xref:akka-hosting-testkit) covers that and more.

## What Is Next?

You now have a hierarchical component that registers and tracks devices and records their readings. Along the way you've used these conversation patterns:

* Request-respond, for temperature readings.
* Delegate-respond, for device registration: the manager and group forward the request, and the device replies to the original sender.
* Create-watch-terminate, for creating group and device actors as children and removing them when they stop.

In the next part you'll add group queries, which introduce a new pattern: scatter-gather. You'll build the feature that lets a user read the status of every device in a group.
