//-----------------------------------------------------------------------
// <copyright file="PersistenceSamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

// Samples for docs/articles/hosting/persistence.md
namespace DocsExamples.Hosting.Persistence
{
    // usings live inside the namespace so that sibling DocsExamples.Hosting.* namespaces
    // can never shadow the Akka.NET types used here
    using System;
    using System.Collections.Generic;
    using System.Collections.Immutable;
    using System.Text;
    using System.Threading.Tasks;
    using Akka;
    using Akka.Actor;
    using Akka.Configuration;
    using Akka.Hosting;
    using Akka.Hosting.TestKit;
    using Akka.Persistence;
    using Akka.Persistence.Hosting;
    using Akka.Persistence.Journal;
    using FluentAssertions;
    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.Extensions.Diagnostics.HealthChecks;
    using Microsoft.Extensions.Hosting;
    using Xunit;

    #region cart-messages
    public sealed class AddItem
    {
        public AddItem(string sku, int quantity)
        {
            Sku = sku;
            Quantity = quantity;
        }

        public string Sku { get; }
        public int Quantity { get; }
    }

    public sealed class ItemAdded
    {
        public ItemAdded(string sku, int quantity)
        {
            Sku = sku;
            Quantity = quantity;
        }

        public string Sku { get; }
        public int Quantity { get; }
    }

    // the shape ItemAdded had before Quantity existed - old journals still contain it
    public sealed class ItemAddedV1
    {
        public ItemAddedV1(string sku)
        {
            Sku = sku;
        }

        public string Sku { get; }
    }
    #endregion

    public sealed class GetCart
    {
        public static readonly GetCart Instance = new();

        private GetCart()
        {
        }
    }

    public sealed class CartState
    {
        public static readonly CartState Empty = new(ImmutableDictionary<string, int>.Empty);

        public CartState(ImmutableDictionary<string, int> items)
        {
            Items = items;
        }

        public ImmutableDictionary<string, int> Items { get; }

        public CartState Apply(ItemAdded evt)
        {
            var current = Items.TryGetValue(evt.Sku, out var quantity) ? quantity : 0;
            return new CartState(Items.SetItem(evt.Sku, current + evt.Quantity));
        }
    }

    public sealed class ShoppingCartActor : ReceivePersistentActor
    {
        private const int SnapshotInterval = 100;
        private CartState _state = CartState.Empty;

        public ShoppingCartActor(string cartId)
        {
            PersistenceId = $"cart-{cartId}";

            Recover<SnapshotOffer>(offer =>
            {
                if (offer.Snapshot is CartState state)
                    _state = state;
            });

            Recover<ItemAdded>(evt => { _state = _state.Apply(evt); });

            Command<AddItem>(cmd =>
            {
                Persist(new ItemAdded(cmd.Sku, cmd.Quantity), evt =>
                {
                    _state = _state.Apply(evt);
                    if (LastSequenceNr % SnapshotInterval == 0)
                        SaveSnapshot(_state);
                    Sender.Tell(_state);
                });
            });

            Command<GetCart>(_ => { Sender.Tell(_state); });
            Command<SaveSnapshotSuccess>(_ => { });
            Command<SaveSnapshotFailure>(_ => { });
        }

        public override string PersistenceId { get; }
    }

    #region cart-event-adapters
    public sealed class ItemAddedUpcaster : IReadEventAdapter
    {
        public IEventSequence FromJournal(object evt, string manifest)
        {
            return evt switch
            {
                // old events had no quantity, so each one meant "add one"
                ItemAddedV1 v1 => EventSequence.Single(new ItemAdded(v1.Sku, 1)),
                _ => EventSequence.Single(evt)
            };
        }
    }

    public static class ShoppingCartJournalConfiguration
    {
        public static AkkaPersistenceJournalBuilder AddShoppingCartEventAdapters(
            this AkkaPersistenceJournalBuilder journal)
        {
            return journal.AddReadEventAdapter<ItemAddedUpcaster>(
                "item-added-upcaster",
                new[] { typeof(ItemAddedV1) });
        }
    }
    #endregion

    public static class ShoppingCartConfiguration
    {
        #region cart-actors
        public static AkkaConfigurationBuilder AddShoppingCartActors(this AkkaConfigurationBuilder builder)
        {
            return builder.WithActors((system, registry) =>
            {
                var cart = system.ActorOf(
                    Props.Create(() => new ShoppingCartActor("demo")), "shopping-cart");
                registry.Register<ShoppingCartActor>(cart);
            });
        }
        #endregion

