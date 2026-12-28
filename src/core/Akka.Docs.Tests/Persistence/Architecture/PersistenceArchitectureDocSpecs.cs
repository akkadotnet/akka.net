//-----------------------------------------------------------------------
// <copyright file="PersistenceArchitectureDocSpecs.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Hosting;
using Akka.Hosting.TestKit;
using Akka.Persistence.Hosting;
using DocsExamples.Persistence.EventSourcing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace DocsExamples.Persistence.Architecture
{
    public static class PersistenceHostingSetup
    {
        #region persistence-hosting-plugin
        public static IServiceCollection AddShoppingCarts(
            this IServiceCollection services,
            JournalOptions journalOptions,
            SnapshotOptions snapshotOptions)
        {
            return services.AddAkka("shop", builder =>
            {
                builder
                    // the options objects come from your plugin's Akka.Hosting package
                    .WithJournal(journalOptions, journal => journal.WithHealthCheck())
                    .WithSnapshot(snapshotOptions, snapshots => snapshots.WithHealthCheck())
                    .WithActors((system, registry) =>
                    {
                        var carts = system.ActorOf(Props.Create(() => new ShoppingCartManager()), "carts");
                        registry.Register<ShoppingCartManager>(carts);
                    });
            });
        }
        #endregion
    }

    #region persistence-hosting-required-actor
    public sealed class CartService
    {
        private readonly IRequiredActor<ShoppingCartManager> _carts;

        public CartService(IRequiredActor<ShoppingCartManager> carts)
        {
            _carts = carts;
        }

        public async Task<object> AddItemAsync(string cartId, string sku, int quantity)
        {
            var carts = await _carts.GetAsync();

            // replies with CommandAck once the event is in the journal, or CommandRejected
            return await carts.Ask<object>(new AddItem(cartId, sku, quantity), TimeSpan.FromSeconds(5));
        }
    }
    #endregion

    public class PersistenceArchitectureDocSpecs : TestKit
    {
        public PersistenceArchitectureDocSpecs(ITestOutputHelper output)
            : base(nameof(PersistenceArchitectureDocSpecs), output)
        {
        }

        protected override void ConfigureServices(HostBuilderContext context, IServiceCollection services)
        {
            services.AddSingleton<CartService>();
        }

        #region persistence-hosting-testkit
        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            builder
                // in-memory plugins: nothing survives the process, which is what a test wants
                .WithInMemoryJournal()
                .WithInMemorySnapshotStore()
                .WithActors((system, registry) =>
                {
                    var carts = system.ActorOf(Props.Create(() => new ShoppingCartManager()), "carts");
                    registry.Register<ShoppingCartManager>(carts);
                });
        }

        [Fact]
        public async Task CartService_should_persist_items_through_the_hosted_ActorSystem()
        {
            var service = Host.Services.GetRequiredService<CartService>();

            var reply = await service.AddItemAsync("hosted-1", "sku-1", 2);

            Assert.IsType<CommandAck>(reply);
        }
        #endregion
    }
}
