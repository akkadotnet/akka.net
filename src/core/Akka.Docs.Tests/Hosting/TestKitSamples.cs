//-----------------------------------------------------------------------
// <copyright file="TestKitSamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Hosting;
using Akka.Hosting;
using Akka.Persistence;
using Akka.Persistence.Hosting;
using Akka.Remote.Hosting;
using Akka.TestKit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

// Samples for docs/articles/testing/akka-hosting-testkit.md
namespace DocsExamples.Hosting.Testing
{
    // ---------------------------------------------------------------
    // Application code under test
    // ---------------------------------------------------------------

    public sealed record GetPrice(string Sku);

    public sealed record PriceQuote(string Sku, decimal Price);

    public sealed record PriceLookedUp(string Sku, decimal Price);

    public interface IPriceService
    {
        Task<decimal> GetPriceAsync(string sku, CancellationToken cancellationToken = default);
    }

    public interface IPriceAuditLog
    {
        void Record(PriceLookedUp entry);
    }

    #region pricing-actors
    public sealed class PricingActor : ReceiveActor
    {
        public PricingActor(IPriceService prices, IRequiredActor<PriceAuditActor> audit)
        {
            ReceiveAsync<GetPrice>(async msg =>
            {
                var sender = Sender; // capture before the await
                var price = await prices.GetPriceAsync(msg.Sku);

                sender.Tell(new PriceQuote(msg.Sku, price));
                audit.ActorRef.Tell(new PriceLookedUp(msg.Sku, price));
            });
        }
    }

    public sealed class PriceAuditActor : ReceiveActor
    {
        public PriceAuditActor(IPriceAuditLog auditLog)
        {
            Receive<PriceLookedUp>(entry => auditLog.Record(entry));
        }
    }
    #endregion

    #region production-config
    public sealed class PricingSettings
    {
        public bool UseClustering { get; set; } = true;
        public string HostName { get; set; } = "localhost";
        public int Port { get; set; } = 8081;
        public string[] SeedNodes { get; set; } = Array.Empty<string>();
    }

    public static class PricingConfiguration
    {
        public static AkkaConfigurationBuilder AddPricingInfrastructure(
            this AkkaConfigurationBuilder builder, PricingSettings settings)
        {
            // local-only ActorSystem: no ports opened, no cluster to join
            if (!settings.UseClustering)
                return builder;

            return builder
                .WithRemoting(new RemoteOptions { HostName = settings.HostName, Port = settings.Port })
                .WithClustering(new ClusterOptions { SeedNodes = settings.SeedNodes, Roles = new[] { "pricing" } });
        }

        public static AkkaConfigurationBuilder AddPriceAuditActor(this AkkaConfigurationBuilder builder)
        {
            return builder.WithActors((system, registry, resolver) =>
            {
                var audit = system.ActorOf(resolver.Props<PriceAuditActor>(), "price-audit");
                registry.Register<PriceAuditActor>(audit);
            });
        }

        public static AkkaConfigurationBuilder AddPricingActors(this AkkaConfigurationBuilder builder)
        {
            return builder.WithActors((system, registry, resolver) =>
            {
                var pricing = system.ActorOf(resolver.Props<PricingActor>(), "pricing");
                registry.Register<PricingActor>(pricing);
            });
        }
    }
    #endregion

    // stand-in for a real price source, such as a database or a pricing API
    public sealed class CatalogPriceService : IPriceService
    {
        private readonly Dictionary<string, decimal> _prices = new()
        {
            ["sku-1"] = 9.99m,
            ["sku-2"] = 24.00m
        };

        public Task<decimal> GetPriceAsync(string sku, CancellationToken cancellationToken = default)
            => Task.FromResult(_prices.TryGetValue(sku, out var price) ? price : 0m);
    }

    public sealed class LoggingPriceAuditLog : IPriceAuditLog
    {
        private readonly ILogger<LoggingPriceAuditLog> _logger;

        public LoggingPriceAuditLog(ILogger<LoggingPriceAuditLog> logger)
        {
            _logger = logger;
        }