        #region cart-storage
        public static AkkaConfigurationBuilder AddShoppingCartStorage(
            this AkkaConfigurationBuilder builder,
            JournalOptions journalOptions,
            SnapshotOptions snapshotOptions)
        {
            return builder.WithJournalAndSnapshot(
                journalOptions,
                snapshotOptions,
                journal => journal
                    .AddShoppingCartEventAdapters()
                    .WithHealthCheck(),
                snapshot => snapshot.WithHealthCheck());
        }
        #endregion
    }

    public static class ShoppingCartProgram
    {
        #region cart-host
        public static IHost BuildHost(JournalOptions journalOptions, SnapshotOptions snapshotOptions)
        {
            // journalOptions / snapshotOptions come from your storage plugin, for example
            // SqlJournalOptions and SqlSnapshotOptions from Akka.Persistence.Sql.Hosting
            return new HostBuilder()
                .ConfigureServices((context, services) =>
                {
                    services.AddHealthChecks(); // exposes the journal and snapshot store checks
                    services.AddAkka("ShoppingCartSystem", (builder, provider) =>
                    {
                        builder
                            .AddShoppingCartStorage(journalOptions, snapshotOptions)
                            .AddShoppingCartActors();
                    });
                })
                .Build();
        }
        #endregion
    }

    // stands in for an older build of the application that wrote ItemAddedV1 events
    public sealed class LegacyCartWriter : ReceivePersistentActor
    {
        public LegacyCartWriter(string persistenceId)
        {
            PersistenceId = persistenceId;
            Command<ItemAddedV1>(evt => Persist(evt, _ => Sender.Tell(Done.Instance)));
        }

        public override string PersistenceId { get; }
    }

    #region in-memory-test
    public sealed class ShoppingCartPersistenceSpecs : TestKit
    {
        public ShoppingCartPersistenceSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            builder
                .WithInMemoryJournal(journal => journal.AddShoppingCartEventAdapters())
                .WithInMemorySnapshotStore()
                .AddShoppingCartActors();
        }

