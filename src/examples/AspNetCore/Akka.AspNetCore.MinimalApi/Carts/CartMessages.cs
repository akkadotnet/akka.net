//-----------------------------------------------------------------------
// <copyright file="CartMessages.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

namespace Akka.AspNetCore.MinimalApi.Carts;

/// <summary>
/// Every message for a cart carries the cart id, so <see cref="CartManagerActor"/>
/// can route it to the right child without knowing the message type.
/// </summary>
public interface ICartMessage
{
    string CartId { get; }
}

public sealed record AddItem(string CartId, string Sku, int Quantity) : ICartMessage;

public sealed record GetCart(string CartId) : ICartMessage;

// replies to AddItem
public abstract record AddItemReply;

public sealed record ItemAdded(CartView Cart) : AddItemReply;

public sealed record ItemRejected(string CartId, string Reason) : AddItemReply;

// reply to GetCart, and the JSON shape the endpoints return
public sealed record CartView(string CartId, IReadOnlyList<CartLine> Lines, decimal Total, DateTimeOffset? LastUpdated)
{
    public static CartView Empty(string cartId) => new(cartId, [], 0m, null);
}

public sealed record CartLine(string Sku, int Quantity, decimal UnitPrice, decimal LineTotal);
