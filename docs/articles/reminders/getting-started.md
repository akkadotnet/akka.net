---
uid: reminders-getting-started
title: Getting Started With Akka.Reminders
---

# Getting Started With Akka.Reminders

This page walks through a sharded `SubscriptionActor` that schedules a durable "trial expired" reminder, receives it when it comes due and acknowledges it. By the end you'll have Akka.Reminders configured with Akka.Hosting, plus recurring reminders, cancellation and the node layout the scheduler needs.

## Prerequisites

Install the core package and a storage provider. This walkthrough uses SQL Server:

```shell
dotnet add package Akka.Reminders
dotnet add package Akka.Reminders.SqlServer
```

`Akka.Reminders` brings in Akka.Cluster.Hosting and Akka.Cluster.Sharding. If you haven't used Akka.Hosting before, start with [Akka.Hosting](../hosting/index.md).

## Step 1: Configure the ActorSystem

Akka.Reminders plugs into the `AkkaConfigurationBuilder` with `WithReminders`. Here's a single node that runs the subscription entities and the reminder scheduler:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/RemindersHostingSamples.cs?name=reminders-hosting-setup)]

A few things worth pointing out here:

* `"reminder-host"` is the cluster role that can run the scheduler. `WithReminders` starts a cluster singleton manager on every node with that role and a singleton proxy on every node, so any node can schedule and cancel reminders;
* `SubscriptionActor.RegionName` is the shard region's type name. Reminders are addressed to a region name and an entity ID, so the name you pass to `WithShardRegion` is the name every reminder client for this entity type must use;
* The node running the scheduler must host that shard region or a proxy for it, because that's how the scheduler reaches the entity. This node hosts the region itself; [Choosing Where the Scheduler Runs](#choosing-where-the-scheduler-runs) covers the other case; and
* `autoInitialize: false` means the reminders table must already exist. For local development you can set it to `true` and let the provider create the table. <xref:reminders-storage> explains both options.

## Step 2: Define Your Messages

The entity needs its normal commands plus one payload type per kind of reminder:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/SubscriptionActor.cs?name=reminder-messages)]

Reminder payloads are serialized with Akka.NET serialization and stored in the database, sometimes for months. Treat them like persisted events: keep them small, and don't rename or move a payload type while reminders of that type are still pending. <xref:reminders-operations> covers what happens when a stored payload can't be read anymore.

The message extractor is ordinary Cluster.Sharding code. Akka.Reminders sends each reminder to the shard region inside a `ShardingEnvelope`, and every shard region already knows how to route those, so the extractor only has to handle your own commands:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/SubscriptionActor.cs?name=subscription-extractor)]

## Step 3: Create a Reminder Client in the Entity

Each entity creates an `IReminderClient` bound to its own region name and entity ID:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/SubscriptionActor.cs?name=subscription-actor-setup)]

`Context.System.ReminderClient()` returns the Akka.Reminders extension, and `CreateClient(RegionName, subscriptionId)` binds a client to this entity. Every reminder the client schedules is delivered back to the same entity. If neither `WithReminders` nor `WithLocalReminders` ran during startup, `CreateClient` throws a `ConfigurationException` that says so.

## Step 4: Schedule a Reminder

`ScheduleSingleReminderAsync` schedules a one-off reminder for an exact point in time:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/SubscriptionActor.cs?name=schedule-single)]

The `ReminderKey` names the reminder within this entity. Scheduling the same key again replaces the existing reminder, payload and due time included, so `StartTrial` is safe to handle twice. The call leaves `maxDeliveryWindow` unset, so with the default settings this reminder has no deadline and is delivered however late it runs. That's the right choice here: a trial that ends late is better than one that never ends. [Recurring Reminders](#recurring-reminders) shows a perishable reminder that does set a window.

The client waits up to 5 seconds for the scheduler's reply and reports the result in `ResponseCode`:

| Response code | Meaning |
|---|---|
| `Success` | The reminder is stored. |
| `ShardRegionNotFound` | The scheduler's node has no shard region or proxy with that name. This is a configuration error. |
| `Error` | A storage error or a timeout. The reminder may or may not have been stored. |
| `InvalidKey` | The region name, entity ID or key is too long for the storage provider. The client throws `ArgumentException` instead of returning this code. |

Treat `Error` as "unknown", not "failed". Scheduling the same key again is safe because it replaces whatever was stored.

## Step 5: Receive and Acknowledge the Reminder

When the reminder comes due, the entity receives a `ReminderEnvelope<TrialExpired>`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/SubscriptionActor.cs?name=handle-reminder)]

The envelope carries the payload in `Message`, plus `Entity`, `Key`, `DueTimeUtc` (which occurrence this is) and `Deadline` (how long this delivery attempt stays relevant). Two rules apply to every reminder handler:

1. Call `AckAsync(envelope)` after the work is done. Until the scheduler records the acknowledgement it treats the occurrence as undelivered, and it redelivers after `AckTimeout` (10 seconds by default); and
2. Make the handler idempotent. Delivery is at-least-once, so a lost acknowledgement means the same occurrence arrives again.

This handler doesn't look at `envelope.Deadline`, and that's deliberate. For perishable work, such as a report nobody needs once the next one is due, a handler can check `envelope.Deadline.IsExpired()`, skip its side effects and acknowledge anyway so the scheduler stops retrying. Ending a trial isn't perishable, so this handler does the work on every delivery. <xref:reminders-delivery> explains what the deadline means and when skipping is safe.

## Step 6: Send Commands to the Entity

