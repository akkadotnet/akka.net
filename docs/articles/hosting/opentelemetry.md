---
uid: hosting-opentelemetry
title: OpenTelemetry Trace Correlation
---

# OpenTelemetry Trace Correlation

You open a slow trace in your observability tool and want the log lines that were written while it ran. Logs from ASP.NET Core and `HttpClient` are there, tagged with the trace's `TraceId`. Logs from your actors aren't, even when the actor wrote them inside a span.

That's because Akka.NET logging is asynchronous. `ILoggingAdapter.Info` doesn't write anything: it publishes a `LogEvent` to the `EventStream`, and a logger actor writes it to its destination later, on a different thread. OpenTelemetry stamps each log record with `Activity.Current`, which is an `AsyncLocal` value. By the time the logger actor writes the record, `Activity.Current` belongs to the logger actor's thread, not to the actor that logged, so the record has no trace context or the wrong one.

Akka.Hosting fixes this for the OpenTelemetry logging pipeline with one call: `AddAkkaTraceCorrelation()`.

## How Trace Correlation Works

Correlation takes 3 steps, split between Akka.NET and Akka.Hosting:

1. When an actor creates a `LogEvent`, Akka.NET captures the `ActivityContext` of `Activity.Current` on the actor's thread and stores it on the event (available since Akka.NET v1.5.59);
2. Akka.Hosting's `LoggerFactoryLogger`, the logger actor that forwards Akka.NET logs to `Microsoft.Extensions.Logging`, includes that context in the log state as the `Akka.TraceId`, `Akka.SpanId`, and `Akka.TraceFlags` attributes; and
3. `AkkaTraceContextProcessor`, which `AddAkkaTraceCorrelation()` registers, copies those attributes onto the OpenTelemetry `LogRecord`'s own `TraceId`, `SpanId`, and `TraceFlags` before the record is exported.

The processor leaves a record alone if it already has a `TraceId`, and it only acts when both the trace and span IDs are present. Records from code outside Akka.NET pass through unchanged.

Besides the trace context, every log record from `LoggerFactoryLogger` carries the `ActorPath`, `LogSource`, `Thread`, and `Timestamp` of the original event, plus any named properties from the message template. You can filter on all of them in your log backend.

## What It Doesn't Do

Trace correlation attaches logs to a span that's already current when the actor logs. It doesn't create spans, and it doesn't carry trace context from one actor to another: `Tell` and `Ask` don't transport `Activity.Current`, so a span started in an ASP.NET Core request handler isn't current inside the actor that receives the message.

There are two ways to get a span that's current inside an actor:

1. Start one yourself in the actor's message handler, as shown in [Starting Spans Inside Actors](#starting-spans-inside-actors); or
2. Use instrumentation that restores trace context when a message is processed. Phobos, Petabridge's commercial OpenTelemetry instrumentation for Akka.NET, does this for actor messaging, Akka.Remote, and Akka.Persistence.

## Install

`AddAkkaTraceCorrelation()` ships in Akka.Hosting, which already depends on the OpenTelemetry SDK. Add the OTLP exporter, and the hosting extensions if you configure tracing through `IServiceCollection`:

```shell
dotnet add package Akka.Hosting
dotnet add package OpenTelemetry.Exporter.OpenTelemetryProtocol
dotnet add package OpenTelemetry.Extensions.Hosting
```

## Setup

The setup has two halves: add the processor to OpenTelemetry's logging pipeline, and send Akka.NET's logs into `Microsoft.Extensions.Logging` so that pipeline sees them:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ObservabilitySamples.cs?name=otel-logging-setup)]

Two things to note.

1. `AddAkkaTraceCorrelation()` has to come before any exporter. OpenTelemetry runs log processors in the order they're registered, so an exporter registered first sees each record before the trace context is applied.
2. `AddLoggerFactory()` is what routes `ILoggingAdapter` output through `ILogger`. Without it, Akka.NET logs go to its default console logger, never reach OpenTelemetry, and there's nothing for the processor to correlate. See [Logging](logging.md) for the rest of the `ConfigureLoggers` options.

## Exporting Over OTLP

We recommend exporting all three signals over OTLP to an OpenTelemetry Collector, and letting the Collector forward them to whichever backends you use. Your application then has one exporter and no vendor SDKs, and changing backends is a Collector configuration change instead of a redeploy.

