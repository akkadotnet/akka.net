---
uid: logging
title: Logging in Akka.NET
---

# Logging

Actors process messages one at a time on thread-pool threads, usually well after the code that sent the message has moved on. When something goes wrong, you need to know which actor wrote a log line and what it was doing, and logging can't be allowed to slow that actor down.

Akka.NET's logging is built around that. You log through an `ILoggingAdapter`, Akka.NET publishes each log statement as a `LogEvent` on the `EventStream`, and logger actors write those events out in the background. The actor that logs never waits on a console, a file or a network call.

This page covers logging from your actors, choosing and configuring loggers, and filtering. For production applications built on Akka.Hosting, we recommend sending Akka.NET's logs through `Microsoft.Extensions.Logging`; [Logging with Microsoft.Extensions.Logging](xref:hosting-logging) covers that setup.

## How to Log

Get an `ILoggingAdapter` from `Context.GetLogger()` and keep it in a field:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Utilities/LoggingDocSpec.cs?name=log-in-actor)]

A few things worth pointing out here:

* `Context.GetLogger()` sets each event's `LogSource` to the actor's path, so every line identifies the actor that wrote it.
* `Debug`, `Info`, `Warning` and `Error` check the log level before they create anything, so a `Debug` call costs next to nothing when the level is `INFO`.
* The overloads that take an `Exception` first record it as the event's `Cause`, stack trace included. Putting `exception.Message` in the template instead throws the stack trace away.
* `{Path}` is a named placeholder. Named placeholders become structured properties in `Microsoft.Extensions.Logging`, Serilog and NLog, which [Semantic Logging](xref:semantic-logging) covers in detail. Don't build log messages with string interpolation: you lose the properties, and the string gets built even when the level is off.

Outside an actor, call `Logging.GetLogger(system, "my-source")` for a logger with its own `LogSource`, or use `system.Log`.

Because loggers write events asynchronously, lines from different actors can show up in a different order from the one they were logged in. Every event records the time it was created, and that's the field to sort on.

## Context Enrichment and Scopes

When several log lines share identifiers, such as a tenant or a request id, attach them once instead of repeating them in every template. `WithContext` returns an adapter that adds a property to every event logged through it, and `BeginScope` does the same for a block of code:

[!code-csharp[LoggingContextExample](../../../src/core/Akka.Tests/Loggers/LoggingContextSpecs.cs?name=LoggingContextExample)]

Context values reach `Microsoft.Extensions.Logging`, Serilog and NLog as structured properties, next to the template's own properties; see [How Do Properties Reach My Logging Backend?](xref:semantic-logging#how-do-properties-reach-my-logging-backend). The stdout logger appends them to the line:

```text
[INFO][...][Thread 0007][akka://sys/user/a][Tenant=foo][Partition=12] Processing 42
```

Context belongs to the adapter, not to the message, so it doesn't follow a message to the next actor. Put correlation ids in your messages and attach them with `WithContext` in each actor that handles them.

## Choosing a Logger

A logger is an actor that receives `LogEvent`s and writes them somewhere. The `ActorSystem` starts every logger in its logger list when it starts:

| Logger | Package | Writes to |
|---|---|---|
| `DefaultLogger` | Akka (the default) | stdout |
| `LoggerFactoryLogger` | Akka.Hosting | The host's `ILoggerFactory`. See [Logging with Microsoft.Extensions.Logging](xref:hosting-logging). |
| `SerilogLogger` | Akka.Logger.Serilog | Serilog. See [Using Serilog for Akka.NET Logging](xref:serilog). |
| `NLogLogger` | Akka.Logger.NLog | NLog. |

Use `LoggerFactoryLogger` in any application built on `Microsoft.Extensions.Hosting`. If Serilog or NLog is already your `Microsoft.Extensions.Logging` provider, Akka.NET's logs go through it that way, and all of your logging is configured in one place. Use `SerilogLogger` or `NLogLogger` directly when your application doesn't use the generic host. `DefaultLogger` is fine for development and small console tools.

To write your own logger, see [Reading Properties in a Custom Logger](xref:semantic-logging#reading-properties-in-a-custom-logger).

### Configuring Loggers With Akka.Hosting

`ConfigureLoggers` sets the log level and the logger list:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Utilities/LoggingDocSpec.cs?name=configure-loggers)]

The loggers you add replace the default list, so `DefaultLogger` stops writing to stdout unless you also call `AddDefaultLogger()`. `ConfigureLoggers` also takes debug options, dead-letter settings and log filters.

### Configuring Loggers With HOCON

Without Akka.Hosting, list the loggers' assembly-qualified type names in `akka.loggers`:

```hocon
akka {
  # OFF, ERROR, WARNING, INFO or DEBUG; the default is INFO
  loglevel = INFO
  # the default is ["Akka.Event.DefaultLogger"]
  loggers = ["Akka.Logger.NLog.NLogLogger, Akka.Logger.NLog"]
}
```

### The Standard Out Logger

Before the configured loggers have started, and after they've stopped during shutdown, Akka.NET writes log events straight to stdout through `StandardOutLogger`. `DefaultLogger` uses it as well. Its level is `akka.stdout-loglevel`, which defaults to `WARNING`, so startup and shutdown problems show up even when your loggers aren't running yet. Set it to `OFF` if you don't want those lines.

To replace it, subclass `MinimalLogger`, give the class a public parameterless constructor, and put its assembly-qualified type name in `akka.stdout-logger-class`.