Nothing outside the entity needs to know about reminders. Code outside the actor system sends a command to the shard region, and the entity schedules its own reminder:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/ReminderClientSamples.cs?name=send-command-to-entity)]

`IRequiredActor<SubscriptionActor>` resolves the shard region that `WithShardRegion<SubscriptionActor>` registered. See [Dependency Injection](../hosting/dependency-injection.md) for how Akka.Hosting injects actors into ASP.NET Core and other services.

## Recurring Reminders

`ScheduleRecurringReminderAsync` takes a first occurrence and an interval. This one sends a usage report every night at midnight UTC:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/SubscriptionActor.cs?name=schedule-recurring)]

The 6-hour `maxDeliveryWindow` makes the report perishable: an occurrence that can't be delivered by 06:00 UTC expires instead of going out mid-morning. A recurring occurrence's deadline is also capped at the next occurrence's due time, even without a window. Each occurrence is delivered and acknowledged on its own, and each gets a fresh retry budget. Recurring reminders are latest-only: if the scheduler falls behind by several intervals, it delivers the newest occurrence and skips the missed ones instead of replaying a backlog. Recurring reminders don't support `ReminderRetryPolicy.UntilAcknowledged`.

## Cancelling and Listing Reminders

Cancel one reminder by key, or everything the entity owns:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/SubscriptionActor.cs?name=cancel-reminders)]

Cancelling a recurring reminder stops all of its future occurrences. `RemindersCancelled.Keys` lists what was cancelled, and its `ResponseCode` is `NotFound` when there was nothing to cancel.

`ListRemindersAsync` returns the entity's active reminders, meaning those still pending or awaiting acknowledgement:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/ReminderClientSamples.cs?name=list-reminders)]

> [!NOTE]
> `ListRemindersAsync` returns at most 10 reminders. Use it for diagnostics, not as the source of truth for an entity that owns many reminders.

## Scheduling Without an IReminderClient

The extension can also schedule on behalf of any entity, which is handy for a background job that schedules reminders in bulk:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/ReminderClientSamples.cs?name=schedule-without-client)]

The reminder is still delivered to the named entity, which must acknowledge it with its own `IReminderClient`. An `IReminderClient` only accepts envelopes that belong to its entity, and `AckAsync` throws `ArgumentException` for anything else.

## Choosing Where the Scheduler Runs

Assign the scheduler role to a small, stable set of nodes. The singleton runs on the oldest node with that role and moves to the next oldest when that node leaves. Nodes without the role can still schedule, cancel and acknowledge reminders through the singleton proxy. If you pass an empty role, the scheduler can run on any node.

Whichever node runs the scheduler must reach every shard region it delivers to. If those nodes don't host the region, start a shard region proxy for it there:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/RemindersHostingSamples.cs?name=reminders-scheduler-only-node)]

Without the proxy, scheduling returns `ShardRegionNotFound`, and reminders that are already stored retry with backoff because the scheduler has nowhere to send them. See <xref:member-roles> and <xref:cluster-singleton> for how roles and singletons behave during deployments.

## Running Without a Cluster

`WithLocalReminders` runs the scheduler as a plain actor with no cluster singleton. It delivers through an `IShardRegionResolver` that maps region names to ordinary actors, and it sends the `ReminderEnvelope<T>` directly, without a `ShardingEnvelope`. Its main use is fast tests (see <xref:reminders-testing>), but it also works for single-process applications that don't run Akka.Cluster - for example with SQLite storage. The actor you map a region name to receives every reminder for that region, so outside of tests it should be a parent actor that forwards each envelope to a child by `envelope.Entity.EntityId`. There's no failover: when that process is down, nothing is delivered until it comes back.

## What Can Go Wrong

1. `ShardRegionNotFound` on every schedule call. The region name passed to `CreateClient` doesn't match a region or proxy on the scheduler's node. Names are case-sensitive;
2. Reminders arrive but keep coming back. The handler doesn't call `AckAsync`, or calls it with a client for a different entity. After 10 attempts the occurrence is marked `Failed`; and
3. Reminders stop arriving after a deployment. A payload type was renamed or moved, so stored rows can't be deserialized. The scheduler logs an error for each unreadable row and leaves it pending until the type mapping is fixed or the row's delivery deadline passes.

## Further Reading

1. For the guided version of Akka.Hosting setup, see Bootcamp: ["Akka.Hosting, Routers, and Dependency Injection"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting/).
2. <xref:reminders-delivery> - acknowledgements, retries, deadlines and settings.
3. <xref:reminders-storage> - configure SQL Server, PostgreSQL, MySQL or SQLite.
4. <xref:reminders-testing> - test this actor with Akka.Hosting.TestKit.
5. [Cluster Sharding with Akka.Hosting](../hosting/cluster-sharding.md) and <xref:cluster-sharding>.
6. [Akka.Reminders: a Reliable, High-Speed, Durable, Distributed Scheduler for .NET](https://petabridge.com/blog/akka-reminders-v1/) on the Petabridge blog.
7. [Akka.Cluster.Sharding: Distribute and Rebalance .NET Entities](https://petabridge.com/blog/distributing-state-with-cluster-sharding/) on the Petabridge blog.
8. [Cluster.Sharding with Akka.Persistence.Sql sample](https://github.com/petabridge/akkadotnet-code-samples/tree/master/src/clustering/sharding-sqlserver) - a runnable Akka.Hosting application with a web role and a sharding host role, the same layout as [Choosing Where the Scheduler Runs](#choosing-where-the-scheduler-runs).
