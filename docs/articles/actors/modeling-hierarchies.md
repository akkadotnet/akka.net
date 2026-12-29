---
uid: modeling-hierarchies
title: Modeling Actor Hierarchies and Child-per-Entity
---

# Modeling Actor Hierarchies and Child-per-Entity

Most business domains already have a tree in them. A fleet owns devices, and an order owns line items. Akka.NET lets you model that containment directly: whatever owns other things becomes a parent actor, and each thing it owns becomes a child. This page covers how to design that tree and how to build its most common form, one child actor per entity, looked up by ID.

If you haven't created child actors before, read [Child Actors](xref:receive-actor-api#child-actors) in the Actor API first.

## Turning a Domain Into a Tree

Don't start with individual actors. Start with the major areas of responsibility in your application, and give each one a top-level actor, created with `ActorOf` on the `ActorSystem`. That actor is the area's public interface: the rest of the application sends messages to it and never needs to know what sits underneath, so you can rework the internals without breaking any callers.

Under each top-level actor, add a child for each thing it owns and manages. A device-tracking application might end up like this:

```text
/user
  /devices                    one parent for every device
    /device-sensor%2F1        one child per device ID
    /device-sensor%2F2
  /alerts
    /rule-high-temperature
```

A few rules of thumb for drawing the tree:

* A parent only knows how its own children are organized. If `alerts` needs a device, it asks `devices`, never `devices/device-sensor%2F1`. That's what lets you reorganize one part of the tree without breaking another;
* Push risky work out to the leaves. Network calls, file access and parsing untrusted input are where exceptions come from, and a leaf actor (one with no children) is the cheapest thing to restart, because nothing else goes down with it; and
* Don't try to design the whole tree before writing any code. Start with the top level and one layer below it, and add depth when a real need shows up.

## The Rules of Children

A parent and its children are bound by three rules, and those rules decide whether an actor should be a child at all.

A child can't move. Its parent is part of its path for its entire life. If an entity needs to change owners, you have to stop it and create a new one under the new parent. That usually means the entity is in the wrong place in the tree.

A child shares its parent's lifecycle. Only a running parent can create children. When a parent stops, it stops all of its children first, recursively, before it finishes stopping itself. When a parent restarts, by default it stops its children too (see [the pitfalls](#a-parent-restart-stops-every-child) below).

Supervision follows the tree. When a child throws, its parent's supervisor strategy decides whether to resume, restart, stop or escalate. [Supervision](xref:supervision) covers the options.

So the parent should be the actor that ought to decide what happens when the child fails, and one that outlives it. If neither is true, the two actors are probably peers that should just talk through messages.

## The Child-per-Entity Pattern

Child-per-entity is the most common way to apply all of this. One parent actor stands for a kind of entity, such as devices, and every entity it has seen gets its own child actor, named after the entity's ID. The parent finds or creates the right child for each message and passes the message along.

Every entity's state lives in exactly one actor, so there are no locks and no shared cache. You write an actor that manages one device, and the parent runs as many of them as there are devices, each working through its own messages without blocking the others.

### Messages Carry the Entity ID

Give every message for an entity a common interface that exposes its ID. The parent can then route all of them with one handler, including message types you add later:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/Patterns/ChildPerEntitySamples.cs?name=entity-messages)]

### The Parent: Find or Create, Then Forward

The parent sends every `IWithDeviceId` message to the right child, creating the child first if it has to:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/Patterns/ChildPerEntitySamples.cs?name=entity-parent)]

The core of the pattern is `GetOrCreateDevice`:

* `Context.Child(name)` returns the child with that name, or `ActorRefs.Nobody` if there isn't one. `IsNobody()` checks for both `Nobody` and `null`;
* If no child exists, `Context.ActorOf` creates one with that name. There's no race between the lookup and the creation, because the parent processes one message at a time;
* Actor names allow only a limited set of characters, so escape IDs that come from outside before you use them as names. `Uri.EscapeDataString` produces names Akka.NET accepts, such as `device-sensor%2F1`; and
* `Forward` passes the message on with the original sender, so the child replies directly to the caller and the parent doesn't have to relay anything.

The rest of the parent deals with passivation and health checks, covered below.

### The Entity Actor

The child holds the entity's state and handles its messages:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/Patterns/ChildPerEntitySamples.cs?name=entity-actor)]

### Passivating Idle Children

Entities nobody is using still take up memory. Passivation means stopping an idle child and creating it again the next time a message arrives for it. Anything the child needs to keep has to live somewhere durable, such as a database or [Akka.Persistence](xref:persistent-actors), and get loaded again when the child starts.

The child detects that it's idle with `Context.SetReceiveTimeout`: once the given time passes without a message, it receives a `ReceiveTimeout`. It could call `Context.Stop(Self)` at that point, but that loses messages:

* The messages already queued in the child's own mailbox never get processed. The stop is a system message, so it jumps ahead of them;
* Until the parent processes the child's termination, `Context.Child(name)` still returns the stopped child, so anything the parent forwards in that window goes to dead letters; and
* The name stays reserved during that window, so creating a replacement with `ActorOf` throws `InvalidActorNameException`.

So the device asks its parent to stop it instead, and the parent does the work:

1. It sends the child a `PoisonPill`. That's an ordinary message, so it queues behind everything already in the child's mailbox, and the child handles those first;
2. It buffers new messages for that device instead of forwarding them; and
3. When the child's termination arrives, it creates a new child if anything was buffered and delivers the buffered messages in order.

[Akka.Cluster.Sharding](xref:cluster-sharding#passivation) does the same handoff when an entity sends its parent a [`Passivate`](xref:Akka.Cluster.Sharding.Passivate) message.

Every message the child processes resets its receive timeout. That's a problem for traffic that isn't real use, such as health checks: a monitor that pings every device every 10 seconds keeps all of them in memory forever. Mark those messages with `INotInfluenceReceiveTimeout`, like `PingDevice` above, and they no longer reset the timer. The parent also answers a `PingDevice` itself when the device isn't running, so a health check doesn't bring a passivated device back.

### Watching Children

The parent needs to know when a child has stopped, so it can release the buffer and recreate the child if needed. `Context.Watch(child)` delivers a `Terminated` message. `Context.WatchWith(child, message)` delivers your own message instead, which saves you from mapping the dead `IActorRef` back to an entity ID. The parent above watches every child with a `DeviceStopped` message that carries the ID.

If you use plain `Watch`, handle `Terminated`. An unhandled `Terminated` throws `DeathPactException`, and the default supervisor strategy stops the parent, and every child with it.

### Starting the Parent With Akka.Hosting

The parent is an ordinary top-level actor. Register it with `WithActors` so the rest of the application can get it from the `ActorRegistry`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/Patterns/ChildPerEntitySamples.cs?name=entity-hosting)]

The tests in [ChildPerEntitySamples.cs](https://github.com/akkadotnet/akka.net/blob/v1.5/src/core/Akka.Docs.Tests/Actors/Patterns/ChildPerEntitySamples.cs) check that the parent reuses one child per ID, and that an idle child stops and comes back with fresh state.

## Pitfalls

### Unbounded Children

Each child is cheap, but outside input decides how many you create. A parent that creates a child for every ID it sees can be made to create millions, by a bug upstream or on purpose. Protect it:

* Passivate idle children, as shown above;
* Validate IDs before creating a child. For a query about an entity that doesn't exist, reply with "not found" rather than creating an empty child to answer it; and
* If the working set is bigger than one process can hold, that's the signal to move to [Cluster Sharding](#when-to-move-to-cluster-sharding).

### A Parent Restart Stops Every Child

If the parent throws and its supervisor restarts it, the default `PreRestart` stops all of its children. Every entity's in-memory state is gone, and so is anything the parent was buffering.

The best defense is a parent that doesn't fail in the first place. Keep its job down to routing and lifecycle management, and leave risky work to the children. If the parent does have to survive restarts with its children intact, override `PreRestart` and `PostRestart` as shown in [Keeping Children Across Restarts](xref:receive-actor-api#keeping-children-across-restarts). The parent's own fields are still reset by the restart, because its constructor runs again.

### `Context.System.ActorOf` Inside an Actor

Inside an actor, `Context.ActorOf` creates a child. `Context.System.ActorOf` creates a new top-level actor under `/user` instead. That actor isn't supervised by your actor, doesn't stop when your actor stops, and leaks if nothing else stops it. Analyzer rule [AK1008](xref:AK1008) warns when you call `ActorSystem.ActorOf` inside an actor.

## When to Move to Cluster Sharding

A child-per-entity parent keeps every entity in one process, and every message for every entity goes through the parent's mailbox. That works well up to a point. Move to [Akka.Cluster.Sharding](xref:cluster-sharding) when:

* The entities, or the load they generate, no longer fit on one machine;
* Entities need to move to another node when the one hosting them shuts down or fails; or
* The parent's mailbox becomes the bottleneck.

The programming model barely changes. Sharding is child-per-entity spread across a cluster: a message extractor replaces the parent's ID-to-name mapping, a shard plays the parent, and passivation is built in. By default Sharding passivates any entity that's been idle for 120 seconds (`passivate-idle-entity-after`), so you can often delete the receive timeout and passivation code entirely. That automatic passivation is off when [remember-entities](xref:cluster-sharding#remembering-entities) is enabled. If you passivate entities yourself, the entity sends its parent `new Passivate(PoisonPill.Instance)`, from the `Akka.Cluster.Sharding` namespace, instead of a message of your own. [Cluster Sharding and Singletons With Akka.Hosting](xref:hosting-cluster-sharding) shows the setup.

## Further Reading

1. For the guided version, see Bootcamp: ["Actor Hierarchies and Domain Modeling"](https://petabridge.com/bootcamp/lessons/unit-1/actor-hierarchies/) and ["Working with Child Actors"](https://petabridge.com/bootcamp/lessons/unit-1/child-actors/)
2. [Actor Systems](xref:actor-systems) and [Supervision](xref:supervision)
3. [Actor API](xref:receive-actor-api)
4. [Scheduling Future and Recurring Messages](xref:schedulers), which covers `ReceiveTimeout` in detail
5. [Coordinating Work with Saga Actors](xref:actor-sagas), for short-lived children that exist for one request
6. ["Meet the Top Akka.NET Design Patterns"](https://petabridge.com/blog/top-akkadotnet-design-patterns/)
7. ["Designing Akka.NET Applications from Scratch Part 2: Hierarchies and SOLID Principles"](https://petabridge.com/blog/akkadotnet-application-design-part2/)
