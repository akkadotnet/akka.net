---
uid: reminders-testing
title: Testing Actors That Use Akka.Reminders
---

# Testing Actors That Use Akka.Reminders

In production, a reminder goes through a cluster singleton, a SQL database and a shard region before it reaches your entity. You don't want any of that in a unit test: forming a cluster and starting a singleton takes seconds, and a database makes tests slow and order-dependent.

`WithLocalReminders` removes all three. It runs the scheduler as a plain actor that starts immediately, stores reminders in memory and delivers them through an `IShardRegionResolver` that you control. The scheduling, acknowledgement and retry logic is the same code that runs in production.

## Prerequisites

The samples on this page use Akka.Hosting.TestKit with xUnit:

```shell
dotnet add package Akka.Hosting.TestKit
dotnet add package Akka.Reminders
```

If you haven't used Akka.Hosting.TestKit before, read [Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md) first.

## Setting Up the TestKit

Override `ConfigureAkka` and call `WithLocalReminders` instead of `WithReminders`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/ReminderTestingSamples.cs?name=local-reminders-testkit)]

Three things to note:

1. `TestShardRegionResolver` stands in for Akka.Cluster.Sharding. Each test registers the actors that should receive reminders for a region name;
2. The in-memory storage is the default for local reminders, and `WithInMemoryStorage()` just makes that explicit; and
3. The settings shrink the timings. `MaxSlippage` drops from 5 seconds to 100 ms so reminders fire close to their due time, and the acknowledgement timeout and redelivery delay drop so retry tests finish in about a second.

xUnit creates a new instance of the test class for each test, and Akka.Hosting.TestKit starts a new `ActorSystem` for each one, so every test gets an empty scheduler and its own resolver.

## Testing That a Reminder Is Delivered

The simplest test registers a `TestProbe` as the shard region, schedules a reminder and expects the envelope:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/ReminderTestingSamples.cs?name=test-reminder-delivery)]

`TestShardRegionResolver` sends the `ReminderEnvelope<T>` itself. In a cluster the shard region receives it inside a `ShardingEnvelope` and unwraps it before the entity sees it, so in both cases the entity's handler receives the same `ReminderEnvelope<T>`. Acknowledge with a client created for the same region name and entity ID; `AckAsync` rejects an envelope that belongs to another entity.

## Testing an Entity End to End

Register the entity actor itself as the region, and the reminder goes straight to it. This test drives the `SubscriptionActor` from <xref:reminders-getting-started> through a whole trial:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/ReminderTestingSamples.cs?name=test-entity-reminder)]

The test asserts on the entity's state, not on timing. `AwaitAssertAsync` retries the query until the reminder has fired and the entity has handled it, or fails after 5 seconds.

## Testing Redelivery

To check that an entity copes with duplicates, don't acknowledge the first delivery and wait for the second:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/ReminderTestingSamples.cs?name=test-redelivery)]

Both deliveries carry the same `DueTimeUtc`, which is how a handler can recognize a duplicate occurrence. With the settings above, the second delivery arrives about 1.2 seconds after the first: the 1-second acknowledgement timeout plus the 200 ms redelivery delay.

## What Can Go Wrong

1. A test asserts that a reminder did not arrive before its due time. Reminders can arrive up to `MaxSlippage` early, so assert on arrival, or give the reminder a due time well past the `MaxSlippage` you configured;
2. In-memory storage passes, production fails. In-memory storage doesn't serialize payloads, so it won't catch a payload type that can't be serialized. Cover that with one test that uses SQLite storage in a temporary file (see <xref:reminders-storage>);
3. The reminder never arrives. Check that the region name passed to `RegisterShardRegion` matches the one passed to `CreateClient`. If nothing is registered under that name, scheduling returns `ShardRegionNotFound`; and
4. A test that schedules a reminder many seconds out is slow. Keep due times in the hundreds of milliseconds, or pass the due time into the entity so the test can choose it.

## Further Reading

1. For the guided version, see Bootcamp: ["Integration Testing with Akka.Hosting.TestKit"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting-testkit/).
2. [Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md) - the TestKit reference.
3. <xref:reminders-getting-started> - the `SubscriptionActor` these tests exercise.
4. <xref:reminders-delivery> - the retry timings you're shrinking here.
