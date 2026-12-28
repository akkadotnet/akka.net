---
uid: semantic-logging
title: Semantic Logging
---

# Semantic Logging

A log line like `Charged order order-1234 42.50 USD` reads fine in a console. It's much less useful in a log store: to find every charge for one order, or to total the charges per currency, you end up writing regular expressions against free text.

Semantic logging, also called structured logging, keeps the values apart from the text. The log event carries `OrderId`, `Amount` and `Currency` as named properties, and Seq, Elasticsearch, Application Insights or any OpenTelemetry backend can index and query them.

Akka.NET supports this out of the box (available since v1.5.57). You write message templates with named placeholders in ordinary `ILoggingAdapter` calls, and Akka.NET passes the property names and values through to whichever logger you've configured. There's no extra package or setting to turn on.

## Writing Semantic Log Messages

Put a name in braces for each value, then pass the values in the same order:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Utilities/SemanticLoggingDocSpec.cs?name=semantic-actor)]

A few things worth pointing out here:

* Values bind to placeholders by position, not by name. The name only labels the property, so passing `(amount, orderId)` to `"{OrderId} {Amount}"` gives you an `OrderId` property that holds the amount.
* Format specifiers and alignment work the way they do in `string.Format`: `{Amount:N2}`, `{Name,10}`, `{Name,-10}`. They change the rendered text, not the property, which keeps the original value.
* Pass an exception as the first argument, before the template. It becomes the event's `Cause`, and loggers record it as the entry's exception rather than as a property.
* Write `{{` and `}}` for literal braces.
* The generic overloads take up to 6 values. Past that, pass the values as an `object[]`.
* Akka.NET's formatter doesn't support Serilog's destructuring operators (`{@Order}`, `{$Order}`): it renders the value's `ToString()`. Only `SerilogLogger` passes them through to Serilog. Log the fields you need as separate properties, so every logger sees them.

Three rules keep those properties useful:

1. Use names, not positions. `{0}` and `{1}` still work, but they produce properties named `0` and `1`, which nobody can query. Pick one name per concept, such as `OrderId`, and use it everywhere, so a single query finds every line about one order;
2. Don't build the message with string interpolation. `_log.Info($"Charged order {charge.OrderId}")` formats the string before Akka.NET sees it, so there are no properties, and the string gets built even when `Info` is turned off. With a template, Akka.NET checks the log level before it creates anything; and
3. Don't mix named and positional placeholders in one template. The formatter decides from the first placeholder whether the whole template is positional or named. A template that starts with `{0}` goes to `string.Format`, which rejects `{OrderId}`, and the line renders as `[INVALID LOG FORMAT] ...`.

## What Changed for Existing Log Statements?

In v1.5.57, `SemanticLogMessageFormatter` replaced `DefaultLogMessageFormatter` as the default `ILogMessageFormatter`. The formatter is what turns a template and its values into text: the line on the console, the text `EventFilter` falls back to, and the message text `LoggerFactoryLogger` hands to `ILogger`.

The short version: nothing you already had breaks, and named templates start working.

1. Positional templates (`"Processed {0} items"`) render exactly as before. The new formatter hands them to `string.Format`, just like the old one did;
2. Named templates (`"Processed {Count} items"`) now render. The old formatter also passed them to `string.Format`, which threw, so those lines came out as `[INVALID LOG FORMAT] str=[...], args=[...]`; and
3. A log call with a plain string and no values never goes through a formatter at all, so it's printed as written, braces included.

Named and positional templates differ in a few edge cases:

| Situation | Positional (`{0}`) | Named (`{OrderId}`) |
|---|---|---|
| A value is `null` | Renders as an empty string | Renders as `null` |
| Fewer values than placeholders | The whole line renders as `[INVALID LOG FORMAT] ...` | The unfilled placeholder stays in the text, for example `{Amount}` |
| More values than placeholders | Extra values are ignored | Extra values are ignored |
| Property names | `0`, `1`, ... | The names in the template |

