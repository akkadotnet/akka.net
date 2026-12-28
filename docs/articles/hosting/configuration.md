---
uid: hosting-configuration
title: Microsoft.Extensions.Configuration Integration
---

# Microsoft.Extensions.Configuration Integration

The same build of your service runs on a laptop, in CI and on three nodes in Kubernetes, and each one needs a different hostname, port, seed node list and set of roles. You don't want a different build for each. You want to set those values in `appsettings.{Environment}.json` and environment variables, like every other setting in a .NET application.

Akka.Hosting gives you two ways to do that:

1. Bind a settings class with the options pattern, including Akka.Hosting's own option types such as `RemoteOptions` and `ClusterOptions`, and pass the result to the `AkkaConfigurationBuilder`; or
2. Convert an `IConfiguration` section straight into HOCON with `AddHocon`.

Use the options pattern for the settings you decide to expose: they're typed, validated when the host starts, and easy to test. Use the HOCON adapter when you need to set an arbitrary Akka.NET setting from outside the application, such as a failure detector threshold that has no typed option.

## Bind Settings With IOptions

Start with a settings class. Akka.Hosting's option types are plain classes with public setters, so they can be properties of your own settings class:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ConfigurationSamples.cs?name=settings-class)]

Here's the matching `appsettings.json` section:

```json
{
  "AkkaSettings": {
    "Remote": {
      "HostName": "0.0.0.0",
      "Port": 8081,
      "PublicHostName": "localhost"
    },
    "Cluster": {
      "Roles": [ "orders" ],
      "SeedNodes": [ "akka.tcp://OrdersSystem@localhost:8081" ]
    }
  }
}
```

The property names under `Remote` and `Cluster` are the property names of `RemoteOptions` and `ClusterOptions`. Leave `ClusterOptions.SplitBrainResolver` out of JSON: its type is abstract, so the binder can't create it. Set it in code instead.

Use a section name other than `akka`. The [HOCON adapter](#feeding-iconfiguration-into-hocon) reads the `akka` section, and configuration keys are case-insensitive, so a section named `Akka` would be read by both.

### Validate at Startup

Next, add a validator. A misconfigured node should fail at startup with a message that names the bad setting, not start up and then fail to join the cluster:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ConfigurationSamples.cs?name=settings-validation)]

Then register the settings and turn them into Akka.Hosting calls:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ConfigurationSamples.cs?name=settings-registration)]

What this does:

1. `AddOptionsWithValidateOnStart<AkkaSettings>()` registers `IOptions<AkkaSettings>` and runs every `IValidateOptions<AkkaSettings>` when the host starts, so an invalid value stops the application before Akka.NET starts;
2. `BindConfiguration("AkkaSettings")` fills the class from the `AkkaSettings` section of whatever configuration sources the host has; and
3. `WithAkkaSettings` passes the bound options to `WithRemoting` and `WithClustering`, the same methods you'd call with hard-coded values.

### Use the Settings in AddAkka

The `AddAkka` overload that takes `(builder, serviceProvider)` runs when the host starts, after configuration is loaded, so it can resolve the bound settings:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ConfigurationSamples.cs?name=options-program)]

`Host.CreateApplicationBuilder` already reads `appsettings.json`, `appsettings.{Environment}.json`, environment variables and command-line arguments, as does ASP.NET Core's `WebApplication.CreateBuilder`. A bare `new HostBuilder()` reads none of them. Add the sources yourself with `ConfigureAppConfiguration`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ConfigurationSamples.cs?name=host-builder-sources)]

In a console or worker project, also make sure `appsettings.json` gets copied to the output folder. The Web SDK does this for you; other project types need:

```xml
<ItemGroup>
  <Content Include="appsettings.json" CopyToOutputDirectory="PreserveNewest" />
</ItemGroup>
```

Actors can use the same settings. An actor created with `resolver.Props<T>()` can take `IOptions<T>` in its constructor like any other dependency. See [Dependency Injection with Akka.Hosting](dependency-injection.md).

### Test the Binding

Because the settings flow through an extension method, a test can feed it the same keys your deployment uses and read back the HOCON it produces, without starting an `ActorSystem` or opening a socket:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ConfigurationSamples.cs?name=settings-test)]

## Override Settings Per Environment

Configuration sources are layered, and a later source wins for any key it sets. With the default host builders the order is:

1. `appsettings.json`;
2. `appsettings.{Environment}.json`, where the environment name comes from `DOTNET_ENVIRONMENT` (or `ASPNETCORE_ENVIRONMENT` in ASP.NET Core) and defaults to `Production`;
3. Environment variables; and
4. Command-line arguments.

Environment variables use `__` (double underscore) as the section separator, because most shells don't allow `:` in variable names. Names are case-insensitive, and array entries are addressed by index. Here's how a Kubernetes pod would override the settings above:

```shell
AkkaSettings__Remote__PublicHostName=orders-1.orders.default.svc.cluster.local
AkkaSettings__Cluster__SeedNodes__0=akka.tcp://OrdersSystem@orders-0.orders.default.svc.cluster.local:8081
AkkaSettings__Cluster__SeedNodes__1=akka.tcp://OrdersSystem@orders-1.orders.default.svc.cluster.local:8081
```

Property names must match exactly here: `PublicHostName`, not `public_hostname`. The underscore-to-dash rule below belongs to the HOCON adapter, not to options binding.

Arrays merge by index across sources. If `appsettings.json` lists 3 seed nodes and an environment variable sets only `SeedNodes__0`, the node ends up with your new first entry plus the second and third entries from the JSON file. Override every entry, or keep lists that vary per environment out of `appsettings.json`.

## Feeding IConfiguration Into HOCON

Sometimes you need to change an Akka.NET setting that you never exposed through a settings class, such as `akka.cluster.failure-detector.acceptable-heartbeat-pause` on one overloaded environment. The HOCON adapter lets operators set any HOCON key under `akka` from `appsettings.json` or an environment variable, without a code change:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ConfigurationSamples.cs?name=hocon-adapter)]

`AddHocon(IConfiguration configuration, HoconAddMode addMode, bool normalizeKeys = true)` converts the section into a HOCON `Config` and merges it like any other HOCON. Here it's the last call and uses `HoconAddMode.Prepend`, so values from configuration override the typed calls above it. Use `HoconAddMode.Append` instead if configuration should only supply defaults that your code can override. [Choosing a HoconAddMode](configuration-builder.md#choosing-a-hoconaddmode) explains the precedence rules.

With that in place, these environment variables:

```shell
AKKA__ACTOR__TELEMETRY__ENABLED=true
AKKA__REMOTE__DOT_NETTY__TCP__PUBLIC_HOSTNAME=orders-1.internal
AKKA__CLUSTER__SEED_NODES__0=akka.tcp://OrdersSystem@orders-1.internal:4055
AKKA__CLUSTER__SEED_NODES__1=akka.tcp://OrdersSystem@orders-2.internal:4055
AKKA__CLUSTER__SEED_NODE_TIMEOUT=5s
```

become this HOCON:

```hocon
akka {
  actor.telemetry.enabled = true
  remote.dot-netty.tcp.public-hostname = orders-1.internal
  cluster {
    seed-nodes = [
      "akka.tcp://OrdersSystem@orders-1.internal:4055",
      "akka.tcp://OrdersSystem@orders-2.internal:4055"
    ]
    seed-node-timeout = 5s
  }
}
```

The same settings can live in `appsettings.json` under an `akka` object, using HOCON's own key names:

```json
{
  "akka": {
    "cluster": {
      "min-nr-of-members": 3,
      "log-info": true
    }
  }
}
```

### How Keys Are Converted

The adapter applies 8 rules:

1. The section you pass becomes the root key: `GetSection("akka")` produces `akka { ... }`. Pass the section, not the whole `IConfiguration`, or every other key in your configuration (`Logging`, `AllowedHosts` and so on) ends up in your HOCON too;
2. `__` in an environment variable name separates sections. The environment variable provider handles this part, the same way it does for every .NET setting;
3. Keys are lower-cased, so `AKKA__CLUSTER__ROLES__0` and `akka:cluster:roles:0` are the same key. Values keep their case;
4. Every `_` in a key becomes `-`. That's how `SEED_NODES` turns into `seed-nodes` and `DOT_NETTY` into `dot-netty`, since environment variable names can't contain dashes. It applies to keys from every source, JSON included;
5. A `.` inside a key splits it into nested HOCON objects, so `"cluster.roles"` inside the `akka` JSON object means `akka.cluster.roles`. A key segment wrapped in double quotes stays one key;
6. A section whose children are all named with integers (`0`, `1`, `2` ...) becomes a HOCON array;
7. JSON `true` and `false` become HOCON `on` and `off`; and
8. Values are copied as-is, so each one must already be a valid HOCON value. Durations in particular use HOCON syntax, such as `5s` or `500ms`. A .NET-style `00:00:05` can't be parsed, and Akka.NET throws a `FormatException` when it reads the setting.

