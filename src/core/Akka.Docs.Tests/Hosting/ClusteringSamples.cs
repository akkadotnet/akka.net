//-----------------------------------------------------------------------
// <copyright file="ClusteringSamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Hosting;
using Akka.Event;
using Akka.Hosting;
using Akka.Remote.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

// Samples for docs/articles/hosting/clustering.md and docs/articles/hosting/cluster-sharding.md.
// The setup methods build a host or configure a builder but never run it, so nothing here opens a socket
// or forms a cluster. The two test classes at the bottom run without any networking.

namespace DocsExamples.Hosting.Clustering
{
    using Akka.Cluster.Hosting.SBR;
    using Akka.Cluster.Tools.Client;
    using Akka.Cluster.Tools.PublishSubscribe;
    using Akka.Hosting.Coordination;

    public static class ClusterSetupSamples
    {
        #region cluster-basic
        public static IHost BuildHost(string[] args)
        {
            var builder = Host.CreateApplicationBuilder(args);

            builder.Services.AddAkka("OrderSystem", akka =>
            {
                akka
                    .WithRemoting(hostname: "0.0.0.0", port: 4053, publicHostname: "orders-1.internal")
                    .WithClustering(new ClusterOptions
                    {
                        Roles = ["backend"],
                        SeedNodes =
                        [
                            "akka.tcp://OrderSystem@orders-1.internal:4053",
                            "akka.tcp://OrderSystem@orders-2.internal:4053",
                            "akka.tcp://OrderSystem@orders-3.internal:4053",
                        ],
                    });
            });

            return builder.Build();
        }
        #endregion

        #region cluster-startup-gates
        public static AkkaConfigurationBuilder WithStartupGates(this AkkaConfigurationBuilder builder)
        {
            return builder.WithClustering(new ClusterOptions
            {
                Roles = ["backend"],
                SeedNodes = ["akka.tcp://OrderSystem@orders-1.internal:4053"],
                // the leader won't move anyone to Up until 3 nodes have joined...
                MinimumNumberOfMembers = 3,
                // ...and at least 2 of them have the "backend" role
                MinimumNumberOfMembersPerRole = new Dictionary<string, int> { ["backend"] = 2 },
                // readiness health check reports Unhealthy until this node is Up
                ClusterReadyCheck = true,
            });
        }
        #endregion

        #region cluster-sbr
        public static AkkaConfigurationBuilder WithOrderCluster(this AkkaConfigurationBuilder builder)
        {
            return builder.WithClustering(new ClusterOptions
            {
                Roles = ["backend"],
                SeedNodes = ["akka.tcp://OrderSystem@orders-1.internal:4053"],
                // only count "backend" nodes when deciding which side of a partition survives
                SplitBrainResolver = new KeepMajorityOption { Role = "backend" },
            });
        }
        #endregion

        #region cluster-sbr-lease
        public static AkkaConfigurationBuilder WithLeaseMajority(
            this AkkaConfigurationBuilder builder, LeaseOptionBase lease)
        {
            // lease comes from a lease package, e.g. KubernetesLeaseOption or AzureLeaseOption;
            // register it with that package's own extension method as well
            return builder.WithClustering(new ClusterOptions
            {
                Roles = ["backend"],
                SplitBrainResolver = new LeaseMajorityOption
                {
                    LeaseImplementation = lease,
                    LeaseName = "orders-akka-sbr",
                },
            });
        }
        #endregion

        #region distributed-pubsub
        public static AkkaConfigurationBuilder WithPriceFeed(this AkkaConfigurationBuilder builder)
        {
            return builder
                .WithDistributedPubSub(role: "") // empty role: run the mediator on every node
                .WithActors((system, registry) =>
                {
                    // WithDistributedPubSub registers the mediator under the DistributedPubSub key
                    var mediator = registry.Get<DistributedPubSub>();
                    system.ActorOf(Props.Create(() => new PriceSubscriber(mediator)), "price-subscriber");
                });
        }
        #endregion