If you set `akka.logger-formatter` to `Akka.Logger.Serilog.SerilogLogMessageFormatter`, or called `WithDefaultLogMessageFormatter<SerilogLogMessageFormatter>()` in Akka.Hosting, to get named templates working, you can remove it. `WithDefaultLogMessageFormatter` is marked obsolete; keep it only to plug in an `ILogMessageFormatter` of your own, as described in [Customizing the ILogMessageFormatter](xref:logging#customizing-the-ilogmessageformatter).

## How Do Properties Reach My Logging Backend?

When an actor logs with values, the `LogEvent` Akka.NET publishes doesn't contain a formatted string. Its `Message` is a `LogMessage` that keeps the template (`LogMessage.Format`) and the raw values, and nothing is formatted until a logger asks for the text. Each logger decides what to do with them:

| Logger | What happens to template properties |
|---|---|
| `DefaultLogger` (stdout, the default) | Renders the text. Context properties from `WithContext` are appended as `[Key=Value]` segments; template properties only appear inside the text. |
| `LoggerFactoryLogger` (Akka.Hosting) | Passes every property to `Microsoft.Extensions.Logging` as structured state, along with `{OriginalFormat}`. See [What Shows Up in Your Logs?](xref:hosting-logging#what-shows-up-in-your-logs). |
| `SerilogLogger` (Akka.Logger.Serilog) | Hands the template and the values straight to Serilog, which extracts the properties itself, and adds the context properties. See [Using Serilog for Akka.NET Logging](xref:serilog). |
| `NLogLogger` (Akka.Logger.NLog) | Builds an NLog `LogEventInfo` from the template and values, and copies every property into `LogEventInfo.Properties`. |

For an application on `Microsoft.Extensions.Hosting`, we recommend `LoggerFactoryLogger`: it sends Akka.NET's logs through the same `ILoggerFactory` as the rest of your application, so Serilog or NLog configured as the `Microsoft.Extensions.Logging` provider get the properties too. [Logging with Microsoft.Extensions.Logging](xref:hosting-logging) covers the setup.

Keep Akka.Logger.Serilog and Akka.Logger.NLog on the same version as Akka.NET. Their releases track Akka.NET's, and older versions don't forward context properties.

## Reading Properties in a Custom Logger

If you need to ship logs somewhere Akka.NET has no logger for, write your own. A logger is an actor that receives every `LogEvent` at or above the configured level. This one writes each event as a [logfmt](https://brandur.org/logfmt) line:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Utilities/SemanticLoggingDocSpec.cs?name=custom-logger)]

The extension methods in `Akka.Event.LogEventExtensions` read the properties:

| Method | Returns |
|---|---|
| `TryGetProperties(out properties)` | Template properties merged with `WithContext` and `BeginScope` properties. A context property wins when both use the same name. Returns `false` for a plain string message with no context. |
| `GetPropertyNames()` | The property names from the template, in order. Empty for a plain string message. |
| `GetTemplate()` | The template, or the message itself when it's a plain string. |
| `GetParameters()` | The raw values, in order. Empty for a plain string message. |

`LogMessage.PropertyNames` and `LogMessage.GetProperties()` give you the same thing for template properties alone, without the context. Names pair with values by position: when a call passes more values than the template has placeholders, or fewer, the extras on either side are left out. Both results are computed on first use and cached on the message, and parsed templates are cached as well, so calling them for every event is cheap.

Register the logger with `AddLogger<T>()`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Utilities/SemanticLoggingDocSpec.cs?name=custom-logger-setup)]

Three things every logger needs:

1. A public parameterless constructor, because Akka.NET creates loggers from their type;
2. `IRequiresMessageQueue<ILoggerMessageQueueSemantics>`, which gives the logger its dedicated mailbox. `AddLogger<T>()` won't compile without it; and
3. A `LoggerInitialized` reply to `InitializeLogger`. Akka.NET only subscribes the logger to log events after that reply. A logger that never replies never receives an event, and after `akka.logger-startup-timeout` (5 seconds by default) the `ActorSystem` logs a warning naming it.

Akka.NET doesn't apply [log filter](xref:logging#filtering-log-messages) rules before events reach a logger. Each logger checks them itself, which is what the `Settings.LogFilter` call in the sample does. Leave it out and your logger ignores every `LogFilterBuilder` rule.

Keep the logger fast. Every log event in the `ActorSystem` goes through its mailbox, so a logger that blocks on network I/O for each event will fall behind under load. Batch writes, or hand them off to a library that does.

Without Akka.Hosting, list the logger's assembly-qualified type name in HOCON:

```hocon
akka.loggers = ["MyApp.Logging.LogfmtLogger, MyApp"]
```

## Testing Semantic Log Output

`EventFilter` matches against the template first and the rendered text second, so you can assert on either:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Utilities/SemanticLoggingDocSpec.cs?name=semantic-event-filter)]

Match on the template when you can. The test then keeps passing when the values change, and it doesn't depend on the culture of the build server, which matters as soon as a template uses a format specifier like `{Amount:N2}`. Match on the rendered text when the value is what you're testing.

To check the property values themselves, subscribe the `TestActor` to the log events on the `EventStream` and inspect the `LogMessage`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Utilities/SemanticLoggingDocSpec.cs?name=semantic-properties-test)]

Two things to note. Events below the `ActorSystem`'s log level are never created, so the test sets `akka.loglevel` to the level it asserts on. And `EventFilter` only works while the TestKit's `TestEventListener` logger is configured, which it is by default; see [Asserting on Log Output With EventFilter](xref:testing-actor-systems#asserting-on-log-output-with-eventfilter).

## Further Reading

1. For the guided version of configuring loggers with Akka.Hosting, see Bootcamp: ["Akka.Hosting, Routers, and Dependency Injection"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting/).
2. [Logging](xref:logging) covers loggers, log levels, context enrichment and log filtering.
3. [Logging with Microsoft.Extensions.Logging](xref:hosting-logging) shows how semantic properties reach `ILoggerFactory` and how to configure logging for production.
4. [Using Serilog for Akka.NET Logging](xref:serilog) covers the Akka.Logger.Serilog package.
5. [Testing Actor Systems](xref:testing-actor-systems) covers `EventFilter` and the rest of the TestKit.
6. The [Message Templates specification](https://messagetemplates.org/) defines the template syntax Akka.NET, Serilog, NLog and `Microsoft.Extensions.Logging` share.
