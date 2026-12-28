//-----------------------------------------------------------------------
// <copyright file="ContextPropagationDocTests.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Akka;
using Akka.Streams;
using Akka.Streams.Dsl;
using Akka.TestKit.Extensions;
using Akka.TestKit.Xunit;
using Xunit;

// Samples for docs/articles/streams/context-propagation.md
namespace DocsExamples.Streams.ContextPropagation
{
    // a message as a broker client (Kafka, Event Hubs, a database change feed) hands it to you
    public sealed record BrokerMessage(long Offset, string Key, string Payload);

    public sealed record ParsedOrder(string OrderId, decimal Total);

    // stands in for a real broker consumer
    public sealed class FakeBroker
    {
        private readonly IReadOnlyList<BrokerMessage> _log;

        public FakeBroker(IReadOnlyList<BrokerMessage> log)
        {
            _log = log;
        }

        public Source<BrokerMessage, NotUsed> Consume(long fromOffset) =>
            Source.From(_log.Where(m => m.Offset >= fromOffset).ToList());
    }

    // stands in for wherever you persist the consumer's position
    public sealed class OffsetStore
    {
        public long Committed { get; private set; } = -1;

        public Task CommitAsync(long offset)
        {
            Committed = offset;
            return Task.CompletedTask;
        }
    }

    #region context-flow-with-context
    public static class OrderFlows
    {
        // a reusable step that knows nothing about offsets - the context rides along untouched
        public static FlowWithContext<BrokerMessage, long, ParsedOrder, long, NotUsed> ParseOrders() =>
            FlowWithContext.Create<BrokerMessage, long>()
                .Where(msg => msg.Key == "order") // a filtered element takes its context with it
                .Select(msg => Parse(msg.Payload));

        private static ParsedOrder Parse(string payload)
        {
            var parts = payload.Split(':');
            return new ParsedOrder(parts[0], decimal.Parse(parts[1], CultureInfo.InvariantCulture));
        }
    }
    #endregion

    public class ContextPropagationDocTests : TestKit
    {
        private static readonly TimeSpan StreamTimeout = TimeSpan.FromSeconds(10);

        private readonly ConcurrentDictionary<string, ParsedOrder> _database = new();

        private ActorMaterializer Materializer { get; }

        public ContextPropagationDocTests(ITestOutputHelper output)
            : base("{}", output)
        {
            Materializer = Sys.Materializer();
        }

        private static FakeBroker CreateBroker()
        {
            // offsets 0-119; every tenth message is a heartbeat that the pipeline filters out
            var log = Enumerable.Range(0, 120)
                .Select(i => i % 10 == 0
                    ? new BrokerMessage(i, "heartbeat", string.Empty)
                    : new BrokerMessage(i, "order", $"order-{i}:{i}.50"))
                .ToList();
            return new FakeBroker(log);
        }

        // idempotent: replaying an order after a crash overwrites the same row
        private Task<ParsedOrder> SaveAsync(ParsedOrder order)
        {
            _database[order.OrderId] = order;
            return Task.FromResult(order);
        }

        [Fact]
        public void AsSourceWithContext_should_pair_each_element_with_its_offset()
        {
            var broker = CreateBroker();

            #region context-as-source-with-context
            // the offset becomes the context; the element is still the whole message
            SourceWithContext<BrokerMessage, long, NotUsed> messages = broker
                .Consume(fromOffset: 0)
                .AsSourceWithContext(msg => msg.Offset);
            #endregion

            Assert.NotNull(messages);
        }

        [Fact]
        public async Task FromTuples_should_wrap_a_source_of_pairs()
        {
            var broker = CreateBroker();

            #region context-from-tuples
            // a client that already hands you (payload, offset) pairs
            Source<(string Payload, long Offset), NotUsed> pairs = broker
                .Consume(fromOffset: 0)
                .Select(msg => (msg.Payload, msg.Offset));

            SourceWithContext<string, long, NotUsed> payloads = SourceWithContext.FromTuples(pairs);
            #endregion

            var lengths = await payloads
                .Select(p => p.Length)
                .AsSource()
                .RunWith(Sink.Seq<(int, long)>(), Materializer)
                .WithTimeout(StreamTimeout);

            Assert.Equal(120, lengths.Count);
            Assert.Equal(119L, lengths[119].Item2);
        }

        [Fact]
        public async Task Pipeline_should_commit_offsets_only_after_processing()
        {
            var broker = CreateBroker();
            var offsets = new OffsetStore();

            #region context-commit-pipeline
            Task<Done> completion = broker
                .Consume(fromOffset: offsets.Committed + 1) // resume after the last committed offset
                .AsSourceWithContext(msg => msg.Offset)
                .Via(OrderFlows.ParseOrders())
                .SelectAsync(4, order => SaveAsync(order)) // ordered, so offsets stay in order
                .Grouped(50)
                .SelectContext(batch => batch[batch.Count - 1]) // commit the highest offset per batch
                .AsSource()
                .SelectAsync(1, async pair =>
                {
                    var (_, offset) = pair;
                    await offsets.CommitAsync(offset);
                    return offset;
                })
                .RunWith(Sink.Ignore<long>(), Materializer);
            #endregion

            await completion.WithTimeout(StreamTimeout);

            Assert.Equal(108, _database.Count);
            Assert.Equal(119L, offsets.Committed);
        }

        [Fact]
        public async Task Via_escape_hatch_should_batch_by_time_and_size()
        {
            var broker = CreateBroker();

            SourceWithContext<ParsedOrder, long, NotUsed> orders = broker
                .Consume(fromOffset: 0)
                .AsSourceWithContext(msg => msg.Offset)
                .Via(OrderFlows.ParseOrders());

            #region context-escape-hatch
            // GroupedWithin has no WithContext variant, so apply it to the (element, context) pairs directly
            SourceWithContext<IReadOnlyList<ParsedOrder>, long, NotUsed> batches = orders
                .Via(Flow.Create<(ParsedOrder, long)>()
                    .GroupedWithin(50, TimeSpan.FromSeconds(1))
                    .Select(group =>
                    {
                        var pairs = group.ToList();
                        IReadOnlyList<ParsedOrder> items = pairs.Select(p => p.Item1).ToList();
                        return (items, pairs[pairs.Count - 1].Item2); // keep the batch's highest offset
                    }));
            #endregion

            IImmutableList<(IReadOnlyList<ParsedOrder>, long)> result = await batches
                .AsSource()
                .RunWith(Sink.Seq<(IReadOnlyList<ParsedOrder>, long)>(), Materializer)
                .WithTimeout(StreamTimeout);

            Assert.Equal(108, result.Sum(b => b.Item1.Count));
            Assert.Equal(119L, result[result.Count - 1].Item2);
        }
    }
}
