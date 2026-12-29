---
uid: designing-messages
title: Designing Messages
---

# Designing Messages

Messages are the public API of your actors. Other actors and the rest of your application can't call an actor's methods or read its fields. All they can do is send it messages and handle what it sends back. A clear set of message types makes an actor easy to use and test. A muddled one leaks into every actor that talks to it.

Design the protocol before you write the actor: decide what it can be asked to do, what it reports back, and what it can be asked about. The handlers mostly fall out of that.

## Commands, Events and Queries

Most messages fall into one of three kinds:

* Commands ask an actor to do something: `AddItem`, `CheckOut`, `ChargeCard`. Name them with an imperative verb. The actor validates a command and may refuse it;
* Events report something that already happened: `ItemAdded`, `CartCheckedOut`, `CardDeclined`. Name them in the past tense. An event is a fact, so the receiver can't refuse it, only react to it. Events are also what persistent actors write to their journal; and
* Queries ask for information without changing anything: `GetCart`, `GetBalance`. Start the name with `Get` or `Fetch`, and name the reply after the data it carries, such as `CartContents`.

The names tell you, without reading the handler, which messages change state and which are safe to send again. They also tell you where validation belongs: in the command handlers.

Commands usually get a reply. A common choice is to reply with the event that describes what happened, or with a rejection that says why the command was refused.

## Group Each Protocol by Actor or Entity

Put the messages for each actor or entity together, so the set of messages an actor understands is easy to find. A static class per kind of message works well:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Concepts/DesigningMessagesSamples.cs?name=cart-protocol)]

Nesting each message in a static class named after its entity and its kind makes it obvious who the message is for and what kind of effect it has: `CartCommands.AddItem` is a command for a cart. In the actor, `using static` keeps the handlers short.

Every cart message also implements `IWithCartId`. Code that routes messages to the right actor, such as a [parent that keeps a child per cart](xref:modeling-hierarchies), or a [Cluster Sharding](xref:cluster-sharding) message extractor, can handle `IWithCartId` instead of every type that implements it. Add a new cart message later, mark it with `IWithCartId`, and the routing code doesn't change.

## Make Messages Immutable

A local `Tell` doesn't copy the message. The receiver gets a reference to the same object the sender created. If the sender keeps a reference, forwards it, or sends it to several actors, more than one actor can be looking at that object at the same time, on different threads.

That's fine as long as nobody can change it. Give the message a public setter or a `List<T>` property, and a change one actor makes is a side effect that every other actor holding the message can see. Making that safe takes a `lock`, and needing a `lock` inside an actor defeats the point of using actors:

```csharp
// DON'T: any actor holding this message can change it while another one reads it
public class OrderPlaced
{
    public string OrderId { get; set; }
    public List<string> Skus { get; set; }
}
```

Bugs like this are hard to find. They tend to show up only under load, and they behave differently once the actors run on different nodes, because remoting gives each receiver its own deserialized copy.

Make every property read-only and set it in the constructor. For collections, use the immutable collections in `System.Collections.Immutable`, such as `ImmutableList<T>` and `ImmutableDictionary<TKey, TValue>`, or copy the data into a new array. Wrapping a `List<T>` in an `IReadOnlyList<T>` isn't enough, because whoever owns the list can still change it.

An actor's private state can stay mutable, because only the actor touches it. Copy it into an immutable collection at the point where it leaves the actor:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Concepts/DesigningMessagesSamples.cs?name=cart-actor)]

The `CartContents` reply is a snapshot. Items added to the cart later don't show up in a reply that was already sent.

### Use Records

In C#, make `sealed record` your default for messages. A positional record declares a message in one line and gives you:

* Init-only properties, so the message can't change after it's created;
* Value equality, so `Assert.Equal(new ItemAdded("cart-1", "sku-1", 2), reply)` works in tests; and
* A readable `ToString()`, which makes log lines, including dead letter entries, easier to understand.

