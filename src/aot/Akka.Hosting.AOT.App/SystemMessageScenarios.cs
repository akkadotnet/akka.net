//-----------------------------------------------------------------------
// <copyright file="SystemMessageScenarios.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System.Buffers;
using System.Text;
using Akka.Actor;
using Akka.Dispatch.SysMsg;
using Akka.Remote;
using Akka.Serialization;

namespace Akka.Hosting.AOT.App;

internal static class SystemMessageScenarios
{
    public static void Verify(ActorSystem system, bool v2Writes)
    {
        const string suspendManifest = "Akka.Dispatch.SysMsg.Suspend, Akka";
        const string recreateManifest = "Akka.Dispatch.SysMsg.Recreate, Akka";
        const string failedManifest = "Akka.Dispatch.SysMsg.Failed, Akka";

        // Representative frozen records from the SystemMessageMessagePackSerializerSpec corpus.
        var suspended = system.Serialization.Deserialize([], 22, suspendManifest);
        var v2Suspended = system.Serialization.Deserialize([0x80], 62, suspendManifest);
        Require(suspended is Suspend && v2Suspended is Suspend, "Both readers must reconstruct Suspend.");
        Require(!ReferenceEquals(v2Suspended, system.Serialization.Deserialize([0x80], 62, suspendManifest)),
            "Suspend instances carry mutable system-message links.");

        VerifyBoth(system, v2Writes, recreateManifest,
            "0A93010A3853797374656D2E496E76616C69644F7065726174696F6E457863657074696F6E2C2053797374656D2E507269766174652E436F72654C69621207726573746172742A440A2F53797374656D2E54696D656F7574457863657074696F6E2C2053797374656D2E507269766174652E436F72654C69621205696E6E65722A003A086D73636F726C69623A086D73636F726C6962", "810195D93853797374656D2E496E76616C69644F7065726174696F6E457863657074696F6E2C2053797374656D2E507269766174652E436F72654C6962A772657374617274C0C095D92F53797374656D2E54696D656F7574457863657074696F6E2C2053797374656D2E507269766174652E436F72654C6962A5696E6E6572C0C0C0",
            message => message is Recreate
            {
                Cause: RemoteException
                {
                    OriginalTypeName: "System.InvalidOperationException, System.Private.CoreLib",
                    Message: "restart",
                    InnerException: RemoteException
                    {
                        OriginalTypeName: "System.TimeoutException, System.Private.CoreLib",
                        Message: "inner"
                    }
                }
            });

        VerifyBoth(system, v2Writes, failedManifest,
            "0A320A30616B6B612E7463703A2F2F66697874757265403132372E302E302E313A323535322F757365722F6368696C6423313233124E0A3853797374656D2E496E76616C69644F7065726174696F6E457863657074696F6E2C2053797374656D2E507269766174652E436F72654C696212066661696C65642A003A086D73636F726C69621880808080808080808001", "8301D930616B6B612E7463703A2F2F66697874757265403132372E302E302E313A323535322F757365722F6368696C64233132330295D93853797374656D2E496E76616C69644F7065726174696F6E457863657074696F6E2C2053797374656D2E507269766174652E436F72654C6962A66661696C6564C0C0C003D38000000000000000",
            message => message is Failed { Uid: long.MinValue, Cause: RemoteException { Message: "failed" } });
    }

    private static void VerifyBoth(ActorSystem system, bool v2Writes, string manifest, string legacyHex,
        string v2Hex, Func<object, bool> matches)
    {
        var serialization = system.Serialization;
        var legacy = serialization.Deserialize(Convert.FromHexString(legacyHex), 22, manifest);
        var v2 = serialization.Deserialize(new ReadOnlySequence<byte>(Convert.FromHexString(v2Hex)), 62,
            new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(manifest)));
        Require(matches(legacy) && matches(v2), $"Unexpected {manifest} contents.");

        var writer = serialization.FindSerializerFor(v2);
        Require(writer.Identifier == (v2Writes ? 62 : 22) && Serialization.Serialization.ManifestFor(writer, v2) == manifest,
            $"Unexpected {manifest} writer id {writer.Identifier}.");

        if (v2Writes)
        {
            var destination = new ArrayBufferWriter<byte>();
            var written = ((SerializerV2)writer).Serialize(v2, destination);
            Require(written == destination.WrittenCount && destination.WrittenSpan.SequenceEqual(writer.ToBinary(v2)),
                $"The {manifest} buffer writer disagrees with the array writer.");
            Require(matches(serialization.Deserialize(new ReadOnlySequence<byte>(destination.WrittenMemory), 62, manifest)),
                $"The {manifest} reader could not read the buffer writer's output.");
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
