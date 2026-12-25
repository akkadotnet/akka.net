//-----------------------------------------------------------------------
// <copyright file="FSharpBridgeSerializer.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using Akka.Actor;
using Akka.Serialization.V2.FSharp.TestTypes;

namespace Akka.Serialization.V2.FSharp.Bridge;

[AkkaSerializer<IProtocol>("fsharp-bridge", 130103)]
public sealed partial class FSharpBridgeSerializer : AkkaSerializer
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}

/// <summary>
/// A C# message in the F# protocol. It lives next to the serializer so the generated serializer covers it.
/// </summary>
[AkkaSerializable(Manifest = "csharp-tuple")]
public sealed record CSharpTuple([property: AkkaField(1)]
    (int First, int Second, int Third, int Fourth, int Fifth, int Sixth, int Seventh, string? Eighth)? Value) : IProtocol;
