//-----------------------------------------------------------------------
// <copyright file="FlowSelectValueTaskAsyncSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Akka.Streams.Dsl;
using Akka.Streams.Supervision;
using Akka.Streams.TestKit;
using Akka.Streams.Tests.TestHelpers;
using Akka.TestKit;
using Akka.TestKit.Extensions;
using FluentAssertions;
using FluentAssertions.Extensions;
using Xunit;

namespace Akka.Streams.Tests.Dsl;

/// <summary>
/// Runs the tests of <see cref="FlowSelectAsyncSpec"/> with <c>SelectValueTaskAsync</c>, and adds those for pooled tasks.
/// </summary>
[Collection(nameof(FlowSelectValueTaskAsyncSpec))]
public class FlowSelectValueTaskAsyncSpec : FlowSelectAsyncSpec
{
    public FlowSelectValueTaskAsyncSpec(ITestOutputHelper helper) : base(helper)
    {
    }

    protected internal override Source<TOut, TMat> ApplySelectAsync<TIn, TOut, TMat>(Source<TIn, TMat> source, int parallelism, Func<TIn, Task<TOut>> asyncMapper)
        => source.SelectValueTaskAsync(parallelism, element => asyncMapper(element).ToValueTask());

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<(long, long, long)> PooledTriple(int n)
    {
        if (n % 3 != 0)
            await Task.Yield();
        if (n % 7 == 0)
            throw new TestException("dropped");
        return (n, n, n);
    }

    [Fact]
    public async Task A_Flow_with_SelectValueTaskAsync_must_keep_order_and_values_when_reusing_pooled_value_tasks()
    {
        await this.AssertAllStagesStoppedAsync(async () =>
        {
            const int count = 5000;
            var result = await Source.From(Enumerable.Range(1, count))
                .SelectValueTaskAsync(8, PooledTriple)
                .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.ResumingDecider))
                .RunWith(Sink.Seq<(long, long, long)>(), Materializer)
                .WaitAsync(20.Seconds());

            result.Should().Equal(Enumerable.Range(1, count).Where(n => n % 7 != 0).Select(n => ((long)n, (long)n, (long)n)));
        }, Materializer);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_Flow_with_SelectValueTaskAsync_must_consume_pending_tasks_once_when_the_stream_is_cancelled(bool fails)
    {
        var first = new ManualValueTaskSource<int>();
        var second = new ManualValueTaskSource<int>();
        await this.AssertAllStagesStoppedAsync(async () =>
        {
            var probe = Source.From([first, second])
                .SelectValueTaskAsync(2, task => task.Start())
                .RunWith(this.SinkProbe<int>(), Materializer);

            await probe.RequestAsync(2);
            await first.Awaited.WaitAsync(3.Seconds());
            await second.Awaited.WaitAsync(3.Seconds());
            await probe.CancelAsync();
        }, Materializer);

        // the stage has stopped by now
        foreach (var task in new[] { first, second })
        {
            task.Results.Should().Be(0);
            task.Complete(1, fails ? new TestException("late") : null);
            task.Results.Should().Be(1);
        }
    }

    /// <summary>
    /// Multiplies by ten. Some calls have completed when they return, others finish later, and 7 fails.
    /// </summary>
    private static async ValueTask<string> TimesTen(int n)
    {
        if (n % 3 != 0)
            await Task.Yield();
        if (n == 7)
            throw new TestException("dropped");
        return (n * 10).ToString();
    }

    private static readonly int[] Kept = Enumerable.Range(1, 50).Where(n => n != 7).ToArray();

    [Fact]
    public async Task SelectValueTaskAsync_must_be_available_on_a_Flow()
    {
        var flow = Flow.Create<int>().SelectValueTaskAsync(4, TimesTen);

        var result = await Source.From(Enumerable.Range(1, 50))
            .Via(flow)
            .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.ResumingDecider))
            .RunWith(Sink.Seq<string>(), Materializer)
            .WaitAsync(3.Seconds());

        result.Should().Equal(Kept.Select(n => (n * 10).ToString()));
    }

    [Fact]
    public async Task SelectValueTaskAsync_must_be_available_on_a_SubFlow()
    {
        var merged = (Source<string, NotUsed>)Source.From(Enumerable.Range(1, 50))
            .GroupBy(2, n => n % 2)
            .SelectValueTaskAsync(4, TimesTen)
            .MergeSubstreams();

        var result = await merged
            .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.ResumingDecider))
            .RunWith(Sink.Seq<string>(), Materializer)
            .WaitAsync(3.Seconds());

        // only the order within a substream is defined
        foreach (var rest in new[] { 0, 1 })
            result.Where(s => int.Parse(s) / 10 % 2 == rest).Should().Equal(Kept.Where(n => n % 2 == rest).Select(n => (n * 10).ToString()));
        result.Should().HaveCount(Kept.Length);
    }

    [Fact]
    public async Task SelectValueTaskAsync_must_keep_the_context_of_a_SourceWithContext()
    {
        var result = await Source.From(Enumerable.Range(1, 50))
            .AsSourceWithContext(n => $"context {n}")
            .SelectValueTaskAsync(4, TimesTen)
            .AsSource()
            .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.ResumingDecider))
            .RunWith(Sink.Seq<(string, string)>(), Materializer)
            .WaitAsync(3.Seconds());

        result.Should().Equal(Kept.Select(n => ((n * 10).ToString(), $"context {n}")));
    }

    [Fact]
    public async Task SelectValueTaskAsync_must_keep_the_context_of_a_FlowWithContext()
    {
        var flow = FlowWithContext.Create<int, string>().SelectValueTaskAsync(4, TimesTen);

        var result = await Source.From(Enumerable.Range(1, 50))
            .AsSourceWithContext(n => $"context {n}")
            .Via(flow)
            .AsSource()
            .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.ResumingDecider))
            .RunWith(Sink.Seq<(string, string)>(), Materializer)
            .WaitAsync(3.Seconds());

        result.Should().Equal(Kept.Select(n => ((n * 10).ToString(), $"context {n}")));
    }
}
