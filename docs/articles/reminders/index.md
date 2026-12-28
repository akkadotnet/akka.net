---
uid: reminders-overview
title: Akka.Reminders - Durable Scheduling for Actors and Sharded Entities
---

# Akka.Reminders

Sooner or later an actor needs to do something in the future: end a free trial in 14 days, retry a failed charge tomorrow at 09:00 UTC, send a usage report every night at midnight. Akka.NET's built-in timers can't do this reliably. `IWithTimers` and `IScheduler` keep their schedules in memory, so a timer dies with the actor that started it and every pending timer disappears when the process restarts or the entity gets passivated.

Akka.Reminders is a durable scheduler for actors. A reminder is a message plus a due time, stored as a row in a SQL table. When it comes due, Akka.Reminders delivers the message to the entity that scheduled it - starting that entity through Akka.Cluster.Sharding if it isn't running - and keeps redelivering until the entity acknowledges it.

Available since v1.5.75.

## How Is This Different From Timers and the Scheduler?

| | `IWithTimers` | `IScheduler` | Akka.Reminders |
|---|---|---|---|
| Survives an actor stop or a process restart | No | No | Yes, stored in SQL |
| Wakes up a stopped or passivated entity | No, timers stop with the actor | Only if the scheduling process stays up | Yes, through its shard region |
| Delivery guarantee | At-most-once | At-most-once | At-least-once, with ack and retry |
| Schedules at a fixed point in time | No, delays only | No, delays only | Yes, a `DateTimeOffset` |
| Needs a database | No | No | Yes, for production use |
| Precision | Milliseconds | Milliseconds | Seconds; can fire up to 5 seconds early by default |
| Cost per tick | An in-memory timer | An in-memory timer | Database reads and writes |

The short version: timers are for things that only matter while the actor is alive, and reminders are for things that must happen even if nothing is running when they come due.

## When Should You Use Akka.Reminders?

You should use Akka.Reminders when any of these 3 conditions are true:

1. A stopped or passivated entity has to be woken up when the work comes due;
2. The work is tied to a point in time, such as "midnight UTC on the 1st", rather than "30 seconds from now"; or
3. You need confirmation that the work was actually done, with retries until it is.

Use `IWithTimers` instead for receive timeouts, retry delays measured in seconds, polling loops, and anything that should stop when the actor stops. Reminders write to the database on every delivery and every acknowledgement, so a 100 ms heartbeat is the wrong job for them. See <xref:schedulers> for the in-memory options.

If you schedule actor work with Akka.Quartz.Actor today, Akka.Reminders replaces it. It's built for Akka.Cluster.Sharding and doesn't depend on Quartz.NET.

## How It Works

Here's the path a reminder takes from scheduling to acknowledgement:

1. An entity actor creates an `IReminderClient` for its own shard region name and entity ID, then calls `ScheduleSingleReminderAsync` or `ScheduleRecurringReminderAsync`;
2. The client sends the request to the reminder scheduler, a cluster singleton that runs on the nodes you assign it to with a cluster role;
3. The scheduler writes the reminder to SQL storage and replies once the write is done;
4. When the reminder comes due, the scheduler marks the occurrence as awaiting acknowledgement in storage, then sends a `ReminderEnvelope<T>` wrapped in a `ShardingEnvelope` to the entity's shard region;
5. Cluster.Sharding routes the envelope to the entity, starting it first if it isn't running;
6. The entity does its work and calls `AckAsync(envelope)`; and
7. If no acknowledgement arrives in time, the scheduler redelivers with backoff until the entity acknowledges, the retry budget runs out or the occurrence's deadline passes.

Recurring reminders follow the same path, one occurrence at a time. <xref:reminders-delivery> covers the retry rules in detail.

## Packages

Install `Akka.Reminders` plus the storage package for your database:

| Package | Use it for |
|---|---|
| `Akka.Reminders` | The scheduler, the client API, Akka.Hosting integration and in-memory storage for tests |
| `Akka.Reminders.SqlServer` | SQL Server and Azure SQL storage |
| `Akka.Reminders.PostgreSql` | PostgreSQL storage |
| `Akka.Reminders.MySql` | MySQL 8.0.19+ storage; ships starting with v1.5.77 |
| `Akka.Reminders.Sqlite` | SQLite storage for single-node applications |

The packages target `netstandard2.0` and `net10.0`, so they run on .NET Framework 4.8 through .NET 10. Akka.Reminders has no `reference.conf`; you configure it through Akka.Hosting. <xref:reminders-storage> helps you pick a backend.

### Coming From Aaron.Akka.Reminders?

Akka.Reminders started as the `Aaron.Akka.Reminders` packages. Replace each `Aaron.Akka.Reminders.*` package reference with the matching `Akka.Reminders.*` package. The namespaces didn't change, and the new packages read data written by `Aaron.Akka.Reminders` 1.5.73. `Akka.Reminders.Sql`, a compatibility package published with v1.5.75 and v1.5.76, is no longer published - reference the provider package for your database instead.

## Further Reading

1. <xref:reminders-getting-started> - set up Akka.Reminders with Akka.Hosting and schedule your first reminder.
2. <xref:reminders-storage> - choose and configure a database.
3. <xref:reminders-delivery> - acknowledgements, retries, deadlines and recurring reminders.
4. <xref:reminders-operations> - what happens during database outages, restarts and upgrades.
5. <xref:reminders-testing> - test reminder-driven actors without a cluster.
6. <xref:cluster-sharding> - how entities and shard regions work.
7. <xref:schedulers> and Bootcamp: ["Writing Sagas with Actors, Message Stashing, and IWithTimers"](https://petabridge.com/bootcamp/lessons/unit-1/akkadotnet-sagas/) - the in-memory timers to use when the work doesn't need to survive a restart.
8. [Akka.Reminders: a Reliable, High-Speed, Durable, Distributed Scheduler for .NET](https://petabridge.com/blog/akka-reminders-v1/) on the Petabridge blog.
