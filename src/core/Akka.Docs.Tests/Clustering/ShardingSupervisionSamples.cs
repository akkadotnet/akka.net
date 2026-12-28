//-----------------------------------------------------------------------
// <copyright file="ShardingSupervisionSamples.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Sharding;
using Akka.Cluster.Tools.Singleton;
using Akka.Hosting;
using Xunit;

// Samples for the "Supervising Entity Actors" section of docs/articles/clustering/cluster-sharding.md.
// The Akka.Hosting method only configures a builder and never starts a host, so nothing here opens a
// socket or forms a cluster. The test at the bottom exercises the supervisor strategy without an ActorSystem.

namespace DocsExamples.Clustering.ShardingSupervision
{
    public sealed record ApplyPayment(string OrderId, decimal Amount);

    /// <summary>
    /// Thrown when an order's state is broken in a way a restart can't repair.
    /// </summary>
    public sealed class CorruptOrderStateException : Exception
    {
        public CorruptOrderStateException(string message) : base(message)
        {
        }
    }

    public sealed class OrderEntity : ReceiveActor
    {
        private decimal _balance;

        public OrderEntity(string orderId)
        {
            Receive<ApplyPayment>(payment =>
            {
                if (payment.OrderId != orderId)
                    throw new CorruptOrderStateException($"Order {orderId} received a payment for {payment.OrderId}");

                // a bad amount is a bug in one message, not in the entity - a restart is fine
                if (payment.Amount <= 0)
                    throw new ArgumentOutOfRangeException(nameof(payment), "Payment amount must be positive");

                _balance += payment.Amount;
                Sender.Tell(_balance);
            });
        }
    }

    /// <summary>
    /// ActorRegistry key for the order ShardRegion. Never instantiated.
    /// </summary>
    public sealed class OrderRegion
    {
        private OrderRegion()
        {
        }
    }

    public static class OrderSharding
    {
        public const string TypeName = "order";

        #region sharding-hashcode-extractor
        // the shard id is a hash of the entity id, so sharding can work out the shard for
        // ShardRegion.StartEntity on its own - never handle StartEntity in your extractor
        public static readonly IMessageExtractor Extractor = HashCodeMessageExtractor.Create(
            maxNumberOfShards: 100, // must never change while the cluster has data for this entity type
            entityIdExtractor: message => message is ApplyPayment payment ? payment.OrderId : null);
        #endregion

        #region sharding-start-region
        public static async Task<IActorRef> StartOrderRegionAsync(ActorSystem system)
        {
            // run this on every node that hosts order entities, with the same typeName and extractor
            var region = await ClusterSharding.Get(system).StartAsync(
                typeName: TypeName,
                entityPropsFactory: orderId => Props.Create(() => new OrderEntity(orderId)),
                settings: ClusterShardingSettings.Create(system),
                messageExtractor: Extractor);

            // the region routes by entity id: you never need to know which node hosts order-1234
            region.Tell(new ApplyPayment("order-1234", 25.00m));
            return region;
        }
        #endregion

        #region sharding-start-proxy
        public static Task<IActorRef> StartOrderProxyAsync(ActorSystem system)
        {
            // for nodes that message order entities without hosting any; "orders" is the hosting nodes' role
            return ClusterSharding.Get(system).StartProxyAsync(TypeName, role: "orders", messageExtractor: Extractor);
        }
        #endregion

        #region sharding-supervisor-strategy
        public static SupervisorStrategy CreateEntitySupervisor()
        {
            // inherit from ShardSupervisionStrategy, not OneForOneStrategy, or remembered
            // entities will keep being restarted after a Stop decision
            return new ShardSupervisionStrategy(
                maxNrOfRetries: 3,
                withinTimeRange: TimeSpan.FromMinutes(1),
                localOnlyDecider: cause => cause switch
                {
                    // a restart can't fix corrupt state, so stop the entity
                    CorruptOrderStateException => Directive.Stop,
                    // everything else: restart, except constructor / PreStart failures, which stop
                    _ => SupervisorStrategy.DefaultDecider.Decide(cause)
                });
        }
        #endregion

        #region sharding-supervisor-hosting
        public static AkkaConfigurationBuilder WithOrderShardRegion(this AkkaConfigurationBuilder builder)
        {
            // ShardOptions has no supervisor strategy property, so start this region yourself
            // instead of calling WithShardRegion<OrderRegion>
            return builder.WithActors(async (system, registry) =>
            {
                var sharding = ClusterSharding.Get(system); // also loads the sharding defaults
                var settings = ClusterShardingSettings.Create(system)
                    .WithStateStoreMode(StateStoreMode.DData)
                    .WithRememberEntities(true)
                    .WithSupervisorStrategy(CreateEntitySupervisor());

                var region = await sharding.StartAsync(
                    TypeName,
                    orderId => Props.Create(() => new OrderEntity(orderId)),
                    settings,
                    Extractor);

                // other code gets it with IRequiredActor<OrderRegion>, same as a WithShardRegion region
                registry.Register<OrderRegion>(region);
            });
        }
        #endregion
    }

    public class OrderEntitySupervisorSpec
    {
        [Fact]
        public void Supervisor_should_stop_on_corrupt_state_and_restart_on_other_failures()
        {
            var strategy = OrderSharding.CreateEntitySupervisor();

            var shardStrategy = Assert.IsAssignableFrom<ShardSupervisionStrategy>(strategy);
            Assert.Equal(3, shardStrategy.MaxNumberOfRetries);
            Assert.Equal(60_000, shardStrategy.WithinTimeRangeMilliseconds);

            Assert.Equal(Directive.Stop, strategy.Decider.Decide(new CorruptOrderStateException("bad state")));
            Assert.Equal(Directive.Stop, strategy.Decider.Decide(new ActorInitializationException("ctor failed")));
            Assert.Equal(Directive.Restart, strategy.Decider.Decide(new ArgumentOutOfRangeException("amount")));
        }

        [Fact]
        public void Sharding_settings_should_carry_the_entity_supervisor()
        {
            var shardingConfig = ClusterSharding.DefaultConfig().GetConfig("akka.cluster.sharding");
            var singletonConfig = ClusterSingleton.DefaultConfig().GetConfig("akka.cluster.singleton");

            var settings = ClusterShardingSettings.Create(shardingConfig, singletonConfig);
            Assert.Null(settings.SupervisorStrategy); // null == the built-in ShardSupervisionStrategy

            var strategy = OrderSharding.CreateEntitySupervisor();
            Assert.Same(strategy, settings.WithSupervisorStrategy(strategy).SupervisorStrategy);
        }
    }
}
