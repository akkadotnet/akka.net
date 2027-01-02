//-----------------------------------------------------------------------
// <copyright file="UnfoldResourceValueTaskAsyncSourceSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Akka.Streams.Dsl;
using Akka.Streams.TestKit;
using Akka.Streams.Tests.TestHelpers;
using Akka.TestKit;
using Akka.TestKit.Extensions;
using Akka.Util;
using FluentAssertions;
using FluentAssertions.Extensions;
using Xunit;
using Directive = Akka.Streams.Supervision.Directive;

namespace Akka.Streams.Tests.Dsl;

/// <summary>
/// Runs the tests of <see cref="UnfoldResourceAsyncSourceSpec"/> with <c>UnfoldResourceValueTaskAsync</c>, and adds
/// those for pooled tasks.
/// </summary>
public class UnfoldResourceValueTaskAsyncSourceSpec : UnfoldResourceAsyncSourceSpec
{
    public UnfoldResourceValueTaskAsyncSourceSpec(ITestOutputHelper helper) : base(helper)
    {
    }

    protected override Source<T, NotUsed> UnfoldResourceAsync<T, TSource>(Func<Task<TSource>> create, Func<TSource, Task<Option<T>>> read, Func<TSource, Task<Done>> close)
        => Source.UnfoldResourceValueTaskAsync(
            () => create().ToValueTask(),
            resource => read(resource).ToValueTask(),
            resource => close(resource).ToValueTask());

    // the source has no dispatcher of its own, so it runs in the same actor as the sink
    protected override string ActorName => "unknown-operation";

    // UnfoldResourceAsync selects the blocking IO dispatcher instead
    protected override string DefaultDispatcher => "akka.actor.default-dispatcher";

    private static ValueTask<Option<int>> ReadNext(IEnumerator<int> iterator)
        => new(iterator.MoveNext() ? iterator.Current : Option<int>.None);

    [Fact]
    public async Task A_UnfoldResourceValueTaskAsyncSource_must_pass_the_state_to_create()
    {
        var result = await Source.UnfoldResourceValueTaskAsync(
                3,
                static count => new ValueTask<IEnumerator<int>>(Enumerable.Range(1, count).GetEnumerator()),
                ReadNext,
                static _ => default)
            .RunWith(Sink.Seq<int>(), Materializer)
            .WaitAsync(3.Seconds());

        result.Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task A_UnfoldResourceValueTaskAsyncSource_must_keep_order_and_values_when_reusing_a_pooled_operation()
    {
        await this.AssertAllStagesStoppedAsync(async () =>
        {
            const int count = 5000;
            var operation = new ManualValueTaskSource<Option<(long, long, long)>>();
            var reads = 0;

            var result = await Source.UnfoldResourceValueTaskAsync(
                    () => new ValueTask<string>("resource"),
                    _ =>
                    {
                        var n = ++reads;
                        return operation.StartNext(
                            n <= count ? ((long)n, (long)n, (long)n) : Option<(long, long, long)>.None,
                            alreadyCompleted: n % 3 == 0,
                            error: n % 7 == 0 && n <= count ? new TestException("dropped") : null);
                    },
                    _ => default)
                .WithAttributes(ActorAttributes.CreateSupervisionStrategy(
                    cause => cause is TestException ? Directive.Resume : Directive.Stop))
                .RunWith(Sink.Seq<(long, long, long)>(), Materializer)
                .WaitAsync(20.Seconds());

            result.Should().Equal(Enumerable.Range(1, count).Where(n => n % 7 != 0).Select(n => ((long)n, (long)n, (long)n)));
            operation.Results.Should().Be(count + 1); // the last one ends the source
        }, Materializer);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_UnfoldResourceValueTaskAsyncSource_must_consume_a_pending_read_once_when_the_stream_is_cancelled(bool fails)
    {
        var read = new ManualValueTaskSource<Option<int>>();
        await this.AssertAllStagesStoppedAsync(async () =>
        {
            var probe = Source.UnfoldResourceValueTaskAsync(
                    () => new ValueTask<string>("resource"),
                    _ => read.Start(),
                    _ => default)
                .RunWith(this.SinkProbe<int>(), Materializer);

            await probe.RequestAsync(1);
            await read.Awaited.WaitAsync(3.Seconds());
            await probe.CancelAsync();
        }, Materializer);

        // the stage has stopped by now
        read.Results.Should().Be(0);
        read.Complete(1, fails ? new TestException("late") : null);
        read.Results.Should().Be(1);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task A_UnfoldResourceValueTaskAsyncSource_must_consume_the_close_task_once_when_the_stream_is_cancelled(bool alreadyCompleted, bool fails)
    {
        var close = new ManualValueTaskSource<Done>();
        var error = fails ? new TestException("close-error") : null;
        if (alreadyCompleted)
            close.Complete(Done.Instance, error);

        async Task CancelAndClose()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var probe = Source.UnfoldResourceValueTaskAsync(
                        // more elements than the buffer behind the source holds, so that it is still open when cancelled
                        () => new ValueTask<IEnumerator<int>>(Enumerable.Range(1, 10_000).GetEnumerator()),
                        ReadNext,
                        _ => close.StartWithoutResult())
                    .RunWith(this.SinkProbe<int>(), Materializer);

                await probe.RequestAsync(1);
                await probe.ExpectNextAsync(1);
                await probe.CancelAsync();
            }, Materializer);

            // the stage has stopped by now, it does not wait for the close task
            if (!alreadyCompleted)
            {
                await close.Awaited.WaitAsync(3.Seconds());
                close.Complete(Done.Instance, error);
            }

            await close.Consumed.WaitAsync(3.Seconds());
        }

        if (fails)
            await EventFilter.Exception<TestException>("close-error").ExpectOneAsync(CancelAndClose);
        else
            await CancelAndClose();

        close.Results.Should().Be(1);
    }
}
