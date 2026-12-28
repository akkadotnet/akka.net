//-----------------------------------------------------------------------
// <copyright file="SagaSamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

// Samples for docs/articles/actors/sagas.md

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Hosting;
using Akka.TestKit;
using Xunit;

namespace DocsExamples.Actors.Patterns.Sagas
{
    #region saga-messages
    // client -> saga
    public sealed record RequestQuote(string QuoteId, string Sku, int Quantity);

    public sealed record GetQuoteProgress(string QuoteId);

    // saga -> suppliers, and their replies
    public sealed record GetSupplierQuote(string QuoteId, string Sku, int Quantity);

    public sealed record SupplierQuote(string QuoteId, string SupplierId, decimal Price);

    public sealed record SupplierDeclined(string QuoteId, string SupplierId);

    // saga -> client
    public enum SupplierStatus
    {
        Pending,
        Quoted,
        Declined,
        TimedOut
    }

    public sealed record QuoteProgress(string QuoteId, IReadOnlyDictionary<string, SupplierStatus> Suppliers);

    public sealed record QuoteResult(
        string QuoteId,
        SupplierQuote BestQuote, // null when nobody quoted in time
        IReadOnlyDictionary<string, SupplierStatus> Suppliers);
    #endregion

    #region saga-actor
    public sealed class PriceQuoteSaga : ReceiveActor, IWithStash, IWithTimers
    {
        private sealed class DeadlineReached
        {
            public static readonly DeadlineReached Instance = new();
            private DeadlineReached() { }
        }

        private const string DeadlineTimerKey = "deadline";

        private readonly IReadOnlyDictionary<string, IActorRef> _suppliers;
        private readonly TimeSpan _deadline;
        private readonly Dictionary<string, SupplierStatus> _statuses = new();
        private readonly List<SupplierQuote> _quotes = new();
        private string _quoteId;

        // the client, plus anyone who retried the same request while we were still working
        private readonly List<IActorRef> _replyTo = new();

        // both are assigned by Akka.NET when the actor is created
        public IStash Stash { get; set; }
        public ITimerScheduler Timers { get; set; }

        public PriceQuoteSaga(IReadOnlyDictionary<string, IActorRef> suppliers, TimeSpan deadline)
        {
            _suppliers = suppliers;
            _deadline = deadline;
            WaitingForRequest();
        }

        private void WaitingForRequest()
        {
            Receive<RequestQuote>(request =>
            {
                _quoteId = request.QuoteId;
                _replyTo.Add(Sender);

                foreach (var supplier in _suppliers)
                {
                    _statuses[supplier.Key] = SupplierStatus.Pending;
                    supplier.Value.Tell(new GetSupplierQuote(request.QuoteId, request.Sku, request.Quantity));
                }

                // an absolute deadline: it fires once, however much traffic arrives before then
                Timers.StartSingleTimer(DeadlineTimerKey, DeadlineReached.Instance, _deadline);

                Become(Collecting);
                Stash.UnstashAll();
            });

            // anything that shows up before the request waits until we can answer it
            ReceiveAny(_ => Stash.Stash());
        }

        private void Collecting()
        {
            Receive<SupplierQuote>(quote => IsPending(quote.QuoteId, quote.SupplierId), quote =>
            {
                _statuses[quote.SupplierId] = SupplierStatus.Quoted;
                _quotes.Add(quote);
                CompleteIfDone();
            });

            Receive<SupplierDeclined>(declined => IsPending(declined.QuoteId, declined.SupplierId), declined =>
            {
                _statuses[declined.SupplierId] = SupplierStatus.Declined;
                CompleteIfDone();
            });

            // a retry, often from a new Ask: don't start over, just include it in the reply
            Receive<RequestQuote>(_ =>
            {
                if (!_replyTo.Contains(Sender))
                    _replyTo.Add(Sender);
            });

            Receive<GetQuoteProgress>(_ =>
                Sender.Tell(new QuoteProgress(_quoteId, new Dictionary<string, SupplierStatus>(_statuses))));

            Receive<DeadlineReached>(_ =>
            {
                // whoever hasn't answered by now is left out of the result
                foreach (var supplierId in _statuses.Keys.ToList())
                {
                    if (_statuses[supplierId] == SupplierStatus.Pending)
                        _statuses[supplierId] = SupplierStatus.TimedOut;
                }

                Complete();
            });

            // duplicate or unknown replies fall through to Unhandled and are logged
        }

