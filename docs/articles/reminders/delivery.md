---
uid: reminders-delivery
title: Akka.Reminders Delivery Guarantees, Acknowledgements and Retries
---

# Delivery Guarantees, Acknowledgements and Retries

A reminder can come due while the entity's node is restarting, while the service the entity calls is down, or while the scheduler itself is failing over. Akka.Reminders keeps redelivering until the entity says it's done, and it needs rules for when to stop. This page covers both: how acknowledgement works, how retries are spaced and when a reminder gives up.

## The Short Version

* Delivery is at-least-once. The entity calls `AckAsync` after doing the work, and anything not acknowledged is delivered again;
* Handlers must be idempotent. An occurrence is identified by `(Entity, Key, DueTimeUtc)`, so use that to detect duplicates;
* The scheduler records each delivery in storage before it sends the message, so a database that accepts reads but rejects writes doesn't cause a storm of duplicates;
* A one-off reminder gets 10 delivery attempts by default, spaced by backoff, and has no deadline unless you give it one;
* Recurring reminders are latest-only. Missed occurrences are skipped, not replayed; and
* A reminder can arrive up to 5 seconds before its due time, because the scheduler fetches due work `MaxSlippage` ahead.

## Acknowledging a Reminder

`AckAsync(envelope)` tells the scheduler that this occurrence is handled. Call it after the work is done, because acknowledging first and then crashing loses the work. The scheduler buffers acknowledgements and writes them in batches of up to 256, and the client waits up to 15 seconds for the result:

| `ReminderAckResponseCode` | Meaning |
|---|---|
| `Success` | The occurrence is marked `Delivered`. |
| `NotFound` | The occurrence is no longer awaiting an acknowledgement: it was already acknowledged, superseded by a newer occurrence, expired or retried. Harmless. |
| `Error` | The write failed or timed out. It may still have landed. If it didn't, the occurrence is redelivered after its acknowledgement timeout. |

Late acknowledgements are safe. Each one is matched to an exact `DueTimeUtc`, so an acknowledgement for an old occurrence can't complete a newer one.

Here's what the scheduler does in each case:

| What happens | Scheduler behavior |
|---|---|
| The entity acknowledges | The occurrence is marked `Delivered`. |
| The entity calls `NackAsync` | The attempt counts as failed, and a retry is scheduled after the backoff delay without waiting for `AckTimeout`. |
| No acknowledgement within `AckTimeout` | The attempt counts as failed and a retry is scheduled. |
| The shard region can't be found | The attempt counts as failed and a retry is scheduled with backoff. |
| `MaxDeliveryAttempts` is used up | The occurrence is marked `Failed`. |
| The occurrence's deadline passes, or the next retry would land after it | The occurrence is marked `Expired`. |

## Rejecting a Reminder With NackAsync

When the entity can't take responsibility for the work yet, because a database or downstream service is unavailable, it should call `NackAsync` instead of waiting out the acknowledgement timeout:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/SubscriptionActor.cs?name=nack-reminder)]

`NackAsync` requires a non-empty reason, which is stored as the occurrence's last failure reason. It shares the attempt count and deadline with timeouts, and its response says what happened next: `RetryScheduled` with the `AttemptCount` and `NextAttemptAtUtc`, or `Failed`, `Expired`, `NotFound` or `Error`.

## How Retries Are Spaced

Five settings control the retry schedule:

| Setting | Default | Role |
|---|---|---|
| `AckTimeout` | 10 seconds | How long the scheduler waits for an acknowledgement after each delivery |
| `AckTimeoutRedeliveryDelay` | 2 seconds | Delay before the retry when the first attempt times out |
| `RetryBackoffBase` | 60 seconds | Backoff for every other failure, doubled for each prior failed attempt |
| `MaxRetryBackoff` | 10 minutes | Cap on the backoff |
| `MaxDeliveryAttempts` | 10 | Attempts per occurrence before it's marked `Failed` |

The backoff is `min(RetryBackoffBase * 2^failedAttempts, MaxRetryBackoff)`. The first attempt's timeout is the exception: it retries after `AckTimeoutRedeliveryDelay`, because a single lost message is the most common reason for a missing acknowledgement.

With the defaults, an entity that never acknowledges sees roughly this:

