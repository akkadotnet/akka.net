//-----------------------------------------------------------------------
// <copyright file="PersistCompletionDocSpecs.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Persistence;
using Akka.Persistence.Journal;
using Akka.TestKit.Xunit;
using Xunit;

namespace DocsExamples.Persistence.EventSourcing.Completion
{
    #region es-oncomplete-protocol
    public sealed record StockLine(string Sku, int Quantity);

    // command: reserve every line of an order, or none of them
    public sealed record ReserveStock(string OrderId, IReadOnlyList<StockLine> Lines);

    // event: one per line, all written in a single atomic batch
    public sealed record StockReserved(string OrderId, string Sku, int Quantity);

    // replies: exactly one per ReserveStock command
    public sealed record ReservationConfirmed(string OrderId, int LineCount);
    public sealed record ReservationFailed(string OrderId, string Reason);

    public sealed record GetReserved(string Sku);
    #endregion

    public sealed class StockReservationActor : ReceivePersistentActor
    {
        private readonly Dictionary<string, int> _reserved = new();
        private bool _failureReplied;

        public StockReservationActor(string warehouseId)
        {
            PersistenceId = "stock-" + warehouseId;

            Recover<StockReserved>(Apply);

            #region es-persistall-oncomplete
            Command<ReserveStock>(cmd =>
            {
                if (cmd.Lines.Count == 0)
                {
                    Sender.Tell(new ReservationFailed(cmd.OrderId, "order has no lines"));
                    return;
                }

                var events = cmd.Lines
                    .Select(line => new StockReserved(cmd.OrderId, line.Sku, line.Quantity))
                    .ToList();

                _failureReplied = false;

                // one handler call per event, then one onComplete call for the whole batch;
                // the next command stays stashed until onComplete has run
                PersistAll(events, Apply,
                    onComplete: () => Sender.Tell(new ReservationConfirmed(cmd.OrderId, events.Count)));
            });
            #endregion

            Command<GetReserved>(query =>
                Sender.Tell(_reserved.TryGetValue(query.Sku, out var quantity) ? quantity : 0));
        }

        public override string PersistenceId { get; }

        private void Apply(StockReserved evt)
        {
            _reserved.TryGetValue(evt.Sku, out var current);
            _reserved[evt.Sku] = current + evt.Quantity;
        }

        #region es-oncomplete-rejected
        protected override void OnPersistRejected(Exception cause, object @event, long sequenceNr)
        {
            // logs the rejection as an error
            base.OnPersistRejected(cause, @event, sequenceNr);

            // called once per event in the rejected batch, and onComplete won't run, so reply
            // here or the caller waits for its Ask to time out. PersistAll stashes the next
            // command, so every rejection for this batch arrives before _failureReplied is reset.
            if (@event is StockReserved evt && !_failureReplied)
            {
                _failureReplied = true;
                Sender.Tell(new ReservationFailed(evt.OrderId, cause.Message));
            }
        }
        #endregion
    }

    #region es-persistallasync-oncomplete
    public sealed record RecordReadings(string BatchId, IReadOnlyList<double> Values);
    public sealed record ReadingRecorded(string SensorId, double Value);
    public sealed record BatchStored(string BatchId, long TotalReadings);

    public sealed class SensorReadingsActor : ReceivePersistentActor
    {
        private long _totalReadings;

        public SensorReadingsActor(string sensorId)
        {
            PersistenceId = "sensor-" + sensorId;

            Recover<ReadingRecorded>(_ => _totalReadings++);

            Command<RecordReadings>(cmd =>
            {
                var events = cmd.Values.Select(v => new ReadingRecorded(sensorId, v)).ToList();

                // no stashing: the next batch can be written while this one is in flight.
                // onComplete still runs after this batch's handlers and before the next batch's.
                PersistAllAsync(events,
                    _ => _totalReadings++,
                    onComplete: () => Sender.Tell(new BatchStored(cmd.BatchId, _totalReadings)));
            });
        }

        public override string PersistenceId { get; }
    }
    #endregion

    public class PersistCompletionDocSpecs : TestKit
    {
        private const string UnserializableSku = "sku-unserializable";

