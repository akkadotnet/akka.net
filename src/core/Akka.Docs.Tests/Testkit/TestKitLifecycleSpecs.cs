//-----------------------------------------------------------------------
// <copyright file="TestKitLifecycleSpecs.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.TestKit.Xunit;
using Xunit;

// Samples for docs/articles/actors/testing-actor-systems.md:
// async setup / teardown and testing restarts with IntentionalRestart
namespace DocsExamples.Testkit.Lifecycle
{
    #region async-lifecycle
    public sealed class LoadPrices
    {
        public static readonly LoadPrices Instance = new();
        private LoadPrices() { }
    }

    public sealed class PricesLoaded
    {
        public PricesLoaded(int count) => Count = count;
        public int Count { get; }
    }

    public sealed class GetPrice
    {
        public GetPrice(string sku) => Sku = sku;
        public string Sku { get; }
    }

    public sealed class Price
    {
        public Price(string sku, decimal amount)
        {
            Sku = sku;
            Amount = amount;
        }

        public string Sku { get; }
        public decimal Amount { get; }
    }

    public sealed class PriceNotFound
    {
        public PriceNotFound(string sku) => Sku = sku;
        public string Sku { get; }
    }

    public sealed class SavePrices
    {
        public static readonly SavePrices Instance = new();
        private SavePrices() { }
    }

    public sealed class PricesSaved
    {
        public static readonly PricesSaved Instance = new();
        private PricesSaved() { }
    }

    public sealed class PriceCacheActor : ReceiveActor
    {
        private readonly Dictionary<string, decimal> _prices = new();

        public PriceCacheActor()
        {
            Receive<LoadPrices>(_ =>
            {
                _prices["sku-1"] = 9.99m;
                _prices["sku-2"] = 19.99m;
                Sender.Tell(new PricesLoaded(_prices.Count));
            });

            Receive<GetPrice>(get =>
            {
                if (_prices.TryGetValue(get.Sku, out var amount))
                    Sender.Tell(new Price(get.Sku, amount));
                else
                    Sender.Tell(new PriceNotFound(get.Sku));
            });

            Receive<SavePrices>(_ => Sender.Tell(PricesSaved.Instance));
        }
    }

    public class PriceCacheSpecs : TestKit
    {
        private IActorRef _cache = ActorRefs.Nobody;

        public PriceCacheSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        // xUnit calls this after the constructor and before the test method
        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();

            _cache = Sys.ActorOf(Props.Create(() => new PriceCacheActor()), "prices");

            // Ask timeouts aren't scaled by akka.test.timefactor, so dilate them yourself
            var loaded = await _cache.Ask<PricesLoaded>(LoadPrices.Instance, Dilated(TimeSpan.FromSeconds(3)));
            Assert.Equal(2, loaded.Count);
        }

        [Fact]
        public async Task PriceCache_should_serve_loaded_prices()
        {
            _cache.Tell(new GetPrice("sku-1"));

            var price = await ExpectMsgAsync<Price>();
            Assert.Equal(9.99m, price.Amount);
        }

        [Fact]
        public async Task PriceCache_should_report_unknown_skus()
        {
            _cache.Tell(new GetPrice("sku-404"));

            var missing = await ExpectMsgAsync<PriceNotFound>();
            Assert.Equal("sku-404", missing.Sku);
        }

        // xUnit calls this after the test method; Sys is still running here
        public override async ValueTask DisposeAsync()
        {
            try
            {
                await _cache.Ask<PricesSaved>(SavePrices.Instance, Dilated(TimeSpan.FromSeconds(3)));
            }
            finally
            {
                // always chain to the base: it shuts Sys down with ShutdownAsync
                await base.DisposeAsync();
            }
        }
    }
    #endregion

    #region intentional-restart
    public sealed class LoadSession
    {
        public LoadSession(string sessionId) => SessionId = sessionId;
        public string SessionId { get; }
    }

    public sealed class SessionLoaded
    {
        public SessionLoaded(string sessionId, int cartItems)
        {
            SessionId = sessionId;
            CartItems = cartItems;
        }

        public string SessionId { get; }
        public int CartItems { get; }
    }

    public sealed class AddToCart
    {
        public static readonly AddToCart Instance = new();
        private AddToCart() { }
    }

    public sealed class GetCart
    {
        public static readonly GetCart Instance = new();
        private GetCart() { }
    }

    public sealed class CartContents
    {
        public CartContents(int items) => Items = items;
        public int Items { get; }
    }

    public sealed class SessionActor : ReceiveActor
    {
        private readonly string _sessionId;
        private readonly IActorRef _store;
        private int _cartItems;

        public SessionActor(string sessionId, IActorRef store)
        {
            _sessionId = sessionId;
            _store = store;

            Receive<SessionLoaded>(loaded => _cartItems = loaded.CartItems);

            // kept in memory only until the next save, so a restart loses it
            Receive<AddToCart>(_ => _cartItems++);

            Receive<GetCart>(_ => Sender.Tell(new CartContents(_cartItems)));
        }

        // runs on first start and, through the default PostRestart, after every restart
        protected override void PreStart() => _store.Tell(new LoadSession(_sessionId));
    }

    public class SessionActorSpecs : TestKit
    {
        public SessionActorSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        [Fact]
        public async Task SessionActor_should_reload_its_cart_from_the_store_after_a_restart()
        {
            var store = CreateTestProbe("session-store");
            var session = Sys.ActorOf(Props.Create(() => new SessionActor("s-1", store.Ref)), "session-s-1");

            // first start: the actor loads its state from the store
            await store.ExpectMsgAsync<LoadSession>(m => m.SessionId == "s-1");
            store.Reply(new SessionLoaded("s-1", cartItems: 2));

            // an unsaved change that the restart should throw away
            session.Tell(AddToCart.Instance);

            // the supervisor logs the restart at Error level: assert on it and keep it out of the output
            await EventFilter.Exception<IntentionalActorRestartException>().ExpectOneAsync(() =>
            {
                session.Tell(IntentionalRestart.Instance);
                return Task.CompletedTask;
            });

            // the new actor instance loads its state again
            await store.ExpectMsgAsync<LoadSession>(m => m.SessionId == "s-1");
            store.Reply(new SessionLoaded("s-1", cartItems: 2));

            session.Tell(GetCart.Instance);
            var cart = await ExpectMsgAsync<CartContents>();
            Assert.Equal(2, cart.Items);
        }
    }
    #endregion
}