        #region cluster-client
        // on the cluster nodes: expose an actor to processes outside the cluster
        public static AkkaConfigurationBuilder WithInventoryService(this AkkaConfigurationBuilder builder)
        {
            return builder
                .WithClusterClientReceptionist()
                .WithActors((system, registry) =>
                {
                    var inventory = system.ActorOf(Props.Create<InventoryActor>(), "inventory");
                    ClusterClientReceptionist.Get(system).RegisterService(inventory);
                });
        }

        // on the client process: Akka.Remote only, no WithClustering
        public static AkkaConfigurationBuilder WithInventoryClient(this AkkaConfigurationBuilder builder)
        {
            return builder
                .WithRemoting(hostname: "0.0.0.0", port: 0, publicHostname: "web-1.internal")
                .WithClusterClient<InventoryClient>(new[]
                {
                    "akka.tcp://OrderSystem@orders-1.internal:4053/system/receptionist",
                    "akka.tcp://OrderSystem@orders-2.internal:4053/system/receptionist",
                });
        }

        public static void SendStockCheck(IActorRegistry registry, string sku)
        {
            var client = registry.Get<InventoryClient>();
            client.Tell(new ClusterClient.Send("/user/inventory", new CheckStock(sku)));
        }
        #endregion
    }

    #region distributed-pubsub-actor
    public sealed class PriceChanged
    {
        public PriceChanged(string sku, decimal price)
        {
            Sku = sku;
            Price = price;
        }

        public string Sku { get; }
        public decimal Price { get; }
    }

    public sealed class PriceSubscriber : ReceiveActor
    {
        private readonly ILoggingAdapter _log = Context.GetLogger();
        private readonly IActorRef _mediator;

        public PriceSubscriber(IActorRef mediator)
        {
            _mediator = mediator;

            Receive<SubscribeAck>(ack => _log.Info("Subscribed to {0}", ack.Subscribe.Topic));
            Receive<PriceChanged>(price => _log.Info("{0} is now {1}", price.Sku, price.Price));
        }

        protected override void PreStart()
        {
            _mediator.Tell(new Subscribe("prices", Self));
        }
    }

    public static class PricePublisher
    {
        // any node can publish; every subscriber to "prices" on every node receives it
        public static void PublishPrice(IActorRef mediator, PriceChanged price)
        {
            mediator.Tell(new Publish("prices", price));
        }
    }
    #endregion

    /// <summary>
    /// ActorRegistry key for the ClusterClient. Never instantiated.
    /// </summary>
    public sealed class InventoryClient
    {
        private InventoryClient() { }
    }

    public sealed class CheckStock
    {
        public CheckStock(string sku) => Sku = sku;

        public string Sku { get; }
    }

    public sealed class InventoryActor : ReceiveActor
    {
        public InventoryActor()
        {
            Receive<CheckStock>(check => Sender.Tell(0));
        }
    }
}

namespace DocsExamples.Hosting.Clustering
{
    using Akka.DistributedData;

    public static class DistributedDataSamples
    {
        #region distributed-data
        public static AkkaConfigurationBuilder WithVisitCounter(this AkkaConfigurationBuilder builder)
        {
            return builder
                .WithDistributedData(new DDataOptions
                {
                    // replicas only run on "backend" nodes
                    Role = "backend",
                })
                .WithActors((system, registry) =>
                {
                    var replicator = DistributedData.Get(system).Replicator;
                    var counter = system.ActorOf(
                        Props.Create(() => new VisitCounter(replicator)), "visit-counter");
                    registry.Register<VisitCounter>(counter);
                });
        }
        #endregion
    }

    #region distributed-data-actor
    public sealed class PageVisited
    {
        public static readonly PageVisited Instance = new();

        private PageVisited() { }
    }

    public sealed class VisitCounter : ReceiveActor
    {
        private static readonly GCounterKey VisitsKey = new("page-visits");

        public VisitCounter(IActorRef replicator)
        {
            var self = Akka.Cluster.Cluster.Get(Context.System).SelfUniqueAddress;

            Receive<PageVisited>(_ =>
            {
                // WriteLocal: update this node's replica now and let gossip spread it
                replicator.Tell(Dsl.Update(VisitsKey, GCounter.Empty, WriteLocal.Instance,
                    counter => counter.Increment(self)));
            });

            // the replicator acknowledges every update
            Receive<UpdateSuccess>(_ => { });
        }
    }
    #endregion
}