        private bool IsPending(string quoteId, string supplierId) =>
            quoteId == _quoteId
            && _statuses.TryGetValue(supplierId, out var status)
            && status == SupplierStatus.Pending;

        private void CompleteIfDone()
        {
            if (_statuses.Values.All(s => s != SupplierStatus.Pending))
                Complete();
        }

        private void Complete()
        {
            var best = _quotes.OrderBy(q => q.Price).FirstOrDefault();
            var result = new QuoteResult(_quoteId, best, new Dictionary<string, SupplierStatus>(_statuses));
            foreach (var client in _replyTo)
                client.Tell(result);

            // the job is over; stopping also cancels the deadline timer if it's still pending
            Context.Stop(Self);
        }
    }
    #endregion

    #region saga-parent
    public sealed class QuoteRequestsActor : ReceiveActor
    {
        public QuoteRequestsActor(IReadOnlyDictionary<string, IActorRef> suppliers, TimeSpan deadline)
        {
            Receive<RequestQuote>(request =>
            {
                // one saga per request, named after it so it's easy to find in logs
                var name = "quote-" + Uri.EscapeDataString(request.QuoteId);
                var saga = Context.Child(name);

                // a retried request that's still running goes to the existing saga, which answers it too
                if (saga.IsNobody())
                    saga = Context.ActorOf(Props.Create(() => new PriceQuoteSaga(suppliers, deadline)), name);

                // Forward keeps the client as Sender, so the saga replies straight to it
                saga.Forward(request);
            });
        }

        // a restarted saga has lost its progress and would wait for a request that never comes again,
        // so stop it instead and let the client's own timeout handle the missing reply
        protected override SupervisorStrategy SupervisorStrategy() => Akka.Actor.SupervisorStrategy.StoppingStrategy;
    }
    #endregion

    public class PriceQuoteSagaSpecs : Akka.Hosting.TestKit.TestKit
    {
        private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);

