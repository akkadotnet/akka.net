---
uid: akkadotnet-v16-whats-new
title: What's New in Akka.NET v1.6?
---

# What's New in Akka.NET v1.6?

Akka.NET v1.6 is in beta. Breaking changes are tracked in [`BREAKING_CHANGES_V1.6.md`](https://github.com/akkadotnet/akka.net/blob/dev/BREAKING_CHANGES_V1.6.md) in the repository root until v1.6.0 ships.

## Ask Timeout

`Ask(message)` uses `akka.actor.ask-timeout`. Its default is `infinite`, as in v1.5. If you relied on the five-second default in a v1.6 preview, set `akka.actor.ask-timeout = 5s` or use `WithActorAskTimeout(TimeSpan.FromSeconds(5))` in Akka.Hosting.

`Ask(message, token)` now ignores the configured timeout. To keep both the configured timeout and caller cancellation, use `Ask(message, timeout: null, cancellationToken: token)`. If the token never cancels, including when you pass `CancellationToken.None`, a missing reply can leave a token-only call waiting indefinitely.

## Types Need a Serializer Binding

A type without a serializer binding can no longer be sent to another node or persisted. Akka.NET v1.5 wrote such types with Newtonsoft.Json; v1.6 throws a `SerializationException` that names the type. Plain values such as `string`, `int` and `Guid` still work, and data that is already stored can still be read.

Give your messages a [source-generated serializer](xref:source-generated-serialization), or set `akka.actor.serialization-settings.allow-unregistered-types = true` (`WithStrictSerialization(false)` in Akka.Hosting) to keep the old behavior. If you bound `System.Object` to a serializer such as Hyperion, you need that setting too. See [Unregistered Types](xref:serialization#unregistered-types).

## Serialization V2 (Source-Generated MessagePack Serializers)

Serialization V2 lets you declare a message's wire schema with attributes and have a Roslyn source generator write the serializer at compile time. The generated code uses [MessagePack](https://msgpack.org/), does not use reflection, and registers serializers without runtime type scanning, which suits AOT and trimming. The full reference is [Source-Generated MessagePack Serialization](xref:source-generated-serialization).

### How It Works

You mark a message with `[AkkaSerializable]` and give each field an index with `[AkkaField(n)]`. Both attributes live in the core `Akka` assembly, so a project that only declares message contracts does not need to reference `Akka.Serialization.V2`. They keep the `Akka.Serialization.V2` namespace, and `Akka.Serialization.V2` forwards them, so code built against earlier betas still resolves them. You declare the serializer as a `sealed partial class` deriving from `AkkaSerializer`. `AkkaSerializer`, `[AkkaSerializer<T>]` and the generator come from the `Akka.Serialization.V2` package.

```csharp
using Akka.Serialization.V2;

public interface IOrderProtocol
{
}

[AkkaSerializable(Manifest = "submit-order-v1")]
public sealed record SubmitOrder(
    [property: AkkaField(0)] string OrderId,
    [property: AkkaField(1)] Guid CustomerId) : IOrderProtocol;

[AkkaSerializer<IOrderProtocol>("orders", 120001)]
public sealed partial class OrderSerializer : AkkaSerializer;
```

You register your own serializers with the generated `CreateSerializerDetails` factory, either through `SerializationSetup` or Akka.Hosting's `WithCustomSerializer`. You can also register one through the classic `akka.actor.serializers` HOCON blocks. HOCON registration needs dynamic type loading, so AOT apps should use `CreateSerializerDetails`. See [Registering the Serializer](xref:source-generated-serialization#registering-the-serializer) and [HOCON Registration](xref:source-generated-serialization#hocon-registration).

Field indexes are the wire contract. Never renumber or reuse one. See [Field Indexes Are the Wire Contract](xref:source-generated-serialization#field-indexes-are-the-wire-contract).

### Writing Messages

`[AkkaField]` works on properties and on public or internal fields. A `readonly` field is filled in through a constructor parameter with the same name. A class also serializes the `[AkkaField]` members it inherits from its base classes, and the base class does not need `[AkkaSerializable]`.

Earlier 1.6 betas ignored inherited members, so a type that inherits `[AkkaField]` members now writes different bytes. If you have such types, read [Inherited Members](xref:source-generated-serialization#inherited-members). It includes a [migration prompt for coding agents](xref:source-generated-serialization#migration-prompt-for-coding-agents) that you can paste into an agent working in your repository.

`IImmutableList<T>`, `IImmutableSet<T>` and `IImmutableDictionary<TKey,TValue>` now work as fields and read back as `ImmutableList`, `ImmutableHashSet` and `ImmutableDictionary` with default comparers. `Akka.Util.Option<T>` works as a field and writes the same bytes as `T?`. A union type (an interface, abstract class, closed hierarchy or C# `union`) can now be a collection element or a dictionary value, but not a dictionary key. See [Supported Field Types](xref:source-generated-serialization#supported-field-types) and [Unions as Collection Elements](xref:source-generated-serialization#unions-as-collection-elements).

### Null and Missing Fields

When nullable annotations are enabled, a reference-typed field that is not declared nullable cannot be null on write. The generated serializer throws a `SerializationException` that names the message type and the member. Earlier 1.6 betas wrote nil instead. If null is a valid value, declare the field `T?`. On read, a nil value always comes back as null, so data that is already stored can still be recovered. See [Nullable Fields](xref:source-generated-serialization#nullable-fields).

A field added to a message later needs a default or a `?`. If its constructor parameter has a default, older data that lacks the field reads as that default:

```csharp
[AkkaSerializable(Manifest = "order-placed")]
public sealed record OrderPlaced(
    [property: AkkaField(1)] string OrderId,
    [property: AkkaField(2)] int Retries = 3) : IOrderProtocol;   // added later; old data reads as 3
```

Property initializers don't count, the parameter type must match the field type, and a `null` default on a non-nullable field is ignored. A key present with an explicit nil still reads as null. Without a default or a nullable type, reading old data that lacks the key throws. Writes are unchanged, because the actual value is always written. See [Versioning and Rolling Upgrades](xref:source-generated-serialization#versioning-and-rolling-upgrades).

### Built-in Serializers

The Cluster protocol messages and cluster router pools now have a generated V2 serializer with id 45. It supersedes the legacy Cluster serializer, id 5. Built-in serializers that supersede legacy serializers share a switch that is off by default.

```hocon
akka.actor.serialization-v2 = off
```

Set it to `on` and each V2 serializer takes over the bindings of the legacy serializer it replaces. The legacy serializer stays registered, so a node reads both formats whatever the setting is. Turn the switch on only once every peer runs a version that can read the V2 formats you use. To roll back, turn it off. A type you bind yourself in `serialization-bindings` keeps your binding. Akka.Hosting's `WithSerializationV2()` turns the switch on. With it on, `akka.cluster.use-legacy-heartbeat-message` is ignored and a warning is logged. See the [serializer id table](xref:serializer-codes).

Akka.Remote actor selections use legacy Protobuf id 6 by default. With the switch on, they use MessagePack id 46, and remote `**` selections work only with this format. Both formats are readable on upgraded peers. To pin the selection wrapper to id 6, bind `"Akka.Actor.ActorSelectionMessage, Akka"` to `akka-containers`. The application payload keeps its own serializer binding.

Akka.Remote system messages, DeathWatch included, use Protobuf id 22 by default and MessagePack id 62 with the switch on. To keep writing id 22, bind `"Akka.Dispatch.SysMsg.SystemMessage, Akka"` to `akka-system-msg`.

The switch also moves the default DistributedData replicator from `/user/ddataReplicator` to `/system/ddataReplicator`. See [Distributed Data](xref:distributed-data).

The Akka.Persistence serializers keep writing the same bytes. They now wrap the event or snapshot payload instead of copying it into the envelope.

### Performance

Generated serializers compute an exact size hint when one can be computed, so callers that pre-size a buffer avoid reallocating it. Messages with no fields have a fast path. A fieldless type that declares a static `Instance` of its own type is read back as that instance, so make it immutable. The built-in serializers also skip several payload copies they used to make.

## Akka.Hosting Configuration

Akka.Hosting can turn on Serialization V2 and configure Artery remoting without HOCON.

`WithSerializationV2()` sets `akka.actor.serialization-v2 = on`, so the built-in V2 serializers take over from the legacy ones they replace. The rollout rules in [Built-in Serializers](#built-in-serializers) apply.

`WithArteryRemoting` makes Artery the remoting transport. It takes either a delegate that configures `ArteryRemoteOptions` or an `ArteryRemoteOptions` instance, so you can bind the options from `Microsoft.Extensions.Configuration`:

```csharp
var artery = configuration.GetSection("Akka:Artery").Get<ArteryRemoteOptions>()
    ?? new ArteryRemoteOptions();

builder
    .WithSerializationV2()
    .WithArteryRemoting(artery);
```

```json
{
  "Akka": {
    "Artery": {
      "HostName": "node1.internal",
      "Port": 25520,
      "BindHostName": "0.0.0.0",
      "MaximumFrameSize": 1048576,
      "TlsOptions": {
        "Mode": "Mutual",
        "Certificate": { "Folder": "/etc/akka/certs" },
        "PinnedThumbprints": [ "<peer certificate thumbprint>" ]
      }
    }
  }
}
```

`HostName` and `Port` are the address peers use to reach the node. `BindHostName` and `BindPort` set the local listener when it differs, for example a wildcard address behind NAT or in a container. The options also cover frame sizes, large-message destinations, the outbound queue size, and the handshake timeout. Properties you leave unset keep their HOCON values.

`TlsOptions` describes an Artery TLS profile with plain values: the mode, a certificate folder or store common name, and optional pinned thumbprints. Certificates from a folder or store are renewed without a restart. For custom trust callbacks, set `Tls` in code instead; it takes precedence over `TlsOptions`.

An actor system runs one remoting transport, so calling both `WithRemoting` and `WithArteryRemoting` on the same builder throws when the actor system starts. See [Migrating From DotNetty to Artery](xref:dotnetty-to-artery#configure-akkahosting) and [Artery TLS configuration](xref:akka-io-tls#use-tls-with-artery-remoting).
