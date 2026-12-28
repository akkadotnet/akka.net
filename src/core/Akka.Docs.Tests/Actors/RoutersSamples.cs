//-----------------------------------------------------------------------
// <copyright file="RoutersSamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

// Samples for docs/articles/actors/routers.md

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Hosting;
using Akka.Routing;
using Akka.TestKit.Xunit;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DocsExamples.Actors.Routers
{
    #region routers-worker
    public sealed record CountWords(string DocumentId, string Text);

    public sealed record WordsCounted(string DocumentId, int Count, string CountedBy);

    // stateless: any instance can handle any document
    public sealed class WordCountWorker : ReceiveActor
    {
        public WordCountWorker()
        {
            Receive<CountWords>(msg =>
            {
                // a failure here is handled by the router's supervisor strategy
                if (msg.Text is null)
                    throw new ArgumentException($"Document {msg.DocumentId} has no text");

                var count = msg.Text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Length;
                Sender.Tell(new WordsCounted(msg.DocumentId, count, Self.Path.Name));
            });
        }
    }
    #endregion

    #region routers-hosting
    public static class WordCountingHostingExtensions
    {
        public static AkkaConfigurationBuilder AddWordCounters(this AkkaConfigurationBuilder builder)
        {
            return builder.WithActors((system, registry, resolver) =>
            {
                // one IActorRef in front of 5 identical workers
                var props = resolver.Props<WordCountWorker>()
                    .WithRouter(new RoundRobinPool(5));

                var router = system.ActorOf(props, "word-counters");
                registry.Register<WordCountWorker>(router);
            });
        }
    }

    // any class resolved from DI can now use the pool
    public sealed class DocumentService
    {
        private readonly IActorRef _wordCounters;

        public DocumentService(IRequiredActor<WordCountWorker> wordCounters)
        {
            _wordCounters = wordCounters.ActorRef;
        }

        public Task<WordsCounted> CountWordsAsync(string documentId, string text, CancellationToken ct)
        {
            // always give Ask a timeout
            return _wordCounters.Ask<WordsCounted>(
                new CountWords(documentId, text), TimeSpan.FromSeconds(5), ct);
        }
    }
    #endregion

    public static class RouterHostingSetup
    {
        public static void ConfigureServices(IServiceCollection services)
        {
            #region routers-hosting-startup
            services.AddAkka("MyActorSystem", builder =>
            {
                builder.AddWordCounters();
            });
            services.AddSingleton<DocumentService>();
            #endregion
        }

        public static void ConfigureServicesFromHocon(IServiceCollection services)
        {
            #region routers-hosting-hocon
            services.AddAkka("MyActorSystem", builder =>
            {
                builder
                    // the deployment path is the actor's path under /user
                    .AddHocon(@"
                        akka.actor.deployment {
                          /word-counters {
                            router = round-robin-pool
                            nr-of-instances = 5
                          }
                        }", HoconAddMode.Prepend)
                    // warn when HOCON says "router" but the Props have no router
                    .ConfigureLoggers(logging => logging.DebugOptions = new DebugOptions
                    {
                        RouterMisconfiguration = true
                    })
                    .WithActors((system, registry, resolver) =>
                    {
                        // FromConfig.Instance: "use whatever router the HOCON describes"
                        var props = resolver.Props<WordCountWorker>().WithRouter(FromConfig.Instance);
                        registry.Register<WordCountWorker>(system.ActorOf(props, "word-counters"));
                    });
            });
            #endregion
        }
    }

    #region routers-pool-in-actor
    public sealed class DocumentIndexer : ReceiveActor
    {
        public DocumentIndexer()
        {
            // the pool is a child of this actor, so it lives at /user/indexer/word-counters
            var wordCounters = Context.ActorOf(
                Props.Create(() => new WordCountWorker()).WithRouter(new RoundRobinPool(5)),
                "word-counters");

            // Forward keeps the original sender, so the worker replies straight to it
            Receive<CountWords>(msg => wordCounters.Forward(msg));
        }
    }
    #endregion

    public class RoutersSamples : TestKit
    {
        public RoutersSamples(ITestOutputHelper output) : base(output: output)
        {
        }

        private async Task<List<WordsCounted>> ReceiveResultsAsync(int count)
        {
            var results = new List<WordsCounted>();
            for (var i = 0; i < count; i++)
                results.Add(await ExpectMsgAsync<WordsCounted>());
            return results;
        }

        [Fact]
        public async Task Pool_should_spread_work_across_routees()
        {
            var indexer = Sys.ActorOf(Props.Create(() => new DocumentIndexer()), "indexer");

            for (var i = 0; i < 10; i++)
                indexer.Tell(new CountWords($"doc-{i}", "one two three"));

            var results = await ReceiveResultsAsync(10);
            results.Should().OnlyContain(r => r.Count == 3);
            results.Select(r => r.CountedBy).Distinct().Should().HaveCount(5);
        }

        [Fact]
        public async Task Group_should_route_to_existing_actors()
        {
            var system = Sys;

            #region routers-group
            // the workers already exist - the group only needs their paths
            for (var i = 1; i <= 3; i++)
                system.ActorOf(Props.Create(() => new WordCountWorker()), $"counter-{i}");

            var group = system.ActorOf(
                Props.Empty.WithRouter(new RoundRobinGroup(
                    "/user/counter-1", "/user/counter-2", "/user/counter-3")),
                "counters");
            #endregion

            for (var i = 0; i < 3; i++)
                group.Tell(new CountWords($"doc-{i}", "a b"));

            var results = await ReceiveResultsAsync(3);
            results.Select(r => r.CountedBy).Should().BeEquivalentTo("counter-1", "counter-2", "counter-3");
        }

        [Fact]
        public async Task Pool_should_restart_a_failed_routee_by_default()
        {
            var router = Sys.ActorOf(
                Props.Create(() => new WordCountWorker()).WithRouter(new RoundRobinPool(1)), "restarting-pool");

            router.Tell(new CountWords("before", "x"));
            var before = await ExpectMsgAsync<WordsCounted>();

            // null text throws ArgumentException - the default strategy restarts the routee
            router.Tell(new CountWords("bad", null));

            router.Tell(new CountWords("after", "x y"));
            var after = await ExpectMsgAsync<WordsCounted>();
            after.CountedBy.Should().Be(before.CountedBy);

            var routees = await router.Ask<Routees>(GetRoutees.Instance, TimeSpan.FromSeconds(3));
            routees.Members.Should().HaveCount(1);
        }

        [Fact]
        public async Task Pool_should_accept_a_custom_supervisor_strategy()
        {
            #region routers-supervision
            var strategy = new OneForOneStrategy(
                maxNrOfRetries: 10,
                withinTimeRange: TimeSpan.FromMinutes(1),
                localOnlyDecider: ex => ex switch
                {
                    // bad input: skip the message and keep the routee as it is
                    ArgumentException => Directive.Resume,
                    _ => Directive.Restart
                });

            var props = Props.Create(() => new WordCountWorker())
                .WithRouter(new RoundRobinPool(5).WithSupervisorStrategy(strategy));
            #endregion

            var router = Sys.ActorOf(props, "custom-supervision");
            router.Tell(new CountWords("bad", null));
            router.Tell(new CountWords("good", "a"));
            (await ExpectMsgAsync<WordsCounted>()).DocumentId.Should().Be("good");
        }

        [Fact]
        public async Task Broadcast_should_reach_every_routee()
        {
            var router = Sys.ActorOf(
                Props.Create(() => new WordCountWorker()).WithRouter(new RoundRobinPool(3)), "broadcast-pool");

            #region routers-broadcast
            // every routee gets its own copy of the CountWords message
            router.Tell(new Broadcast(new CountWords("all", "hello workers")));
            #endregion

            var results = await ReceiveResultsAsync(3);
            results.Select(r => r.CountedBy).Distinct().Should().HaveCount(3);
        }

        [Fact]
        public async Task Broadcast_PoisonPill_should_drain_routees_then_stop_router()
        {
            var router = Sys.ActorOf(
                Props.Create(() => new WordCountWorker()).WithRouter(new RoundRobinPool(3)), "draining-pool");
            Watch(router);

            for (var i = 0; i < 6; i++)
                router.Tell(new CountWords($"doc-{i}", "a"));

            #region routers-graceful-stop
            // each routee finishes the work already in its mailbox, then stops;
            // the pool stops itself once its last routee is gone
            router.Tell(new Broadcast(PoisonPill.Instance));
            #endregion

            var results = await ReceiveResultsAsync(6);
            results.Should().HaveCount(6);
            await ExpectTerminatedAsync(router);
        }

        [Fact]
        public async Task Management_messages_should_change_pool_size()
        {
            var router = Sys.ActorOf(
                Props.Create(() => new WordCountWorker()).WithRouter(new RoundRobinPool(2)), "managed-pool");

            #region routers-management
            // add 3 routees to the pool
            router.Tell(new AdjustPoolSize(3));

            var routees = await router.Ask<Routees>(GetRoutees.Instance, TimeSpan.FromSeconds(3));
            var size = routees.Members.Count(); // 5
            #endregion

            size.Should().Be(5);
        }

        [Fact]
        public async Task Resizer_should_start_at_lower_bound()
        {
            #region routers-resizer
            // starts with 2 routees and grows to 10 when all of them are busy
            var props = Props.Create(() => new WordCountWorker())
                .WithRouter(new RoundRobinPool(2, new DefaultResizer(lower: 2, upper: 10)));
            #endregion

            var router = Sys.ActorOf(props, "resizing-pool");
            var routees = await router.Ask<Routees>(GetRoutees.Instance, TimeSpan.FromSeconds(3));
            routees.Members.Count().Should().BeGreaterOrEqualTo(2);
        }
    }

#if NET
    #region routers-hosting-test
    public class WordCountersSpecs : Akka.Hosting.TestKit.TestKit
    {
        public WordCountersSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        // same extension method production uses
        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            builder.AddWordCounters();
        }

        [Fact]
        public async Task Should_count_words_through_the_pool()
        {
            var wordCounters = await ActorRegistry.GetAsync<WordCountWorker>();

            wordCounters.Tell(new CountWords("doc-1", "the quick brown fox"), TestActor);

            var result = await ExpectMsgAsync<WordsCounted>();
            result.Count.Should().Be(4);
        }
    }
    #endregion
#endif
}
