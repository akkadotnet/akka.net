//-----------------------------------------------------------------------
// <copyright file="BatchingLookupDocTests.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Akka;
using Akka.Streams;
using Akka.Streams.Dsl;
using Akka.TestKit.Xunit;
using Xunit;

namespace DocsExamples.Streams
{
    public class BatchingLookupDocTests : TestKit
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        private ActorMaterializer Materializer { get; }

        public BatchingLookupDocTests(ITestOutputHelper output)
            : base("{}", output)
        {
            Materializer = Sys.Materializer();
        }

        #region batching-lookup
        public delegate Task<IReadOnlyDictionary<string, string>> Query(IReadOnlyCollection<string> ids);

        public sealed class BatchingLookup : IAsyncDisposable
        {
            private sealed record Request(string Id, TaskCompletionSource<string?> Reply);

            private const int Partitions = 4;
            private const int MaxBatchSize = 25;

            private readonly Channel<Request> _queue = Channel.CreateBounded<Request>(1000);
            private readonly Query _query;
            private readonly Task _stopped;

            public BatchingLookup(Query query, IMaterializer materializer)
            {
                _query = query;

                var stream = Source.ChannelReader(_queue.Reader)
                    // requests for the same id always go to the same partition
                    .GroupBy(Partitions, request => PartitionOf(request.Id))
                    // collects requests while the previous query of this partition is running
                    .Batch(MaxBatchSize,
                        first => new List<Request> { first },
                        (batch, next) =>
                        {
                            batch.Add(next);
                            return batch;
                        })
                    // one query at a time in each partition
                    .SelectAsync(1, RunQuery)
                    .MergeToSource()
                    // reports every way in which the stream can end, including a shutdown of the materializer
                    .WatchTermination(Keep.Right)
                    .To(Sink.Ignore<Done>())
                    .Run(materializer);

                _stopped = CloseQueueWhenStopped(stream);
            }

            public async Task<string?> Find(string id, CancellationToken cancellationToken = default)
            {
                var reply = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

                // throws a ChannelClosedException once the lookup has stopped
                await _queue.Writer.WriteAsync(new Request(id, reply), cancellationToken);

                // the stream can stop before it answers this request
                await Task.WhenAny(reply.Task, _stopped).WaitAsync(cancellationToken);
                if (!reply.Task.IsCompleted)
                    throw new InvalidOperationException("The lookup stopped before it answered the request.");

                return await reply.Task;
            }

            // accepts no new requests, and waits until all earlier ones are answered
            public async ValueTask DisposeAsync()
            {
                _queue.Writer.TryComplete();
                await _stopped;
            }

            private async Task CloseQueueWhenStopped(Task stream)
            {
                Exception? error = null;
                try
                {
                    await stream;
                }
                catch (Exception e)
                {
                    error = e;
                }

                _queue.Writer.TryComplete(error);
            }

            // GetHashCode can be negative, so clear the sign bit before using %
            private static int PartitionOf(string id) => (id.GetHashCode() & int.MaxValue) % Partitions;

            private async Task<Done> RunQuery(List<Request> batch)
            {
                try
                {
                    var rows = await _query(batch.Select(request => request.Id).Distinct().ToList());

                    // go through the requests, not the rows, so that ids without a row get an answer too
                    foreach (var request in batch)
                        request.Reply.TrySetResult(rows.TryGetValue(request.Id, out var value) ? value : null);
                }
                catch (Exception e)
                {
                    // fail only this batch; an exception that leaves this method would stop the whole stream
                    foreach (var request in batch)
                        request.Reply.TrySetException(e);
                }

                return Done.Instance;
            }
        }
        #endregion

        private static Task<IReadOnlyDictionary<string, string>> Rows(IEnumerable<string> ids) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(ids.Where(id => !id.StartsWith("missing")).ToDictionary(id => id, id => $"value of {id}"));

