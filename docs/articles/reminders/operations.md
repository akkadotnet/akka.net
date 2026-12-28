---
uid: reminders-operations
title: Operating Akka.Reminders - Failure Modes, Upgrades and Monitoring
---

# Operating Akka.Reminders in Production

Reminders are only as reliable as the scheduler that delivers them and the database that holds them. This page covers what happens when either one misbehaves: database outages, scheduler handovers, slow nodes, unreadable payloads and rolling upgrades. It also covers how you'd notice. The guarantee underneath all of it doesn't change: delivery is at-least-once, so failures make reminders late or duplicated, and the rules on <xref:reminders-delivery> decide when they give up.

## What Happens When the Scheduler Moves?

The scheduler is a cluster singleton, so it runs on the oldest node with its role and moves when that node leaves or crashes.

On a planned handover, the singleton manager tells the scheduler to stop. The scheduler first writes any acknowledgements it has buffered, then stops. Acknowledgements that arrive after that are dropped, so those occurrences stay awaiting acknowledgement and the next scheduler redelivers them after the acknowledgement timeout. Expect a few duplicates during every deployment that moves the singleton.

When the new scheduler starts, it loads the next due time and the earliest acknowledgement deadline from storage before it handles any client request. Requests that arrive in the meantime are stashed, not rejected. Occurrences whose acknowledgement timed out while no scheduler was running are retried through the normal timeout path, with the delay for their stored attempt count. If that first load fails, the scheduler logs an error and tries the load again every 10 seconds (`StorageTimeout` times 2) until it succeeds. Client requests stay stashed in the meantime, so schedule calls made during that time return `Error` when the client's 5-second timeout runs out.

Schedule and cancel calls made while the singleton is moving wait in the singleton proxy. If the move takes longer than the client's 5-second timeout, the call returns `Error`, which means the outcome is unknown.

## What Happens When the Database Is Down?

The scheduler reacts differently depending on which part of the database fails:

1. Nothing works. The fetch for due reminders fails before anything is sent. The scheduler logs the failure and tries again on a later tick, paced so it doesn't hammer the database. Reminders arrive late, but none are lost or duplicated;
2. Reads work but writes fail. The scheduler records each delivery in storage before it sends the message, so a failed write means nothing is sent. The write circuit opens, and the scheduler logs `Write circuit OPEN`. While it's open, each run probes with a single reminder, and full batches resume once a write succeeds; and
3. A write lands but reports failure, for example when the connection drops during `COMMIT`. The rows may be marked as awaiting acknowledgement with nothing sent. The scheduler arms its acknowledgement-timeout check anyway, so those rows are retried one acknowledgement timeout later. Each one costs an attempt.

That last case is why you shouldn't set `MaxDeliveryAttempts` to 1. An attempt that was recorded but never sent would mark the occurrence `Failed` without the entity ever seeing it.

### What Does Error Mean on a Schedule or Cancel Call?

`Error` or a client-side timeout means the outcome is unknown. A stored reminder can still be delivered even though the caller saw `Error`. If the write did land, the scheduler finds it once storage recovers, without another command or a restart.

To recover, schedule the same key again, which replaces whatever was stored, or check the occurrence with `GetOccurrenceStatusAsync`. A cancel call has one known gap: if the cancel is stored but the scheduler's follow-up read fails, the call still returns `Error`.

## Where Do Duplicates Come From?

Every duplicate traces back to an acknowledgement the scheduler didn't record:

* The entity crashed, or was rebalanced to another node, before it acknowledged;
* The acknowledgement message was lost, or its write failed;
* The scheduler crashed between receiving acknowledgements and writing them. It buffers acknowledgements and writes them in batches, so a crash loses the unwritten ones; or
* The scheduler moved and dropped acknowledgements that arrived during the handover.

In each case the occurrence is redelivered after the acknowledgement timeout. Make handlers idempotent and use `(Entity, Key, DueTimeUtc)` to detect duplicates.

## What Happens When the Scheduler Falls Behind?

Thread-pool starvation, long garbage collection pauses, slow storage or a long failover can delay the scheduler past a recurring occurrence's deadline. When it catches up, it marks the stale occurrence `Expired` without delivering it and writes the next live slot in the same commit. A lag of many intervals produces one delivery, not a backlog.

The scheduler judges deadlines when it prepares each batch, not when the message arrives. A slow commit can still deliver an occurrence just after its deadline, which is why handlers for perishable work check `envelope.Deadline.IsExpired()` (see <xref:reminders-delivery>). That check uses the receiving node's clock, so keep clocks synchronized across the cluster.

Akka.Reminders accepts any recurring interval above zero, but very short intervals work against it. When the interval is shorter than `MaxSlippage` divided by 256 (about 20 ms with the defaults) and the target shard region is unavailable for a while, an older occurrence can still be delivered after a newer one. Use `IWithTimers` for anything that repeats faster than every few seconds.

