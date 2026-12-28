//-----------------------------------------------------------------------
// <copyright file="CartManagerActor.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using Akka.Actor;
using Akka.DependencyInjection;
using Akka.Event;

namespace Akka.AspNetCore.MinimalApi.Carts;

/// <summary>
/// The single top-level actor the endpoints talk to. It creates one <see cref="CartActor"/>
/// child per cart id on demand and forwards every <see cref="ICartMessage"/> to it.
/// </summary>
/// <remarks>
/// <c>Forward</c> keeps the original sender, so the child replies straight to the endpoint's
/// <c>Ask</c> and the manager never becomes a bottleneck for replies.
/// </remarks>
public sealed class CartManagerActor : ReceiveActor
{
    private readonly ILoggingAdapter _log = Context.GetLogger();
    private readonly DependencyResolver _resolver = DependencyResolver.For(Context.System);

    public CartManagerActor()
    {
        Receive<ICartMessage>(msg =>
        {
            // cart ids come from the URL, so escape them into a valid actor name
            var childName = Uri.EscapeDataString(msg.CartId);
            var cart = Context.Child(childName);

            if (cart.IsNobody())
            {
                // reading a cart that was never written to shouldn't create an actor for it
                if (msg is GetCart)
                {
                    Sender.Tell(CartView.Empty(msg.CartId));
                    return;
                }

                // cartId is passed explicitly; the remaining constructor arguments come from DI
                cart = Context.ActorOf(_resolver.Props<CartActor>(msg.CartId), childName);
                _log.Info("Started cart {0}", msg.CartId);
            }

            cart.Forward(msg);
        });
    }
}