A record is only as immutable as its properties. A record with a `List<T>` property can still be changed through that list, so the advice about collections still applies. Value equality also stops at collections: two records holding equal `ImmutableList<T>` instances compare by reference, not by contents.

Use `with` to create a changed copy of a message instead of mutating it.

## Correlate Requests and Replies

When an actor `Ask`s, Akka.NET creates a temporary actor for each request, so the reply can't be confused with any other. Between actors there's no such help. If an actor has several requests in flight to the same target, it needs a way to tell the replies apart, and they can arrive in any order.

Put an ID in the request and have the receiver copy it into the reply:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Concepts/DesigningMessagesSamples.cs?name=correlation-ids)]

`CheckoutActor` generates a `PaymentId` per charge and remembers who is waiting for it. Each reply carries the same `PaymentId`, so the actor can find the right requester no matter which payment finishes first. A reply with an ID it doesn't recognize, such as a duplicate, is ignored.

Because `CheckoutActor` makes up the ID, a `PayForCart` that's sent twice gets two IDs and charges the card twice. If your clients can retry, have them generate the `PaymentId` and send the same one with every retry, so that both `CheckoutActor` and the payment service can recognize a repeat.

If no reply arrives in time, the actor doesn't know whether the card was charged: the request or the reply may be lost, or just late. So a [timer](xref:schedulers) started with `IWithTimers` answers `PaymentUnconfirmed`, not `PaymentFailed`, and the actor keeps the entry. If `CardCharged` turns up later, it sends `RefundCard`. Entries that never get an answer stay in `_pending`, all of them are lost if the actor restarts, and the refund is a `Tell` that can be lost too. A real application would persist each payment until it's settled, and ask the payment service what happened to each `PaymentId`.

If an ID from your domain already identifies the request, such as an order ID when each order has one request in flight, use it. Generate a new ID when the same entity can have several requests in flight at once.

## Messages That Leave the Process

Messages between local actors are never serialized (unless you turn on `serialize-messages`, below). Once you add [Akka.Remote](xref:remote-overview), [Akka.Cluster](xref:cluster-overview) or [Akka.Persistence](xref:persistent-actors), every message that crosses the network or goes into a journal is. See [Serialization](xref:serialization) for how Akka.NET chooses a serializer and how to register your own.

You can make that move much easier by keeping messages plain data from the start:

* Use strings, numbers, IDs, immutable collections of those, and other message records;
* Leave out anything that can't be serialized or doesn't mean anything in another process, such as delegates, `Task`s, streams, `HttpClient` or an EF Core `DbContext`; and
* Keep messages small - kilobytes, not megabytes. Send an ID and let the receiver look up the data, instead of shipping a large object graph.

Akka.NET's serializers know how to send an `IActorRef` to another node, so a request can carry a reply address across the network (see [Serializing ActorRefs](xref:serialization#serializing-actorrefs)). Keep `IActorRef`s out of persisted events, though. An `IActorRef` points to one incarnation of an actor, and when the events are replayed after a restart, that incarnation is gone. Store the entity's ID and look the actor up again.

Persisted events also stay in the journal for as long as you keep it, so a persistent actor has to be able to read every version of an event it ever wrote. Add new fields as optional and avoid renaming events or their properties. [Event Adapters](xref:event-adapters) can help when the shape of an event has to change.

> [!TIP]
> To find messages that won't survive serialization before you deploy, turn on `akka.actor.serialize-messages = on` in your tests. Every local message then goes through the serializer. It's slow, so don't use it in production.

## Further Reading

1. For the guided version, see Bootcamp: ["Effective Actor Messaging"](https://petabridge.com/bootcamp/lessons/unit-0/effective-actor-messaging/)
2. ["How to Design Akka.NET Domain Messages"](https://petabridge.com/blog/how-to-design-akkadotnet-domain-messages/)
3. [Tell vs Ask](xref:tell-vs-ask)
4. [Common Beginner Mistakes](xref:common-mistakes)
5. [Serialization](xref:serialization)
6. [Message Delivery Reliability](xref:message-delivery-reliability)