For logs, call `AddOtlpExporter()` on the logger options, after `AddAkkaTraceCorrelation()`, where the comment in the sample above sits. For traces, call `AddOtlpExporter()` inside `services.AddOpenTelemetry().WithTracing(...)`, next to the `AddSource` calls for your own `ActivitySource` names. Prefer these per-signal exporter calls to the cross-cutting `UseOtlpExporter()`, because they keep the order of the log processors visible in your code.

The exporter reads its endpoint and protocol from the standard OpenTelemetry environment variables, so the same build runs against a local Collector, a sidecar, or a node-level agent:

```shell
OTEL_SERVICE_NAME=order-service
OTEL_EXPORTER_OTLP_ENDPOINT=http://otel-collector:4317
OTEL_EXPORTER_OTLP_PROTOCOL=grpc
```

The Collector listens on port 4317 for OTLP over gRPC and port 4318 for OTLP over HTTP. Use `http/protobuf` as the protocol with port 4318.

## Starting Spans Inside Actors

To trace work done inside an actor, give the actor an `ActivitySource` and start a span in its message handler. Any log line written while that span is current gets its trace context:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ObservabilitySamples.cs?name=otel-actor-span)]

A few things worth pointing out here:

* `StartActivity` returns `null` unless something listens to the source. Register the source name with `AddSource("OrderService.Payments")` on your tracer provider, or you get neither the span nor the correlation;
* The `using` declaration ends the span when the handler returns, so log only inside the handler. A log written from a `PipeTo` continuation or a later message runs after the span has ended and doesn't get its context; and
* This span starts a new trace, because `Activity.Current` is empty when the actor's message handler starts. To continue the sender's trace, put the sender's `ActivityContext` in the message and pass it as the `parentContext` argument of `StartActivity`.

## Akka.Streams Spans

Akka.Streams emits a span per stage, from an `ActivitySource` named `Akka.Streams`, for elements that enter a graph with trace context. Add `AddSource("Akka.Streams")` to your tracing configuration and stream stages appear in the same traces as the code that fed them. See [Stream Tracing with OpenTelemetry](../streams/stream-tracing.md) for what gets traced and what doesn't.

## Verify Correlation in a Test

You don't need a running Collector to check that your configuration correlates logs. Swap the exporter for a processor that records what it sees, and compare the log record's trace context with the span's:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ObservabilitySamples.cs?name=otel-correlation-test)]

The test registers the capturing processor after `AddAkkaTraceCorrelation()`, in the same position an exporter would take, so it sees exactly what an exporter would export. The tracer provider only exists to listen to the actor's `ActivitySource`, which is what makes `StartActivity` return a real span.

## What Can Go Wrong

1. Actor logs reach your backend without a `TraceId`. Check, in order: `AddLoggerFactory()` is configured; `AddAkkaTraceCorrelation()` comes before the exporter; the actor's `ActivitySource` is registered with `AddSource`; and the log line runs while the span is current, not in a continuation after it.
2. Akka.NET logs don't reach OpenTelemetry at all. `ConfigureLoggers` doesn't include `AddLoggerFactory()`, or the `ILogger` minimum level filters them out before the OpenTelemetry provider sees them.
3. A log record carries a `TraceId` but the trace is missing from your backend. The span was sampled out. The log record keeps the trace context either way, so check your sampler before you blame the logs.
4. Logs written through Serilog or another provider don't get correlated. The processor is part of the OpenTelemetry logging pipeline only. Other `ILogger` providers receive `Akka.TraceId` and `Akka.SpanId` as ordinary structured properties, which you can map in that provider's configuration.

## Further Reading

1. For the guided version of wiring Akka.NET logs into `Microsoft.Extensions.Logging`, see Bootcamp: ["Akka.Hosting, Routers, and Dependency Injection"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting/).
2. [Logging](logging.md) covers `ConfigureLoggers`, log levels, and log filtering.
3. [Stream Tracing with OpenTelemetry](../streams/stream-tracing.md) covers the `Akka.Streams` activity source.
4. [Health Checks](health-checks.md) covers liveness and readiness probes, the other half of running Akka.NET in production.
5. ["The Easiest Way to Do OpenTelemetry in .NET: OTLP + Collector"](https://petabridge.com/blog/easiest-opentelemetry-dotnet-otlp-collector/) walks through Collector configuration and deployment patterns.
6. ["Visualize Your Akka.Streams Graphs with OpenTelemetry"](https://petabridge.com/blog/akkadotnet-streams-opentelemetry-tracing/) shows stream tracing against a production application, with a video walkthrough.
