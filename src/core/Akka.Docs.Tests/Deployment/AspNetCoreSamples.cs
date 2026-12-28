//-----------------------------------------------------------------------
// <copyright file="AspNetCoreSamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

// Samples for docs/articles/deployment/aspnet-core.md

using System.Collections.Generic;
using Akka.Actor;
using Akka.Hosting;

#if NET
using System;
using System.Threading;
using System.Threading.Tasks;
using Akka.Hosting.TestKit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
#endif

namespace DocsExamples.Deployment.AspNetCore
{
    #region aspnet-counter-actor
    public sealed record GetCounter(string CounterId);

    public sealed record IncrementCounter(string CounterId, int Amount);

    public sealed record CounterValue(string CounterId, int Value);

    public sealed class CounterActor : ReceiveActor
    {
        private readonly Dictionary<string, int> _counters = new();

        public CounterActor()
        {
            Receive<GetCounter>(msg =>
                Sender.Tell(new CounterValue(msg.CounterId, Current(msg.CounterId))));

            Receive<IncrementCounter>(msg =>
            {
                var value = Current(msg.CounterId) + msg.Amount;
                _counters[msg.CounterId] = value;
                Sender.Tell(new CounterValue(msg.CounterId, value));
            });
        }

        private int Current(string counterId) =>
            _counters.TryGetValue(counterId, out var value) ? value : 0;
    }
    #endregion

    #region aspnet-actor-registration
    public static class CounterActorHostingExtensions
    {
        public static AkkaConfigurationBuilder WithCounterActor(this AkkaConfigurationBuilder builder)
        {
            return builder.WithActors((system, registry) =>
            {
                var counterActor = system.ActorOf(Props.Create(() => new CounterActor()), "counters");

                // makes the actor injectable as IRequiredActor<CounterActor>
                registry.Register<CounterActor>(counterActor);
            });
        }
    }
    #endregion

#if NET
    public static class WebCounterApp
    {
        public static async Task RunAsync(string[] args)
        {
            #region aspnet-program
            var builder = WebApplication.CreateBuilder(args);

            builder.Services.AddHealthChecks();
            builder.Services.AddAkka("WebCounters", (akka, serviceProvider) =>
            {
                akka
                    // safety net: no Ask in this process can wait forever
                    .WithActorAskTimeout(TimeSpan.FromSeconds(10))
                    .WithActorSystemLivenessCheck()
                    .WithCounterActor();
            });

            var app = builder.Build();

            app.MapCounterEndpoints();
            app.MapHealthChecks("/healthz");

            await app.RunAsync();
            #endregion
        }

        public static async Task RunWithSignalRAsync(string[] args)
        {
            #region aspnet-signalr-program
            var builder = WebApplication.CreateBuilder(args);

            builder.Services.AddSignalR();
            builder.Services.AddAkka("WebCounters", (akka, serviceProvider) =>
            {
                akka
                    .WithCounterActor()
                    .WithCounterNotifier();
            });

            var app = builder.Build();

            app.MapCounterEndpoints();
            app.MapHub<CounterHub>("/hubs/counters");

            await app.RunAsync();
            #endregion
        }
    }

    #region aspnet-minimal-api
    public sealed record IncrementRequest(int Amount);

    public static class CounterEndpoints
    {
        // never Ask without a deadline - the default akka.actor.ask-timeout is infinite
        public static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(5);

        public static IEndpointRouteBuilder MapCounterEndpoints(this IEndpointRouteBuilder app)
        {
            app.MapGet("/counters/{counterId}", GetCounterAsync);
            app.MapPost("/counters/{counterId}", IncrementCounterAsync);
            return app;
        }

        public static Task<IResult> GetCounterAsync(
            string counterId,
            [FromServices] IRequiredActor<CounterActor> counterActor,
            CancellationToken cancellationToken) // bound to HttpContext.RequestAborted
        {
            return AskCounterAsync(counterActor.ActorRef, new GetCounter(counterId), cancellationToken);
        }

