---
uid: fsharp-serialization
title: Serializing F# Types
---

# Serializing F# Types

Keep your protocol in an F# class library. Add a small C# class library that references it and
declares the serializer. The C# compiler runs the Akka.Serialization.V2 generator, which reads the
F# types from the referenced assembly's metadata.

## 1. Define the F# Protocol

Reference `Akka.Serialization.V2.Abstractions` from `Protocol.fsproj`. It contains `AkkaSerializable` and `AkkaField`.
Use matching Akka package versions in both projects.

```xml
<ItemGroup>
  <Compile Include="Protocol.fs" />
  <PackageReference Include="Akka.Serialization.V2.Abstractions" Version="..." />
</ItemGroup>
```

In `Protocol.fs`, define a marker interface and the messages it covers.

```fsharp
namespace Example.Protocol

open Akka.Serialization.V2

type IProtocol = interface end

[<AkkaSerializable>]
type Reading =
    { [<AkkaField(1)>] Celsius: int option
      [<AkkaField(2)>] Check: Result<int, string>
      [<AkkaField(3)>] Coordinates: int * int }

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
using Akka.Serialization.V2;
using Example.Protocol;

[AkkaSerializer<IProtocol>("sensor-protocol", 130001)]
public sealed partial class ProtocolSerializer : AkkaSerializer;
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

With Akka.Hosting, pass the serializer type to `WithCustomSerializer`.

```fsharp
open Akka.Hosting
open Microsoft.Extensions.Hosting

let builder = Host.CreateApplicationBuilder()

builder.Services.AddAkka("sensors", fun akka ->
    akka.WithCustomSerializer<ProtocolSerializer>() |> ignore)
|> ignore
```

Generated serializers implement `ISerializerDetailsFactory`, and `WithCustomSerializer<TSerializer>()`
calls its `CreateSerializerDetails` factory. The overload is available in releases after
1.6.0-beta10. In C#, `WithCustomSerializer(ProtocolSerializer.CreateSerializerDetails)` does the
same thing.

In 1.6.0-beta10 and earlier, wrap the generated method in `Func<_, _>`:

```fsharp
akka.WithCustomSerializer(Func<_, _>(ProtocolSerializer.CreateSerializerDetails)) |> ignore
```

Open `System` for `Func`. F# converts lambdas and function values to delegate arguments, but it
doesn't convert a method name by itself. Without the wrapper, the call fails with
`error FS0002: This function takes too many arguments, or is used in a context where a function is
not expected`. A lambda also works:
`akka.WithCustomSerializer(fun system -> ProtocolSerializer.CreateSerializerDetails system)`.

See [Getting Started](source-generated-serialization.md#getting-started) for HOCON registration.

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
  F# supports `AkkaField` on record fields. Put a numbered record like `Reading` in the case
  payload when the field numbers must be independent of declaration order.

## FSharp.Core Types

The bridge generates codecs for these field types using the FSharp.Core reference from the F#
project. Type arguments follow the usual V2 rules and can nest, as in
`Result<int option, string> list`.

* `list<'T>` and `Set<'T>` use MessagePack arrays. `Map<'Key, 'Value>` uses a map.
* `None` writes `nil`. `Some value` writes a one-element array, so `Some null` writes
  `[nil]`.
* `voption` and `Result` use the union map `{1: case name, 2: payload map}`. A single case
  field uses key `1` and a fieldless case has an empty payload map.
* `unit` writes `nil` and reads as the F# unit value.
* Reference and struct tuples use positional arrays. For more than seven positions, the eighth
  entry contains the remaining positions in a nested array. Keep tuple arity, order, and types
  stable.

See [Hand-Written Formatters](source-generated-serialization.md#hand-written-formatters) for
formatter registration and wire requirements.

Union representations with private or internal cases require a custom codec because the bridge
needs public access to their factories and payload getters. Unions compiled with a null case
(`UseNullAsTrueValue`) also require a custom codec because they lack the public instance `Tag`
used by generated union dispatch. A null case cannot be sent as a top-level Akka message.