namespace DocsExamples.Hosting.ClusterSharding
{
    using Akka.Cluster.Sharding;

    #region sharding-messages
    public interface IWithCustomerId
    {
        string CustomerId { get; }
    }

    public sealed class Deposit : IWithCustomerId
    {
        public Deposit(string customerId, decimal amount)
        {
            CustomerId = customerId;
            Amount = amount;
        }

        public string CustomerId { get; }
        public decimal Amount { get; }
    }

    public sealed class GetBalance : IWithCustomerId
    {
        public GetBalance(string customerId) => CustomerId = customerId;

        public string CustomerId { get; }
    }

    public sealed class CustomerBalance
    {
        public CustomerBalance(string customerId, decimal balance)
        {
            CustomerId = customerId;
            Balance = balance;
        }

        public string CustomerId { get; }
        public decimal Balance { get; }
    }
    #endregion

    #region sharding-extractor
    public sealed class CustomerMessageExtractor : HashCodeMessageExtractor
    {
        // about 10 shards per node at peak: room for up to 20 backend nodes.
        // never change this number on a running cluster.
        public CustomerMessageExtractor() : base(maxNumberOfShards: 200)
        {
        }

        public override string? EntityId(object message)
            => message is IWithCustomerId withId ? withId.CustomerId : null;
    }
    #endregion

    #region sharding-entity
    public sealed class CustomerActor : ReceiveActor
    {
        private decimal _balance;

        public CustomerActor(string customerId)
        {
            Receive<Deposit>(deposit => { _balance += deposit.Amount; });
            Receive<GetBalance>(_ => Sender.Tell(new CustomerBalance(customerId, _balance)));
        }
    }
    #endregion

    #region sharding-marker
    /// <summary>
    /// ActorRegistry key for the customer ShardRegion, or for its proxy on nodes that don't host
    /// customers. Never instantiated.
    /// </summary>
    public sealed class CustomerRegion
    {
        private CustomerRegion() { }
    }
    #endregion

    public static class CustomerShardingSetup
    {
        #region sharding-region
        public static AkkaConfigurationBuilder WithCustomerShards(this AkkaConfigurationBuilder builder)
        {
            return builder.WithShardRegion<CustomerRegion>(
                typeName: "customer",
                entityPropsFactory: customerId => Props.Create(() => new CustomerActor(customerId)),
                messageExtractor: new CustomerMessageExtractor(),
                shardOptions: new ShardOptions
                {
                    // only nodes with this role host customer entities
                    Role = "backend",
                    // keep shard allocation state in Distributed Data, not in a journal
                    StateStoreMode = StateStoreMode.DData,
                });
        }
        #endregion

        #region sharding-region-di
        public static AkkaConfigurationBuilder WithCustomerShardsFromDi(this AkkaConfigurationBuilder builder)
        {
            return builder.WithShardRegion<CustomerRegion>(
                "customer",
                (_, _, resolver) => customerId => resolver.Props<CustomerActor>(customerId),
                new CustomerMessageExtractor(),
                new ShardOptions { Role = "backend", StateStoreMode = StateStoreMode.DData });
        }
        #endregion

        #region sharding-proxy
        public static AkkaConfigurationBuilder WithCustomerShardProxy(this AkkaConfigurationBuilder builder)
        {
            // same type name, extractor, and registry key as the real region
            return builder.WithShardRegionProxy<CustomerRegion>(
                typeName: "customer",
                roleName: "backend",
                messageExtractor: new CustomerMessageExtractor());
        }
        #endregion

