---
uid: fsharp-serialization
title: Serializing F# Types
---

# Serializing F# Types

Keep your protocol in an F# class library. Add a small C# class library that references it and
declares the serializer. The C# compiler runs the Akka.Serialization.V2 generator, which reads the
F# types from the referenced assembly's metadata.

## 1. Define the F# Protocol

Reference the core Akka package from `Protocol.fsproj`. It contains `AkkaSerializable` and `AkkaField`.
Use matching Akka package versions in both projects.

```xml
<ItemGroup>
  <Compile Include="Protocol.fs" />
  <PackageReference Include="Akka" Version="..." />
</ItemGroup>
```

In `Protocol.fs`, define a marker interface and the messages it covers.

```fsharp
namespace Example.Protocol

open Akka.Serialization.V2

type IProtocol = interface end

[<AkkaSerializable>]
type Reading = { [<AkkaField(1)>] Celsius: int }

[<AkkaSerializable(Manifest = "sensor-event")>]
type SensorEvent =
    | Sampled of Reading
    | Idle
    interface IProtocol
```

Give each record field its own `AkkaField` number. Use `AkkaSerializable` on nested records and
unions as well. A message sent on its own implements the marker interface and declares a unique
`Manifest`. A nested type such as `Reading` can omit it.

## 2. Declare the C# Serializer

Reference the F# class library and the V2 package from `Protocol.Bridge.csproj`.

```xml
<ItemGroup>
  <ProjectReference Include="../Protocol/Protocol.fsproj" />
  <PackageReference Include="Akka.Serialization.V2" Version="..." />
</ItemGroup>
```

Declare a sealed partial class and choose a serializer ID unique to your application.

```csharp
using Akka.Actor;
using Akka.Serialization;
using Akka.Serialization.V2;
using Example.Protocol;

[AkkaSerializer<IProtocol>("sensor-protocol", 130001)]
public sealed partial class ProtocolSerializer : AkkaSerializer
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}
```

## 3. Bind the Serializer

Reference `Protocol.Bridge.csproj` from your application. Register the generated factory when
you create the actor system. The factory binds `IProtocol` to `ProtocolSerializer`.

```fsharp
open System.Collections.Immutable
open Akka.Actor
open Akka.Actor.Setup
open Akka.Serialization

let serialization =
    SerializationSetup.Create(fun system ->
        ImmutableHashSet.Create(ProtocolSerializer.CreateSerializerDetails(system)))

let system = ActorSystem.Create("sensors", BootstrapSetup.Create().And(serialization))
```

See [Getting Started](source-generated-serialization.md#getting-started) for HOCON and Akka.Hosting
registration.

## Discriminated Unions

Public reference and struct unions can have single, multiple, fieldless, or recursive cases. A
record can contain a union, and a union can contain a record. The generated code uses the public
`Tag` to select a case, reads its public properties, and reconstructs it through its public
factory or static case property.

* Each case name is its manifest inside the union payload. Keep that name and any top-level
  `Manifest` stable. A renamed or removed case can make stored messages unreadable.
* Reordering cases is safe because the wire format stores the case name. Readers need to know
  about a new case before writers start sending it.
* Case fields are numbered from 1 in declaration order. Keep each position and its type stable.
  To assign explicit field numbers to an evolving payload, use an annotated record as the case's
  payload.

## FSharp.Core Types

* `list<'T>` and `Set<'T>` use MessagePack arrays. `Map<'Key, 'Value>` uses a MessagePack map.
  Their elements, keys, and values follow the V2 field rules.
* `option`, `voption`, `Result`, and `unit` require a formatter for each concrete CLR type you
  use. For example, register a formatter for `FSharpOption<int>` on the C# bridge.
  An `option` formatter should preserve the distinction between `None` and `Some null` when the
  payload can be null.
* F# reference and struct tuples also require a formatter. A numbered record is another way to
  represent a group of values.

See [Hand-Written Formatters](source-generated-serialization.md#hand-written-formatters) for
formatter registration and wire requirements.

Union representations with private or internal cases require a custom codec because the bridge
needs public access to their factories and payload getters. Unions compiled with a null case
(`UseNullAsTrueValue`) also require a custom codec because they lack the public instance `Tag`
used by generated union dispatch. A null case cannot be sent as a top-level Akka message.
