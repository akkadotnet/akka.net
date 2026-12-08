//-----------------------------------------------------------------------
// <copyright file="ChannelSourceSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Akka.Streams.Dsl;
using Akka.Streams.TestKit;
using FluentAssertions;
using Xunit;

namespace Akka.Streams.Tests.Implementation
{
    public class ChannelSourceSpec : Akka.TestKit.Xunit.TestKit
    {
        private readonly ActorMaterializer _materializer;

        public ChannelSourceSpec(ITestOutputHelper output) : base(output: output)
        {
            _materializer = Sys.Materializer();
        }

        [Fact]
        public void ChannelSource_must_complete_after_channel_completes()
        {
            var channel = Channel.CreateUnbounded<int>();
            var probe = this.CreateManualSubscriberProbe<int>();

            ChannelSource.FromReader<int>(channel)
                .To(Sink.FromSubscriber(probe))
                .Run(_materializer);

            var subscription = probe.ExpectSubscription();
            subscription.Request(2);

            channel.Writer.Complete();

            probe.ExpectComplete();
        }


        [Fact]
        public void ChannelSource_must_complete_after_channel_fails()
        {
            var channel = Channel.CreateUnbounded<int>();
            var probe = this.CreateManualSubscriberProbe<int>();
            var failure = new Exception("BOOM!");

            ChannelSource.FromReader<int>(channel)
                .To(Sink.FromSubscriber(probe))
                .Run(_materializer);

            var subscription = probe.ExpectSubscription();
            subscription.Request(2);

            channel.Writer.Complete(failure);

            probe.ExpectError().InnerException.Should().Be(failure);
        }

        [Fact]
        public async Task ChannelSource_must_read_incoming_events()
        {
            var tcs = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var channel = Channel.CreateBounded<int>(3);
            await channel.Writer.WriteAsync(1, tcs.Token);
            await channel.Writer.WriteAsync(2, tcs.Token);
            await channel.Writer.WriteAsync(3, tcs.Token);

            var probe = this.CreateManualSubscriberProbe<int>();

            ChannelSource.FromReader<int>(channel)
                .To(Sink.FromSubscriber(probe))
                .Run(_materializer);

            var subscription = probe.ExpectSubscription();
            subscription.Request(5);

            probe.ExpectNext(1);
            probe.ExpectNext(2);

            await channel.Writer.WriteAsync(4, tcs.Token);
            await channel.Writer.WriteAsync(5, tcs.Token);
            
            probe.ExpectNext(3);
            probe.ExpectNext(4);
            probe.ExpectNext(5);
        }

        /// <summary>
        /// Reproduces GitHub issue #7940: NullReferenceException when completing
        /// a ChannelReader while the stream is waiting for data.
        /// </summary>
        [Fact(DisplayName = "ChannelSource should not throw NRE when completing channel while waiting for data")]
        public async Task ChannelSource_should_not_throw_NRE_when_completing_channel_while_waiting_for_data()
        {
            // This test reproduces the race condition from #7940
            // Run multiple iterations to increase chance of hitting the race
            for (var iteration = 0; iteration < 20; iteration++)
            {
                var channel = Channel.CreateUnbounded<string>();
                var processed = new ConcurrentBag<string>();

                // Exactly matches the repro from the issue - using ImmutableArray.Create and Sink.Ignore<Done>
                var streamTask = ChannelSource.FromReader(channel.Reader)
                    .Select(ImmutableArray.Create)
                    .Select(s =>
                    {
                        foreach (var item in s) processed.Add(item);
                        return Done.Instance;
                    })
                    .ToMaterialized(Sink.Ignore<Done>(), Keep.Right)
                    .Run(_materializer);

                // Write some items
                var testInput = Enumerable.Range(1, 5).Select(i => i.ToString()).ToList();
                foreach (var item in testInput)
                    await channel.Writer.WriteAsync(item);

                // Wait 1 second for stream to process items and then wait for more data
                // This is the key to reproducing the race - the stream needs to be
                // waiting in WaitToReadAsync when we complete the writer (channel is empty)
                await Task.Delay(1000);

                // Complete the channel - this can cause NRE if there's a race
                // between OnReaderComplete and the async continuation of WaitToReadAsync
                channel.Writer.Complete();

                // Stream should complete cleanly without exceptions
                await streamTask;

                // Verify all items were processed
                processed.Count.Should().Be(5, $"iteration {iteration} failed");
            }
        }

