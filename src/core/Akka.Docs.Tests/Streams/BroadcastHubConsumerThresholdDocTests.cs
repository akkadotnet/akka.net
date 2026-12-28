//-----------------------------------------------------------------------
// <copyright file="BroadcastHubConsumerThresholdDocTests.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Akka;
using Akka.Streams;
using Akka.Streams.Dsl;
using Akka.TestKit.Extensions;
using Akka.TestKit.Xunit;
using Xunit;

// Samples for docs/articles/streams/stream-dynamic.md ("Waiting for Consumers Before Broadcasting")
namespace DocsExamples.Streams
{
    public sealed record AccountEvent(long SequenceNr, string AccountId, decimal Amount);

    public class BroadcastHubConsumerThresholdDocTests : TestKit
    {
        private static readonly TimeSpan StreamTimeout = TimeSpan.FromSeconds(10);

        private ActorMaterializer Materializer { get; }

        public BroadcastHubConsumerThresholdDocTests(ITestOutputHelper output)
            : base("{}", output)
        {
            Materializer = Sys.Materializer();
        }

        [Fact]
        public async Task BroadcastHub_should_wait_for_two_consumers_before_pulling_upstream()
        {
            #region broadcast-hub-start-after
            // replaying an account's history: every projection must see every event, starting with the first
            Source<AccountEvent, NotUsed> history = Source.From(Enumerable.Range(1, 1_000))
                .Select(i => new AccountEvent(i, "account-42", i % 2 == 0 ? 10m : -5m));

            // the hub won't pull from history until two consumers have attached
            Source<AccountEvent, NotUsed> events = history
                .ToMaterialized(BroadcastHub.Sink<AccountEvent>(startAfterNrOfConsumers: 2, bufferSize: 256), Keep.Right)
                .Run(Materializer);

            Task<decimal> balance = events
                .RunAggregate(0m, (total, e) => total + e.Amount, Materializer);

            Task<IImmutableList<long>> auditTrail = events
                .Select(e => e.SequenceNr)
                .RunWith(Sink.Seq<long>(), Materializer);
            #endregion

            Assert.Equal(2500m, await balance.WithTimeout(StreamTimeout));

            var sequenceNrs = await auditTrail.WithTimeout(StreamTimeout);
            Assert.Equal(1_000, sequenceNrs.Count);
            Assert.Equal(1L, sequenceNrs[0]);
        }
    }
}