        private static Config JournalConfig()
        {
            var journalType = typeof(RejectingJournal);
            return $$"""
                akka.persistence.journal.plugin = "akka.persistence.journal.rejecting"
                akka.persistence.journal.rejecting {
                    class = "{{journalType.FullName}}, {{journalType.Assembly.GetName().Name}}"
                    plugin-dispatcher = "akka.actor.default-dispatcher"
                }
                akka.persistence.snapshot-store.plugin = "akka.persistence.snapshot-store.inmem"
                """;
        }

        public PersistCompletionDocSpecs(ITestOutputHelper output) : base(JournalConfig(), output: output)
        {
        }

        [Fact]
        public async Task PersistAll_onComplete_should_reply_once_and_hold_back_the_next_command()
        {
            var stock = Sys.ActorOf(Props.Create(() => new StockReservationActor("complete-1")));

            stock.Tell(new ReserveStock("order-1", new[] { new StockLine("sku-1", 2), new StockLine("sku-2", 1) }), TestActor);
            stock.Tell(new ReserveStock("order-2", new[] { new StockLine("sku-1", 3) }), TestActor);
            stock.Tell(new GetReserved("sku-1"), TestActor);

            Assert.Equal(new ReservationConfirmed("order-1", 2), await ExpectMsgAsync<ReservationConfirmed>());
            Assert.Equal(new ReservationConfirmed("order-2", 1), await ExpectMsgAsync<ReservationConfirmed>());

            // the query was stashed until both completion callbacks had run
            Assert.Equal(5, await ExpectMsgAsync<int>());
        }

        [Fact]
        public async Task Rejected_batch_should_skip_onComplete_and_reply_with_one_failure()
        {
            var stock = Sys.ActorOf(Props.Create(() => new StockReservationActor("rejected-1")));

            stock.Tell(new ReserveStock("order-bad", new[] { new StockLine("sku-1", 1), new StockLine(UnserializableSku, 1) }), TestActor);
            stock.Tell(new ReserveStock("order-good", new[] { new StockLine("sku-1", 4) }), TestActor);
            stock.Tell(new GetReserved("sku-1"), TestActor);

            // one failure for the whole rejected batch, then the next command runs normally
            var failure = await ExpectMsgAsync<ReservationFailed>();
            Assert.Equal("order-bad", failure.OrderId);
            Assert.Equal(new ReservationConfirmed("order-good", 1), await ExpectMsgAsync<ReservationConfirmed>());

            // nothing from the rejected batch was applied
            Assert.Equal(4, await ExpectMsgAsync<int>());
        }

        [Fact]
        public async Task PersistAllAsync_onComplete_should_ack_batches_in_order()
        {
            var sensor = Sys.ActorOf(Props.Create(() => new SensorReadingsActor("sensor-1")));

            sensor.Tell(new RecordReadings("b1", new[] { 1.0, 2.0 }), TestActor);
            sensor.Tell(new RecordReadings("b2", new[] { 3.0, 4.0 }), TestActor);
            sensor.Tell(new RecordReadings("b3", new[] { 5.0 }), TestActor);

            // each callback sees its own batch's handlers and none of the later ones
            Assert.Equal(new BatchStored("b1", 2), await ExpectMsgAsync<BatchStored>());
            Assert.Equal(new BatchStored("b2", 4), await ExpectMsgAsync<BatchStored>());
            Assert.Equal(new BatchStored("b3", 5), await ExpectMsgAsync<BatchStored>());
        }

        /// <summary>
        /// Stands in for a journal that can't serialize an event: rejects any batch
        /// that contains a reservation for <see cref="UnserializableSku"/>.
        /// </summary>
        public sealed class RejectingJournal : MemoryJournal
        {
            protected override async Task<IImmutableList<Exception>> WriteMessagesAsync(
                IEnumerable<AtomicWrite> messages, CancellationToken cancellationToken)
            {
                var results = ImmutableList.CreateBuilder<Exception>();
                foreach (var write in messages)
                {
                    var payloads = ((IEnumerable<IPersistentRepresentation>)write.Payload).Select(p => p.Payload);
                    if (payloads.OfType<StockReserved>().Any(e => e.Sku == UnserializableSku))
                    {
                        results.Add(new InvalidOperationException("simulated serialization failure"));
                        continue;
                    }

                    await base.WriteMessagesAsync(new[] { write }, cancellationToken);
                    results.Add(null);
                }

                return results.ToImmutable();
            }
        }
    }
}
