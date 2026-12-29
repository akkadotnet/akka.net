//-----------------------------------------------------------------------
// <copyright file="AskTimeoutExceptionHandler.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using Akka.Actor;
using Microsoft.AspNetCore.Diagnostics;

namespace Akka.AspNetCore.MinimalApi;

/// <summary>
/// Turns an <see cref="AskTimeoutException"/> from any endpoint into a 504 problem response,
/// instead of a generic 500, so callers know the request may be worth retrying.
/// </summary>
public sealed class AskTimeoutExceptionHandler(
    IProblemDetailsService problemDetails,
    ILogger<AskTimeoutExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception,
        CancellationToken cancellationToken)
    {
        if (exception is not AskTimeoutException)
            return false;

        logger.LogWarning(exception, "No reply from an actor for {Method} {Path}",
            httpContext.Request.Method, httpContext.Request.Path);

        httpContext.Response.StatusCode = StatusCodes.Status504GatewayTimeout;
        return await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            Exception = exception,
            ProblemDetails =
            {
                Status = StatusCodes.Status504GatewayTimeout,
                Title = "The request timed out",
                Detail = "The actor handling this request did not reply in time.",
            },
        });
    }
}