        /// <summary>A query that does not finish before <see cref="Release"/> is called.</summary>
        private sealed class BlockedQuery
        {
            private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task Started => _started.Task;
            public void Release() => _release.TrySetResult();

            public async Task<IReadOnlyDictionary<string, string>> Run(IReadOnlyCollection<string> ids)
            {
                _started.TrySetResult();
                await _release.Task;
                return await Rows(ids);
            }
        }

        [Fact]
        public async Task BatchingLookup_must_answer_every_request()
        {
            await using var lookup = new BatchingLookup(Rows, Materializer);

            var found = Enumerable.Range(0, 200).Select(i => lookup.Find($"id-{i}"));
            var missing = Enumerable.Range(0, 20).Select(i => lookup.Find($"missing-{i}"));

            Assert.Equal(Enumerable.Range(0, 200).Select(i => $"value of id-{i}"), await Task.WhenAll(found).WaitAsync(Timeout));
            Assert.All(await Task.WhenAll(missing).WaitAsync(Timeout), Assert.Null);
        }

        // requests are only batched while a query is running, so the fake queries must take some time
        private static Task QueryLatency() => Task.Delay(TimeSpan.FromMilliseconds(20));

        [Fact]
        public async Task BatchingLookup_must_batch_requests_while_a_query_is_running()
        {
            var queries = 0;
            await using var lookup = new BatchingLookup(async ids =>
            {
                Interlocked.Increment(ref queries);
                await QueryLatency();
                return await Rows(ids);
            }, Materializer);

            await Task.WhenAll(Enumerable.Range(0, 200).Select(i => lookup.Find($"id-{i}"))).WaitAsync(Timeout);

            Assert.True(Volatile.Read(ref queries) < 100, $"{queries} queries for 200 requests");
        }

        [Fact]
        public async Task BatchingLookup_must_report_a_failed_query_and_continue()
        {
            await using var lookup = new BatchingLookup(
                ids => ids.Contains("broken") ? throw new TimeoutException("query failed") : Rows(ids), Materializer);

            await Assert.ThrowsAsync<TimeoutException>(() => lookup.Find("broken").WaitAsync(Timeout));
            Assert.Equal("value of again", await lookup.Find("again").WaitAsync(Timeout));
        }

        [Fact]
        public async Task BatchingLookup_must_answer_waiting_requests_when_it_is_disposed()
        {
            var query = new BlockedQuery();
            var lookup = new BatchingLookup(query.Run, Materializer);
            var waiting = Enumerable.Range(0, 50).Select(i => lookup.Find($"id-{i}")).ToArray();
            await query.Started.WaitAsync(Timeout);

            var disposed = lookup.DisposeAsync().AsTask();
            await Assert.ThrowsAsync<ChannelClosedException>(() => lookup.Find("late"));
            query.Release();

            await disposed.WaitAsync(Timeout);
            Assert.Equal(Enumerable.Range(0, 50).Select(i => $"value of id-{i}"), await Task.WhenAll(waiting).WaitAsync(Timeout));
        }

        [Fact]
        public async Task BatchingLookup_must_not_leave_callers_waiting_when_the_stream_is_stopped()
        {
            var materializer = ActorMaterializer.Create(Sys);
            var query = new BlockedQuery(); // is never released
            var lookup = new BatchingLookup(query.Run, materializer);

            // more than the queue and the batches can hold, so some are still waiting for space
            var waiting = Enumerable.Range(0, 1500).Select(i => lookup.Find($"id-{i}")).ToArray();
            await query.Started.WaitAsync(Timeout);

            materializer.Shutdown();

            foreach (var task in waiting)
                Assert.True(await Record.ExceptionAsync(() => task.WaitAsync(Timeout)) is InvalidOperationException);
            await Assert.ThrowsAnyAsync<ChannelClosedException>(() => lookup.Find("late").WaitAsync(Timeout));
            await lookup.DisposeAsync().AsTask().WaitAsync(Timeout);
        }
    }
}