        public PriceQuoteSagaSpecs(ITestOutputHelper output) : base(nameof(PriceQuoteSagaSpecs), output)
        {
        }

        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            // each test creates its own saga, with TestProbes standing in for the suppliers
        }

        private (TestProbe Acme, TestProbe Globex, TestProbe Initech, Dictionary<string, IActorRef> Map) CreateSuppliers()
        {
            var acme = CreateTestProbe("acme");
            var globex = CreateTestProbe("globex");
            var initech = CreateTestProbe("initech");
            var map = new Dictionary<string, IActorRef>
            {
                ["acme"] = acme.Ref,
                ["globex"] = globex.Ref,
                ["initech"] = initech.Ref
            };
            return (acme, globex, initech, map);
        }

        #region saga-test
        [Fact]
        public async Task Saga_should_complete_with_partial_results_at_the_deadline_and_stop()
        {
            var (acme, globex, initech, suppliers) = CreateSuppliers();

            // long enough for acme and globex to answer, even on a slow machine
            var saga = Sys.ActorOf(Props.Create(() => new PriceQuoteSaga(suppliers, TimeSpan.FromSeconds(2))));
            var client = CreateTestProbe();
            client.Watch(saga);

            saga.Tell(new RequestQuote("q-1", "sku-1", 10), client);

            var request = await acme.ExpectMsgAsync<GetSupplierQuote>(WaitLimit);
            acme.Reply(new SupplierQuote(request.QuoteId, "acme", 9.50m));

            await globex.ExpectMsgAsync<GetSupplierQuote>(WaitLimit);
            globex.Reply(new SupplierDeclined("q-1", "globex"));

            // initech never answers
            await initech.ExpectMsgAsync<GetSupplierQuote>(WaitLimit);

            var result = await client.ExpectMsgAsync<QuoteResult>(WaitLimit);
            Assert.Equal("acme", result.BestQuote.SupplierId);
            Assert.Equal(9.50m, result.BestQuote.Price);
            Assert.Equal(SupplierStatus.Quoted, result.Suppliers["acme"]);
            Assert.Equal(SupplierStatus.Declined, result.Suppliers["globex"]);
            Assert.Equal(SupplierStatus.TimedOut, result.Suppliers["initech"]);

            await client.ExpectTerminatedAsync(saga, WaitLimit);
        }
        #endregion

        [Fact]
        public async Task Saga_should_answer_every_asker_when_a_request_is_retried()
        {
            var (acme, globex, initech, suppliers) = CreateSuppliers();
            var saga = Sys.ActorOf(Props.Create(() => new PriceQuoteSaga(suppliers, TimeSpan.FromMinutes(5))));
            var request = new RequestQuote("q-4", "sku-1", 1);

            // each Ask has its own temporary sender, so the retry is a different client to the saga
            var first = saga.Ask<QuoteResult>(request, WaitLimit);
            var retry = saga.Ask<QuoteResult>(request, WaitLimit);

            await acme.ExpectMsgAsync<GetSupplierQuote>(WaitLimit);
            acme.Reply(new SupplierQuote("q-4", "acme", 10m));
            await globex.ExpectMsgAsync<GetSupplierQuote>(WaitLimit);
            globex.Reply(new SupplierDeclined("q-4", "globex"));
            await initech.ExpectMsgAsync<GetSupplierQuote>(WaitLimit);
            initech.Reply(new SupplierDeclined("q-4", "initech"));

            Assert.Equal("acme", (await first).BestQuote.SupplierId);
            Assert.Equal("acme", (await retry).BestQuote.SupplierId);

            // the retry didn't send a second round of requests to the suppliers
            await acme.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));
        }

        [Fact]
        public async Task Saga_should_complete_early_when_every_supplier_answers()
        {
            var (acme, globex, initech, suppliers) = CreateSuppliers();

            // a deadline far longer than the test's wait limit
            var saga = Sys.ActorOf(Props.Create(() => new PriceQuoteSaga(suppliers, TimeSpan.FromMinutes(5))));
            var client = CreateTestProbe();
            client.Watch(saga);

            saga.Tell(new RequestQuote("q-2", "sku-1", 1), client);

            await acme.ExpectMsgAsync<GetSupplierQuote>(WaitLimit);
            acme.Reply(new SupplierQuote("q-2", "acme", 12m));
            await globex.ExpectMsgAsync<GetSupplierQuote>(WaitLimit);
            globex.Reply(new SupplierQuote("q-2", "globex", 11m));
            await initech.ExpectMsgAsync<GetSupplierQuote>(WaitLimit);
            initech.Reply(new SupplierQuote("q-2", "initech", 13m));

            var result = await client.ExpectMsgAsync<QuoteResult>(WaitLimit);
            Assert.Equal("globex", result.BestQuote.SupplierId);
            Assert.All(result.Suppliers.Values, s => Assert.Equal(SupplierStatus.Quoted, s));

            await client.ExpectTerminatedAsync(saga, WaitLimit);
        }

        [Fact]
        public async Task Saga_should_stash_queries_that_arrive_before_the_request()
        {
            var (_, _, _, suppliers) = CreateSuppliers();
            var saga = Sys.ActorOf(Props.Create(() => new PriceQuoteSaga(suppliers, TimeSpan.FromMinutes(5))));
            var observer = CreateTestProbe();
            var client = CreateTestProbe();

            // the query gets there first; the saga can't answer it yet
            saga.Tell(new GetQuoteProgress("q-3"), observer);
            saga.Tell(new RequestQuote("q-3", "sku-1", 1), client);

            var progress = await observer.ExpectMsgAsync<QuoteProgress>(WaitLimit);
            Assert.Equal("q-3", progress.QuoteId);
            Assert.Equal(3, progress.Suppliers.Count);
            Assert.All(progress.Suppliers.Values, s => Assert.Equal(SupplierStatus.Pending, s));
        }
    }
}