        #region sharding-remember-entities
        public static AkkaConfigurationBuilder WithRememberedCustomers(this AkkaConfigurationBuilder builder)
        {
            return builder.WithShardRegion<CustomerRegion>(
                typeName: "customer",
                entityPropsFactory: customerId => Props.Create(() => new CustomerActor(customerId)),
                messageExtractor: new CustomerMessageExtractor(),
                shardOptions: new ShardOptions
                {
                    Role = "backend",
                    StateStoreMode = StateStoreMode.DData,
                    // restart every known entity after a rebalance or crash; turns off idle passivation
                    RememberEntities = true,
                    // keep the list of remembered entities in the default Akka.Persistence journal
                    RememberEntitiesStore = RememberEntitiesStore.Eventsourced,
                });
        }
        #endregion

        #region sharding-ddata
        public static AkkaConfigurationBuilder WithDurableShardingState(this AkkaConfigurationBuilder builder)
        {
            // applies to every entity type: sharding runs one replicator per role
            return builder.WithShardingDistributedData(options =>
            {
                // a fixed path, so a restarted node finds its remembered entities again
                options.Durable.Lmdb.Directory = "/var/lib/orders/sharding-ddata";
            });
        }
        #endregion

        #region sharding-passivation
        public static AkkaConfigurationBuilder WithShortLivedCustomers(this AkkaConfigurationBuilder builder)
        {
            return builder.WithShardRegion<CustomerRegion>(
                typeName: "customer",
                entityPropsFactory: customerId => Props.Create(() => new CustomerActor(customerId)),
                messageExtractor: new CustomerMessageExtractor(),
                shardOptions: new ShardOptions
                {
                    Role = "backend",
                    StateStoreMode = StateStoreMode.DData,
                    // stop entities that haven't received a message in 10 minutes (default: 2 minutes)
                    PassivateIdleEntityAfter = TimeSpan.FromMinutes(10),
                });
        }
        #endregion
    }

    public static class ShardingProgram
    {
        #region sharding-program
        public static IHost BuildHost(string[] args)
        {
            var builder = Host.CreateApplicationBuilder(args);

            builder.Services.AddSingleton<CustomerService>();
            builder.Services.AddAkka("OrderSystem", akka =>
            {
                akka
                    .WithRemoting(hostname: "0.0.0.0", port: 4053, publicHostname: "orders-1.internal")
                    .WithClustering(new ClusterOptions
                    {
                        Roles = ["backend"],
                        SeedNodes = ["akka.tcp://OrderSystem@orders-1.internal:4053"],
                    })
                    .WithCustomerShards();
            });

            return builder.Build();
        }
        #endregion
    }

    #region sharding-service
    public sealed class CustomerService
    {
        private readonly IRequiredActor<CustomerRegion> _customers;

        public CustomerService(IRequiredActor<CustomerRegion> customers)
        {
            _customers = customers;
        }

        public void AddFunds(string customerId, decimal amount)
        {
            _customers.ActorRef.Tell(new Deposit(customerId, amount));
        }

        public Task<CustomerBalance> GetBalanceAsync(string customerId, CancellationToken ct)
        {
            return _customers.ActorRef.Ask<CustomerBalance>(
                new GetBalance(customerId), TimeSpan.FromSeconds(3), ct);
        }
    }
    #endregion

    #region singleton-actor
    public sealed class RunSettlement
    {
        public static readonly RunSettlement Instance = new();

        private RunSettlement() { }
    }

    /// <summary>
    /// Starts one settlement batch every 5 minutes for the whole cluster.
    /// </summary>
    public sealed class SettlementScheduler : ReceiveActor, IWithTimers
    {
        private readonly ILoggingAdapter _log = Context.GetLogger();

        public ITimerScheduler Timers { get; set; } = null!;

        public SettlementScheduler()
        {
            Receive<RunSettlement>(_ => _log.Info("Starting settlement batch"));
        }

        protected override void PreStart()
        {
            Timers.StartPeriodicTimer("settle", RunSettlement.Instance, TimeSpan.FromMinutes(5));
        }
    }
    #endregion

    public static class SingletonSetup
    {
        #region singleton
        public static AkkaConfigurationBuilder WithSettlementScheduler(this AkkaConfigurationBuilder builder)
        {
            // starts the singleton manager and a proxy, and registers the proxy under SettlementScheduler
            return builder.WithSingleton<SettlementScheduler>(
                singletonName: "settlement-scheduler",
                actorProps: Props.Create<SettlementScheduler>(),
                options: new ClusterSingletonOptions { Role = "backend" });
        }
        #endregion

