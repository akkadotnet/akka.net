---
uid: akkadotnet-v16-whats-new
title: What's New in Akka.NET v1.6?
---

# What's New in Akka.NET v1.6?

Akka.NET v1.6 is in beta. Breaking changes are tracked in [`BREAKING_CHANGES_V1.6.md`](https://github.com/akkadotnet/akka.net/blob/dev/BREAKING_CHANGES_V1.6.md) in the repository root until v1.6.0 ships.

## Serialization V2 (Source-Generated MessagePack Serializers)

Serialization V2 lets you declare a message's wire schema with attributes and have a Roslyn source generator write the serializer at compile time. The generated code uses [MessagePack](https://msgpack.org/), does not use reflection, and registers serializers without runtime type scanning, which suits AOT and trimming. The full reference is [Source-Generated MessagePack Serialization](xref:source-generated-serialization).

### How It Works

You mark a message with `[AkkaSerializable]` and give each field an index with `[AkkaField(n)]`. Both attributes live in the core `Akka` assembly, so a project that only declares message contracts does not need to reference `Akka.Serialization.V2`. They keep the `Akka.Serialization.V2` namespace, and `Akka.Serialization.V2` forwards them, so code built against earlier betas still resolves them. You declare the serializer as a `sealed partial class` deriving from `AkkaSerializer`. `AkkaSerializer`, `[AkkaSerializer<T>]` and the generator come from the `Akka.Serialization.V2` package.

```csharp
using Akka.Actor;
using Akka.Serialization;
using Akka.Serialization.V2;

public interface IOrderProtocol
{
}

[AkkaSerializable(Manifest = "submit-order-v1")]
public sealed record SubmitOrder(
    [property: AkkaField(0)] string OrderId,
    [property: AkkaField(1)] Guid CustomerId) : IOrderProtocol;

[AkkaSerializer<IOrderProtocol>("orders", 120001)]
public sealed partial class OrderSerializer : AkkaSerializer
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}
```

You register your own serializers with `CreateSerializerDetails`, either through `SerializationSetup` or Akka.Hosting's `WithCustomSerializer`. You can also register one through the classic `akka.actor.serializers` HOCON blocks. HOCON registration needs dynamic type loading, so AOT apps should use `CreateSerializerDetails`. See [Registering the Serializer](xref:source-generated-serialization#registering-the-serializer) and [HOCON Registration](xref:source-generated-serialization#hocon-registration).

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

The Cluster protocol messages and cluster router pools now have a generated V2 serializer with id 45. It supersedes the legacy Cluster serializer, id 5. A built-in serializer that replaces a legacy one sits behind one switch, off by default. Today that is only the Cluster serializer.

```hocon
akka.actor.serialization-v2 = off
```

Set it to `on` and the V2 serializer takes over the bindings of the legacy serializer it replaces. The legacy serializer stays registered, so a node reads both formats whatever the setting is. Turn the switch on only once every node in the cluster runs a version that includes the Cluster V2 serializer (id 45). To roll back, turn it off. A type you bind yourself in `serialization-bindings` keeps your binding. Akka.Hosting's `WithSerializationV2()` turns the switch on. With it on, `akka.cluster.use-legacy-heartbeat-message` is ignored and a warning is logged. See the [serializer id table](xref:serializer-codes).

The Akka.Persistence serializers keep writing the same bytes. They now wrap the event or snapshot payload instead of copying it into the envelope.

### Performance

Generated serializers compute an exact size hint when one can be computed, so callers that pre-size a buffer avoid reallocating it. Messages with no fields have a fast path. A fieldless type that declares a static `Instance` of its own type is read back as that instance, so make it immutable. The built-in serializers also skip several payload copies they used to make.