## What Happens When a Payload Can't Be Deserialized?

The SQL providers store each payload with Akka.NET serialization: a serializer ID, a manifest and the serialized bytes. If you rename or move a payload type, remove it, or change its serializer, rows written before the change can't be read anymore. Here's how the scheduler handles them:

* Past its delivery deadline, the row is marked `Failed`. For a recurring reminder, that ends the series;
* Inside its deadline, or with no deadline, the scheduler logs an error, skips the row and leaves it pending. Fixing the type mapping recovers it, and the unreadable row doesn't block other reminders; and
* A row awaiting acknowledgement that can't be read is skipped and logged again every 10 seconds (`StorageTimeout` times 2) until it's readable, cancelled or past its deadline.

Bind reminder payload types to a serializer with a stable manifest, the same way you would for persisted events, and keep old payload types readable until their reminders have drained. See <xref:serialization>.

## Pruning

Completed rows - delivered, failed, expired or cancelled - are deleted every 12 hours (`PruneInterval`) once they've been complete for 12 days (`PruneOlderThan`). Pruning goes by completion time and never deletes a pending or awaiting-acknowledgement row, however old it is.

## Upgrades and Rolling Deployments

Upgrade the nodes that can host the scheduler before you use a feature that adds new messages. For v1.5.76's `ReminderRetryPolicy.UntilAcknowledged`, that means:

1. Deploy v1.5.76 or later to every node that can host the scheduler, and to every node that receives schedule responses or reminder listings;
2. Make sure the reminders table has the `retry_policy` column (see <xref:reminders-storage>); and
3. Only then schedule reminders with the new policy.

Don't let an older scheduler take over while opted-in reminders exist. It ignores the policy and can mark them `Failed` after `MaxDeliveryAttempts`. To roll back, resolve or cancel the opted-in reminders first.

Data written by `Aaron.Akka.Reminders` 1.5.73 is readable by the Akka.Reminders packages, so you can switch packages without migrating data.

## Security

Run the application under a database account that can read and write the reminders table but can't change the schema. Apply the schema through migrations with `autoInitialize: false`, as described in <xref:reminders-storage>.

Payloads sit in the database as serialized bytes for as long as the reminder is pending, plus the 12-day retention after it completes. Don't put secrets or personal data in a payload. Store an ID and look up the details when the reminder fires.

## Custom Storage Providers

To store reminders somewhere else, implement `IReminderStorage`. A provider also needs these optional interfaces to support every feature:

| Interface | Without it |
|---|---|
| `IConditionalReminderMutationStorage` | Recurring schedule calls return `Error`. |
| `IConditionalReminderRetryStorage` | A retry can overwrite an acknowledgement or cancellation that commits while the retry is being written. |
| `IReminderRetryPolicyStorage` | `UntilAcknowledged` schedule calls return `Error`. |
| `IReminderKeyLimitStorage` | Keys aren't checked against the store's length limits before the write. |

The [Failure Modes and Design Decisions](https://github.com/akkadotnet/akka.net/blob/v1.5/src/contrib/reminders/docs/design/failure-modes.md#custom-storage-providers) document specifies what each contract requires.

## Monitoring

Watch the scheduler's log for these entries:

* `Write circuit OPEN` and `Write circuit CLOSED`, which bracket a period of failing database writes;
* `Failed to fetch due reminders from storage` and other storage errors;
* `could not be resolved to a ShardRegion`, which usually means a region name doesn't match or a proxy is missing on the scheduler's node;
* `whose payload could not be deserialized` and `Marking reminder occurrence ... as Failed`, which mean stored payloads can't be read (see the section above); and
* The warning about a missing retry-policy column, which means the table needs the upgrade before you can use `UntilAcknowledged`.

The reminders table is also easy to query directly. This query, using the default schema and table names, shows how many occurrences are in each state:

```sql
SELECT completion_status, COUNT(*) AS occurrences, MAX(attempt_count) AS max_attempts
FROM reminders.scheduled_reminders
GROUP BY completion_status;
```

A growing number of `Failed` or `Expired` rows, or active rows with high `attempt_count`, means entities aren't acknowledging. `last_failure_reason` holds the reason the last attempt failed.

## Further Reading

1. <xref:reminders-delivery> - the retry and deadline rules these failure modes rely on.
2. <xref:cluster-singleton> - how singletons hand over between nodes.
3. <xref:serialization> - binding payload types to a stable serializer.
4. [Failure Modes and Design Decisions](https://github.com/akkadotnet/akka.net/blob/v1.5/src/contrib/reminders/docs/design/failure-modes.md) - the behavioral specification for the scheduler.
5. [Akka.Reminders: a Reliable, High-Speed, Durable, Distributed Scheduler for .NET](https://petabridge.com/blog/akka-reminders-v1/) on the Petabridge blog.
