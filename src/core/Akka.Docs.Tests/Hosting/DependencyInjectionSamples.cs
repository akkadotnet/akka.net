//-----------------------------------------------------------------------
// <copyright file="DependencyInjectionSamples.cs" company="Akka.NET Project">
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
using Akka.Cluster.Sharding;
using Akka.Event;
using Akka.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;
using HostingTestKit = Akka.Hosting.TestKit.TestKit;

// Samples for docs/articles/hosting/dependency-injection.md
namespace DocsExamples.Hosting.DependencyInjection
{
    // ---------------------------------------------------------------
    // Messages and domain types (not shown on the page)
    // ---------------------------------------------------------------

    public interface ICustomerMessage
    {
        string CustomerId { get; }
    }

    public sealed class PlaceOrder : ICustomerMessage
    {
        public PlaceOrder(string customerId, string orderId, string sku, int quantity)
        {
            CustomerId = customerId;
            OrderId = orderId;
            Sku = sku;
            Quantity = quantity;
        }

        public string CustomerId { get; }
        public string OrderId { get; }
        public string Sku { get; }
        public int Quantity { get; }
    }

    public sealed class OrderPlaced
    {
        public OrderPlaced(string orderId, decimal total)
        {
            OrderId = orderId;
            Total = total;
        }

        public string OrderId { get; }
        public decimal Total { get; }
    }

    public sealed class GetPrice
    {
        public GetPrice(string sku, int quantity)
        {
            Sku = sku;
            Quantity = quantity;
        }

        public string Sku { get; }
        public int Quantity { get; }
    }

    public sealed class PriceQuote
    {
        public PriceQuote(string sku, decimal total)
        {
            Sku = sku;
            Total = total;
        }

        public string Sku { get; }
        public decimal Total { get; }
    }

    public sealed class Order
    {
        public Order(string orderId, string sku, int quantity, decimal total)
        {
            OrderId = orderId;
            Sku = sku;
            Quantity = quantity;
            Total = total;
        }

        public string OrderId { get; }
        public string Sku { get; }
        public int Quantity { get; }
        public decimal Total { get; }
    }

    public sealed class FixedPricingService : IPricingService
    {
        public decimal PriceFor(string sku, int quantity) => quantity * 10m;
    }

    public interface IOrderRepository
    {
        Task SaveAsync(Order order, CancellationToken cancellationToken = default);
    }

    // stands in for a database: one instance for the whole application
    public sealed class InMemoryOrderStore
    {
        private int _disposedRepositories;

        public ConcurrentDictionary<string, Order> Orders { get; } = new ConcurrentDictionary<string, Order>();

        public int DisposedRepositories => Volatile.Read(ref _disposedRepositories);

        public void RecordDispose() => Interlocked.Increment(ref _disposedRepositories);
    }

    // stands in for a DbContext-backed repository: registered as scoped
    public sealed class InMemoryOrderRepository : IOrderRepository, IDisposable
    {
        private readonly InMemoryOrderStore _store;

        public InMemoryOrderRepository(InMemoryOrderStore store)
        {
            _store = store;
        }

        public Task SaveAsync(Order order, CancellationToken cancellationToken = default)
        {
            _store.Orders[order.OrderId] = order;
            return Task.CompletedTask;
        }

        public void Dispose() => _store.RecordDispose();
    }

    // ---------------------------------------------------------------
    // Actors consuming services
    // ---------------------------------------------------------------

    #region di-pricing-actor
    public interface IPricingService
    {
        decimal PriceFor(string sku, int quantity);
    }

    public sealed class PricingActor : ReceiveActor
    {
        // IPricingService is stateless and registered as a singleton,
        // so it's safe to hold for the actor's whole lifetime
        public PricingActor(IPricingService pricing)
        {
            Receive<GetPrice>(msg =>
            {
                var total = pricing.PriceFor(msg.Sku, msg.Quantity);
                Sender.Tell(new PriceQuote(msg.Sku, total));
            });
        }
    }
    #endregion

    #region di-scoped-actor
    public sealed class OrderWriterActor : ReceiveActor
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IPricingService _pricing;