        public void Record(PriceLookedUp entry)
            => _logger.LogInformation("Price lookup for {Sku} returned {Price}", entry.Sku, entry.Price);
    }

    public static class PricingProgram
    {
        #region production-host
        public static IHost BuildHost(string[] args)
        {
            return Host.CreateDefaultBuilder(args)
                .ConfigureServices((context, services) =>
                {
                    var settings = context.Configuration.GetSection("Pricing").Get<PricingSettings>()
                                   ?? new PricingSettings();

                    services.AddSingleton(settings);
                    services.AddSingleton<IPriceService, CatalogPriceService>();
                    services.AddSingleton<IPriceAuditLog, LoggingPriceAuditLog>();

                    services.AddAkka("pricing", builder =>
                    {
                        builder
                            .AddPricingInfrastructure(settings)
                            .AddPriceAuditActor()
                            .AddPricingActors();
                    });
                })
                .Build();
        }
        #endregion
    }

    // ---------------------------------------------------------------
    // Test doubles
    // ---------------------------------------------------------------

    #region test-doubles
    public sealed class FakePriceService : IPriceService
    {
        private readonly IReadOnlyDictionary<string, decimal> _prices;

        public FakePriceService(IReadOnlyDictionary<string, decimal> prices)
        {
            _prices = prices;
        }

        public Task<decimal> GetPriceAsync(string sku, CancellationToken cancellationToken = default)
            => Task.FromResult(_prices[sku]);
    }

    public sealed class InMemoryPriceAuditLog : IPriceAuditLog
    {
        public ConcurrentQueue<PriceLookedUp> Entries { get; } = new();

        public void Record(PriceLookedUp entry) => Entries.Enqueue(entry);
    }
    #endregion

    // ---------------------------------------------------------------
    // Tests
    // ---------------------------------------------------------------

    #region first-spec
    public partial class PricingActorSpecs : Akka.Hosting.TestKit.TestKit
    {
        private readonly FakePriceService _prices =
            new(new Dictionary<string, decimal> { ["sku-1"] = 12.50m });

        private readonly InMemoryPriceAuditLog _auditLog = new();

        public PricingActorSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        protected override void ConfigureServices(HostBuilderContext context, IServiceCollection services)
        {
            // tests run as a single local node
            services.AddSingleton(new PricingSettings { UseClustering = false });

            // fakes replace the production services the actors depend on
            services.AddSingleton<IPriceService>(_prices);
            services.AddSingleton<IPriceAuditLog>(_auditLog);
        }

        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            var settings = provider.GetRequiredService<PricingSettings>();

            // the same extension methods the production host calls
            builder
                .AddPricingInfrastructure(settings)
                .AddPriceAuditActor()
                .AddPricingActors();
        }