| Attempt | Sent at |
|---|---|
| 1 | 0:00 |
| 2 | 0:12 |
| 3 | 2:22 |
| 4 | 6:32 |
| 5 | 14:42 |
| 6 through 10 | every 10 minutes 10 seconds after that, the last at 65:32 |

The occurrence is marked `Failed` about 66 minutes after its due time. Each recurring occurrence gets its own budget of 10, and a failed occurrence doesn't stop the series.

## Deadlines and Delivery Windows

A deadline is the absolute time after which an occurrence is no longer worth delivering. Pass `maxDeliveryWindow` when you schedule, and the deadline is the due time plus that window:

* For a one-off reminder, the deadline is `due + maxDeliveryWindow`, or no deadline at all if neither the call nor `DefaultMaxDeliveryWindow` sets a window; and
* For a recurring reminder, the deadline is whichever comes first: `due + maxDeliveryWindow` or the next occurrence's due time.

Passing `maxDeliveryWindow: null` uses `DefaultMaxDeliveryWindow`. Retries never go past the deadline. Once it passes, or once the next retry would land after it, the occurrence is marked `Expired`.

> [!WARNING]
> By default a one-off reminder has no deadline. After a long outage or a delayed deployment, every overdue reminder fires at once, however late. Set `DefaultMaxDeliveryWindow` to how long your reminders stay meaningful, for example 24 hours, and override it per call where a reminder is more or less perishable. Once a default is set, passing `null` inherits it, so a reminder that must run however late needs an explicit window longer than any outage you'd accept.

### What Envelope.Deadline Means

`ReminderEnvelope.Deadline` tells the entity how long the current delivery attempt is relevant:

1. If another retry is possible, it's the acknowledgement deadline for this attempt, because a new delivery will replace this one after that;
2. If this is the last attempt, it's the occurrence's deadline; and
3. If this is the last attempt and the occurrence has no deadline, it's `ReminderDeadline.Infinite`.

`envelope.Deadline.IsExpired()` is therefore a cheap check for "a newer delivery has probably replaced this one, or the window has closed", and `TimeRemaining()` returns how much time is left. Use it to skip perishable work, the way the usage-report handler in [Rejecting a Reminder With NackAsync](#rejecting-a-reminder-with-nackasync) does: skip the side effects, then acknowledge so the scheduler stops retrying.

Don't use it to skip work that has to happen. On every attempt but the last, the deadline is only this attempt's acknowledgement deadline, so an entity that takes longer than `AckTimeout` to get to the envelope sees `IsExpired()` return `true` even though no newer delivery exists yet. If its acknowledgement reaches the scheduler before the scheduler has processed that timeout, the occurrence is marked `Delivered` and the skipped work never runs. For work like ending a trial or charging an invoice, make the handler idempotent, do the work and acknowledge, whatever the deadline says.

## Recurring Reminders Are Latest-Only

A recurring reminder is a series of occurrences, and the scheduler keeps at most one of them live:

1. The next occurrence is written in the same commit that processes the current one, whether the current one is delivered, retried or ended;
2. The next occurrence is the earliest slot whose deadline hasn't passed. If the scheduler was down for 6 intervals, the entity gets one occurrence, not 6;
3. When a newer occurrence is sent, any older one still waiting for an acknowledgement or a retry is marked `Expired`, and its late acknowledgement returns `NotFound`; and
4. Each occurrence has its own deadline and its own attempt budget.

This keeps a slow or offline entity from building an unbounded replay backlog. If you need every slot processed, track the last processed slot in the entity and catch up from `DueTimeUtc`.

## Retrying Until Acknowledged

Some one-off work must not be dropped just because it failed 10 times, such as a charge that has to run eventually. `ReminderRetryPolicy.UntilAcknowledged` removes the attempt limit for one reminder:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/ReminderClientSamples.cs?name=retry-until-acknowledged)]

Available since v1.5.76. The default policy, `UseConfiguredAttemptLimit`, keeps the `MaxDeliveryAttempts` limit, and existing calls don't change. Six things to know before you opt in:

1. It's for one-off reminders only. `IReminderClient` offers it only on `ScheduleSingleReminderAsync`, and the scheduler answers `Error` to a recurring request that carries it;
2. Deadlines still apply. A `null` `maxDeliveryWindow` inherits `DefaultMaxDeliveryWindow`, so leave both unset if the reminder must never expire. Cancelling or rescheduling the key also ends it;
3. Retries use the normal delays. Once the backoff reaches its cap, an entity that never answers sees a retry every `AckTimeout` plus `MaxRetryBackoff`, about every 10 minutes 10 seconds with the defaults;
4. A permanently broken reminder stays active forever and keeps using scheduler capacity until you fix the cause or cancel it. Watch for occurrences with high attempt counts;
5. The storage table needs the `retry_policy` column. Without it, the call returns `Error` rather than silently falling back to the attempt limit. See <xref:reminders-storage>; and
6. Every node that can host the scheduler must run v1.5.76 or later before any reminder uses this policy. An older scheduler ignores the policy and can exhaust the attempts, and older nodes can't deserialize the messages for opted-in reminders.

## Checking an Occurrence's Status

`GetOccurrenceStatusAsync` reads the stored state of one occurrence, which is useful when an acknowledgement or a schedule call returned `Error` and you need to know what actually happened:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/ReminderClientSamples.cs?name=occurrence-status)]

The status includes the completion status, attempt count, last failure reason, next attempt time, delivery and acknowledgement deadlines, and completion time. Completed occurrences stay queryable until pruning removes them, 12 days after completion by default.

These are the states an occurrence moves through:

| State | Meaning |
|---|---|
| `Pending` | Waiting for its due time or its next retry |
| `AwaitingAck` | Sent, waiting for an acknowledgement |
| `Delivered` | Acknowledged |
| `Failed` | Used up its attempts |
| `Expired` | Passed its deadline, or was superseded by a newer recurring occurrence |
| `Cancelled` | Cancelled or replaced by a new schedule call for the same key |

## Settings Reference

Pass a `ReminderSettings` to `WithSettings`, or transform the defaults with a function:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Reminders/RemindersHostingSamples.cs?name=reminders-settings)]

| Setting | Default | Meaning |
|---|---|---|
| `MaxSlippage` | 5 seconds | How far ahead of the due time the scheduler fetches and sends reminders |
| `StorageTimeout` | 5 seconds | Timeout for each storage operation the scheduler performs |
| `MaxDeliveryAttempts` | 10 | Attempts per occurrence, unless it uses `UntilAcknowledged` |
| `DefaultMaxDeliveryWindow` | `null`, no deadline | Delivery window for calls that don't pass `maxDeliveryWindow` |
| `AckTimeout` | 10 seconds | Wait for an acknowledgement before retrying |
| `AckTimeoutRedeliveryDelay` | 2 seconds | Retry delay after the first attempt times out |
| `RetryBackoffBase` | 60 seconds | Base for exponential backoff |
| `MaxRetryBackoff` | 10 minutes | Cap on the backoff |
| `MaxBatchSize` | 1000 | Most due reminders fetched in one query |
| `DeliveryCommitChunkSize` | 100 | Reminders committed and sent together within a batch |
| `AckFlushBatchSize` | 256 | Most acknowledgements written in one storage batch |
| `PruneInterval` | 12 hours | How often completed rows are deleted |
| `PruneOlderThan` | 12 days | How long completed rows are kept |

The settings are validated at startup. `StorageTimeout` and `AckTimeoutRedeliveryDelay` must be positive, the batch and chunk sizes must be at least 1, and `DefaultMaxDeliveryWindow` must be positive or `null`. The `WithSettings(Action<ReminderSettings>)` overload is obsolete, because `ReminderSettings` is immutable. Use the `Func<ReminderSettings, ReminderSettings>` overload with a `with` expression instead.

## Further Reading

1. <xref:reminders-operations> - how these guarantees hold up during database outages, restarts and singleton handovers.
2. <xref:reminders-getting-started> - the full entity these samples come from.
3. [Failure Modes and Design Decisions](https://github.com/akkadotnet/akka.net/blob/v1.5/src/contrib/reminders/docs/design/failure-modes.md) - the behavioral specification for the scheduler.
4. [Improving Messaging Safety with Time-to-Live Values (TTLs) and Expiring Messages](https://petabridge.com/blog/akkadotnet-expiring-messages/) on the Petabridge blog.
5. [Akka.Reminders: a Reliable, High-Speed, Durable, Distributed Scheduler for .NET](https://petabridge.com/blog/akka-reminders-v1/) on the Petabridge blog.