        public OrderWriterActor(IServiceScopeFactory scopeFactory, IPricingService pricing)
        {
            _scopeFactory = scopeFactory;
            _pricing = pricing;

            ReceiveAsync<PlaceOrder>(async msg =>
            {
                var sender = Sender;
                var total = _pricing.PriceFor(msg.Sku, msg.Quantity);

                // one scope per message: the repository (and its DbContext, connection, etc.)
                // is created for this unit of work and disposed as soon as it's done
                using (var scope = _scopeFactory.CreateScope())
                {
                    var repository = scope.ServiceProvider.GetRequiredService<IOrderRepository>();
                    await repository.SaveAsync(new Order(msg.OrderId, msg.Sku, msg.Quantity, total));
                }

                sender.Tell(new OrderPlaced(msg.OrderId, total));
            });
        }
    }
    #endregion

    #region di-add-actors
    public static class OrderActorConfiguration
    {
        public static AkkaConfigurationBuilder AddOrderActors(this AkkaConfigurationBuilder builder)
        {
            return builder.WithActors((system, registry, resolver) =>
            {
                // resolver.Props<T>() fills every constructor parameter from the IServiceProvider
                var pricing = system.ActorOf(resolver.Props<PricingActor>(), "pricing");
                registry.Register<PricingActor>(pricing);

                var orderWriter = system.ActorOf(resolver.Props<OrderWriterActor>(), "order-writer");
                registry.Register<OrderWriterActor>(orderWriter);
            });
        }
    }
    #endregion

    // ---------------------------------------------------------------
    // Non-actor code consuming actors
    // ---------------------------------------------------------------

    #region di-required-actor
    // inject this into minimal API endpoints, controllers, SignalR hubs or gRPC services
    public sealed class OrderService
    {
        private readonly IRequiredActor<OrderWriterActor> _orderWriter;

        public OrderService(IRequiredActor<OrderWriterActor> orderWriter)
        {
            _orderWriter = orderWriter;
        }

        public Task<OrderPlaced> PlaceOrderAsync(PlaceOrder order, CancellationToken cancellationToken)
        {
            return _orderWriter.ActorRef.Ask<OrderPlaced>(order, TimeSpan.FromSeconds(5), cancellationToken);
        }
    }
    #endregion

    #region di-hosted-service
    public sealed class OrderImportService : BackgroundService
    {
        private readonly IRequiredActor<OrderWriterActor> _orderWriter;

        public OrderImportService(IRequiredActor<OrderWriterActor> orderWriter)
        {
            _orderWriter = orderWriter;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // Akka.Hosting starts actors in its own IHostedService, so this method can run
            // before the actor is registered: wait for it instead of reading ActorRef
            var orderWriter = await _orderWriter.GetAsync(stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                foreach (var order in await FetchPendingOrdersAsync(stoppingToken))
                    orderWriter.Tell(order);

                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            }
        }

        private static Task<IReadOnlyList<PlaceOrder>> FetchPendingOrdersAsync(CancellationToken cancellationToken)
        {
            // read from a queue, a file drop, an outbox table...
            return Task.FromResult<IReadOnlyList<PlaceOrder>>(Array.Empty<PlaceOrder>());
        }
    }
    #endregion

    public static class OrderSystemProgram
    {
        #region di-program
        public static IHost BuildHost(string[] args)
        {
            var builder = Host.CreateApplicationBuilder(args);

            // stateless and thread-safe: actors can take these in their constructors
            builder.Services.AddSingleton<IPricingService, FixedPricingService>();
            builder.Services.AddSingleton<InMemoryOrderStore>();

            // unit-of-work services: actors must open a scope to use these
            builder.Services.AddScoped<IOrderRepository, InMemoryOrderRepository>();

            // non-actor code that talks to actors
            builder.Services.AddSingleton<OrderService>();
            builder.Services.AddHostedService<OrderImportService>();

            builder.Services.AddAkka("OrderSystem", (akka, serviceProvider) =>
            {
                akka.AddOrderActors();
            });

            return builder.Build();
        }
        #endregion
    }

    // ---------------------------------------------------------------
    // Cluster Sharding with DI
    // ---------------------------------------------------------------

    #region di-sharding
    // registry key for the shard region: there's no "region" class, so use a marker type
    public sealed class CustomerRegion
    {
    }

    public sealed class CustomerActor : ReceiveActor
    {
        private readonly ILoggingAdapter _log = Context.GetLogger();

        // customerId is passed explicitly; IRequiredActor<OrderWriterActor> comes from DI
        public CustomerActor(string customerId, IRequiredActor<OrderWriterActor> orderWriter)
        {
            var writer = orderWriter.ActorRef;

            Receive<PlaceOrder>(msg =>
            {
                _log.Info("Customer {CustomerId} placed order {OrderId}", customerId, msg.OrderId);
                writer.Forward(msg);
            });
        }
    }

    public static class CustomerShardingConfiguration
    {
        private static readonly IMessageExtractor Extractor = HashCodeMessageExtractor.Create(
            maxNumberOfShards: 50,
            entityIdExtractor: msg => msg is ICustomerMessage customer ? customer.CustomerId : null);

        public static AkkaConfigurationBuilder AddCustomerSharding(this AkkaConfigurationBuilder builder)
        {
            return builder.WithShardRegion<CustomerRegion>(
                typeName: "customers",
                entityPropsFactory: (system, registry, resolver) =>
                    entityId => resolver.Props<CustomerActor>(entityId),
                messageExtractor: Extractor,
                shardOptions: new ShardOptions { Role = "orders" });
        }
    }
    #endregion

    // ---------------------------------------------------------------
    // Testing the same configuration
    // ---------------------------------------------------------------

    #region di-test
    public class OrderActorSpecs : HostingTestKit
    {
        public OrderActorSpecs(ITestOutputHelper output) : base(nameof(OrderActorSpecs), output)
        {
        }

        protected override void ConfigureServices(HostBuilderContext context, IServiceCollection services)
        {
            services.AddSingleton<IPricingService, FixedPricingService>();
            services.AddSingleton<InMemoryOrderStore>();
            services.AddScoped<IOrderRepository, InMemoryOrderRepository>();
        }

        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            // the same extension method Program.cs calls
            builder.AddOrderActors();
        }

        [Fact]
        public async Task OrderWriter_should_save_each_order_in_its_own_scope()
        {
            var orderWriter = await ActorRegistry.GetAsync<OrderWriterActor>();

            var placed = await orderWriter.Ask<OrderPlaced>(
                new PlaceOrder("customer-1", "order-1", "sku-42", 3), TimeSpan.FromSeconds(3));

            var store = Host.Services.GetRequiredService<InMemoryOrderStore>();
            Assert.Equal(30m, placed.Total);
            Assert.True(store.Orders.ContainsKey("order-1"));

            // the scoped repository was disposed before the reply was sent
            Assert.Equal(1, store.DisposedRepositories);
        }
    }
    #endregion
}
