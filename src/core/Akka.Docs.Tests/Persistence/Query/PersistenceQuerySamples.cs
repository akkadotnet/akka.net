//-----------------------------------------------------------------------
// <copyright file="PersistenceQuerySamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

// Samples for docs/articles/persistence/persistence-query.md
namespace DocsExamples.Persistence.Queries
{
    // usings live inside the namespace so that sibling DocsExamples.Persistence.* namespaces
    // can never shadow the Akka.NET types used here
    using System;
    using System.Linq;
    using System.Threading.Tasks;
    using Akka;
    using Akka.Actor;
    using Akka.Hosting;
    using Akka.Persistence;
    using Akka.Persistence.Hosting;
    using Akka.Persistence.Journal;
    using Akka.Persistence.Query;
    using Akka.Persistence.Query.InMemory;
    using Akka.Streams;
    using Akka.Streams.Dsl;
    using Xunit;

    #region order-messages
    public sealed record PlaceOrder(string OrderId, decimal Amount);

    public sealed record OrderPlaced(string CustomerId, string OrderId, decimal Amount);
    #endregion

    // the write side: one persistent actor per customer
    public sealed class CustomerActor : ReceivePersistentActor
    {
        public CustomerActor(string customerId)
        {
            PersistenceId = $"customer-{customerId}";

            Recover<OrderPlaced>(_ => { });

            Command<PlaceOrder>(cmd =>
            {
                Persist(new OrderPlaced(customerId, cmd.OrderId, cmd.Amount), evt => Sender.Tell(evt));
            });
        }

        public override string PersistenceId { get; }
    }

    #region order-tagger
    // wraps every OrderPlaced in Tagged so EventsByTag("order") can find it
    public sealed class OrderTagger : IWriteEventAdapter
    {
        public const string OrderTag = "order";

        public string Manifest(object evt) => string.Empty;

        public object ToJournal(object evt) => evt switch
        {
            OrderPlaced => new Tagged(evt, new[] { OrderTag }),
            _ => evt
        };
    }

    public static class OrderJournalConfiguration
    {
        // called by the production journal setup and by tests, so both tag events the same way
        public static AkkaPersistenceJournalBuilder AddOrderTagging(this AkkaPersistenceJournalBuilder journal)
        {
            return journal.AddWriteEventAdapter<OrderTagger>("order-tagger", new[] { typeof(OrderPlaced) });
        }
    }
    #endregion

    #region resumable-projection
    public sealed class OrderTotalsProjection
    {
        // in production, store the offset in the read-side database,
        // in the same transaction as the totals it produced
        public Offset LastOffset { get; private set; } = Offset.NoOffset();

        public decimal Revenue { get; private set; }

        public int OrderCount { get; private set; }

        // depends on the query interface, not on a specific plugin's read journal class
        public Task CatchUpAsync(ICurrentEventsByTagQuery queries, IMaterializer materializer)
        {
            return queries
                .CurrentEventsByTag(OrderTagger.OrderTag, LastOffset)
                .RunForeach(envelope =>
                {
                    var evt = (OrderPlaced)envelope.Event;
                    Revenue += evt.Amount;
                    OrderCount++;

                    // offsets are exclusive: passing this back later resumes after this event
                    LastOffset = envelope.Offset;
                }, materializer);
        }
    }
    #endregion

    #region recent-orders
    public static class RecentOrders
    {
        // the last `count` orders, followed by every new order as it's written
        public static Source<OrderPlaced, NotUsed> Stream(IEventsByTagQuery queries, int count)
        {
            return queries
                .EventsByTag(OrderTagger.OrderTag, Offset.FromEnd(count))
                .Select(envelope => (OrderPlaced)envelope.Event);
        }
    }
    #endregion

    public class OffsetSamples
    {
        [Fact]
        public void Offsets_are_created_with_the_factory_methods()
        {
            #region offset-factories
            // a version-1 (time-based) UUID copied from an EventEnvelope.Offset earlier
            var storedUuid = Guid.Parse("49225740-2019-11ea-a6f0-a0a60c2ef4ff");

            Offset fromTheStart = Offset.NoOffset();
            Offset afterOrdering42 = Offset.Sequence(42);
            Offset afterStoredUuid = Offset.TimeBasedUuid(storedUuid);
            Offset lastTen = Offset.FromEnd(10);
            #endregion

            Assert.IsType<NoOffset>(fromTheStart);
            Assert.Equal(42L, Assert.IsType<Sequence>(afterOrdering42).Value);
            Assert.Equal(storedUuid, Assert.IsType<TimeBasedUuid>(afterStoredUuid).Value);
            Assert.Equal(10, Assert.IsType<FromEnd>(lastTen).Count);

            // FromEnd needs a positive count and can't be ordered against other offsets
            Assert.Throws<ArgumentException>(() => Offset.FromEnd(0));
            Assert.Throws<InvalidOperationException>(() => lastTen.CompareTo(Offset.FromEnd(5)));
        }
    }

    #region in-memory-read-journal-setup
    public sealed class OrderProjectionSpecs : Akka.Hosting.TestKit.TestKit
    {
        public OrderProjectionSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            // the in-memory read journal reads from the default journal, so this is all the setup it needs
            builder
                .WithInMemoryJournal(journal => journal.AddOrderTagging())
                .WithInMemorySnapshotStore();
        }

        private InMemoryReadJournal ReadJournal =>
            Sys.ReadJournalFor<InMemoryReadJournal>(InMemoryReadJournal.Identifier);
        #endregion

        #region projection-test
        [Fact]
        public async Task Projection_should_resume_from_its_last_offset()
        {
            var materializer = Sys.Materializer();
            var customer = Sys.ActorOf(Props.Create(() => new CustomerActor("c-1")));
            await customer.Ask<OrderPlaced>(new PlaceOrder("o-1", 10m), RemainingOrDefault);
            await customer.Ask<OrderPlaced>(new PlaceOrder("o-2", 15m), RemainingOrDefault);

            var projection = new OrderTotalsProjection();
            await projection.CatchUpAsync(ReadJournal, materializer);
            Assert.Equal(25m, projection.Revenue);

            // the next run only sees what was written after the stored offset
            await customer.Ask<OrderPlaced>(new PlaceOrder("o-3", 5m), RemainingOrDefault);
            await projection.CatchUpAsync(ReadJournal, materializer);
            Assert.Equal(30m, projection.Revenue);
            Assert.Equal(3, projection.OrderCount);
        }
        #endregion

        #region from-end-test
        [Fact]
        public async Task RecentOrders_should_start_with_the_last_N_orders()
        {
            var materializer = Sys.Materializer();
            var customer = Sys.ActorOf(Props.Create(() => new CustomerActor("c-2")));
            for (var i = 1; i <= 5; i++)
                await customer.Ask<OrderPlaced>(new PlaceOrder($"o-{i}", i), RemainingOrDefault);

            var recent = await RecentOrders.Stream(ReadJournal, count: 2)
                .Take(2) // the query is live, so stop once the initial window has arrived
                .RunWith(Sink.Seq<OrderPlaced>(), materializer);

            Assert.Equal(new[] { "o-4", "o-5" }, recent.Select(o => o.OrderId));
        }
        #endregion
    }
}
