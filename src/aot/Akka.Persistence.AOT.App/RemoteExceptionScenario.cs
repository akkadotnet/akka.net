//-----------------------------------------------------------------------
// <copyright file="RemoteExceptionScenario.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using Akka.Actor;
using Akka.Remote;
using Akka.Remote.Serialization;

namespace Akka.Persistence.AOT.App;

/// <summary>
/// A legacy exception record arrives as a <see cref="RemoteException"/> that keeps what the sender wrote, without reflection.
/// </summary>
internal static class RemoteExceptionScenario
{
    // a frozen legacy Status.Failure record: System.InvalidOperationException "message" with an inner System.Exception
    private const string StatusFailureHex = "0aa3010a3853797374656d2e496e76616c69644f7065726174696f6e457863657074696f6e2c2053797374656d2e507269766174652e436f72654c696212076d657373616765220d6c65676163792d736f757263652a450a2853797374656d2e457863657074696f6e2c2053797374656d2e507269766174652e436f72654c6962120d696e6e6572206d6573736167652a003a086d73636f726c69623a086d73636f726c69621200";

    public static async Task RunAsync()
    {
        const string label = "remote-exception";
        var system = (ExtendedActorSystem)ActorSystem.Create(label);
        try
        {
            var serializer = new MiscMessageSerializer(system);
            var failure = serializer.FromBinary(Convert.FromHexString(StatusFailureHex), "STF") as Status.Failure;
            var cause = failure?.Cause as RemoteException;
            Require(label, cause is not null, $"the cause was [{failure?.Cause?.GetType().FullName ?? "null"}], not a RemoteException");
            Require(label, cause!.OriginalTypeName.StartsWith("System.InvalidOperationException", StringComparison.Ordinal), $"original type was [{cause.OriginalTypeName}]");
            Require(label, cause.Message == "message", "the original message was lost");
            Require(label, cause.InnerException is RemoteException { Message: "inner message" }, "the inner exception was not preserved");
            Console.WriteLine("[canary-persistence] remote-exception: legacy cause preserved as RemoteException");
        }
        finally
        {
            await system.Terminate();
        }
    }

    private static void Require(string label, bool condition, string problem)
    {
        if (!condition)
            throw new InvalidOperationException($"{label}: {problem}");
    }
}
