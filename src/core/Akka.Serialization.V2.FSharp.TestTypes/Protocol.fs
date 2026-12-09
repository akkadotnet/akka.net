namespace Akka.Serialization.V2.FSharp.TestTypes

open Akka.Serialization.V2

type IProtocol = interface end

[<AkkaSerializable>]
type Address = { [<AkkaField(1)>] City: string }

[<AkkaSerializable(Manifest = "person")>]
type Person =
    { [<AkkaField(1)>] Name: string
      [<AkkaField(2)>] Address: Address }
    interface IProtocol

[<AkkaSerializable(Manifest = "event")>]
type Event =
    | Created of person: Person * revision: int
    | Heartbeat
    interface IProtocol

[<AkkaSerializable>]
type TokenValue = { [<AkkaField(1)>] Value: string }

[<AkkaSerializable>]
type Token =
    | Token of TokenValue

[<AkkaSerializable>]
type Chain =
    | End
    | Link of head: int * tail: Chain

[<Struct; AkkaSerializable(Manifest = "position")>]
type Position =
    | Unknown
    | Absolute of x: int * y: int
    | Relative of z: int * x: int
    interface IProtocol

[<AkkaSerializable(Manifest = "nested")>]
type Nested =
    { [<AkkaField(1)>] Event: Event
      [<AkkaField(2)>] Token: Token
      [<AkkaField(3)>] Chain: Chain
      [<AkkaField(4)>] Position: Position
      [<AkkaField(5)>] History: Event array }
    interface IProtocol

[<AkkaSerializable(Manifest = "opaque")>]
type Opaque = private Hidden of int

[<AkkaSerializable(Manifest = "null-union"); CompilationRepresentation(CompilationRepresentationFlags.UseNullAsTrueValue)>]
type NullUnion =
    | Missing
    | Present of int

type IOriginal = interface end
type IReordered = interface end

[<AkkaSerializable(Manifest = "versioned")>]
type Original =
    | Stop
    | Move of dx: int * dy: int
    interface IOriginal

[<AkkaSerializable(Manifest = "versioned")>]
type Reordered =
    | Move of dx: int * dy: int
    | Stop
    interface IReordered

[<AkkaSerializable(Manifest = "collections")>]
type Collections =
    { [<AkkaField(1)>] Queue: Event list
      [<AkkaField(2)>] Lookup: Map<string, Event list>
      [<AkkaField(3)>] Members: Set<int> }
    interface IProtocol

[<AkkaSerializable(Manifest = "core-values")>]
type CoreValues =
    | CoreValues of maybe: int option * maybeValue: int voption * outcome: Result<int, string> * doneValue: unit


[<AkkaSerializable(Manifest = "protocol-envelope")>]
type ProtocolEnvelope =
    { [<AkkaField(1)>] Payload: IProtocol }
    interface IProtocol
