//-----------------------------------------------------------------------
// <copyright file="SourceQueueDocTests.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using Akka.Streams;
using Akka.Streams.Dsl;
using Akka.TestKit.Extensions;
using Akka.TestKit.Xunit;
using Xunit;

// Samples for docs/articles/streams/integration.md ("Source.Queue")
namespace DocsExamples.Streams
{
    public sealed record QueuedRequest(string RequestId);

    public enum EnqueueOutcome
    {
        Accepted,
        TimedOut,
        Rejected
    }

    #region source-queue-offer-cancellation
    public static class RequestQueue
    {
        public static async Task<EnqueueOutcome> TryEnqueueAsync(
            ISourceQueueWithComplete<QueuedRequest> queue,
            QueuedRequest request,
            TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            try
            {
                var result = await queue.OfferAsync(request, cts.Token);
                return result is QueueOfferResult.Enqueued
                    ? EnqueueOutcome.Accepted
                    : EnqueueOutcome.Rejected; // Dropped, QueueClosed or Failure
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                // the stream will never emit this request, so it's safe to retry or return a 503
                return EnqueueOutcome.TimedOut;
            }
        }
    }
    #endregion

    public class SourceQueueDocTests : TestKit
    {
        private static readonly TimeSpan StreamTimeout = TimeSpan.FromSeconds(10);

        private ActorMaterializer Materializer { get; }

        public SourceQueueDocTests(ITestOutputHelper output)
            : base("{}", output)
        {
            Materializer = Sys.Materializer();
        }

        [Fact]
        public async Task OfferAsync_with_token_should_cancel_pending_offer_without_emitting_it()
        {
            // SelectAsync(1) holds one element until the gate opens, so the stream has no demand
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            #region source-queue-materialize
            var (queue, processed) = Source.Queue<QueuedRequest>(bufferSize: 0, OverflowStrategy.Backpressure)
                .SelectAsync(1, async request =>
                {
                    await gate.Task; // stands in for slow downstream work
                    return request.RequestId;
                })
                .ToMaterialized(Sink.Seq<string>(), Keep.Both)
                .Run(Materializer);
            #endregion

            // the first request is pulled straight into SelectAsync
            Assert.Equal(EnqueueOutcome.Accepted,
                await RequestQueue.TryEnqueueAsync(queue, new QueuedRequest("r-1"), StreamTimeout));

            // the second one waits for demand that never comes, so it times out
            Assert.Equal(EnqueueOutcome.TimedOut,
                await RequestQueue.TryEnqueueAsync(queue, new QueuedRequest("r-2"), TimeSpan.FromMilliseconds(200)));

            // a new offer is allowed once the cancelled one is gone
            var third = RequestQueue.TryEnqueueAsync(queue, new QueuedRequest("r-3"), StreamTimeout);

            gate.SetResult(true);
            Assert.Equal(EnqueueOutcome.Accepted, await third.WithTimeout(StreamTimeout));

            queue.Complete();
            IImmutableList<string> ids = await processed.WithTimeout(StreamTimeout);

            // the cancelled request was never emitted
            Assert.Equal(new[] { "r-1", "r-3" }, ids);
        }
    }
}