        /// <summary>
        /// Simulates another consumer of the same channel that wins the race for the item whose arrival woke the
        /// stage up: <see cref="WaitToReadAsync"/> reports data, but by the time the stage calls
        /// <see cref="TryRead"/> it is gone.
        /// </summary>
        private sealed class CompetingReader : ChannelReader<int>
        {
            private readonly ChannelReader<int> _inner;
            private int _stealsRemaining;

            public CompetingReader(ChannelReader<int> inner, int steals)
            {
                _inner = inner;
                _stealsRemaining = steals;
            }

            public override bool TryRead(out int item) => _inner.TryRead(out item);

            public override async ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default)
            {
                var ok = await _inner.WaitToReadAsync(cancellationToken);
                if (ok && Interlocked.Decrement(ref _stealsRemaining) >= 0)
                    _inner.TryRead(out _);
                return ok;
            }

            public override Task Completion => _inner.Completion;
        }

        /// <summary>
        /// Same race, but the competing consumer takes the item between a synchronously completed
        /// <see cref="WaitToReadAsync"/> and the stage's <see cref="TryRead"/>.
        /// </summary>
        private sealed class SynchronouslyRacedReader : ChannelReader<int>
        {
            private readonly ChannelReader<int> _inner;
            private int _waitCalls;

            public SynchronouslyRacedReader(ChannelReader<int> inner) => _inner = inner;

            public override bool TryRead(out int item) => _inner.TryRead(out item);

            public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default)
                => Interlocked.Increment(ref _waitCalls) == 1
                    ? new ValueTask<bool>(true) // data was there, but someone else already read it
                    : _inner.WaitToReadAsync(cancellationToken);

            public override Task Completion => _inner.Completion;
        }

        [Fact(DisplayName = "Should_not_complete_ChannelSource_When_competing_reader_wins_race_for_item")]
        public async Task Should_not_complete_ChannelSource_When_competing_reader_wins_race_for_item()
        {
            var channel = Channel.CreateUnbounded<int>();
            var reader = new CompetingReader(channel.Reader, steals: 1);
            var probe = ChannelSource.FromReader<int>(reader).RunWith(this.SinkProbe<int>(), _materializer);

            await probe.RequestAsync(3);
            await Task.Delay(100); // let the stage park on WaitToReadAsync
            channel.Writer.TryWrite(1); // stolen by the competing consumer
            await Task.Delay(100);
            channel.Writer.TryWrite(2);
            channel.Writer.TryWrite(3);

            // the channel is still open, so the stream must not complete
            await probe.ExpectNextAsync(2, TimeSpan.FromSeconds(3));
            await probe.ExpectNextAsync(3, TimeSpan.FromSeconds(3));
            channel.Writer.Complete();
            await probe.ExpectCompleteAsync();
        }

        [Fact(DisplayName = "Should_not_complete_ChannelSource_When_competing_reader_wins_race_after_synchronous_wait")]
        public async Task Should_not_complete_ChannelSource_When_competing_reader_wins_race_after_synchronous_wait()
        {
            var channel = Channel.CreateUnbounded<int>();
            var probe = ChannelSource.FromReader<int>(new SynchronouslyRacedReader(channel.Reader))
                .RunWith(this.SinkProbe<int>(), _materializer);

            await probe.RequestAsync(2);
            await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(200));
            channel.Writer.TryWrite(1);
            channel.Writer.TryWrite(2);

            await probe.ExpectNextAsync(1, TimeSpan.FromSeconds(3));
            await probe.ExpectNextAsync(2, TimeSpan.FromSeconds(3));
            channel.Writer.Complete();
            await probe.ExpectCompleteAsync();
        }
    }
}
