---
uid: actor-telemetry
title: Actor Lifecycle Telemetry
---
# Actor Lifecycle Telemetry

How many actors is this process running right now, and are any of them stuck in a restart loop? Logs can't answer either question well. An entity actor that never passivates leaks memory one instance at a time without logging anything, and an actor that restarts a thousand times an hour writes a thousand `ERROR` lines you can't graph by actor type.

Actor telemetry is a set of 3 lifecycle events, `ActorStarted`, `ActorStopped` and `ActorRestarted`, that every actor publishes to its `ActorSystem`'s `EventStream` when `akka.actor.telemetry.enabled = on`. You subscribe an actor to them and turn them into counts, gauges or alerts. Telemetry is off by default and has been available since v1.5.0.

## Do I Need Actor Telemetry?

Turn it on when you need any of these 3 things:

1. Live actor counts by type, to catch leaks such as entity actors that never passivate or per-request actors that are never stopped;
2. Restart rates by actor type and exception, to alert on crash loops; or
3. Lifecycle data for your own tooling, without adding code to every actor's `PreStart` and `PostStop`.

Leave it off if what you need is message throughput, mailbox depth, processing latency or distributed traces. These events don't carry any of that; you need an OpenTelemetry instrumentation library for Akka.NET for those.

## The Events

Each event implements `IActorTelemetryEvent`, which carries `Subject` (the actor's `IActorRef`), `ActorType` (the actor class from its `Props`) and `ActorTypeOverride` (an empty string unless an instrumentation library set it).

| Event | Published when | Extra data |
|---|---|---|
| `ActorStarted` | The actor's constructor and `PreStart` completed. Not published on restart | None |
| `ActorStopped` | The actor terminated, after `PostStop` | None |
| `ActorRestarted` | The actor's supervisor restarted it, after `PostRestart` | `Reason`: the exception that caused the restart |

A few things worth pointing out:

1. A restart publishes `ActorRestarted` and nothing else for the restarting actor: no stop, no start. Children that the default `PreRestart` stops each publish `ActorStopped`. A parent with 100 children that restarts publishes 1 `ActorRestarted` and 100 `ActorStopped` events;
2. Routers count as actors. A `RoundRobinPool(10)` publishes 11 `ActorStarted` events: one for the router and one per routee;
3. System actors publish events too: loggers, cluster daemons, persistence plugins and everything else under `/system`. Check `Subject.Path` if you only care about your own actors under `/user`;
4. Only actors running in this process publish events. A `RemoteActorRef` doesn't, and neither does the temporary actor behind an `Ask`; and
5. The events are for local consumption. They aren't meant to be serialized or sent over the network, and receiving them doesn't reset an actor's `ReceiveTimeout`.

## Enabling Telemetry

Telemetry is a single HOCON setting, read once when the `ActorSystem` starts:

```hocon
akka.actor.telemetry.enabled = on
```

With Akka.Hosting, add it with `AddHocon` next to the actor that consumes the events, as the next section does. Operators can also turn it on without a code change through the HOCON adapter, with the environment variable `AKKA__ACTOR__TELEMETRY__ENABLED=true`. [Microsoft.Extensions.Configuration Integration](xref:hosting-configuration) explains how that works. You can't turn telemetry on or off while the `ActorSystem` is running.

## Turning Lifecycle Events Into Metrics

The `EventStream` only delivers to actors, so you need one subscriber actor. Keep that actor thin: it translates each event into a measurement and keeps no state of its own. This example uses the `System.Diagnostics.Metrics` API built into .NET, which OpenTelemetry, Prometheus exporters and `dotnet-counters` all read.

First, the instruments. They live outside the actor, so a restart of the subscriber can't reset a count:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Utilities/ActorTelemetrySamples.cs?name=telemetry-instruments)]

Then the subscriber, which records each event against the actor's type name:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Utilities/ActorTelemetrySamples.cs?name=telemetry-metrics-actor)]

`akka.actor.live` goes up on every start and down on every stop, so it reads as the number of actors alive per type. `akka.actor.restarts` also carries the exception type, which is the tag you'll want when an alert fires. Both tags have a bounded number of values: you have a fixed number of actor classes and exception types. Don't tag measurements with the actor's path. With per-entity actors that creates one time series per entity, which is the fastest way to overload a metrics backend.

Next, package the setting and the subscriber as one Akka.Hosting extension method:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Utilities/ActorTelemetrySamples.cs?name=telemetry-hosting-setup)]

The method subscribes inside the `WithActors` delegate rather than in the actor's `PreStart`. `PreStart` runs asynchronously after `ActorOf` returns, so any actor that a later `WithActors` call creates in that window would publish its `ActorStarted` before anyone was listening. Subscribing right after `ActorOf` closes that window. Events that arrive before the subscriber has started wait in its mailbox.

