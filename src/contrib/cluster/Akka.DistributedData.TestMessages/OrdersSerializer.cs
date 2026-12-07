// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using Akka.Actor;
using Akka.Serialization;
using Akka.Serialization.V2;

namespace Akka.DistributedData.TestMessages;

public interface IOrdersProtocol;

public interface IOrderEvent : IOrdersProtocol;

public abstract record SharedOrderEvent;

public abstract record OrderEvent : SharedOrderEvent, IOrderEvent;

[AkkaSerializable(Manifest = "order-v1")]
public sealed record Order(
    [property: AkkaField(1)] int Id,
    [property: AkkaField(2)] string Sku = "",
    [property: AkkaField(3)] long Quantity = 0) : OrderEvent;

[AkkaSerializable(Manifest = "receipt-v1")]
public readonly record struct Receipt([property: AkkaField(1)] int Id) : IOrdersProtocol;

[AkkaSerializable(Manifest = "order-count-v1")]
public readonly record struct OrderCount([property: AkkaField(1)] int Count) : IOrdersProtocol, IReplicatedData<OrderCount>
{
    public OrderCount Merge(OrderCount other) => new(System.Math.Max(Count, other.Count));

    IReplicatedData IReplicatedData.Merge(IReplicatedData other) => Merge((OrderCount)other);
}

public abstract record OrderState : IOrdersProtocol, IReplicatedData<OrderState>
{
    public abstract OrderState Merge(OrderState other);

    IReplicatedData IReplicatedData.Merge(IReplicatedData other) => Merge((OrderState)other);
}

[AkkaSerializable(Manifest = "orders-open-v1")]
public sealed record OpenOrders([property: AkkaField(1)] int Count) : OrderState
{
    public override OrderState Merge(OrderState other) => new OpenOrders(System.Math.Max(Count, ((OpenOrders)other).Count));
}

[AkkaSerializer<IOrdersProtocol>("orders", Id)]
public sealed partial class OrdersSerializer : AkkaSerializer
{
    public const int Id = 781;

    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}

public interface IAlternateOrders;

[AkkaSerializable(Manifest = "alternate-order-v1")]
public sealed record AlternateOrder([property: AkkaField(1)] int Id) : SharedOrderEvent, IAlternateOrders;

[AkkaSerializer<IAlternateOrders>("alternate-orders", Id)]
public sealed partial class AlternateOrdersSerializer : AkkaSerializer
{
    public const int Id = 782;

    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}