        [Fact]
        public async Task Cart_should_recover_items_after_restart()
        {
            // arrange
            var cart = await ActorRegistry.GetAsync<ShoppingCartActor>();
            await cart.Ask<CartState>(new AddItem("sku-1", 2), RemainingOrDefault);

            // act - stop the actor, then start a new one with the same PersistenceId
            await WatchAsync(cart);
            cart.Tell(PoisonPill.Instance);
            await ExpectTerminatedAsync(cart);
            var revived = Sys.ActorOf(Props.Create(() => new ShoppingCartActor("demo")));

            // assert - the state came back from the journal
            var state = await revived.Ask<CartState>(GetCart.Instance, RemainingOrDefault);
            state.Items["sku-1"].Should().Be(2);
        }
    }
    #endregion

    public sealed class ShoppingCartUpcastingSpecs : TestKit
    {
        public ShoppingCartUpcastingSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        // same storage and adapter configuration as ShoppingCartPersistenceSpecs
        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            builder
                .WithInMemoryJournal(journal => journal.AddShoppingCartEventAdapters())
                .WithInMemorySnapshotStore()
                .AddShoppingCartActors();
        }

        #region event-adapter-test
        [Fact]
        public async Task Cart_should_upcast_legacy_events()
        {
            // arrange - write an ItemAddedV1 the way an older build would have
            var writer = Sys.ActorOf(Props.Create(() => new LegacyCartWriter("cart-legacy")));
            await writer.Ask<Done>(new ItemAddedV1("sku-9"), RemainingOrDefault);
            await WatchAsync(writer);
            writer.Tell(PoisonPill.Instance);
            await ExpectTerminatedAsync(writer);

            // act - recover the current actor from the same event stream
            var cart = Sys.ActorOf(Props.Create(() => new ShoppingCartActor("legacy")));
            var state = await cart.Ask<CartState>(GetCart.Instance, RemainingOrDefault);

            // assert - ItemAddedUpcaster turned the V1 event into ItemAdded(sku-9, 1)
            state.Items["sku-9"].Should().Be(1);
        }
        #endregion
    }

    #region audit-actor
    public sealed class AuditTrailActor : ReceivePersistentActor
    {
        public const string AuditJournalPluginId = "akka.persistence.journal.audit";
        private readonly List<string> _entries = new();

        public AuditTrailActor(string streamId)
        {
            PersistenceId = $"audit-{streamId}";

            // every other persistent actor keeps using the default journal
            JournalPluginId = AuditJournalPluginId;

            Recover<string>(entry => _entries.Add(entry));
            Command<string>(entry => Persist(entry, e =>
            {
                _entries.Add(e);
                Sender.Tell(_entries.Count);
            }));
        }

        public override string PersistenceId { get; }
    }
    #endregion

    public sealed class MultipleJournalsSpecs : TestKit
    {
        public MultipleJournalsSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        #region multiple-journals
        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            builder
                // default journal: akka.persistence.journal.inmem
                .WithInMemoryJournal()
                // second journal: akka.persistence.journal.audit, used only by actors that ask for it
                .WithInMemoryJournal(_ => { }, journalId: "audit", isDefaultPlugin: false)
                .WithInMemorySnapshotStore();
        }
        #endregion

        [Fact]
        public async Task Audit_actor_should_persist_to_the_audit_journal()
        {
            Sys.Settings.Config.GetString("akka.persistence.journal.plugin")
                .Should().Be("akka.persistence.journal.inmem");

            var audit = Sys.ActorOf(Props.Create(() => new AuditTrailActor("orders")));
            (await audit.Ask<int>("order-1 created", RemainingOrDefault)).Should().Be(1);
            (await audit.Ask<int>("order-1 paid", RemainingOrDefault)).Should().Be(2);

            await WatchAsync(audit);
            audit.Tell(PoisonPill.Instance);
            await ExpectTerminatedAsync(audit);

            var revived = Sys.ActorOf(Props.Create(() => new AuditTrailActor("orders")));
            (await revived.Ask<int>("order-1 shipped", RemainingOrDefault)).Should().Be(3);
        }
    }

    public sealed class PersistenceHealthCheckSpecs : TestKit
    {
        public PersistenceHealthCheckSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        #region health-check-test
        protected override void ConfigureServices(HostBuilderContext context, IServiceCollection services)
        {
            services.AddHealthChecks();
        }

        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            builder
                .WithInMemoryJournal(journal => journal.WithHealthCheck())
                .WithInMemorySnapshotStore();
        }

        [Fact]
        public async Task Journal_health_check_should_be_registered_and_healthy()
        {
            var healthChecks = Host.Services.GetRequiredService<HealthCheckService>();

            var report = await healthChecks.CheckHealthAsync();

            // the default name is the journal's plugin id
            var journal = report.Entries["akka.persistence.journal.inmem"];
            journal.Status.Should().Be(HealthStatus.Healthy);
            journal.Tags.Should().Contain("persistence");
        }
        #endregion
    }

    #region custom-journal-options
    public sealed class KeyValueJournalOptions : JournalOptions
    {
        private static readonly Config PluginDefaults = ConfigurationFactory.ParseString("""
            class = "MyCompany.Persistence.KeyValueJournal, MyCompany.Persistence"
            plugin-dispatcher = "akka.actor.default-dispatcher"
            """);

        public KeyValueJournalOptions(bool isDefaultPlugin = true, string identifier = "key-value")
            : base(isDefaultPlugin)
        {
            Identifier = identifier;
        }

        // becomes akka.persistence.journal.{Identifier}
        public override string Identifier { get; set; }

        public string ConnectionString { get; set; } = "";

        // the plugin's full reference configuration, without the akka.persistence.journal.{id} prefix
        protected override Config InternalDefaultConfig => PluginDefaults;

        protected override StringBuilder Build(StringBuilder sb)
        {
            // add your keys BEFORE base.Build(), which wraps everything in the plugin's HOCON block
            sb.AppendLine($"connection-string = {ConnectionString.ToHocon()}");
            return base.Build(sb);
        }
    }
    #endregion

    public class KeyValueJournalOptionsSpecs
    {
        [Fact]
        public void Options_should_render_plugin_configuration()
        {
            var options = new KeyValueJournalOptions { ConnectionString = "Server=kv;Database=events" };

            var config = options.ToConfig();

            config.GetString("akka.persistence.journal.key-value.connection-string")
                .Should().Be("Server=kv;Database=events");
            config.GetString("akka.persistence.journal.plugin")
                .Should().Be("akka.persistence.journal.key-value");
            options.DefaultConfig.GetString("akka.persistence.journal.key-value.class")
                .Should().Be("MyCompany.Persistence.KeyValueJournal, MyCompany.Persistence");
        }
    }
}
