---
uid: custom-serialization
title: Custom serialization
---
# Custom Serialization

When a journal uses [Akka.NET serialization](xref:serialization), you can choose a serializer for
your events independently of the journal's storage format. Snapshots can use a separate binding.
Check which types your [storage plugin](xref:storage-plugins) passes to Akka serialization.

## Use a generated serializer for new events

In Akka.NET 1.6, add the `Akka.Serialization.V2` NuGet package to the project that declares the
serializer. The package includes the MessagePack source generator. Give the events a dedicated
interface so the binding applies only to that protocol. The binding applies wherever the actor
system serializes these events, including remoting.

```csharp
using System.Collections.Immutable;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Serialization;
using Akka.Serialization.V2;
```

[!code-csharp[Order event and serializer](../../../src/core/Akka.Docs.Tests/Persistence/GeneratedEventSerializationExample.cs?name=order-event)]

Choose a serializer ID that is unused in your actor system. Register the generated serializer
when you create the system. If you already use `SerializationSetup`, add the generated details
to the same set as your other serializers.

[!code-csharp[Register the order event serializer](../../../src/core/Akka.Docs.Tests/Persistence/GeneratedEventSerializationExample.cs?name=order-event-setup)]

Call `OrderEventSystem.Create()` to use the default configuration, or
combine the registration with your application's existing setup and persistence configuration.

Pass the `OrderPlaced` event to `Persist` as usual. A journal that calls the event serializer's
`ToBinary` method can use the generated serializer through its byte-array API. If the journal
serializes a `Persistent` envelope with Akka.Persistence's built-in serializer, the envelope
serializer looks up the binding for the event inside it. Leave the envelope binding in place.

If an [event adapter](xref:event-adapters) converts the event to another storage type in
`ToJournal`, bind the serializer to that type. The adapter's manifest and the serializer's
manifest serve different purposes. The generated serializer uses `order-placed-v1` to identify
the event when reading it back.

## Keep existing data readable

Changing a binding affects future writes. It does not rewrite stored events or snapshots.

1. Keep the serializers needed to read existing records registered under their original IDs.
   Keep the generated manifest and field numbers stable as you [evolve the schema](xref:source-generated-serialization#versioning-and-rolling-upgrades).
2. Deploy support for reading the new format to every reader, including projections, before
   enabling writes. Check that the journal and query plugins accept the generated string manifest.
3. Test recovery against a copy of existing data. Replay old and new events together, restore a
   snapshot and replay the events after it. If you need to roll back, verify that the rollback
   build can read the new records.

## Configure serializers with HOCON

You can also bind custom serializers to event and snapshot types in the application configuration.
Replace the example type and assembly names with your own.

```hocon
akka.actor {
  serializers {
    my-payload = "Docs.Persistence.MyPayloadSerializer, Docs.Persistence"
    my-snapshot = "Docs.Persistence.MySnapshotSerializer, Docs.Persistence"
  }
  serialization-bindings {
    "Docs.Persistence.MyPayload, Docs.Persistence" = my-payload
    "Docs.Persistence.MySnapshot, Docs.Persistence" = my-snapshot
  }
}
```
