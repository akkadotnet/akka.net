//-----------------------------------------------------------------------
// <copyright file="TellVsAskSamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

// Samples for docs/articles/concepts/tell-vs-ask.md

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Hosting;
using Akka.TestKit.Xunit;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DocsExamples.Concepts.TellVsAsk
{
    #region tell-and-ask
    public sealed record RecordSale(string Sku, int Quantity);

    public sealed record GetSalesTotal(string Sku);

    public sealed record SalesTotal(string Sku, int Quantity);

    public sealed class SalesActor : ReceiveActor
    {
        private readonly Dictionary<string, int> _totals = new();

        public SalesActor()
        {
            Receive<RecordSale>(sale =>
            {
                _totals[sale.Sku] = Total(sale.Sku) + sale.Quantity;
            });
            Receive<GetSalesTotal>(query => Sender.Tell(new SalesTotal(query.Sku, Total(query.Sku))));
        }

        private int Total(string sku) => _totals.TryGetValue(sku, out var quantity) ? quantity : 0;
    }

    public static class SalesClient
    {
        public static async Task<int> RecordAndCountAsync(IActorRef sales, CancellationToken cancellationToken)
        {
            // Tell returns as soon as each message is in the mailbox
            sales.Tell(new RecordSale("sku-1", 2));
            sales.Tell(new RecordSale("sku-1", 3));

            // Ask returns a Task that completes with the reply, or fails when the timeout expires
            var total = await sales.Ask<SalesTotal>(
                new GetSalesTotal("sku-1"), TimeSpan.FromSeconds(3), cancellationToken);

            // 5: for a local actor, both Tells are already in its mailbox ahead of the Ask
            return total.Quantity;
        }
    }
    #endregion

    #region ask-at-the-edge
    public static class SalesActorHostingExtensions
    {
        public static AkkaConfigurationBuilder AddSalesActor(this AkkaConfigurationBuilder builder)
        {
            return builder.WithActors((system, registry) =>
            {
                var sales = system.ActorOf(Props.Create(() => new SalesActor()), "sales");
                registry.Register<SalesActor>(sales);
            });
        }
    }

    // an ordinary .NET service, such as one used by an HTTP endpoint or a hosted service
    public sealed class SalesReportService
    {
        private static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(3);
        private readonly IRequiredActor<SalesActor> _sales;

        public SalesReportService(IRequiredActor<SalesActor> sales)
        {
            _sales = sales;
        }

        public async Task<int> GetTotalAsync(string sku, CancellationToken cancellationToken)
        {
            // GetAsync waits until WithActors has registered the actor, so it's safe during startup
            var sales = await _sales.GetAsync(cancellationToken);

            // non-actor code needs an answer: this is what Ask is for
            var total = await sales.Ask<SalesTotal>(new GetSalesTotal(sku), AskTimeout, cancellationToken);
            return total.Quantity;
        }
    }
    #endregion

    public sealed record PlaceOrder(string OrderId, decimal Amount);

    public sealed record OrderAccepted(string OrderId);

    public sealed record OrderRejected(string OrderId, string Reason);

    #region ask-deadlock
    // DON'T DO THIS: two actors that Ask each other from inside their message handlers
    public sealed record CheckCredit(IActorRef Orders, decimal Amount);

    public sealed record CreditChecked(bool Approved);

    public sealed record GetOpenOrderTotal;

    public sealed record OpenOrderTotal(decimal Amount);

    public sealed class BlockingOrdersActor : ReceiveActor
    {
        private decimal _openOrders = 100m;

        public BlockingOrdersActor(IActorRef credit)
        {
            ReceiveAsync<PlaceOrder>(async order =>
            {
                var sender = Sender;

                // the mailbox is suspended until this Ask completes,
                // so GetOpenOrderTotal below can't be processed in the meantime
                var result = await credit.Ask<CreditChecked>(
                    new CheckCredit(Self, order.Amount), TimeSpan.FromSeconds(1));

                if (result.Approved)
                {
                    _openOrders += order.Amount;
                    sender.Tell(new OrderAccepted(order.OrderId));
                }
                else
                {
                    sender.Tell(new OrderRejected(order.OrderId, "credit limit"));
                }
            });

            Receive<GetOpenOrderTotal>(_ => Sender.Tell(new OpenOrderTotal(_openOrders)));
        }
    }

    public sealed class BlockingCreditActor : ReceiveActor
    {
        private const decimal CreditLimit = 1_000m;

        public BlockingCreditActor()
        {
            ReceiveAsync<CheckCredit>(async check =>
            {
                var sender = Sender;

                // waits on BlockingOrdersActor, which is waiting on us
                var open = await check.Orders.Ask<OpenOrderTotal>(
                    new GetOpenOrderTotal(), TimeSpan.FromMilliseconds(500));

                sender.Tell(new CreditChecked(open.Amount + check.Amount <= CreditLimit));
            });
        }
    }
    #endregion

    #region reply-to-sender
    public sealed record ReserveCredit(string OrderId, decimal Amount);

    public sealed record CreditReserved(string OrderId);

    public sealed record CreditDenied(string OrderId);

    public sealed record ReleaseCredit(string OrderId);

    public sealed class CreditActor : ReceiveActor
    {
        private decimal _available = 1_000m;

        // what each order holds, so that repeating a request or releasing it is safe
        private readonly Dictionary<string, decimal> _reserved = new();

        public CreditActor()
        {
            Receive<ReserveCredit>(reserve =>
            {
                // a repeat of a request we already granted gets the same answer and reserves nothing more
                if (!_reserved.ContainsKey(reserve.OrderId))
                {
                    if (reserve.Amount > _available)
                    {
                        Sender.Tell(new CreditDenied(reserve.OrderId));
                        return;
                    }

                    _available -= reserve.Amount;
                    _reserved[reserve.OrderId] = reserve.Amount;
                }

                // reply to whoever sent the request; no temporary actor, no waiting
                Sender.Tell(new CreditReserved(reserve.OrderId));
            });

            Receive<ReleaseCredit>(release =>
            {
                if (!_reserved.TryGetValue(release.OrderId, out var amount))
                    return;

                _reserved.Remove(release.OrderId);
                _available += amount;
            });
        }
    }

    public sealed class OrdersActor : ReceiveActor, IWithTimers
    {
        private sealed record CreditCheckTimedOut(string OrderId);

        // orders waiting on a credit decision, and who to tell about it
        private readonly Dictionary<string, HashSet<IActorRef>> _pending = new();

        public ITimerScheduler Timers { get; set; }

        public OrdersActor(IActorRef credit, TimeSpan creditTimeout)
        {
            Receive<PlaceOrder>(order =>
            {
                // a retry of a pending order: answer this sender too, but don't start over
                if (_pending.TryGetValue(order.OrderId, out var waiting))
                {
                    waiting.Add(Sender);
                    return;
                }

                _pending[order.OrderId] = new HashSet<IActorRef> { Sender };

                // Tell, then go back to processing the mailbox
                credit.Tell(new ReserveCredit(order.OrderId, order.Amount));

                // give up if no decision arrives in time, so _pending can't grow forever
                Timers.StartSingleTimer(order.OrderId, new CreditCheckTimedOut(order.OrderId), creditTimeout);
            });

            // the reply is just another message
            Receive<CreditReserved>(reply =>
                Complete(reply.OrderId, new OrderAccepted(reply.OrderId)));

            Receive<CreditDenied>(reply =>
                Complete(reply.OrderId, new OrderRejected(reply.OrderId, "credit limit")));

            Receive<CreditCheckTimedOut>(timedOut =>
            {
                // no reply doesn't mean no reservation, so release it before rejecting the order.
                // The release can't overtake the request: both go from this actor to the same one
                credit.Tell(new ReleaseCredit(timedOut.OrderId));
                Complete(timedOut.OrderId, new OrderRejected(timedOut.OrderId, "credit check timed out"));
            });
        }

        private void Complete(string orderId, object result)
        {
            // a reply for an order we already completed or gave up on: ignore it
            if (!_pending.TryGetValue(orderId, out var requesters))
                return;

            _pending.Remove(orderId);
            Timers.Cancel(orderId);
            foreach (var requester in requesters)
                requester.Tell(result);
        }
    }
    #endregion

    public sealed record RequestRate(string OrderId);

    public sealed record CarrierRate(string OrderId, decimal Price);

    #region ask-pipe-to
    public sealed record GetShippingQuote(string OrderId);

    public sealed record ShippingQuote(string OrderId, decimal Price);

    public sealed class ShippingActor : ReceiveActor
    {
        public ShippingActor(IActorRef carrier)
        {
            Receive<GetShippingQuote>(request =>
            {
                // the carrier only speaks request/response, so Ask it - but pipe the result
                // back as a message instead of awaiting it, so this actor isn't suspended
                carrier.Ask<CarrierRate>(new RequestRate(request.OrderId), TimeSpan.FromSeconds(3))
                    .PipeTo(
                        Sender, // evaluated now, so it's the sender of this request
                        success: rate => new ShippingQuote(request.OrderId, rate.Price),
                        failure: ex => new Status.Failure(ex));
            });
        }
    }
    #endregion

    public sealed record GetPrice(string Sku);

    public sealed record Price(string Sku, decimal UnitPrice);

    public sealed record GetStock(string Sku);

    public sealed record Stock(string Sku, int Available);

    #region per-request-worker
    public sealed record GetQuote(string Sku, int Quantity);

    public sealed record Quote(string Sku, int Quantity, decimal UnitPrice, bool InStock);

    public sealed record QuoteFailed(string Sku, string Reason);

    public sealed class QuoteActor : ReceiveActor
    {
        public QuoteActor(IActorRef prices, IActorRef stock)
        {
            Receive<GetQuote>(request =>
            {
                // one short-lived child per request: it replies to the original sender, then stops
                Context.ActorOf(Props.Create(() => new QuoteWorker(request, Sender, prices, stock)));
            });
        }
    }

    public sealed class QuoteWorker : ReceiveActor, IWithTimers
    {
        private sealed record DeadlineReached;

        public ITimerScheduler Timers { get; set; }

        private readonly GetQuote _request;
        private readonly IActorRef _replyTo;
        private readonly IActorRef _prices;
        private readonly IActorRef _stock;
        private decimal? _unitPrice;
        private int? _available;

        public QuoteWorker(GetQuote request, IActorRef replyTo, IActorRef prices, IActorRef stock)
        {
            _request = request;
            _replyTo = replyTo;
            _prices = prices;
            _stock = stock;

            Receive<Price>(price =>
            {
                _unitPrice = price.UnitPrice;
                ReplyWhenComplete();
            });

            Receive<Stock>(stockLevel =>
            {
                _available = stockLevel.Available;
                ReplyWhenComplete();
            });

            Receive<DeadlineReached>(_ =>
            {
                _replyTo.Tell(new QuoteFailed(_request.Sku, "timed out"));
                Context.Stop(Self);
            });
        }

        protected override void PreStart()
        {
            // both requests are in flight at the same time
            _prices.Tell(new GetPrice(_request.Sku));
            _stock.Tell(new GetStock(_request.Sku));

            // a deadline for the whole request: replies that do arrive don't push it back
            Timers.StartSingleTimer("deadline", new DeadlineReached(), TimeSpan.FromSeconds(3));
        }

        private void ReplyWhenComplete()
        {
            if (_unitPrice is null || _available is null)
                return;

            _replyTo.Tell(new Quote(_request.Sku, _request.Quantity, _unitPrice.Value,
                _available.Value >= _request.Quantity));
            Context.Stop(Self);
        }
    }
    #endregion

    // test doubles

    public sealed class SlowCarrierActor : ReceiveActor
    {
        public SlowCarrierActor()
        {
            Receive<RequestRate>(request =>
            {
                var delay = request.OrderId == "slow" ? TimeSpan.FromMilliseconds(500) : TimeSpan.Zero;
                RateAfterAsync(request.OrderId, delay).PipeTo(Sender);
            });
        }

        private static async Task<CarrierRate> RateAfterAsync(string orderId, TimeSpan delay)
        {
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay);
            return new CarrierRate(orderId, 12.50m);
        }
    }

    public sealed class PriceListActor : ReceiveActor
    {
        public PriceListActor()
        {
            Receive<GetPrice>(get => Sender.Tell(new Price(get.Sku, 4.25m)));
        }
    }

    public sealed class StockListActor : ReceiveActor
    {
        public StockListActor()
        {
            Receive<GetStock>(get => Sender.Tell(new Stock(get.Sku, 10)));
        }
    }

    public sealed class SilentActor : ReceiveActor
    {
        public SilentActor()
        {
            ReceiveAny(_ => { });
        }
    }

    public class TellVsAskSpecs : TestKit
    {
        public TellVsAskSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        [Fact]
        public async Task Tell_then_Ask_should_see_every_told_message()
        {
            var sales = Sys.ActorOf(Props.Create(() => new SalesActor()));

            var total = await SalesClient.RecordAndCountAsync(sales, TestContext.Current.CancellationToken);

            Assert.Equal(5, total);
        }

        [Fact]
        public async Task Actors_that_Ask_each_other_should_deadlock_until_timeout()
        {
            var ct = TestContext.Current.CancellationToken;
            var credit = Sys.ActorOf(Props.Create(() => new BlockingCreditActor()));
            var orders = Sys.ActorOf(Props.Create(() => new BlockingOrdersActor(credit)));

            // neither actor can answer the other: each inner Ask times out inside its handler,
            // which crashes both actors, and the customer never gets a reply
            await EventFilter.Exception<AskTimeoutException>().ExpectAsync(2, async () =>
            {
                await Assert.ThrowsAsync<AskTimeoutException>(() =>
                    orders.Ask<OrderAccepted>(new PlaceOrder("order-1", 50m), TimeSpan.FromSeconds(2), ct));
            }, ct);
        }

        [Fact]
        public async Task Reply_to_sender_should_complete_the_order_without_Ask()
        {
            var credit = Sys.ActorOf(Props.Create(() => new CreditActor()));
            var orders = Sys.ActorOf(Props.Create(() => new OrdersActor(credit, TimeSpan.FromSeconds(3))));

            orders.Tell(new PlaceOrder("order-1", 600m), TestActor);
            orders.Tell(new PlaceOrder("order-2", 600m), TestActor);

            await ExpectMsgAsync(new OrderAccepted("order-1"));
            await ExpectMsgAsync<OrderRejected>(r => r.OrderId == "order-2");
        }

        [Fact]
        public async Task Reply_to_sender_should_reject_the_order_when_no_reply_arrives()
        {
            var credit = CreateTestProbe();
            var orders = Sys.ActorOf(Props.Create(() => new OrdersActor(credit.Ref, TimeSpan.FromMilliseconds(200))));

            orders.Tell(new PlaceOrder("order-1", 50m), TestActor);
            await credit.ExpectMsgAsync(new ReserveCredit("order-1", 50m));

            await ExpectMsgAsync(new OrderRejected("order-1", "credit check timed out"), TimeSpan.FromSeconds(3));

            // the credit may have been reserved anyway, so it's released
            await credit.ExpectMsgAsync(new ReleaseCredit("order-1"));

            // a reply that arrives after the timeout finds nothing pending and is ignored
            orders.Tell(new CreditReserved("order-1"), TestActor);
            await ExpectNoMsgAsync(TimeSpan.FromMilliseconds(300));
        }

        [Fact]
        public async Task Retried_order_should_reserve_credit_once_and_answer_every_requester()
        {
            var credit = CreateTestProbe();
            var orders = Sys.ActorOf(Props.Create(() => new OrdersActor(credit.Ref, TimeSpan.FromSeconds(30))));
            var retry = CreateTestProbe();

            orders.Tell(new PlaceOrder("order-1", 50m), TestActor);
            orders.Tell(new PlaceOrder("order-1", 50m), retry.Ref);
            await credit.ExpectMsgAsync(new ReserveCredit("order-1", 50m));

            orders.Tell(new CreditReserved("order-1"), credit.Ref);

            await ExpectMsgAsync(new OrderAccepted("order-1"));
            await retry.ExpectMsgAsync(new OrderAccepted("order-1"));
            await credit.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));
        }

        [Fact]
        public async Task Credit_should_be_reserved_once_per_order_and_be_releasable()
        {
            var credit = Sys.ActorOf(Props.Create(() => new CreditActor()));

            credit.Tell(new ReserveCredit("order-1", 600m), TestActor);
            credit.Tell(new ReserveCredit("order-1", 600m), TestActor);
            credit.Tell(new ReserveCredit("order-2", 400m), TestActor);
            await ExpectMsgAsync(new CreditReserved("order-1"));
            await ExpectMsgAsync(new CreditReserved("order-1"));
            await ExpectMsgAsync(new CreditReserved("order-2"));

            credit.Tell(new ReleaseCredit("order-1"), TestActor);
            credit.Tell(new ReserveCredit("order-3", 600m), TestActor);
            await ExpectMsgAsync(new CreditReserved("order-3"));
        }

        [Fact]
        public async Task Per_request_worker_should_give_up_at_its_deadline_while_replies_keep_arriving()
        {
            var prices = CreateTestProbe();
            var stock = CreateTestProbe();
            var quotes = Sys.ActorOf(Props.Create(() => new QuoteActor(prices.Ref, stock.Ref)));

            quotes.Tell(new GetQuote("sku-1", 3), TestActor);
            await prices.ExpectMsgAsync<GetPrice>();
            var worker = prices.LastSender;

            // stock never answers, and repeated prices mustn't keep the worker waiting for it
            for (var i = 0; i < 20 && !HasMessages; i++)
            {
                worker.Tell(new Price("sku-1", 4.25m));
                await Task.Delay(500, TestContext.Current.CancellationToken);
            }

            await ExpectMsgAsync(new QuoteFailed("sku-1", "timed out"), TimeSpan.FromSeconds(1));
        }

        [Fact]
        public async Task Piped_Ask_should_leave_the_actor_free_to_handle_other_requests()
        {
            var carrier = Sys.ActorOf(Props.Create(() => new SlowCarrierActor()));
            var shipping = Sys.ActorOf(Props.Create(() => new ShippingActor(carrier)));

            shipping.Tell(new GetShippingQuote("slow"), TestActor);
            shipping.Tell(new GetShippingQuote("fast"), TestActor);

            // the fast quote overtakes the slow one: the actor didn't wait for the first Ask
            await ExpectMsgAsync<ShippingQuote>(q => q.OrderId == "fast");
            await ExpectMsgAsync<ShippingQuote>(q => q.OrderId == "slow");
        }

        [Fact]
        public async Task Piped_Ask_should_turn_a_timeout_into_a_failure_reply()
        {
            var carrier = Sys.ActorOf(Props.Create(() => new SilentActor()));
            var shipping = Sys.ActorOf(Props.Create(() => new ShippingActor(carrier)));

            shipping.Tell(new GetShippingQuote("order-1"), TestActor);

            var failure = await ExpectMsgAsync<Status.Failure>(TimeSpan.FromSeconds(5));
            Assert.IsType<AskTimeoutException>(failure.Cause);
        }

        [Fact]
        public async Task Per_request_worker_should_combine_replies_and_stop()
        {
            var prices = Sys.ActorOf(Props.Create(() => new PriceListActor()));
            var stock = Sys.ActorOf(Props.Create(() => new StockListActor()));
            var quotes = Sys.ActorOf(Props.Create(() => new QuoteActor(prices, stock)));

            quotes.Tell(new GetQuote("sku-1", 3), TestActor);

            await ExpectMsgAsync(new Quote("sku-1", 3, 4.25m, true));
        }
    }

    public class SalesReportServiceSpecs : Akka.Hosting.TestKit.TestKit
    {
        public SalesReportServiceSpecs(ITestOutputHelper output) : base(nameof(SalesReportServiceSpecs), output)
        {
        }

        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            builder.AddSalesActor();
        }

        [Fact]
        public async Task Service_should_Ask_the_registered_actor()
        {
            var ct = TestContext.Current.CancellationToken;
            var sales = await ActorRegistry.GetAsync<SalesActor>();
            sales.Tell(new RecordSale("sku-9", 4));

            var service = new SalesReportService(Host.Services.GetRequiredService<IRequiredActor<SalesActor>>());

            Assert.Equal(4, await service.GetTotalAsync("sku-9", ct));
        }
    }
}