> [!WARNING]
> A `MinimalLogger` isn't an actor. It can't use the `ActorSystem` or its extensions, because it runs while the `ActorSystem` is starting up and shutting down. Keep it as simple as writing a line to a stream. There's exactly one per `ActorSystem`, and it isn't interchangeable with the loggers in `akka.loggers`.

## Customizing the ILogMessageFormatter

An `ILogMessageFormatter` turns a template and its values into text. The default, `SemanticLogMessageFormatter`, handles both positional (`{0}`) and named (`{OrderId}`) placeholders, and most applications never need anything else; see [Semantic Logging](xref:semantic-logging).

Write your own when you need to change how every message renders. This one delegates to the default formatter and caps the length of the result:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Utilities/LoggingDocSpec.cs?name=custom-formatter)]

Register it with `akka.logger-formatter`, which takes an assembly-qualified type name. The class needs a public parameterless constructor:

```hocon
akka.logger-formatter = "MyApp.Logging.TruncatingLogMessageFormatter, MyApp"
```

With Akka.Hosting, call `setup.WithDefaultLogMessageFormatter<TruncatingLogMessageFormatter>()` inside `ConfigureLoggers`. The method is marked obsolete because the default formatter no longer needs replacing, but it's still how you plug in a custom one.

A formatter only changes rendered text: the stdout line, the message text `LoggerFactoryLogger` hands to `ILogger`, and the text `EventFilter` falls back to. Structured property values pass through untouched, and Serilog and NLog render the text from the template themselves. Don't rely on a formatter to strip sensitive data out of your logs.

## Debug Logging

When you need to see inside the `ActorSystem`, Akka.NET can log extra events at `DEBUG` level. With Akka.Hosting, turn them on through `DebugOptions` in `ConfigureLoggers`, as [Troubleshooting with Debug Logging](xref:hosting-logging#troubleshooting-with-debug-logging) shows. The HOCON equivalent:

```hocon
akka {
  loglevel = DEBUG
  actor.debug {
    receive = on       # every message handled by actors that implement ILogReceive
    autoreceive = on   # PoisonPill, Kill and other auto-received messages
    lifecycle = on     # actor starts, restarts and stops
    fsm = on           # LoggingFSM events, transitions and timers
    event-stream = on  # EventStream subscription changes
    unhandled = on     # unhandled messages
  }
}
```

All of these default to `off`, and none of them log anything unless `akka.loglevel` is `DEBUG`.

`receive = on` only applies to actors that opt in by implementing `ILogReceive`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Utilities/LoggingDocSpec.cs?name=log-receive)]

Each message that actor processes produces a line like this:

```text
[DEBUG][...][akka://OrderSystem/user/audited] received handled message hello from akka://OrderSystem/user/importer
```

Turn these settings off again once you've found the problem. On a busy system they produce more log volume than everything else combined.

## Filtering Log Messages

Running at `DEBUG` level is often the fastest way to find a problem, but some sources drown out everything else. Log filters drop events by their source or their content while keeping the rest. Available since v1.5.21.

With Akka.Hosting, add the rules with `WithLogFilter`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Utilities/LoggingDocSpec.cs?name=log-filter-hosting)]

Without Akka.Hosting, build the rules with a `LogFilterBuilder` and pass them to the `ActorSystem` as part of its `ActorSystemSetup`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Utilities/LoggingDocSpec.cs?name=log-filter-setup)]

There are two kinds of built-in rules:

* `ExcludeSource...` rules (`ExcludeSourceExactly`, `ExcludeSourceStartingWith`, `ExcludeSourceContaining`, `ExcludeSourceEndingWith`, `ExcludeSourceRegex`) match the event's `LogSource`. They're cheap, because the source is already a string; and
* `ExcludeMessage...` rules (`ExcludeMessageContaining`, `ExcludeMessageRegex`) match the rendered log line, the same text the stdout logger prints, so every event gets formatted before it's checked.

An event is dropped as soon as one rule returns `LogFilterDecision.Drop`. Once remoting is on, an actor's `LogSource` includes the node's address (`akka.tcp://OrderSystem@10.0.0.4:4053/user/order-import`), so match on the path rather than a full `akka://` prefix.

Filters are applied by the logger, not by the `EventStream`. `DefaultLogger`, the stdout logger and `SerilogLogger` apply them. `LoggerFactoryLogger` and `NLogLogger` don't, so with those loggers, filter in the logging framework itself, for example with `Microsoft.Extensions.Logging` category levels. A custom logger has to check `Context.System.Settings.LogFilter` itself.

For rules the built-in ones can't express, subclass `LogFilterBase`:

[!code-csharp[LogFilterBase](../../../src/core/Akka/Event/LogFilter.cs?name=LogFilterBase)]

Set `FilterType` to `LogFilterType.Source` if your rule only looks at the event's source, and to `LogFilterType.Content` if it looks at the message. Content rules receive the rendered message in `expandedMessage`, so the message is formatted once and shared by every rule instead of once per rule. Add the rule with `LogFilterBuilder.Add`.

## Further Reading

1. For the guided version, see Bootcamp: ["Akka.Hosting, Routers, and Dependency Injection"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting/), which routes Akka.NET's logs through `Microsoft.Extensions.Logging` with `AddLoggerFactory`.
2. [Semantic Logging](xref:semantic-logging) covers named templates, structured properties, custom loggers and testing log output.
3. [Logging with Microsoft.Extensions.Logging](xref:hosting-logging) covers `ILoggerFactory` integration and a production logging setup.
4. [Using Serilog for Akka.NET Logging](xref:serilog) covers the Akka.Logger.Serilog package.
5. [Testing Actor Systems](xref:testing-actor-systems) shows how to assert on log output with `EventFilter`.
