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

type IOutcomePayload = interface end

[<AkkaSerializable(Manifest = "outcome-payload")>]
type OutcomePayload =
    { [<AkkaField(1)>] Count: int }
    interface IOutcomePayload

[<AkkaSerializable(Manifest = "core-values")>]
type CoreValues =
    | Maybe of string option
    | MaybeValue of int voption
    | Outcomes of Result<int option, string> list
    | Done of unit
    | Pair of (int * string)
    | StructPair of struct (int * string)
    | LongTuple of (int * int * int * int * int * int * int * int)
    | TupleOutcome of Result<struct (int * string), string>
    | InterfaceOutcome of Result<IOutcomePayload, string>
    interface IProtocol

type WideEnum = Wide = 0UL

[<AkkaSerializable(Manifest = "invalid-option")>]
type InvalidOption = { [<AkkaField(1)>] Value: WideEnum option }

[<AkkaSerializable(Manifest = "invalid-value-option")>]
type InvalidValueOption = { [<AkkaField(1)>] Value: WideEnum voption }

[<AkkaSerializable(Manifest = "invalid-result")>]
type InvalidResult = { [<AkkaField(1)>] Value: Result<int, WideEnum> }

[<AkkaSerializable(Manifest = "invalid-tuple")>]
type InvalidTuple = { [<AkkaField(1)>] Value: int * WideEnum }

[<AkkaSerializable(Manifest = "protocol-envelope")>]
type ProtocolEnvelope =
    { [<AkkaField(1)>] Payload: IProtocol }
    interface IProtocol

type ISpaced = interface end

[<AkkaSerializable>]
type ``Odd Record`` = { [<AkkaField(1)>] Value: int }

[<AkkaSerializable>]
type ``Odd Union`` =
    | ``Two Words`` of value: int
    | Plain

[<AkkaSerializable(Manifest = "spaced")>]
type Spaced =
    { [<AkkaField(1)>] Record: ``Odd Record``
      [<AkkaField(2)>] Union: ``Odd Union`` }
    interface ISpaced