        [Fact]
        public async Task PricingActor_should_reply_with_current_price()
        {
            // arrange
            var pricing = await ActorRegistry.GetAsync<PricingActor>();
            var probe = CreateTestProbe();

            // act
            pricing.Tell(new GetPrice("sku-1"), probe);

            // assert
            var quote = await probe.ExpectMsgAsync<PriceQuote>();
            Assert.Equal(12.50m, quote.Price);
        }
    }
    #endregion

    #region await-assert
    public partial class PricingActorSpecs
    {
        [Fact]
        public async Task PricingActor_should_record_every_lookup_in_audit_log()
        {
            var pricing = await ActorRegistry.GetAsync<PricingActor>();

            pricing.Tell(new GetPrice("sku-1"), ActorRefs.NoSender);

            // the audit entry is a side effect, not a reply - poll until it shows up
            await AwaitAssertAsync(() =>
                Assert.Contains(new PriceLookedUp("sku-1", 12.50m), _auditLog.Entries));
        }
    }
    #endregion

    #region replace-actor
    public class PricingActorAuditSpecs : Akka.Hosting.TestKit.TestKit
    {
        public PricingActorAuditSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        protected override void ConfigureServices(HostBuilderContext context, IServiceCollection services)
        {
            services.AddSingleton<IPriceService>(
                new FakePriceService(new Dictionary<string, decimal> { ["sku-1"] = 12.50m }));
        }

        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            builder
                .WithActors((system, registry) =>
                {
                    // anything sent to PriceAuditActor now goes to this test's TestActor
                    registry.Register<PriceAuditActor>(registry.Get<TestProbe>());
                })
                .AddPricingActors();
        }

        [Fact]
        public async Task PricingActor_should_send_each_lookup_to_audit_actor()
        {
            var pricing = await ActorRegistry.GetAsync<PricingActor>();
            var replyProbe = CreateTestProbe();

            pricing.Tell(new GetPrice("sku-1"), replyProbe);

            var lookup = await ExpectMsgAsync<PriceLookedUp>();
            Assert.Equal(new PriceLookedUp("sku-1", 12.50m), lookup);

            // exactly one audit message per lookup
            await ExpectNoMsgAsync(TimeSpan.FromMilliseconds(250));
        }
    }
    #endregion

    // ---------------------------------------------------------------
    // Persistence
    // ---------------------------------------------------------------

    public sealed record AddItem(string Sku);

    public sealed record ItemAdded(string Sku);

    public sealed record CartContents(string[] Items);

    public sealed class GetCart
    {
        public static readonly GetCart Instance = new();

        private GetCart()
        {
        }
    }

    #region cart-actor
    public sealed class ShoppingCartActor : ReceivePersistentActor
    {
        private readonly List<string> _items = new();

        public ShoppingCartActor(string cartId)
        {
            PersistenceId = $"cart-{cartId}";

            Recover<ItemAdded>(evt => _items.Add(evt.Sku));

            Command<AddItem>(cmd =>
            {
                Persist(new ItemAdded(cmd.Sku), evt =>
                {
                    _items.Add(evt.Sku);
                    Sender.Tell(evt);
                });
            });

            Command<GetCart>(_ => Sender.Tell(new CartContents(_items.ToArray())));
        }

        public override string PersistenceId { get; }
    }
    #endregion

    #region persistence-in-memory
    public class ShoppingCartSpecs : Akka.Hosting.TestKit.TestKit
    {
        public ShoppingCartSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            // replaces the production journal and snapshot store for this test
            builder
                .WithInMemoryJournal()
                .WithInMemorySnapshotStore();
        }

        [Fact]
        public async Task ShoppingCart_should_recover_items_after_restart()
        {
            var props = Props.Create(() => new ShoppingCartActor("42"));

            var cart = Sys.ActorOf(props);
            cart.Tell(new AddItem("sku-1"), TestActor);
            await ExpectMsgAsync<ItemAdded>();
            cart.Tell(new AddItem("sku-2"), TestActor);
            await ExpectMsgAsync<ItemAdded>();

            // stop the first incarnation and wait until it's gone
            await WatchAsync(cart);
            cart.Tell(PoisonPill.Instance);
            await ExpectTerminatedAsync(cart);

            // a new incarnation with the same PersistenceId replays the journal
            var recovered = Sys.ActorOf(props);
            recovered.Tell(GetCart.Instance, TestActor);

            var contents = await ExpectMsgAsync<CartContents>();
            Assert.Equal(new[] { "sku-1", "sku-2" }, contents.Items);
        }
    }
    #endregion

    #region persistence-failure
    public class ShoppingCartJournalFailureSpecs : Akka.Hosting.TestKit.PersistenceTestKit
    {
        public ShoppingCartJournalFailureSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        [Fact]
        public async Task ShoppingCart_should_stop_when_journal_write_fails()
        {
            var cart = Sys.ActorOf(Props.Create(() => new ShoppingCartActor("43")));
            await WatchAsync(cart);

            await WithJournalWrite(write => write.Fail(), async () =>
            {
                cart.Tell(new AddItem("sku-1"), TestActor);

                // a failed Persist always stops the persistent actor
                await ExpectTerminatedAsync(cart);
            });
        }
    }
    #endregion
}
