//-----------------------------------------------------------------------
// <copyright file="QuickStartSamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Akka;
using Akka.Actor;
using Akka.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

// Samples for docs/articles/hosting/index.md
namespace DocsExamples.Hosting.QuickStart
{
    #region quickstart-actor
    public sealed class Greet
    {
        public Greet(string name)
        {
            Name = name;
        }

        public string Name { get; }
    }

    public sealed class GreeterActor : ReceiveActor
    {
        public GreeterActor()
        {
            Receive<Greet>(greet => Sender.Tell($"Hello, {greet.Name}!"));
        }
    }
    #endregion

    #region quickstart-extension
    public static class GreeterConfiguration
    {
        public static AkkaConfigurationBuilder AddGreeterActor(this AkkaConfigurationBuilder builder)
        {
            return builder.WithActors((system, registry) =>
            {
                var greeter = system.ActorOf(Props.Create(() => new GreeterActor()), "greeter");

                // the registry key is a type - here we use the actor's own type
                registry.Register<GreeterActor>(greeter);
            });
        }
    }
    #endregion

    #region quickstart-hosted-service
    public sealed class GreetingService : BackgroundService
    {
        private readonly IRequiredActor<GreeterActor> _greeter;
        private readonly ILogger<GreetingService> _logger;

        public GreetingService(IRequiredActor<GreeterActor> greeter, ILogger<GreetingService> logger)
        {
            _greeter = greeter;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // waits until WithActors has registered the greeter, so it's safe during startup
            var greeter = await _greeter.GetAsync(stoppingToken);

            // always give Ask a timeout - a lost reply otherwise waits forever
            var reply = await greeter.Ask<string>(new Greet("Akka.NET"), TimeSpan.FromSeconds(3), stoppingToken);
            _logger.LogInformation("Greeter replied: {Reply}", reply);
        }
    }
    #endregion

    public static class QuickStartProgram
    {
        #region quickstart-program
        public static IHost BuildHost(string[] args)
        {
            var builder = Host.CreateApplicationBuilder(args);

            builder.Services.AddAkka("MyActorSystem", (akka, serviceProvider) =>
            {
                akka
                    // send Akka.NET logs to the host's ILoggerFactory
                    .ConfigureLoggers(logging => logging.AddLoggerFactory())
                    .AddGreeterActor();
            });

            // an ordinary .NET service that talks to an actor
            builder.Services.AddHostedService<GreetingService>();

            return builder.Build();
        }
        #endregion
    }

    #region quickstart-test
    public class GreeterActorSpecs : Akka.Hosting.TestKit.TestKit
    {
        public GreeterActorSpecs(ITestOutputHelper output) : base(nameof(GreeterActorSpecs), output)
        {
        }

        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            // the same extension method the production host uses
            builder.AddGreeterActor();
        }

        [Fact]
        public async Task Greeter_should_reply_to_Greet()
        {
            var greeter = await ActorRegistry.GetAsync<GreeterActor>();

            var reply = await greeter.Ask<string>(new Greet("tests"), TimeSpan.FromSeconds(3));

            Assert.Equal("Hello, tests!", reply);
        }
    }
    #endregion
}

// Samples for docs/articles/hosting/lifecycle.md
namespace DocsExamples.Hosting.Lifecycle
{
    public sealed class CheckStock
    {
        public CheckStock(string sku)
        {
            Sku = sku;
        }

        public string Sku { get; }
    }

    public sealed class StockLevel
    {
        public StockLevel(string sku, int quantity)
        {
            Sku = sku;
            Quantity = quantity;
        }

        public string Sku { get; }

        public int Quantity { get; }
    }

    #region lifecycle-inventory-actor
    public sealed class InventoryActor : ReceiveActor, IWithStash
    {
        public sealed class WaitUntilReady
        {
            public static readonly WaitUntilReady Instance = new();
            private WaitUntilReady() { }
        }

        public sealed class Ready
        {
            public static readonly Ready Instance = new();
            private Ready() { }
        }

        private sealed class StockLoaded
        {
            public StockLoaded(IReadOnlyDictionary<string, int> stock)
            {
                Stock = stock;
            }

            public IReadOnlyDictionary<string, int> Stock { get; }
        }

        private IReadOnlyDictionary<string, int> _stock = new Dictionary<string, int>();

        public IStash Stash { get; set; }

        public InventoryActor()
        {
            Loading();
        }

        protected override void PreStart()
        {
            // don't block the constructor or PreStart on I/O - pipe the result back as a message
            LoadStockAsync().PipeTo(Self, success: stock => new StockLoaded(stock));
        }

        private void Loading()
        {
            Receive<StockLoaded>(loaded =>
            {
                _stock = loaded.Stock;
                Become(Running);
                Stash.UnstashAll();
            });

            Receive<Status.Failure>(failure => OnLoadFailed(failure));

            // everything else waits until the stock is loaded
            ReceiveAny(_ => Stash.Stash());
        }

        private static void OnLoadFailed(Status.Failure failure)
        {
            // crash and let the supervisor restart us, which re-runs PreStart
            throw new InvalidOperationException("Unable to load inventory", failure.Cause);
        }

