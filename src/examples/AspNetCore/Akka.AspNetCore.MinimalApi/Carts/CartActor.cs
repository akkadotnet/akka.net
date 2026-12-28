//-----------------------------------------------------------------------
// <copyright file="CartActor.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using Akka.Actor;
using Akka.Event;

namespace Akka.AspNetCore.MinimalApi.Carts;

/// <summary>
/// Owns the state of exactly one shopping cart. Messages are processed one at a time,
/// so concurrent requests for the same cart never race and no locks are needed.
/// </summary>
/// <remarks>
/// <paramref name="cartId"/> is passed in by <see cref="CartManagerActor"/>; <see cref="IPricingService"/>
/// and <see cref="TimeProvider"/> come from the ASP.NET Core <see cref="IServiceProvider"/>
/// through <c>DependencyResolver.Props&lt;CartActor&gt;(cartId)</c>.
/// </remarks>
public sealed class CartActor : ReceiveActor
{
    private const int MaxQuantityPerLine = 99;

    private readonly ILoggingAdapter _log = Context.GetLogger();
    private readonly string _cartId;
    private readonly IPricingService _pricing;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, CartLine> _lines = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset? _lastUpdated;

    public CartActor(string cartId, IPricingService pricing, TimeProvider time)
    {
        _cartId = cartId;
        _pricing = pricing;
        _time = time;

        Receive<AddItem>(Handle);
        Receive<GetCart>(_ => Sender.Tell(View()));
    }

    private void Handle(AddItem msg)
    {
        if (!_pricing.TryGetUnitPrice(msg.Sku, out var unitPrice))
        {
            Sender.Tell(new ItemRejected(_cartId, $"Unknown SKU '{msg.Sku}'."));
            return;
        }

        var quantity = msg.Quantity + (_lines.TryGetValue(msg.Sku, out var existing) ? existing.Quantity : 0);
        if (quantity > MaxQuantityPerLine)
        {
            Sender.Tell(new ItemRejected(_cartId, $"A cart can hold at most {MaxQuantityPerLine} of '{msg.Sku}'."));
            return;
        }

        _lines[msg.Sku] = new CartLine(msg.Sku, quantity, unitPrice, quantity * unitPrice);
        _lastUpdated = _time.GetUtcNow();
        _log.Info("Cart {0}: {1} x {2} (now {3})", _cartId, msg.Quantity, msg.Sku, quantity);

        Sender.Tell(new ItemAdded(View()));
    }

    private CartView View() =>
        new(_cartId, _lines.Values.ToList(), _lines.Values.Sum(l => l.LineTotal), _lastUpdated);
}
