//-----------------------------------------------------------------------
// <copyright file="FlowSelectValueTaskAsyncSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Streams.Dsl;
using Akka.Streams.Implementation;
using Akka.Streams.Supervision;
using Akka.Streams.TestKit;
using Akka.TestKit;
using Akka.TestKit.Extensions;
using Akka.Util;
using Akka.Util.Internal;
using FluentAssertions;
using FluentAssertions.Extensions;
using Xunit;
using Directive = Akka.Streams.Supervision.Directive;

namespace Akka.Streams.Tests.Dsl;

#pragma warning disable 162
[Collection(nameof(FlowSelectValueTaskAsyncSpec))]
public class FlowSelectValueTaskAsyncSpec : AkkaSpec
{
    private ActorMaterializer Materializer { get; }

    public FlowSelectValueTaskAsyncSpec(ITestOutputHelper helper) : base(helper)
    {
        Materializer = ActorMaterializer.Create(Sys);
    }

    [Fact]
    public async Task A_Flow_with_SelectValueTaskAsync_must_produce_task_elements()
    {
        await this.AssertAllStagesStoppedAsync(async() => {
            var c = this.CreateManualSubscriberProbe<int>();
            Source.From(Enumerable.Range(1, 3))
                .SelectValueTaskAsync(4, static a => new ValueTask<int>(a))
                .RunWith(Sink.FromSubscriber(c), Materializer);
            var sub = await c.ExpectSubscriptionAsync();

            sub.Request(2);
            await c.ExpectNextAsync(1);
            await c.ExpectNextAsync(2);
            await c.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(200));
            sub.Request(2);

            await c.ExpectNextAsync(3);
            await c.ExpectCompleteAsync();
        }, Materializer);
    }

    [Fact]
    public async Task A_Flow_with_SelectValueTaskAsync_must_produce_task_elements_in_order()
    {
        var c = this.CreateManualSubscriberProbe<int>();
        Source.From(Enumerable.Range(1, 50))
            .SelectValueTaskAsync(4, i =>
            {
                if (i%3 == 0)
                    return new ValueTask<int>(Task.FromResult(i));

                return new ValueTask<int>(Task.Factory.StartNew(() =>
                {
                    Thread.Sleep(ThreadLocalRandom.Current.Next(1, 10));
                    return i;
                }, TaskCreationOptions.LongRunning));
            })
            .RunWith(Sink.FromSubscriber(c), Materializer);
        var sub = await c.ExpectSubscriptionAsync();
        sub.Request(1000);
        foreach (var n in Enumerable.Range(1, 50))
            await c.ExpectNextAsync(n);
        await c.ExpectCompleteAsync();
    }

    [Fact]
    public async Task A_Flow_with_SelectValueTaskAsync_must_not_run_more_futures_than_requested_parallelism()
    {
        await this.AssertAllStagesStoppedAsync(async () =>
        {
            var probe = CreateTestProbe();
            var c = this.CreateManualSubscriberProbe<int>();

            Source.From(Enumerable.Range(1, 20))
                .SelectValueTaskAsync(8, async n =>  
                {
                    await Task.Yield();
                    probe.Ref.Tell(n);
                    return n;
                })
                .RunWith(Sink.FromSubscriber(c), Materializer);
            var sub = await c.ExpectSubscriptionAsync();
            await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(200));
            sub.Request(1);
            (await probe.ReceiveNAsync(9).ToListAsync()).Should().BeEquivalentTo(Enumerable.Range(1, 9));
            await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(200));
            sub.Request(2);
            (await probe.ReceiveNAsync(2).ToListAsync()).Should().BeEquivalentTo(Enumerable.Range(10, 2));
            await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(200));
            sub.Request(10);
            (await probe.ReceiveNAsync(9).ToListAsync()).Should().BeEquivalentTo(Enumerable.Range(12, 9));
            await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(200));

            foreach (var n in Enumerable.Range(1, 13))
                await c.ExpectNextAsync(n);

            await c.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(200));
        }, Materializer).WaitAsync(RemainingOrDefault);
    }

    [Fact]
    public async Task A_Flow_with_parallel_execution_SelectValueTaskAsync_must_signal_task_failure()
    {
        await this.AssertAllStagesStoppedAsync(async() => {
            var c = this.CreateManualSubscriberProbe<int>();

            Source.From(Enumerable.Range(1, 5))
                .SelectValueTaskAsync(4, async n =>
                {
                    if (n == 4)
                        throw new TestException("err1");
                    await Task.Delay(10.Seconds());

                    return n;
                })
                .To(Sink.FromSubscriber(c)).Run(Materializer);

            var sub = await c.ExpectSubscriptionAsync();
            sub.Request(10);

            var exception = await c.ExpectErrorAsync();
            exception.Message.Should().Be("err1");
        }, Materializer).WaitAsync(RemainingOrDefault);
    }

    [Fact]
    public async Task A_Flow_with_SelectValueTaskAsync_must_signal_task_failure()
    {
        await this.AssertAllStagesStoppedAsync(async() => {
            var probe = Source.From(Enumerable.Range(1, 5))
                .SelectValueTaskAsync(1, async n =>
                {
                    await Task.Delay(10);
                    if (n == 3)
                        throw new TestException("err1");

                    return n;
                })
                .RunWith(this.SinkProbe<int>(), Materializer);

            var exception = await probe.AsyncBuilder()
                .Request(10)
                .ExpectNextN(new[]{1, 2})
                .ExpectErrorAsync()
                .WaitAsync(RemainingOrDefault);
            exception.Message.Should().Be("err1");
        }, Materializer);
    }

    [Fact]
    public async Task A_Flow_with_SelectValueTaskAsync_must_signal_task_failure_asap()
    {
        await this.AssertAllStagesStoppedAsync(async () => {
            var done = Source.From(Enumerable.Range(1, 5))
                .SelectValueTaskAsync(4, n =>
                {
                    if (n == 1)
                    {
                        var c = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                        c.SetException(new Exception("err1"));
                        return new ValueTask<int>(c.Task);
                    }
                    return new ValueTask<int>(Task.FromResult(n));
                }).RunWith(Sink.Ignore<int>(), Materializer);

            await FluentActions.Awaiting(async () => await done).Should()
                .ThrowAsync<Exception>()
                .WithMessage("err1")
                .WaitAsync(RemainingOrDefault);
        }, Materializer);
    }

    [Fact]
    public async Task A_Flow_with_SelectValueTaskAsync_must_signal_error_from_SelectValueTaskAsync()
    {
        await this.AssertAllStagesStoppedAsync(async () => {
            var c = this.CreateManualSubscriberProbe<int>();
            Source.From(Enumerable.Range(1, 5))
                .SelectValueTaskAsync(4, n =>
                {
                    if (n == 3)
                        throw new TestException("err2");

                    return new ValueTask<int>(Task.Run(async () =>
                    {
                        await Task.Delay(10.Seconds());
                        return n;
                    }));
                })
                .RunWith(Sink.FromSubscriber(c), Materializer);
            var sub = await c.ExpectSubscriptionAsync();
            sub.Request(10);
            (await c.ExpectErrorAsync()).Message.Should().Be("err2");
        }, Materializer);
    }

    [Fact]
    public async Task A_Flow_with_SelectValueTaskAsync_must_invoke_supervision_strategy_on_task_failure()
    {
        await this.AssertAllStagesStoppedAsync(async () =>
        {
            var invoked = false;
            var probe = Source.From(Enumerable.Range(1, 5))
                .SelectValueTaskAsync(1, n => new ValueTask<int>( Task.Run(() =>
                {
                    if (n == 3)
                        throw new TestException("err3");
                    return n;
                })))
                .WithAttributes(ActorAttributes.CreateSupervisionStrategy(_ =>
                {
                    invoked = true;
                    return Directive.Stop;
                }))
                .RunWith(this.SinkProbe<int>(), Materializer);

            await probe.AsyncBuilder()
                .Request(10)
                .ExpectNextN(new[] { 1, 2 })
                .ExpectErrorAsync();

            invoked.Should().BeTrue();
        }, Materializer);
    }

    [Fact]
    public async Task A_Flow_with_SelectValueTaskAsync_must_resume_after_task_failure()
    {
        await this.AssertAllStagesStoppedAsync(async () => {
            var c = this.CreateManualSubscriberProbe<int>();
            Source.From(Enumerable.Range(1, 5))
                .SelectValueTaskAsync(4, n => new ValueTask<int>(Task.Run(() =>
                {
                    if (n == 3)
                        throw new TestException("err3");
                    return n;
                })))
                .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.ResumingDecider))
                .RunWith(Sink.FromSubscriber(c), Materializer);
            var sub = await c.ExpectSubscriptionAsync();
            sub.Request(10);
            foreach (var i in new[] { 1, 2, 4, 5 })
                await c.ExpectNextAsync(i);
            await c.ExpectCompleteAsync();
        }, Materializer);
    }

    [Fact]
    public async Task A_Flow_with_SelectValueTaskAsync_must_resume_after_multiple_failures()
    {
        await this.AssertAllStagesStoppedAsync(async () => {
            var futures = new[]
            {
                Task.Run(() => { throw new TestException("failure1"); return "";}),
                Task.Run(() => { throw new TestException("failure2"); return "";}),
                Task.Run(() => { throw new TestException("failure3"); return "";}),
                Task.Run(() => { throw new TestException("failure4"); return "";}),
                Task.Run(() => { throw new TestException("failure5"); return "";}),
                Task.FromResult("happy")
            };

            var t = Source.From(futures)
                .SelectValueTaskAsync(2, x => new ValueTask<string>(x))
                .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.ResumingDecider))
                .RunWith(Sink.First<string>(), Materializer);

            (await t.WaitAsync(3.Seconds())).Should().Be("happy");
        }, Materializer);
    }

    [Fact]
    public async Task A_Flow_with_SelectValueTaskAsync_must_finish_after_task_failure()
    {
        await this.AssertAllStagesStoppedAsync(async() =>
        {
            var t = Source.From(Enumerable.Range(1, 3))
                .SelectValueTaskAsync(1, n => new ValueTask<int>(Task.Run(() =>
                {
                    if (n == 3)
                        throw new TestException("err3b");
                    return n;
                })))
                .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.ResumingDecider))
                .Grouped(10)
                .RunWith(Sink.First<IEnumerable<int>>(), Materializer);

            var complete = await t.WaitAsync(3.Seconds());
            complete.Should().BeEquivalentTo(new[] { 1, 2 });
        }, Materializer);
    }

    [Fact]
    public async Task A_Flow_with_SelectValueTaskAsync_must_resume_when_SelectValueTaskAsync_throws()
    {
        var c = this.CreateManualSubscriberProbe<int>();
        Source.From(Enumerable.Range(1, 5))
            .SelectValueTaskAsync(4, n =>
            {
                if (n == 3)
                    throw new TestException("err4");
                return new ValueTask<int>(Task.FromResult(n));
            })
            .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.ResumingDecider))
            .RunWith(Sink.FromSubscriber(c), Materializer);
        var sub = await c.ExpectSubscriptionAsync();
        sub.Request(10);
        foreach (var i in new[] { 1, 2, 4, 5 })
            await c.ExpectNextAsync(i);
        await c.ExpectCompleteAsync();
    }

    [Fact]
    public async Task A_Flow_with_SelectValueTaskAsync_must_signal_NPE_when_task_is_completed_with_null()
    {
        var c = this.CreateManualSubscriberProbe<string>();

        Source.From(new[] {"a", "b"})
            .SelectValueTaskAsync(4, _ =>new ValueTask<string>(Task.FromResult(null as string)))
            .To(Sink.FromSubscriber(c)).Run(Materializer);

        var sub = await c.ExpectSubscriptionAsync();
        sub.Request(10);
        (await c.ExpectErrorAsync()).Message.Should().StartWith(ReactiveStreamsCompliance.ElementMustNotBeNullMsg);
    }

    [Fact]
    public async Task A_Flow_with_SelectValueTaskAsync_must_resume_when_task_is_completed_with_null()
    {
        var c = this.CreateManualSubscriberProbe<string>();
        Source.From(new[] { "a", "b", "c" })
            .SelectValueTaskAsync(4, s => s.Equals("b") ? new ValueTask<string>(null as string) : new ValueTask<string>(s))
            .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.ResumingDecider))
            .To(Sink.FromSubscriber(c)).Run(Materializer);
        var sub = await c.ExpectSubscriptionAsync();
        sub.Request(10);
        await c.ExpectNextAsync("a");
        await c.ExpectNextAsync("c");
        await c.ExpectCompleteAsync();
    }

    [Fact]
    public async Task A_Flow_with_SelectValueTaskAsync_must_handle_cancel_properly()
    {
        await this.AssertAllStagesStoppedAsync(async() => {
            var pub = this.CreateManualPublisherProbe<int>();
            var sub = this.CreateManualSubscriberProbe<int>();

            Source.FromPublisher(pub)
                .SelectValueTaskAsync(4, _ => new ValueTask<int>(0))
                .RunWith(Sink.FromSubscriber(sub), Materializer);

            var upstream = await pub.ExpectSubscriptionAsync();
            await upstream.ExpectRequestAsync();

            (await sub.ExpectSubscriptionAsync()).Cancel();

            await upstream.ExpectCancellationAsync();
        }, Materializer);
    }

    [Fact]
    public async Task A_Flow_with_SelectValueTaskAsync_must_not_run_more_futures_than_configured()
    {
        await this.AssertAllStagesStoppedAsync(async () =>
        {
            const int parallelism = 8;
            const int n = 10000;
            var counter = new AtomicCounter();

            var result = await Source.From(Enumerable.Range(1, n))
                .SelectValueTaskAsync(parallelism, async _ =>
                {
                    if (counter.IncrementAndGet() > parallelism)
                        throw new Exception("Parallelism exceeded");

                    await Task.Yield();
                    counter.Decrement();
                    return 1;
                })
                .RunAggregate(0, (acc, i) => acc + i, Materializer)
                .WaitAsync(10.Seconds());

            result.Should().Be(n);
        }, Materializer);
    }

    /// <summary>
    /// A cancelled task, either right away or after the stage has started waiting for it.
    /// </summary>
    private static async ValueTask<int> Cancelled(bool alreadyCompleted)
    {
        if (!alreadyCompleted)
            await Task.Delay(20);
        throw new OperationCanceledException("cancelled");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_Flow_with_SelectValueTaskAsync_must_fail_when_a_task_is_cancelled(bool alreadyCompleted)
    {
        await this.AssertAllStagesStoppedAsync(async () =>
        {
            var probe = Source.From(Enumerable.Range(1, 3))
                .SelectValueTaskAsync(1, n => n == 2 ? Cancelled(alreadyCompleted) : new ValueTask<int>(n))
                .RunWith(this.SinkProbe<int>(), Materializer);

            await probe.RequestAsync(10);
            await probe.ExpectNextAsync(1);
            (await probe.ExpectErrorAsync()).Should().BeAssignableTo<OperationCanceledException>();
        }, Materializer);
    }

    [Theory]
    [InlineData(true, Directive.Resume)]
    [InlineData(false, Directive.Resume)]
    [InlineData(true, Directive.Restart)]
    [InlineData(false, Directive.Restart)]
    public async Task A_Flow_with_SelectValueTaskAsync_must_drop_a_cancelled_task_when_the_decider_continues(bool alreadyCompleted, Directive directive)
    {
        await this.AssertAllStagesStoppedAsync(async () =>
        {
            var causes = new List<Exception>();
            var result = await Source.From(Enumerable.Range(1, 5))
                .SelectValueTaskAsync(4, n => n == 3 ? Cancelled(alreadyCompleted) : new ValueTask<int>(n))
                .WithAttributes(ActorAttributes.CreateSupervisionStrategy(cause =>
                {
                    causes.Add(cause);
                    return directive;
                }))
                .RunWith(Sink.Seq<int>(), Materializer)
                .WaitAsync(3.Seconds());

            result.Should().Equal(1, 2, 4, 5);
            causes.Should().ContainSingle().Which.Should().BeAssignableTo<OperationCanceledException>();
        }, Materializer);
    }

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
    [InlineData(true, Directive.Resume)]
    [InlineData(false, Directive.Resume)]
    [InlineData(true, Directive.Restart)]
    [InlineData(false, Directive.Restart)]
    public async Task A_Flow_with_SelectValueTaskAsync_must_complete_without_further_demand_when_the_last_element_is_dropped(bool alreadyCompleted, Directive directive)
    {
        await this.AssertAllStagesStoppedAsync(async () =>
        {
            var probe = Source.From(Enumerable.Range(1, 2))
                .SelectValueTaskAsync(2, n => n == 2 ? Cancelled(alreadyCompleted) : new ValueTask<int>(n))
                .WithAttributes(ActorAttributes.CreateSupervisionStrategy(_ => directive))
                .RunWith(this.SinkProbe<int>(), Materializer);

            await probe.RequestAsync(1);
            await probe.ExpectNextAsync(1);
            await probe.ExpectCompleteAsync();
        }, Materializer);
    }

    [Fact]
    public async Task A_Flow_with_SelectValueTaskAsync_must_complete_without_further_demand_when_dropped_elements_wait_behind_the_last_one()
    {
        await this.AssertAllStagesStoppedAsync(async () =>
        {
            var first = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var dropped = new AtomicCounter(0);
            var probe = Source.From(Enumerable.Range(1, 3))
                .SelectValueTaskAsync(3, n => n == 1 ? new ValueTask<int>(first.Task) : Cancelled(true))
                .WithAttributes(ActorAttributes.CreateSupervisionStrategy(_ =>
                {
                    dropped.IncrementAndGet();
                    return Directive.Resume;
                }))
                .RunWith(this.SinkProbe<int>(), Materializer);

            await probe.RequestAsync(1);
            await AwaitConditionAsync(() => Task.FromResult(dropped.Current == 2), 3.Seconds());
            first.SetResult(1);
            await probe.ExpectNextAsync(1);
            await probe.ExpectCompleteAsync();
        }, Materializer);
    }

    [Fact]
    public async Task A_Flow_with_SelectValueTaskAsync_must_keep_a_result_until_there_is_demand()
    {
        await this.AssertAllStagesStoppedAsync(async () =>
        {
            var probe = Source.From(Enumerable.Range(1, 4))
                .SelectValueTaskAsync(4, n => n % 2 == 0 ? Cancelled(true) : new ValueTask<int>(n))
                .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.ResumingDecider))
                .RunWith(this.SinkProbe<int>(), Materializer);

            await probe.RequestAsync(1);
            await probe.ExpectNextAsync(1);
            await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(200));
            await probe.RequestAsync(1);
            await probe.ExpectNextAsync(3);
            await probe.ExpectCompleteAsync();
        }, Materializer);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_Flow_with_SelectValueTaskAsync_must_fail_when_the_decider_throws(bool alreadyCompleted)
    {
        await this.AssertAllStagesStoppedAsync(async () =>
        {
            var calls = new AtomicCounter(0);
            var probe = Source.From(Enumerable.Range(1, 3))
                .SelectValueTaskAsync(1, _ => Cancelled(alreadyCompleted))
                .WithAttributes(ActorAttributes.CreateSupervisionStrategy(_ =>
                    calls.IncrementAndGet() == 1 ? throw new TestException("decider") : Directive.Resume))
                .RunWith(this.SinkProbe<int>(), Materializer);

            await probe.RequestAsync(1);
            (await probe.ExpectErrorAsync()).Message.Should().Be("decider");
            calls.Current.Should().Be(1);
        }, Materializer);
    }
}
