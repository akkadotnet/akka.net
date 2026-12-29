//-----------------------------------------------------------------------
// <copyright file="Program.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using Akka.AspNetCore.MinimalApi;
using Akka.AspNetCore.MinimalApi.Carts;
using Akka.Hosting;
using LogLevel = Akka.Event.LogLevel;

var builder = WebApplication.CreateBuilder(args);

// ordinary DI services - CartActor takes both of these through its constructor
builder.Services.AddSingleton<IPricingService, CatalogPricingService>();
builder.Services.AddSingleton(TimeProvider.System);

// map AskTimeoutException to a 504 problem response for every endpoint
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<AskTimeoutExceptionHandler>();

// Akka.Hosting adds its health checks (WithActorSystemLivenessCheck below) to this service
builder.Services.AddHealthChecks();

// AddAkka starts the ActorSystem with the host and runs CoordinatedShutdown when the host stops (Ctrl+C)
builder.Services.AddAkka("CartSystem", akka =>
{
    akka
        .ConfigureLoggers(logging =>
        {
            // send Akka.NET logs to Microsoft.Extensions.Logging instead of the console logger
            logging.LogLevel = LogLevel.InfoLevel;
            logging.ClearLoggers();
            logging.AddLoggerFactory();
        })
        .WithActorSystemLivenessCheck()
        .WithActors((system, registry, resolver) =>
        {
            // one top-level actor; it creates a CartActor child per cart id
            var cartManager = system.ActorOf(resolver.Props<CartManagerActor>(), "carts");

            // makes IRequiredActor<CartManagerActor> available to endpoints, controllers and services
            registry.Register<CartManagerActor>(cartManager);
        });
});

var app = builder.Build();

app.UseExceptionHandler();

app.MapCartEndpoints();
app.MapHealthChecks("/healthz");

app.Run();