This test sets the environment variables above and checks what the adapter produced:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ConfigurationSamples.cs?name=env-var-adapter-test)]

### Keys That Must Keep Their Case

Rule 3 is a problem for the few HOCON keys that are case-sensitive, mainly `serialization-bindings`, whose keys are .NET type names. Pass `normalizeKeys: false` to keep keys exactly as written:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ConfigurationSamples.cs?name=hocon-adapter-preserve-case)]

With normalization off, nothing is lower-cased, so every key has to be written in the exact case HOCON expects, and a key containing dots must be wrapped in escaped double quotes:

```json
{
  "akka": {
    "actor": {
      "serializers": {
        "order-events": "MyApp.Serialization.OrderEventSerializer, MyApp"
      },
      "serialization-bindings": {
        "\"MyApp.Messages.OrderPlaced, MyApp\"": "order-events"
      }
    }
  }
}
```

Two limits apply. Rule 4 still runs, so a type name that contains `_` can't be expressed this way. And most shells don't accept double quotes in environment variable names, so keep these keys in JSON. For serializers, [`WithCustomSerializer`](configuration-builder.md#registering-serializers-with-withcustomserializer) avoids both problems, because it binds real types instead of type-name strings.

## What Can Go Wrong

### An Environment Variable Has No Effect

Check these 3 causes in order:

1. The key doesn't exist. Akka.NET ignores HOCON keys it doesn't recognize, so a misspelled key fails silently. `AKKA__ACTOR__TELEMETRY__ENABLE` sets `akka.actor.telemetry.enable`, which nothing reads, because the real key is `enabled`. Compare your key names against the [HOCON configuration reference](../configuration/config.md);
2. The variable feeds the wrong mechanism. `AKKA__*` variables only reach Akka.NET through the HOCON adapter, and `AkkaSettings__*` variables only reach your options class. If you never call `AddHocon` with the `akka` section, `AKKA__*` variables do nothing; and
3. Something added later overrode it. A typed `With*` call made after an adapter call that used `Prepend` wins over it, and an adapter call with `Append` loses to everything.

To see the configuration the `ActorSystem` actually started with, set `LogConfigOnStart = true` inside `ConfigureLoggers`. Akka.NET logs the full configuration at startup.

### Startup Fails With a FormatException

A duration or size has a .NET format instead of HOCON's. Change `00:00:05` to `5s`.

### Startup Fails With an OptionsValidationException

This is validation doing its job. The exception message lists every failed check, with the setting it names. Fix the values and start again.

### A List Has Extra Entries

A later source set some indexes of an array and an earlier source supplied the rest. See [Override Settings Per Environment](#override-settings-per-environment).

### Settings From the JSON File Are Ignored

Either the file isn't in the output folder, the host was built with `new HostBuilder()` and no configuration sources, or the environment name doesn't match the file name. Check `IHostEnvironment.EnvironmentName` at startup if `appsettings.Staging.json` isn't being picked up.

## Further Reading

1. For the guided version, see Bootcamp: ["Using IOptions and Microsoft.Extensions.Configuration"](https://petabridge.com/bootcamp/lessons/unit-1/msft-configuration/)
2. [The AkkaConfigurationBuilder API](configuration-builder.md)
3. [Configuring Akka.Remote With Akka.Hosting](remoting.md)
4. [Dependency Injection with Akka.Hosting](dependency-injection.md)
5. [Configuration](../configuration/config.md), the HOCON reference
6. [HOCON Syntax and Practices in Akka.NET](../configuration/hocon.md)
7. ["Akka.NET v1.5: No Hocon, No Lighthouse, No Problem"](https://petabridge.com/blog/akkadotnet-1.5-no-hocon-no-lighthouse-no-problem/)
8. ["Run Local Akka.NET Clusters with Aspire"](https://petabridge.com/blog/akkadotnet-aspire/)
9. ["Options pattern in .NET"](https://learn.microsoft.com/dotnet/core/extensions/options) and ["Configuration providers in .NET"](https://learn.microsoft.com/dotnet/core/extensions/configuration-providers) on Microsoft Learn