        private void Running()
        {
            Receive<WaitUntilReady>(_ => Sender.Tell(Ready.Instance));
            Receive<CheckStock>(check =>
            {
                var quantity = _stock.TryGetValue(check.Sku, out var q) ? q : 0;
                Sender.Tell(new StockLevel(check.Sku, quantity));
            });
        }

        // stands in for a database or HTTP call
        private static async Task<IReadOnlyDictionary<string, int>> LoadStockAsync()
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50));
            return new Dictionary<string, int> { ["sku-1"] = 10, ["sku-2"] = 0 };
        }
    }
    #endregion

    public sealed class OrdersActor : ReceiveActor
    {
        public sealed class ResumePendingOrders
        {
            public static readonly ResumePendingOrders Instance = new();
            private ResumePendingOrders() { }
        }

        public OrdersActor(IRequiredActor<InventoryActor> inventory)
        {
            // safe in the constructor: the inventory actor was registered by an earlier WithActors call
            var inventoryRef = inventory.ActorRef;

            Receive<CheckStock>(check => inventoryRef.Forward(check));
            Receive<ResumePendingOrders>(_ =>
            {
                // reload and resume any orders that were in flight when the process last stopped
            });
        }
    }

    public static class InventoryConfiguration
    {
        #region lifecycle-startup-order
        public static AkkaConfigurationBuilder AddInventoryActors(this AkkaConfigurationBuilder builder)
        {
            return builder
                // 1. runs first - the host waits for the returned Task before moving on
                .WithActors(async (system, registry) =>
                {
                    var inventory = system.ActorOf(Props.Create(() => new InventoryActor()), "inventory");
                    registry.Register<InventoryActor>(inventory);

                    // hold startup until the inventory is loaded - always with a timeout
                    await inventory.Ask<InventoryActor.Ready>(
                        InventoryActor.WaitUntilReady.Instance, TimeSpan.FromSeconds(10));
                })
                // 2. runs second, so the inventory actor is already in the registry
                .WithActors((system, registry, resolver) =>
                {
                    var orders = system.ActorOf(resolver.Props<OrdersActor>(), "orders");
                    registry.Register<OrdersActor>(orders);
                })
                // 3. runs after every WithActors delegate has finished
                .AddStartup((system, registry) =>
                {
                    registry.Get<OrdersActor>().Tell(OrdersActor.ResumePendingOrders.Instance);
                });
        }
        #endregion

        #region lifecycle-shutdown-task
        public static AkkaConfigurationBuilder AddOrdersShutdownTask(this AkkaConfigurationBuilder builder)
        {
            return builder.AddStartup((system, registry) =>
            {
                var orders = registry.Get<OrdersActor>();

                // let the orders actor finish the messages already in its mailbox,
                // before the node leaves the cluster or the ActorSystem terminates
                CoordinatedShutdown.Get(system).AddTask(
                    CoordinatedShutdown.PhaseServiceStop,
                    "stop-orders",
                    async () =>
                    {
                        await orders.GracefulStop(TimeSpan.FromSeconds(3));
                        return Done.Instance;
                    });
            });
        }
        #endregion
    }

    public sealed class OrderImportService : BackgroundService
    {
        private readonly IRequiredActor<OrdersActor> _orders;

        public OrderImportService(IRequiredActor<OrdersActor> orders)
        {
            _orders = orders;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var orders = await _orders.GetAsync(stoppingToken);
            orders.Tell(OrdersActor.ResumePendingOrders.Instance);
        }
    }

    public static class LifecycleProgram
    {
        #region lifecycle-program
        public static IHost BuildHost(string[] args)
        {
            var builder = Host.CreateApplicationBuilder(args);

            // leave enough time for CoordinatedShutdown to hand off shards and leave the cluster
            builder.Services.Configure<HostOptions>(options =>
                options.ShutdownTimeout = TimeSpan.FromSeconds(60));

            builder.Services.AddAkka("OrdersSystem", (akka, serviceProvider) =>
            {
                akka
                    .AddInventoryActors()
                    .AddOrdersShutdownTask();
            });

            // registered after AddAkka: starts once every WithActors and AddStartup
            // delegate has finished, and stops before the ActorSystem shuts down
            builder.Services.AddHostedService<OrderImportService>();

            return builder.Build();
        }
        #endregion
    }

    #region lifecycle-startup-test
    public class InventoryStartupSpecs : Akka.Hosting.TestKit.TestKit
    {
        public InventoryStartupSpecs(ITestOutputHelper output) : base(nameof(InventoryStartupSpecs), output)
        {
        }

        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            builder.AddInventoryActors();
        }

        [Fact]
        public async Task Inventory_should_be_loaded_before_the_test_starts()
        {
            // the TestKit waits for every WithActors and AddStartup delegate before running the test,
            // so the registry is populated and the inventory has already loaded its stock
            var orders = ActorRegistry.Get<OrdersActor>();

            var stock = await orders.Ask<StockLevel>(new CheckStock("sku-1"), TimeSpan.FromSeconds(3));

            Assert.Equal(10, stock.Quantity);
        }
    }
    #endregion
}
