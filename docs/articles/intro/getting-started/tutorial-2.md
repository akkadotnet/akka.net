---
uid: tutorial-2
title: Part 2. The Device Actor
---

# Part 2: The Device Actor

Part 1 looked at actor systems in the large: how components become actors and where those actors sit in the hierarchy. This part looks at one actor up close. You'll build the actor that represents a device, and pick up the conversation patterns you'll use most often along the way.

The device actor has two jobs:

* Record temperature measurements.
* Report the latest measurement when asked.

## Messages Are the Actor's API

With objects, you describe an API as an interface: a set of methods for the implementation to fill in. You never call methods on an actor, though - you send it messages. So an actor's API is its protocol, the set of messages it accepts and the messages it sends back. C# can't describe a whole protocol, but it can describe the messages, and that's where you should start any actor design.

Most messages fall into one of three groups:

* Commands ask an actor to do something, such as record a temperature.
* Events report that something already happened, such as a temperature being recorded.
* Queries ask an actor for information, such as its latest temperature, and expect a reply.

Name each message for what it is. `RecordTemperature`, `TemperatureRecorded` and `ReadTemperature` tell you at a glance which is which. It helps when you read someone else's actor, too: you can see at a glance which messages can change its state and which ones only read it.

### Messages Must Be Immutable

An actor processes one message at a time, so its own fields are safe from other threads. Messages are different. Inside one process, Akka.NET hands the receiver the same object the sender created, without copying it, and the sender can still hold a reference to it. If either side changes the message, the other side sees the change from a different thread, and the thread safety the actor model gives you is gone.

So make every message immutable. C# records with positional parameters work well here: their properties are init-only, and value equality keeps test assertions short. When a message carries a collection, use an immutable one, such as `ImmutableHashSet<T>` or `ImmutableDictionary<TKey, TValue>`.

## The Query Protocol

A device that has just started has no reading yet, and the protocol has to allow for that. It also means you can build and test the query side of the device before the write side exists.

Reading the current temperature takes two steps:

1. Wait for a request for the current temperature.
2. Reply with the current temperature, or with an indication that there isn't one yet.

That's two messages, a request and a reply. A first attempt could look like this:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial2/DeviceInProgress.cs?name=read-protocol-1)]

`ReadTemperature` carries no data, so one shared instance is enough. `RespondTemperature` holds a `double?`, where `null` means there's no reading yet.

This works, but it's less flexible than it could be. To see why, you need to know what Akka.NET does and doesn't guarantee about delivering messages.

## Message Delivery and Ordering

A `Tell` looks the same whether the receiving actor is in this process or on another machine. Sending over the network involves more steps, so more can go wrong, and it adds latency and limits how large a message can be. Sending within one process is much more reliable, but not perfect. If an actor crashes while processing a message, that message is lost, just as a request is lost when a server crashes halfway through handling it. In both cases the service recovers (a supervisor restarts the actor, an operator or orchestrator restarts the server), but the individual messages are gone.

The safe assumption is that any message can be lost, so design your actors that way.

Akka.NET's rules for sending messages are:

* At-most-once delivery: each message arrives once or not at all. Messages can be lost, but never duplicated.
* Ordering is guaranteed for each sender and receiver pair.

### Why No Guaranteed Delivery?

There are three common delivery guarantees:

* At-most-once: messages may be lost but are never duplicated. It needs no state on either side, so it's the cheapest and fastest.
* At-least-once: the sender retries until the message is acknowledged, so messages may be duplicated but aren't lost. The sender has to keep state for every unacknowledged message.
* Exactly-once: no losses and no duplicates. On top of the sender's state, the receiver has to remember what it has already seen so it can filter out duplicates, which makes this the most expensive option.

Cost isn't the only reason Akka.NET picks the first one. A delivery guarantee doesn't answer the question you actually care about. Suppose a user places an order, and you only want to report success once the order is safely in the database. A transport that guarantees delivery can tell you the message reached the order service. It can't tell you whether the host crashed right after, whether validation failed, whether the database was down, or whether a bug threw an exception.

Only your application knows what success means for an order, so only your application can confirm it. Akka.NET leaves delivery guarantees to you, which also means you only pay for the ones you need. When you do need retries and acknowledgments, [Reliable Delivery](xref:reliable-delivery) provides them.

### Message Ordering

For a given pair of actors, messages that the first sends directly to the second arrive in the order they were sent. The guarantee only covers direct sends. Once a message passes through an intermediary, such as another actor that forwards it, the guarantee no longer applies.

Suppose:

* Actor `A1` sends messages `M1`, `M2` and `M3` to `A2`.
* Actor `A3` sends messages `M4`, `M5` and `M6` to `A2`.

Then:

* If `M1` arrives, it arrives before `M2` and `M3`.
* If `M2` arrives, it arrives before `M3`.
* If `M4` arrives, it arrives before `M5` and `M6`.
* If `M5` arrives, it arrives before `M6`.
* `A2` may see messages from `A1` interleaved with messages from `A3`.
* Any of the messages may be lost, since delivery isn't guaranteed.

[Message Delivery Reliability](xref:message-delivery-reliability) has the full details.

### Dead Letters

A message that can't be delivered, because its receiver has stopped or because there was no receiver to begin with, goes to dead letters. Replies are a common case. When code outside an actor calls `Tell` without passing a sender, the receiving actor's `Sender` points at dead letters, and any reply it sends ends up there. Akka.NET logs dead letters, which makes them a useful debugging signal, but nothing retries them.

## Adding a Request ID

Because messages can be lost, a requester may need to send a request again. And a requester that asks several actors at once needs to match each reply to its request. Both get easier when the messages carry an ID:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial2/DeviceInProgress.cs?name=read-protocol-2)]

The device copies the request ID into its reply. Here's a first version of the device actor:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial2/DeviceInProgress.cs?name=device-with-read)]

A few things worth pointing out:

* The device's IDs come in through its constructor. You'll use them in part 3.
* `_lastTemperatureReading` starts as `null` and is reported back as is.
* `Receive<T>` registers a handler for one message type. The device replies with `Sender.Tell(...)`, where `Sender` is the actor that sent the message being processed.

### Tell and Ask

`Tell` deposits a message in the receiver's mailbox and returns. It doesn't wait for the receiver to process the message, or even to start. It's the fastest way to send a message, and it's how actors should normally talk to each other.

`Ask` sends a message and returns a `Task` that completes when the reply arrives. That's what you want at the edge of your system, where code that isn't an actor needs an answer, and part 4 uses it that way. Don't make it the default, though. Every `Ask` creates a temporary actor to receive the reply, which makes it roughly an order of magnitude slower than `Tell`. And an actor that awaits an `Ask` can't process anything else until the reply comes back, so two actors that ask each other can deadlock. When you do use `Ask`, always give it a timeout. ["Why IActorRef.Tell Doesn't Return a Task"](https://petabridge.com/blog/actorref-tell-ask/) goes deeper.

## Testing the Device

Even an actor this small should have a test. The device doesn't depend on the host, so the test creates it directly. It uses the standard Akka.NET TestKit for xUnit v3, `Akka.TestKit.Xunit`, which `Akka.Hosting.TestKit` brings in. Close the class with a `}` after this first test:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial2/DeviceSpec.cs?name=device-read-test)]

Each test gets its own `ActorSystem`, available as `Sys`. `CreateTestProbe()` creates a test actor that records every message it receives, and passing `probe.Ref` as the sender makes the device reply to the probe. `ExpectMsgAsync<T>()` waits for the probe's next message (3 seconds by default) and fails the test if nothing arrives or the message has the wrong type.

> [!NOTE]
> Use the async TestKit methods, such as `ExpectMsgAsync` and `ExpectNoMsgAsync`. Their synchronous counterparts block a thread while they wait. These tests also use plain xUnit assertions: Akka.NET's own test suites have [moved off FluentAssertions](https://petabridge.com/blog/why-akkadotnet-remove-fluentassertions/).

Part 3 uses `Akka.Hosting.TestKit` for tests that need the host. Isolated actor tests like this one don't.

## The Write Protocol

Recording a temperature could also be a single message:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial2/DeviceInProgress.cs?name=write-protocol-1)]

The problem is that the sender never finds out whether the device processed it. Akka.NET doesn't guarantee delivery and leaves acknowledgments to the application, so the device should acknowledge each reading with a `TemperatureRecorded` event. As with queries, a request ID in both messages makes the protocol more flexible.

Here's the device's full protocol:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial2/Device.cs?name=device-protocol)]

And the device actor that implements it:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial2/Device.cs?name=full-device)]

Add a second test inside the `DeviceSpec` class, before its closing brace, to exercise the write and read sides together. Because the messages are records, the test compares whole messages instead of checking fields one by one:

[!code-csharp[Main](../../../../src/core/Akka.Docs.Tutorials/Tutorial2/DeviceSpec.cs?name=device-write-read-test)]

## What Is Next?

You've sketched the overall architecture and written your first actor that maps directly to the domain. Next you'll build the component that maintains groups of devices and creates the device actors themselves.