        #region singleton-proxy
        public static AkkaConfigurationBuilder WithSettlementSchedulerProxy(this AkkaConfigurationBuilder builder)
        {
            // Role tells the proxy which nodes can host the singleton
            return builder.WithSingletonProxy<SettlementScheduler>(
                singletonName: "settlement-scheduler",
                options: new ClusterSingletonOptions { Role = "backend" });
        }
        #endregion
    }

    #region sharded-daemon-actor
    public sealed class IndexDocument
    {
        public IndexDocument(string documentId) => DocumentId = documentId;

        public string DocumentId { get; }
    }

    public sealed class IndexWorker : ReceiveActor
    {
        private readonly ILoggingAdapter _log = Context.GetLogger();

        public IndexWorker(int workerId)
        {
            Receive<IndexDocument>(doc => _log.Info("Worker {0} indexing {1}", workerId, doc.DocumentId));
        }
    }

    /// <summary>
    /// ActorRegistry key for the search indexer daemon router. Never instantiated.
    /// </summary>
    public sealed class SearchIndexers
    {
        private SearchIndexers() { }
    }
    #endregion

    public static class ShardedDaemonSetup
    {
        #region sharded-daemon
        public static AkkaConfigurationBuilder WithSearchIndexers(this AkkaConfigurationBuilder builder)
        {
            return builder.WithShardedDaemonProcess<SearchIndexers>(
                name: "search-indexers",
                numberOfInstances: 4,
                entityPropsFactory: (_, _, _) => workerId => Props.Create(() => new IndexWorker(workerId)),
                options: new ClusterDaemonOptions { Role = "backend" });
        }
        #endregion

        #region sharded-daemon-proxy
        public static AkkaConfigurationBuilder WithSearchIndexersProxy(this AkkaConfigurationBuilder builder)
        {
            // name, instance count, and role must match the WithShardedDaemonProcess call
            return builder.WithShardedDaemonProcessProxy<SearchIndexers>(
                name: "search-indexers",
                numberOfInstances: 4,
                role: "backend");
        }
        #endregion
    }

    public sealed class CustomerMessageExtractorSpecs
    {
        #region sharding-extractor-test
        [Fact]
        public void Should_route_all_messages_for_a_customer_to_the_same_shard()
        {
            var extractor = new CustomerMessageExtractor();
            var deposit = new Deposit("customer-42", 10m);
            var query = new GetBalance("customer-42");

            Assert.Equal("customer-42", extractor.EntityId(deposit));
            Assert.Equal("customer-42", extractor.EntityId(query));
            Assert.Equal(extractor.ShardId("customer-42", deposit), extractor.ShardId("customer-42", query));

            // a message without a customer id can't be routed
            Assert.Null(extractor.EntityId("not a customer message"));
        }
        #endregion
    }

    #region sharding-testkit
    public sealed class CustomerServiceSpecs : Akka.Hosting.TestKit.TestKit
    {
        public CustomerServiceSpecs(ITestOutputHelper output)
            : base(nameof(CustomerServiceSpecs), output)
        {
        }

        protected override void ConfigureServices(HostBuilderContext context, IServiceCollection services)
        {
            services.AddSingleton<CustomerService>();
        }

        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            // no WithClustering or WithShardRegion: the test registers a probe under CustomerRegion
        }

        [Fact]
        public async Task Should_ask_the_customer_region_for_a_balance()
        {
            var region = CreateTestProbe();
            ActorRegistry.Register<CustomerRegion>(region.Ref);
            var service = Host.Services.GetRequiredService<CustomerService>();

            var balanceTask = service.GetBalanceAsync("customer-42", TestContext.Current.CancellationToken);

            var query = await region.ExpectMsgAsync<GetBalance>();
            Assert.Equal("customer-42", query.CustomerId);
            region.Reply(new CustomerBalance("customer-42", 100m));

            var balance = await balanceTask;
            Assert.Equal(100m, balance.Balance);
        }
    }
    #endregion
}
