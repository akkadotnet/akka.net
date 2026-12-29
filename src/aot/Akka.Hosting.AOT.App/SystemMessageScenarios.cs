//-----------------------------------------------------------------------
// <copyright file="SystemMessageScenarios.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System.Buffers;
using Akka.Actor;
using Akka.Dispatch.SysMsg;
using Akka.Remote;
using Akka.Serialization;

namespace Akka.Hosting.AOT.App;

internal static class SystemMessageScenarios
{
    // These systems have no remoting, so the child ref in Failed resolves to dead letters and can't be re-encoded
    // byte for byte as the BuiltInCodecScenarios table requires. Same record as the failed-negative-uid snapshot.
    public static void Verify(ActorSystem system, bool v2Writes)
    {
        const string legacyManifest = "Akka.Dispatch.SysMsg.Failed, Akka";
        const string v2Manifest = "i";
        var serialization = system.Serialization;
        var v2Bytes = Convert.FromHexString(
            "8301D930616B6B612E7463703A2F2F66697874757265403132372E302E302E313A323535322F757365722F6368696C64233132330295D93853797374656D2E496E76616C69644F7065726174696F6E457863657074696F6E2C2053797374656D2E507269766174652E436F72654C6962A66661696C6564C0C0C003D38000000000000000");

        var legacy = serialization.Deserialize(Convert.FromHexString(
            "0A320A30616B6B612E7463703A2F2F66697874757265403132372E302E302E313A323535322F757365722F6368696C6423313233124E0A3853797374656D2E496E76616C69644F7065726174696F6E457863657074696F6E2C2053797374656D2E507269766174652E436F72654C696212066661696C65642A003A086D73636F726C69621880808080808080808001"),
            22, legacyManifest);
        var v2 = serialization.Deserialize(new ReadOnlySequence<byte>(v2Bytes), 62, v2Manifest);
        Require(IsExpected(legacy) && IsExpected(v2), "Unexpected Failed contents.");

        var writer = serialization.FindSerializerFor(v2);
        Require(writer.Identifier == (v2Writes ? 62 : 22)
                && Serialization.Serialization.ManifestFor(writer, v2) == (v2Writes ? v2Manifest : legacyManifest),
            $"Unexpected Failed writer id {writer.Identifier}.");

        if (v2Writes)
        {
            var destination = new ArrayBufferWriter<byte>();
            ((SerializerV2)writer).Serialize(v2, destination);
            Require(IsExpected(serialization.Deserialize(new ReadOnlySequence<byte>(destination.WrittenMemory), 62,
                v2Manifest)), "The V2 reader could not read the Failed buffer writer's output.");
        }
    }

    private static bool IsExpected(object message)
        => message is Failed { Uid: long.MinValue, Cause: RemoteException { Message: "failed" } };

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
