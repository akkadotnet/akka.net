---
uid: hosting-logging
title: Logging with Microsoft.Extensions.Logging
---

# Logging with Microsoft.Extensions.Logging

Out of the box, Akka.NET writes its logs to stdout through its own `DefaultLogger`, in its own format. Those lines never pass through `ILoggerFactory`, so your console formatter, your `appsettings.json` log levels and your OpenTelemetry, Seq or Application Insights exporters never see them. In production that means the logs you most need during an incident - cluster membership changes, failed persistence calls, actor crashes - aren't where the rest of your logs are.

Akka.Hosting fixes this with `LoggerFactoryLogger`, an Akka.NET logger that forwards every Akka.NET log event to the host's `ILoggerFactory`. It isn't on by default: you turn it on with `ConfigureLoggers`.

## Sending Akka.NET Logs to ILoggerFactory

Add `ConfigureLoggers` to your `AddAkka` call and replace the default logger with the `ILoggerFactory` one:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/LoggingSamples.cs?name=logging-program)]

What each call does:

1. `AddLoggerFactory()` adds `LoggerFactoryLogger` and points it at the `ILoggerFactory` registered in the host. `AddAkka` picks that factory up automatically. If you need a specific factory instead, pass it in: `AddLoggerFactory(myLoggerFactory)`;
2. `ClearLoggers()` empties the logger list. The loggers you add in `ConfigureLoggers` replace Akka.NET's default `akka.loggers` list, so `AddLoggerFactory()` on its own already removes the stdout `DefaultLogger`; `ClearLoggers()` makes that explicit. If you want both, call `AddDefaultLogger()` as well, but expect every line twice when the host also logs to the console; and
3. `LogLevel` sets Akka.NET's minimum log level. It defaults to `InfoLevel`.

That's all most applications need. Everything Akka.NET logs, including your actors' logs and Akka.NET's own internals, now goes wherever the rest of your application's logs go.

## What Shows Up in Your Logs?

`LoggerFactoryLogger` writes every event through one `ILogger` whose category is `Akka.Actor.ActorSystem`. Akka.NET's levels map to `Microsoft.Extensions.Logging` levels one-to-one: `DebugLevel` to `Debug`, `InfoLevel` to `Information`, `WarningLevel` to `Warning` and `ErrorLevel` to `Error`. An exception you log with `_log.Error(exception, ...)` arrives as the log entry's exception, not as text in the message.

Each entry carries structured properties your logging provider can index and query:

| Property | What it contains |
|---|---|
| Named template properties | `{OrderId}` in the template becomes an `OrderId` property holding the value you passed. |
| Context properties | Anything attached with `WithContext`, covered below. |
| `LogSource` | Where the event came from. For a logger created with `Context.GetLogger()`, this is the actor's path. |
| `ActorPath` | The actor path associated with the event. |
| `Timestamp` | When the event was created. Logging is asynchronous, so this can differ from the time your provider writes the line; sort by this one. |
| `Thread` | The managed thread id the event was created on. |
| `{OriginalFormat}` | The message template, by the usual `Microsoft.Extensions.Logging` convention. |
| `Akka.TraceId`, `Akka.SpanId`, `Akka.TraceFlags` | The OpenTelemetry trace context that was active when the event was created, if any. See [OpenTelemetry](opentelemetry.md). |

## Writing Structured Log Messages

Akka.NET's default log formatter, `SemanticLogMessageFormatter`, understands message templates: the same `{Name}` placeholder syntax Serilog, NLog and `Microsoft.Extensions.Logging` use. `LoggerFactoryLogger` passes each placeholder's value through as a property, so you get structured logs from ordinary `ILoggingAdapter` calls:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/LoggingSamples.cs?name=logging-actor)]

A few things worth pointing out here:

* `"Charged {Amount} for order {OrderId}"` produces `Amount` and `OrderId` properties. Positional placeholders (`{0}`, `{1}`) still work, but they produce properties named `0` and `1`, which nobody can query. Use names.
* Don't build the message with string interpolation. `_log.Info($"Charged {amount}")` formats the string before Akka.NET sees it, so there are no properties, and it allocates the string even when the level is turned off.
* Serilog's destructuring operators (`{@Order}`, `{$Order}`) aren't supported. Log the fields you need as separate properties.
* `WithContext("OrderId", refund.OrderId)` returns an adapter that attaches `OrderId` to every event logged through it. Use it when several log lines in a handler share the same identifiers. See [Context Enrichment and Scopes](../utilities/logging.md#context-enrichment-and-scopes) for `BeginScope`, which does the same for a block of code.

`ILogger.BeginScope` scopes from the calling code don't flow into actors. An actor processes the message later, on another thread, so an ASP.NET Core request scope is gone by then. Put correlation ids in the message itself and attach them with `WithContext`.

### Should Actors Use ILoggingAdapter or ILogger?

Use `ILoggingAdapter` from `Context.GetLogger()`. You can inject an `ILogger<T>` into an actor through `resolver.Props<T>()`, and it will work, but it bypasses Akka.NET's logging entirely:

1. Events don't carry `LogSource` or the actor's path;
2. Akka.NET's `LogLevel` and log filters don't apply to them; and
3. `EventFilter` assertions in your tests can't see them.

## Akka.NET and Microsoft.Extensions.Logging Both Filter by Level

Every Akka.NET log event passes through two filters, and the stricter one wins:

1. Akka.NET's own `LogLevel` (`akka.loglevel`), checked when the event is created. Below this level, the event is never created at all, which makes it the cheap filter; and
2. `Microsoft.Extensions.Logging`'s level for the `Akka` category, checked after `LoggerFactoryLogger` hands the event over.

`Microsoft.Extensions.Logging` matches categories by prefix, so the `Akka` key in `appsettings.json` covers `Akka.Actor.ActorSystem`:

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "Microsoft.Hosting.Lifetime": "Information",
      "Akka": "Warning"
    }
  }
}
```

When the two disagree, you either waste work or lose logs. With Akka.NET at `DebugLevel` and the `Akka` category at `Information`, every debug event is formatted, shipped to the logger actor and then thrown away. With Akka.NET at `InfoLevel` and the category at `Debug`, debug logs never appear, and it looks like the `appsettings.json` setting is broken.

Because every Akka.NET event shares one category, you can't use `appsettings.json` to quiet one actor or one Akka.NET module. Use a log filter for that, as the next section shows.

## Configuring Logging for Production

Here's a production setup in an `AkkaConfigurationBuilder` extension method. It reads Akka.NET's level from the same `Logging:LogLevel:Akka` key `Microsoft.Extensions.Logging` uses, so one setting drives both filters:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/LoggingSamples.cs?name=logging-production)]

Call it from `AddAkka` with `akka.AddProductionLogging(builder.Configuration)`.

`WithLogFilter` drops events before they reach `ILoggerFactory`. Source filters (`ExcludeSourceExactly`, `ExcludeSourceStartingWith`, `ExcludeSourceContaining`, `ExcludeSourceEndingWith`, `ExcludeSourceRegex`) are cheap because they don't need to format the message. Message filters (`ExcludeMessageContaining`, `ExcludeMessageRegex`) format every message before checking it, so they cost more. Once remoting is on, an actor's `LogSource` includes the node's address (`akka.tcp://OrderSystem@10.0.0.4:4053/user/order-import`), so match on the path rather than a full `akka://` prefix. See [Filtering Log Messages](../utilities/logging.md#filtering-log-messages) for writing custom filter rules.

The production checklist:

1. Route Akka.NET through `ILoggerFactory` with `AddLoggerFactory()`, and leave `DefaultLogger` out so you don't log every line twice;
2. Run Akka.NET at `InfoLevel` (the default) or `WarningLevel`. Turn on `DebugLevel` only while you're troubleshooting something specific;
3. Keep Akka.NET's level and the `Akka` category level in sync, as above;
4. Leave dead-letter logging at its defaults: Akka.NET logs the first 10 dead letters, suspends dead-letter logging for 5 minutes, then logs again, and it doesn't log dead letters during shutdown;
5. Leave `LogConfigOnStart` off. It logs the entire merged HOCON configuration at startup, including any connection strings or passwords your plugins were configured with; and
6. Expect a few lines on stdout that bypass `ILoggerFactory`. Before the configured loggers start, and after they stop during shutdown, Akka.NET writes warnings and errors straight to stdout (`akka.stdout-loglevel`, `WARNING` by default). In a container those lines still end up in the container's log stream.

