---
uid: at-least-once-delivery
title: At-Least-Once Delivery (Legacy)
---
# At-Least-Once Delivery (Legacy)

> [!WARNING]
> `AtLeastOnceDeliveryActor` and `AtLeastOnceDeliveryReceiveActor` are legacy. Use [Akka.Delivery](xref:reliable-delivery) for new code, or [Reliable Delivery over Akka.Cluster.Sharding](xref:cluster-sharding-delivery) when the consumers are sharded entities.

`AtLeastOnceDeliveryReceiveActor` is a persistent actor base class that resends a message on a timer until the destination replies with a confirmation. You call `Deliver` with a destination and a function that embeds a `deliveryId` in the outgoing message. The destination sends that ID back, and you call `ConfirmDelivery(deliveryId)` to stop the resends. The base class persists nothing on its own: your actor has to persist an event for every `Deliver` and every confirmation, and replay them during recovery, or unconfirmed messages are lost when it restarts.

## Why Use Akka.Delivery Instead?

Akka.Delivery's `ProducerController` and `ConsumerController` do the same job with fewer ways to get it wrong:

1. Messages reach the consumer in the order the producer sent them, and the consumer side discards duplicates. With at-least-once delivery the destination sees resends as duplicates and has to handle them itself;
2. The consumer requests messages as it has capacity, so a slow consumer isn't buried. At-least-once delivery resends up to 10,000 unconfirmed messages per interval whether the destination can keep up or not;
3. The durable producer queue, `EventSourcedProducerQueue`, persists unconfirmed messages for you. With at-least-once delivery you design the events and snapshots by hand; and
4. Large messages can be split into chunks, and there's a Cluster.Sharding integration.

## When Does It Still Apply?

Two situations:

1. You already run at-least-once delivery actors, and their delivery and confirmation events are in your journal. Keep the actor able to replay those events until no unconfirmed deliveries are left, then move to Akka.Delivery.
2. You can't run code next to the consumer. Akka.Delivery needs a `ConsumerController` in the same `ActorSystem` as the consumer. At-least-once delivery only needs the destination to reply with the `deliveryId`.

## Settings

Existing actors are configured under `akka.persistence.at-least-once-delivery`, or by passing a `PersistenceSettings.AtLeastOnceDeliverySettings` to the base class constructor:

| Setting | Default | What it does |
| --- | --- | --- |
| `redeliver-interval` | `5s` | How long a message waits for confirmation before it's resent. |
| `redelivery-burst-limit` | `10000` | Maximum unconfirmed messages resent in one redelivery pass. |
| `warn-after-number-of-unconfirmed-attempts` | `5` | After this many attempts the actor receives an `UnconfirmedWarning`. Resending continues unless you call `ConfirmDelivery`. |
| `max-unconfirmed-messages` | `100000` | Once this many messages are unconfirmed, `Deliver` throws `MaxUnconfirmedMessagesExceededException`. |

The [`AtLeastOnceDeliveryReceiveActor` API reference](xref:Akka.Persistence.AtLeastOnceDeliveryReceiveActor) lists the full set of members.

## Further Reading

1. [Reliable Message Delivery with Akka.Delivery](xref:reliable-delivery).
2. [Reliable Delivery over Akka.Cluster.Sharding](xref:cluster-sharding-delivery).
3. [Message Delivery Reliability](xref:message-delivery-reliability), on what at-most-once, at-least-once and exactly-once mean in Akka.NET.
4. Petabridge: ["Why You Should Try to Avoid Exactly Once Message Delivery"](https://petabridge.com/blog/akkadotnet-exactly-once-message-delivery/).