        public static Task<IResult> IncrementCounterAsync(
            string counterId,
            IncrementRequest request,
            [FromServices] IRequiredActor<CounterActor> counterActor,
            CancellationToken cancellationToken)
        {
            return AskCounterAsync(counterActor.ActorRef,
                new IncrementCounter(counterId, request.Amount), cancellationToken);
        }

        private static async Task<IResult> AskCounterAsync(
            IActorRef counterActor, object message, CancellationToken cancellationToken)
        {
            try
            {
                var counter = await counterActor.Ask<CounterValue>(message, AskTimeout, cancellationToken);
                return Results.Ok(counter);
            }
            catch (AskTimeoutException)
            {
                // the actor didn't answer in time - fail fast so the caller can retry
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
        }
    }
    #endregion

    #region aspnet-controller
    [ApiController]
    [Route("api/counters")]
    public sealed class CountersController : ControllerBase
    {
        private readonly IActorRef _counterActor;

        public CountersController(IRequiredActor<CounterActor> counterActor)
        {
            // safe here: controllers are created per request, after Akka.NET has started
            _counterActor = counterActor.ActorRef;
        }

        [HttpGet("{counterId}")]
        public async Task<ActionResult<CounterValue>> Get(string counterId, CancellationToken cancellationToken)
        {
            return await _counterActor.Ask<CounterValue>(
                new GetCounter(counterId), CounterEndpoints.AskTimeout, cancellationToken);
        }
    }
    #endregion

    #region aspnet-signalr-actor
    public sealed class CounterHub : Hub
    {
    }

    public sealed class CounterNotifierActor : ReceiveActor
    {
        public CounterNotifierActor(IHubContext<CounterHub> hubContext)
        {
            // any actor can Tell this one a CounterValue to push it to connected browsers
            ReceiveAsync<CounterValue>(value =>
                hubContext.Clients.All.SendAsync("counterChanged", value.CounterId, value.Value));
        }
    }

    public static class CounterNotifierHostingExtensions
    {
        public static AkkaConfigurationBuilder WithCounterNotifier(this AkkaConfigurationBuilder builder)
        {
            return builder.WithActors((system, registry, resolver) =>
            {
                // resolver.Props pulls IHubContext<CounterHub> from the ASP.NET Core IServiceProvider
                var notifier = system.ActorOf(resolver.Props<CounterNotifierActor>(), "counter-notifier");
                registry.Register<CounterNotifierActor>(notifier);
            });
        }
    }
    #endregion

    #region aspnet-testing
    public class CounterEndpointSpecs : TestKit
    {
        public CounterEndpointSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            // the same extension method Program.cs uses
            builder.WithCounterActor();
        }

        [Fact]
        public async Task Increment_then_get_should_return_updated_value()
        {
            var counterActor = Host.Services.GetRequiredService<IRequiredActor<CounterActor>>();
            var ct = TestContext.Current.CancellationToken;

            await CounterEndpoints.IncrementCounterAsync("orders", new IncrementRequest(3), counterActor, ct);
            var result = await CounterEndpoints.GetCounterAsync("orders", counterActor, ct);

            var ok = Assert.IsType<Ok<CounterValue>>(result);
            Assert.Equal(new CounterValue("orders", 3), ok.Value);
        }
    }
    #endregion

    public class CountersControllerSpecs : TestKit
    {
        public CountersControllerSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            builder.WithCounterActor();
        }

        [Fact]
        public async Task Controller_should_return_counter_value()
        {
            var counterActor = Host.Services.GetRequiredService<IRequiredActor<CounterActor>>();
            var controller = new CountersController(counterActor);

            var result = await controller.Get("unknown", TestContext.Current.CancellationToken);

            Assert.Equal(new CounterValue("unknown", 0), result.Value);
        }
    }
#endif
}
