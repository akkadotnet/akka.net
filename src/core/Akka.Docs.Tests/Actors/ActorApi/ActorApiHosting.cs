//-----------------------------------------------------------------------
// <copyright file="ActorApiHosting.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

// Samples for docs/articles/actors/receive-actor-api.md

using System;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Hosting;
using DocsExamples.Actors.ActorApi.Defining;
using Microsoft.Extensions.DependencyInjection;

namespace DocsExamples.Actors.ActorApi.Hosting
{
    public static class CounterHostingSetup
    {
        #region hosting-create-actors
        public static IServiceCollection AddCounterActors(this IServiceCollection services)
        {
            return services.AddAkka("MyActorSystem", builder =>
            {
                builder.WithActors((system, registry) =>
                {
                    // a top-level actor, at /user/counter
                    var counter = system.ActorOf(Props.Create<CounterActor>(), "counter");

                    // lets the rest of the app inject IRequiredActor<CounterActor>
                    registry.Register<CounterActor>(counter);
                });
            });
        }
        #endregion
    }

    #region hosting-required-actor
    public sealed class CounterService
    {
        private readonly IActorRef _counter;

        public CounterService(IRequiredActor<CounterActor> counter)
        {
            _counter = counter.ActorRef;
        }

        public Task<CountResult> GetCountAsync(string key, CancellationToken cancellationToken) =>
            _counter.Ask<CountResult>(
                new CounterQueries.GetCount(key), TimeSpan.FromSeconds(3), cancellationToken);
    }
    #endregion
}