## Troubleshooting with Debug Logging

When you need to see inside Akka.NET, a few settings turn on extra debug-level events. Put them in their own extension method so they're easy to switch on and off:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/LoggingSamples.cs?name=logging-troubleshooting)]

* `LogConfigOnStart = true` logs the final HOCON that Akka.Hosting produced. When a setting isn't taking effect, this shows what the `ActorSystem` actually received. Don't ship it (see the checklist above).
* `DeadLetterOptions` with `TriStateValue.All` logs every dead letter instead of a sample.
* `DebugOptions` turns on debug events for actor lifecycle changes (`LifeCycle`), unhandled messages (`Unhandled`), `PoisonPill` and `Kill` handling (`AutoReceive`), `LoggingFSM` transitions (`FiniteStateMachine`) and `EventStream` subscriptions (`EventStream`). `DebugOptions.Receive` logs every received message, but only for actors that implement `ILogReceive`.

These events log at `DebugLevel`, so they need `LogLevel = DebugLevel` and a `Debug` level for the `Akka` category in `Microsoft.Extensions.Logging`. Turn them off again when you're done: on a busy system they produce far more log volume than anything else.

## Using Serilog or NLog

If your application already uses Serilog or NLog as its `Microsoft.Extensions.Logging` provider, `AddLoggerFactory()` routes Akka.NET's logs through it too. That's the setup we recommend: one logging pipeline, configured in one place.

If you'd rather send Akka.NET's logs straight to Serilog without going through `ILoggerFactory`, add the `Akka.Logger.Serilog` logger with `setup.AddLogger<SerilogLogger>()`; see [Using Serilog for Akka.NET Logging](../utilities/serilog.md). You no longer need `WithDefaultLogMessageFormatter<SerilogLogMessageFormatter>()` to get named properties: `SemanticLogMessageFormatter` is the default formatter, and `WithDefaultLogMessageFormatter` is obsolete.

## Logging in Tests

Akka.Hosting.TestKit writes Akka.NET's logs to the xUnit test output when you pass `ITestOutputHelper` to its constructor, and its `logLevel` constructor parameter sets the minimum level. See [Testing with Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md).

## HOCON Reference

`ConfigureLoggers` writes these HOCON settings for you. They're listed here for reading existing configuration and for migrating from HOCON:

| `LoggerConfigBuilder` member | HOCON setting | Default |
|---|---|---|
| `LogLevel` | `akka.loglevel` | `INFO` |
| `AddLogger<T>()`, `AddLoggerFactory()`, `AddDefaultLogger()`, `ClearLoggers()` | `akka.loggers` | `["Akka.Event.DefaultLogger"]` |
| `LogConfigOnStart` | `akka.log-config-on-start` | `off` |
| `DeadLetterOptions.ShouldLog`, `DeadLetterOptions.LogCount` | `akka.log-dead-letters` | `10` |
| `DeadLetterOptions.LogDuringShutdown` | `akka.log-dead-letters-during-shutdown` | `off` |
| `DeadLetterOptions.LogSuspendDuration` | `akka.log-dead-letters-suspend-duration` | `5 minutes` |
| `DebugOptions.*` | `akka.actor.debug.*` | all `off` |
| `WithLogFilter` | none (applied as an `ActorSystemSetup`) | no filters |
| none | `akka.stdout-loglevel` | `WARNING` |

## Further Reading

1. For the guided version, see Bootcamp: ["Akka.Hosting, Routers, and Dependency Injection"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting/), which sets up `ConfigureLoggers` in a real application, and ["Using IOptions and Microsoft.Extensions.Configuration"](https://petabridge.com/bootcamp/lessons/unit-1/msft-configuration/) for the `appsettings.json` side.
2. [Logging in Akka.NET](../utilities/logging.md)
3. [OpenTelemetry](opentelemetry.md)
4. [Using Serilog for Akka.NET Logging](../utilities/serilog.md)
5. [Dependency Injection with Akka.Hosting](dependency-injection.md)
6. ["The Easiest Way to Do OpenTelemetry in .NET: OTLP + Collector"](https://petabridge.com/blog/easiest-opentelemetry-dotnet-otlp-collector/)
