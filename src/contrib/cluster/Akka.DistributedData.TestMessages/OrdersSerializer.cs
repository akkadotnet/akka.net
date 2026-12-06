// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using Akka.Actor;
using Akka.Serialization;
using Akka.Serialization.V2;

namespace Akka.DistributedData.TestMessages;

public interface IOrdersProtocol;

[AkkaSerializable(Manifest = "order-v1")]
public sealed record Order([property: AkkaField(1)] int Id) : IOrdersProtocol;

[AkkaSerializable(Manifest = "receipt-v1")]
public readonly record struct Receipt([property: AkkaField(1)] int Id) : IOrdersProtocol;

[AkkaSerializer<IOrdersProtocol>("orders", Id)]
public sealed partial class OrdersSerializer : AkkaSerializer
{
    public const int Id = 781;

    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}