Finally, call it from your host. Register the instruments once and call `WithActorLifecycleMetrics` before anything else inside `AddAkka`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Utilities/ActorTelemetrySamples.cs?name=telemetry-hosting-program)]

To export the measurements, add the meter to your OpenTelemetry metrics pipeline with `.AddMeter(ActorLifecycleMetrics.DefaultMeterName)`. To watch them on a running process without any exporter, run `dotnet-counters monitor -n <process-name> --counters MyCompany.Akka.Actors`.

## Testing the Subscriber

The Akka.Hosting.TestKit runs the same extension method the production host uses, and a `MeterListener` collects what the instruments record:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Utilities/ActorTelemetrySamples.cs?name=telemetry-metrics-test)]

Each test instance gets its own meter name, so tests running in parallel can't count each other's actors. The assertions use `AwaitAssertAsync` because the events reach the subscriber asynchronously, a little after the lifecycle change that caused them.

To unit test a subscriber's logic without an `ActorSystem` full of real actors, `Tell` it events you construct yourself. The event constructors are public.

## Overhead

With telemetry off, each actor start, stop or restart costs one boolean check.

With it on, each of those lifecycle changes allocates one small event object and publishes it to the `EventStream`, which finds the subscribers for that event type and sends each of them a message. Ordinary message processing doesn't change at all. There's no per-message cost.

So the cost tracks how fast you create and stop actors, not how many messages you process. A service that creates and stops 10,000 short-lived actors per second sends 20,000 events per second to each subscriber, and each subscriber handles them one at a time. Keep the handlers to in-memory work like the instrument calls above. Never do I/O or log per event: a subscriber that falls behind grows its mailbox without limit.

Don't turn telemetry on without a subscriber. Every lifecycle change still allocates and publishes its event, and nobody reads it.

## What Goes Wrong in Production?

1. Counts are relative to when the subscriber subscribed. System actors created during startup, and actors from `WithActors` calls that run before yours, never published an `ActorStarted` your subscriber saw. Stopping them later still publishes `ActorStopped`, so register the subscriber first. Even then, treat `akka.actor.live` as a number to trend and alert on, not an exact inventory;
2. The live count drifts low when actors fail during creation. An actor whose constructor or `PreStart` throws never publishes `ActorStarted`, but its supervisor stops it, which publishes `ActorStopped`. A steady downward drift points at an actor that keeps failing at startup, so check the `ERROR` logs for `ActorInitializationException`;
3. Unsubscribing in `PostStop` loses the subscription on the first restart. The default `PreRestart` calls `PostStop`, and a subscription made in the startup delegate isn't made again. You don't need to unsubscribe at all: the `EventStream` removes terminated subscribers itself; and
4. Some actors restart as part of normal operation, such as one that throws on a transient connection error and relies on its supervisor to restart it. Set restart alert thresholds per actor type, so expected restarts don't trip an alert meant for a real crash loop.

## Type Names and Filtering for Instrumentation Authors

This section is for authors of instrumentation libraries. Application code doesn't need it.

`ActorCell` creates each event in a protected virtual method: `CreateActorStartedEvent()`, `CreateActorStoppedEvent()` and `CreateActorRestartedEvent(Exception cause)`. A subclass can override them to change what's published:

1. Return an event constructed with `actorTypeOverride` to report a different type name than `Props.Type`, such as the user actor behind a generic wrapper that every entity shares. Consumers should prefer `ActorTypeOverride` when it isn't empty, as the subscriber above does; or
2. Return `null` to skip the event entirely, for actors that aren't worth measuring. Akka.NET doesn't publish anything when the method returns `null`.

You only get an `ActorCell` subclass by supplying your own `LocalActorRef` through a custom actor ref provider, which is why this is library territory. Applications that want to filter events should do it in the subscriber, by `Subject.Path` or `ActorType`.

## Further Reading

1. [Event Bus](xref:event-bus) - the `EventStream` that delivers these events, and the other events you can subscribe to;
2. [Microsoft.Extensions.Configuration Integration](xref:hosting-configuration) - turning HOCON settings such as this one on from `appsettings.json` and environment variables;
3. [OpenTelemetry Trace Correlation](xref:hosting-opentelemetry) - getting Akka.NET logs into the same OpenTelemetry pipeline as these metrics;
4. [Supervision](xref:supervision) - what causes the restarts that `ActorRestarted` reports; and
5. [The Easiest Way to Do OpenTelemetry in .NET: OTLP + Collector](https://petabridge.com/blog/easiest-opentelemetry-dotnet-otlp-collector/) - exporting metrics like these to a backend.
