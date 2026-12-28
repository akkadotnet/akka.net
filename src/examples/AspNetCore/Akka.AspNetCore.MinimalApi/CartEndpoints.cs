//-----------------------------------------------------------------------
// <copyright file="CartEndpoints.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System.Diagnostics;
using Akka.Actor;
using Akka.AspNetCore.MinimalApi.Carts;
using Akka.Hosting;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Akka.AspNetCore.MinimalApi;

public sealed record AddItemRequest(string Sku, int Quantity);

public static class CartEndpoints
{
    // akka.actor.ask-timeout defaults to infinite: always give Ask an explicit timeout
    private static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(5);

    public static IEndpointRouteBuilder MapCartEndpoints(this IEndpointRouteBuilder app)
    {
        var carts = app.MapGroup("/carts");
        carts.MapPost("/{cartId}/items", AddItemAsync);
        carts.MapGet("/{cartId}", GetCartAsync);
        return app;
    }

    // IRequiredActor<CartManagerActor> is injected by ASP.NET Core; cancellationToken is HttpContext.RequestAborted,
    // so if the client disconnects we stop waiting for the actor's reply
    private static async Task<Results<Ok<CartView>, ValidationProblem, ProblemHttpResult>> AddItemAsync(
        string cartId,
        AddItemRequest request,
        IRequiredActor<CartManagerActor> carts,
        CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(request.Sku))
            errors["sku"] = ["A SKU is required."];
        if (request.Quantity <= 0)
            errors["quantity"] = ["Quantity must be at least 1."];
        if (errors.Count > 0)
            return TypedResults.ValidationProblem(errors);

        // an AskTimeoutException is turned into a 504 by AskTimeoutExceptionHandler
        var reply = await carts.ActorRef.Ask<AddItemReply>(
            new AddItem(cartId, request.Sku, request.Quantity), AskTimeout, cancellationToken);

        return reply switch
        {
            ItemAdded added => TypedResults.Ok(added.Cart),
            ItemRejected rejected => TypedResults.Problem(
                title: "Item rejected", detail: rejected.Reason, statusCode: StatusCodes.Status422UnprocessableEntity),
            _ => throw new UnreachableException($"Unexpected reply {reply}"),
        };
    }

    private static async Task<Ok<CartView>> GetCartAsync(
        string cartId,
        IRequiredActor<CartManagerActor> carts,
        CancellationToken cancellationToken)
    {
        var cart = await carts.ActorRef.Ask<CartView>(new GetCart(cartId), AskTimeout, cancellationToken);
        return TypedResults.Ok(cart);
    }
}
