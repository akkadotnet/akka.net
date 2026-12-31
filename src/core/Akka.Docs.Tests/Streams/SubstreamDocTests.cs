//-----------------------------------------------------------------------
// <copyright file="SubstreamDocTests.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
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
    public class SubstreamDocTests : TestKit
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        private ActorMaterializer Materializer { get; }

        public SubstreamDocTests(ITestOutputHelper output)
            : base("{}", output)
        {
            Materializer = Sys.Materializer();
        }

        private Task<IImmutableList<T>> Collect<T>(Source<T, NotUsed> source) =>
            source.RunWith(Sink.Seq<T>(), Materializer).WaitAsync(Timeout);

        #region reading
        public sealed record Reading(string Sensor, int Value);
        #endregion

        private static Source<Reading, NotUsed> Readings => Source.From(new Reading[]
        {
            new("a", 1), new("b", 10), new("a", 3), new("b", 30), new("a", 5)
        });

        [Fact]
        public async Task Substreams_must_demonstrate_GroupBy()
        {
            var readings = Readings;

            #region group-by
            Source<Reading, NotUsed> highest = readings
                .GroupBy(maxSubstreams: 100, r => r.Sensor)
                // from here on, every operator runs separately for each sensor
                .Sum((l, r) => r.Value > l.Value ? r : l)
                // back to a single stream
                .MergeToSource();
            #endregion

            Assert.Equal(new Reading[] { new("a", 5), new("b", 30) }, (await Collect(highest)).OrderBy(r => r.Sensor));
        }

        [Fact]
        public async Task Substreams_must_demonstrate_SplitWhen()
        {
            #region split-when
            var lines = Source.From(new[] { "# Fruit", "apple", "pear", "# Empty", "# Vegetables", "carrot" });

            Source<string, NotUsed> sections = lines
                // a heading starts a new section
                .SplitWhen(line => line.StartsWith("# "))
                .Sum((section, line) => $"{section} {line}")
                // one substream at a time, so the sections stay in order
                .MergeToSource(parallelism: 1);
            #endregion

            Assert.Equal(new[] { "# Fruit apple pear", "# Empty", "# Vegetables carrot" }, await Collect(sections));
        }

        [Fact]
        public async Task Substreams_must_demonstrate_closing_with_a_sink()
        {
            var readings = Readings;
            var written = new ConcurrentBag<Reading>();
            Task Write(IEnumerable<Reading> batch)
            {
                foreach (var reading in batch)
                    written.Add(reading);
                return Task.CompletedTask;
            }

            #region to-sink
            readings
                .GroupBy(100, r => r.Sensor)
                .Grouped(10)
                // every sensor gets its own copy of the sink
                .To(Sink.ForEachAsync<IEnumerable<Reading>>(1, Write))
                .Run(Materializer);
            #endregion

            await AwaitAssertAsync(() => Assert.Equal(5, written.Count));
        }

        #region batch-request
        public sealed record LookupRequest(string Id, TaskCompletionSource<string?> Reply);
        #endregion

        #region batch-loader
        public sealed class BatchingLookup
        {
            private const int Partitions = 4;
            private const int MaxBatchSize = 25;

            private readonly Channel<LookupRequest> _queue = Channel.CreateBounded<LookupRequest>(1000);
            private readonly Func<IReadOnlyCollection<string>, Task<IReadOnlyDictionary<string, string>>> _query;

            public BatchingLookup(Func<IReadOnlyCollection<string>, Task<IReadOnlyDictionary<string, string>>> query, IMaterializer materializer)
            {
                _query = query;

                Source.ChannelReader(_queue.Reader)
                    // requests for the same id always go to the same partition
                    .GroupBy(Partitions, request => PartitionOf(request.Id))
                    // collects requests while the previous query of this partition is running
                    .Batch(MaxBatchSize,
                        first => new List<LookupRequest> { first },
                        (batch, next) =>
                        {
                            batch.Add(next);
                            return batch;
                        })
                    // one query at a time in each partition
                    .SelectAsync(1, RunQuery)
                    .MergeToSource()
                    .RunWith(Sink.Ignore<Done>(), materializer);
            }

            public async Task<string?> Find(string id, CancellationToken cancellationToken = default)
            {
                var reply = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                await _queue.Writer.WriteAsync(new LookupRequest(id, reply), cancellationToken);
                return await reply.Task.WaitAsync(cancellationToken);
            }

            // GetHashCode can be negative, so clear the sign bit before using %
            private static int PartitionOf(string id) => (id.GetHashCode() & int.MaxValue) % Partitions;

            private async Task<Done> RunQuery(List<LookupRequest> batch)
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

        // requests are only batched while a query is running, so the fake queries must take some time
        private static Task QueryLatency() => Task.Delay(TimeSpan.FromMilliseconds(20));

        [Fact]
        public async Task Substreams_must_demonstrate_batched_lookups()
        {
            var queries = 0;
            var lookup = new BatchingLookup(async ids =>
            {
                Interlocked.Increment(ref queries);
                await QueryLatency();
                if (ids.Contains("broken"))
                    throw new InvalidOperationException("query failed");
                return ids.Where(id => !id.StartsWith("missing")).ToDictionary(id => id, id => $"value of {id}");
            }, Materializer);

            var found = Enumerable.Range(0, 200).Select(i => lookup.Find($"id-{i}")).ToArray();
            var missing = Enumerable.Range(0, 20).Select(i => lookup.Find($"missing-{i}")).ToArray();

            Assert.Equal(Enumerable.Range(0, 200).Select(i => $"value of id-{i}"), await Task.WhenAll(found).WaitAsync(Timeout));
            Assert.All(await Task.WhenAll(missing).WaitAsync(Timeout), Assert.Null);
            Assert.True(Volatile.Read(ref queries) < 100, $"{queries} queries for 220 requests");

            // a failing query is reported to its callers and does not stop the stream
            await Assert.ThrowsAsync<InvalidOperationException>(() => lookup.Find("broken").WaitAsync(Timeout));
            Assert.Equal("value of again", await lookup.Find("again").WaitAsync(Timeout));
        }

        [Fact]
        public async Task Substreams_must_demonstrate_ViaSubFlow()
        {
            var readings = Readings;

            #region via-sub-flow
            // the difference between each reading and the one before it
            Flow<Reading, int, NotUsed> changes = Flow.Create<Reading>()
                .Select(r => r.Value)
                .Sliding(2)
                .Where(pair => pair.Count() == 2)
                .Select(pair => pair.Last() - pair.First());

            Source<int, NotUsed> changesPerSensor = readings
                .GroupBy(100, r => r.Sensor)
                .ViaSubFlow(changes)
                .MergeToSource();
            #endregion

            #region via-sub-flow-test
            // the flow can be tested without any grouping
            var result = await Source.From(new Reading[] { new("a", 1), new("a", 3), new("a", 10) })
                .Via(changes)
                .RunWith(Sink.Seq<int>(), Materializer);

            Assert.Equal(new[] { 2, 7 }, result);
            #endregion

            Assert.Equal(new[] { 2, 2, 20 }, (await Collect(changesPerSensor)).OrderBy(i => i));
        }

        [Fact]
        public async Task Substreams_must_demonstrate_nested_grouping()
        {
            var readings = Readings;

            #region nested
            // counts even and odd values
            Flow<Reading, string, NotUsed> countEvenAndOdd = Flow.Create<Reading>()
                .GroupBy(2, r => r.Value % 2 == 0)
                .Aggregate((Name: "", Count: 0), (sum, r) => ($"{r.Sensor} {(r.Value % 2 == 0 ? "even" : "odd")}", sum.Count + 1))
                .Select(sum => $"{sum.Name}: {sum.Count}")
                .MergeToFlow();

            Source<string, NotUsed> counts = readings
                .GroupBy(100, r => r.Sensor)
                .ViaSubFlow(countEvenAndOdd)
                .MergeToSource();
            #endregion

            Assert.Equal(new[] { "a odd: 3", "b even: 2" }, (await Collect(counts)).OrderBy(s => s));
        }

        [Fact]
        public async Task Substreams_must_demonstrate_a_result_per_substream()
        {
            var readings = Readings;
            var ended = new ConcurrentBag<bool>();
            void OnSensorEnded(Task termination) => ended.Add(termination.IsCompletedSuccessfully);

            #region per-substream
            Flow<Reading, Reading, NotUsed> watched = Flow.Create<Reading>()
                .WatchTermination((_, termination) =>
                {
                    // called once for each substream, when it starts
                    termination.ContinueWith(OnSensorEnded);
                    return NotUsed.Instance;
                });

            Source<Reading, NotUsed> source = readings
                .GroupBy(100, r => r.Sensor)
                .ViaSubFlow(watched)
                .MergeToSource();
            #endregion

            Assert.Equal(5, (await Collect(source)).Count);
            await AwaitAssertAsync(() => Assert.Equal(new[] { true, true }, ended));
        }

        [Fact]
        public async Task Substreams_must_demonstrate_recovering_a_substream()
        {
            var readings = Readings;
            int Check(Reading r) => r.Sensor == "a" && r.Value == 3 ? throw new InvalidOperationException("bad reading") : r.Value;

            #region recover
            Source<int, NotUsed> source = readings
                .GroupBy(100, r => r.Sensor)
                .Select(Check)
                // end only the failed substream
                .RecoverWithRetries(_ => Source.Empty<int>(), attempts: 1)
                .MergeToSource();
            #endregion

            // sensor a fails at its second reading, and its third one is dropped
            Assert.Equal(new[] { 1, 10, 30 }, (await Collect(source)).OrderBy(i => i));

            // without the recovery, the whole stream fails
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Collect(readings.GroupBy(100, r => r.Sensor).Select(Check).MergeToSource()));
        }

        [Fact]
        public async Task GroupBy_must_fail_when_negative_keys_exceed_the_limit()
        {
            // -3 % 4 is -3, so this gives 7 keys instead of 4
            await Assert.ThrowsAsync<TooManySubstreamsOpenException>(() =>
                Collect(Source.From(Enumerable.Range(-3, 7)).GroupBy(4, i => i % 4).MergeToSource()));
        }
    }
}
