// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System.Collections.Immutable;
using Akka.Actor;
using Akka.Cluster;
using Akka.DistributedData;
using Akka.Serialization;
using Akka.Serialization.V2;

namespace Akka.Hosting.AOT.App;

internal static class CrdtTypeWitnessScenarios
{
    public static readonly SerializationSetup SerializerSetup =
        SerializationSetup.Create(system => ImmutableHashSet.Create(CrdtCanarySerializer.CreateSerializerDetails(system)));

    public static void Verify(ActorSystem system)
    {
        var node = new UniqueAddress(new Address("akka.tcp", "canary", "127.0.0.1", 2552), 1);
        RoundTrip(system, ORSet<CanaryReference>.Empty.Add(node, new CanaryReference(41)));
        Console.WriteLine("[built-in-codecs] serializer 51 ORSet<reference type> OK");
        RoundTrip(system, ORSet<CanaryValue>.Empty.Add(node, new CanaryValue(42)));
        Console.WriteLine("[built-in-codecs] serializer 51 ORSet<value type> OK");
        RoundTrip(system, ORSet<ICrdtCanaryMessage>.Empty.Add(node, new CanaryReference(43)).Add(node, new CanaryValue(44)));
        Console.WriteLine("[built-in-codecs] serializer 51 ORSet<protocol type> OK");
    }

    private static void RoundTrip<T>(ActorSystem system, ORSet<T> value) where T : notnull
    {
        var serialization = system.Serialization;
        var serializer = serialization.FindSerializerFor(value);
        if (serializer.Identifier != 51)
            throw new InvalidOperationException($"Expected serializer 51 for ORSet<{typeof(T)}>, got {serializer.Identifier}.");

        var manifest = Serialization.Serialization.ManifestFor(serializer, value);
        if (serialization.Deserialize(serializer.ToBinary(value), 51, manifest) is not ORSet<T> decoded || !decoded.Equals(value))
            throw new InvalidOperationException($"Serializer 51 failed to round-trip ORSet<{typeof(T)}>.");
    }
}

internal interface ICrdtCanaryMessage;

[AkkaSerializable(Manifest = "canary-ref-v1")]
internal sealed record CanaryReference([property: AkkaField(1)] int Id) : ICrdtCanaryMessage;

[AkkaSerializable(Manifest = "canary-value-v1")]
internal readonly record struct CanaryValue([property: AkkaField(1)] int Id) : ICrdtCanaryMessage;

[AkkaSerializer<ICrdtCanaryMessage>("crdt-canary", 781)]
internal sealed partial class CrdtCanarySerializer : AkkaSerializer
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}
