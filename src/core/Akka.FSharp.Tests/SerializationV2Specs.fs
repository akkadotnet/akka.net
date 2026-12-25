//-----------------------------------------------------------------------
// <copyright file="SerializationV2Specs.fs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

/// Acceptance specs for Serialization V2 used from F#: an F# protocol, its generated C# bridge
/// serializer, and registration through core setup and Akka.Hosting.
module Akka.FSharp.Tests.SerializationV2Specs

open System.Collections.Immutable
open Akka.Actor
open Akka.Actor.Setup
open Akka.Configuration
open Akka.FSharp
open Akka.Hosting
open Akka.Serialization
open Akka.Serialization.V2.FSharp.Bridge
open Akka.Serialization.V2.FSharp.TestTypes
open Xunit
open Akka.TestKit
open Microsoft.Extensions.DependencyInjection

type private ProtocolEvent = Akka.Serialization.V2.FSharp.TestTypes.Event

let private ada = { Name = "Ada"; Address = { City = "London" } }

let private messages: obj list =
    [ ada
      ProtocolEvent.Created(ada, 42)
      ProtocolEvent.Heartbeat
      Position.Relative(3, 4) ]

let private coreSetup =
    ActorSystemSetup.Create(
        BootstrapSetup.Create().WithConfig(ConfigurationFactory.ParseString "akka.actor.serialize-messages = on"),
        SerializationSetup.Create(fun system ->
            ImmutableHashSet.Create(FSharpBridgeSerializer.CreateSerializerDetails system)))

type SerializationV2Specs(output: ITestOutputHelper) =
    inherit AkkaSpec(coreSetup, output)

    [<Fact>]
    member this.``Generated serializer should carry F# messages between actors`` () =
        // serialize-messages = on round-trips every message through its bound serializer.
        let echo = spawn this.Sys "echo" (actorOf2 (fun mailbox (msg: obj) -> mailbox.Sender() <! msg))

        for msg in messages do
            Assert.IsType<FSharpBridgeSerializer>(this.Sys.Serialization.FindSerializerFor msg) |> ignore
            echo.Tell(msg, this.TestActor)
            this.ExpectMsg(msg) |> ignore

/// Starts an actor system through Akka.Hosting and returns the serializer type bound to an F# message.
let private boundSerializerType (register: AkkaConfigurationBuilder -> AkkaConfigurationBuilder) =
    let services = ServiceCollection()
    services.AddAkka("fsharp-hosting", fun (builder: AkkaConfigurationBuilder) -> register builder |> ignore)
    |> ignore
    use provider = services.BuildServiceProvider()
    use system = provider.GetRequiredService<ActorSystem>()
    system.Serialization.FindSerializerFor(ada).GetType()

[<Fact>]
let ``Hosting should bind the generated serializer passed as a type argument`` () =
    let bound = boundSerializerType (fun akka -> akka.WithCustomSerializer<FSharpBridgeSerializer>())
    Assert.Equal(typeof<FSharpBridgeSerializer>, bound)

[<Fact>]
let ``Hosting should bind the generated serializer factory wrapped in a Func`` () =
    let bound =
        boundSerializerType (fun akka ->
            // Qualified because Akka.FSharp's Cont union has a Func case.
            akka.WithCustomSerializer(System.Func<_, _>(FSharpBridgeSerializer.CreateSerializerDetails)))

    Assert.Equal(typeof<FSharpBridgeSerializer>, bound)
