//-----------------------------------------------------------------------
// <copyright file="FlowSelectAsyncSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Streams.Dsl;
using Akka.Streams.Implementation;
using Akka.Streams.Supervision;
using Akka.Streams.TestKit;
using Akka.Streams.Tests.TestHelpers;
using Akka.TestKit;
using Akka.TestKit.Internal;
using Akka.TestKit.Xunit.Attributes;
using Akka.Util;
using Akka.Util.Internal;
using FluentAssertions;
using Akka.TestKit.Extensions;
using Xunit;
using FluentAssertions.Extensions;
using static FluentAssertions.FluentActions;
using Directive = Akka.Streams.Supervision.Directive;

// ReSharper disable InvokeAsExtensionMethod
#pragma warning disable 162

namespace Akka.Streams.Tests.Dsl
{
    [Collection(nameof(FlowSelectAsyncSpec))]
    public class FlowSelectAsyncSpec : AkkaSpec
    {
        protected ActorMaterializer Materializer { get; }

        public FlowSelectAsyncSpec(ITestOutputHelper helper) : base(helper)
        {
            Materializer = ActorMaterializer.Create(Sys);
        }

        /// <summary>
        /// Applies the operator under test. <see cref="FlowSelectValueTaskAsyncSpec"/> runs the same tests with its own.
        /// </summary>
        protected internal virtual Source<TOut, TMat> ApplySelectAsync<TIn, TOut, TMat>(Source<TIn, TMat> source, int parallelism, Func<TIn, Task<TOut>> asyncMapper)
            => source.SelectAsync(parallelism, asyncMapper);

        [Fact]
        public async Task A_Flow_with_SelectAsync_must_produce_task_elements()
        {
            await this.AssertAllStagesStoppedAsync(async() => {
                var c = this.CreateManualSubscriberProbe<int>();
                Source.From(Enumerable.Range(1, 3))
                    .SelectAsync(this, 4, Task.FromResult)
                    .RunWith(Sink.FromSubscriber(c), Materializer);
                var sub = await c.ExpectSubscriptionAsync();

                sub.Request(2);
                await c.ExpectNext(1)
                    .ExpectNext(2)
                    .ExpectNoMsgAsync(TimeSpan.FromMilliseconds(200));
                sub.Request(2);

                await c.ExpectNext(3)
                    .ExpectCompleteAsync();
            }, Materializer);
        }

        [Fact]
        public async Task A_Flow_with_SelectAsync_must_produce_task_elements_in_order()
        {
            var c = this.CreateManualSubscriberProbe<int>();
            Source.From(Enumerable.Range(1, 50))
                .SelectAsync(this, 4, i =>
                {
                    if (i%3 == 0)
                        return Task.FromResult(i);

                    return Task.Run(() =>
                    {
                        Thread.Sleep(ThreadLocalRandom.Current.Next(1, 10));
                        return i;
                    });
                })
                .RunWith(Sink.FromSubscriber(c), Materializer);
            var sub = await c.ExpectSubscriptionAsync();
            sub.Request(1000);
            foreach (var n in Enumerable.Range(1, 50))
                await c.ExpectNextAsync(n);
           
            await c.ExpectCompleteAsync();
        }

        // Turning this on in CI/CD for now
        [Fact]
        public async Task A_Flow_with_SelectAsync_must_not_run_more_futures_than_requested_parallelism()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var probe = CreateTestProbe();
                var c = this.CreateManualSubscriberProbe<int>();
                
                Source.From(Enumerable.Range(1, 20))
                    .SelectAsync(this, 8, async n =>  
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

                await c.ExpectNextNAsync(Enumerable.Range(1, 13));
            
                await c.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(200));
            }, Materializer).WaitAsync(RemainingOrDefault);
        }

        // Turning this on in CI/CD for now
        [Fact]
        public async Task A_Flow_with_parallel_execution_SelectAsync_must_signal_task_failure()
        {
            await this.AssertAllStagesStoppedAsync(async() => {
                var c = this.CreateManualSubscriberProbe<int>();
                
                Source.From(Enumerable.Range(1, 5))
                    .SelectAsync(this, 4, async n =>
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
                exception.Should().BeOfType<TestException>().Which.Message.Should().Be("err1");
            }, Materializer).WaitAsync(RemainingOrDefault);
        }

        // A task that has already failed is handled synchronously, without awaiting it. The decider must
        // get the task's own exception, not the AggregateException that Task.Exception wraps it in.
        [Fact]
        public async Task A_Flow_with_SelectAsync_must_pass_the_failure_of_an_already_failed_task_to_the_decider()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var failure = new TestException("err3");
                var decided = new List<Exception>();
                await Source.From(Enumerable.Range(1, 5))
                    .SelectAsync(this, 4, n => n == 3 ? Task.FromException<int>(failure) : Task.FromResult(n))
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(ex =>
                    {
                        decided.Add(ex);
                        return Directive.Resume;
                    }))
                    .RunWith(this.SinkProbe<int>(), Materializer)
                    .Request(10)
                    .ExpectNext(1, 2, 4, 5)
                    .ExpectCompleteAsync();

                decided.Should().ContainSingle().Which.Should().BeSameAs(failure);
            }, Materializer);
        }

#nullable enable
        [Theory(DisplayName = "SelectAsync must preserve all faults from a task")]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Should_Preserve_All_Task_Faults_When_The_Task_Completes(bool alreadyFaulted)
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var failures = new[] { new TestException("first"), new TestException("second") };
                var task = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                var secondMapped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var decidedFailure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (alreadyFaulted)
                    task.SetException(failures);

                var probe = Source.From(new[] { 1, 2 })
                    .SelectAsync(2, element =>
                    {
                        if (element == 1)
                            return task.Task;

                        secondMapped.SetResult();
                        return Task.FromResult(element);
                    })
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(exception =>
                    {
                        decidedFailure.TrySetResult(exception);
                        return Directive.Stop;
                    }))
                    .RunWith(this.SinkProbe<int>(), Materializer);
                await probe.RequestAsync(2);

                if (!alreadyFaulted)
                {
                    // Mapping the second element ensures the stage has accepted the first as a pending task.
                    await secondMapped.Task.WaitAsync(RemainingOrDefault);
                    task.SetException(failures);
                }

                var error = await probe.ExpectErrorAsync().WaitAsync(RemainingOrDefault);
                error.Should().BeOfType<AggregateException>().Which.InnerExceptions.Should().Equal(failures);
                (await decidedFailure.Task.WaitAsync(RemainingOrDefault)).Should().BeSameAs(error);
            }, Materializer);
        }
#nullable restore

        [Fact]
        public async Task A_Flow_with_SelectAsync_must_signal_task_failure()
        {
            await this.AssertAllStagesStoppedAsync(async() => {
                var probe = Source.From(Enumerable.Range(1, 5))
                    .SelectAsync(this, 1, async n =>
                    {
                        await Task.Delay(10);
                        if (n == 3)
                            throw new TestException("err1");

                        return n;
                    })
                    .RunWith(this.SinkProbe<int>(), Materializer);
                
                var exception = await probe.AsyncBuilder()
                    .Request(10)
                    .ExpectNextN([1, 2])
                    .ExpectErrorAsync()
                    .WaitAsync(RemainingOrDefault);
                exception.Message.Should().Be("err1");
            }, Materializer);
        }
        
        [Fact]
        public async Task A_Flow_with_SelectAsync_must_signal_task_failure_asap()
        {
            await this.AssertAllStagesStoppedAsync(async () => {
                var latch = CreateTestLatch();
                var done = Source.From(Enumerable.Range(1, 5))
                    .Select(n =>
                    {
                        if (n != 1)
                            // slow upstream should not block the error
                            latch.Ready(TimeSpan.FromSeconds(10));

                        return n;
                    })
                    .SelectAsync(this, 4, n =>
                    {
                        if (n == 1)
                        {
                            var c = new TaskCompletionSource<int>();
                            c.SetException(new Exception("err1"));
                            return c.Task;
                        }
                        return Task.FromResult(n);
                    }).RunWith(Sink.Ignore<int>(), Materializer);

                await Awaiting(async () => await done).Should()
                    .ThrowAsync<Exception>()
                    .WithMessage("err1")
                    .WaitAsync(RemainingOrDefault);
                
                latch.CountDown();
            }, Materializer);
        }
        
         [Fact(DisplayName = "A Flow with SelectAsync that failed mid-stream MUST cause a failure ASAP (stopping strategy)")]
        public async Task A_Flow_with_SelectAsync_must_signal_error_from_SelectAsync_MidStream_Stop()
        {
            var tsa = new TaskCompletionSource<string>();
            var tsb = new TaskCompletionSource<string>();
            var tsc = new TaskCompletionSource<string>();
            var tsd = new TaskCompletionSource<string>();
            var tse = new TaskCompletionSource<string>();
            var tsf = new TaskCompletionSource<string>();

            var input = new []{ tsa, tsb, tsc, tsd, tse , tsf };

            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var probe = Source.From(input)
                    .SelectAsync(this, 5, n => n.Task)
                    .RunWith(this.SinkProbe<string>(), Materializer);

                probe.Request(100);

                // placing the future completion signals here is important
                // the ordering is meant to expose a race between the failure at C and subsequent elements
                tsa.SetResult("A");
                tsb.SetResult("B");
                tsc.SetException(new TestException("Boom at C"));
                tsd.SetResult("D");
                tse.SetResult("E");
                tsf.SetResult("F");

                switch (await probe.ExpectNextOrErrorAsync())
                {
                    case Exception ex:
                        ex.Should().BeOfType<TestException>()
                            .Which.Message.Should().Be("Boom at C");  // fine, error can over-take elements
                        return;
                    case "A":
                        switch (await probe.ExpectNextOrErrorAsync())
                        {
                            case Exception ex:
                                ex.Should().BeOfType<TestException>()
                                    .Which.Message.Should().Be("Boom at C");  // fine, error can over-take elements
                                return;
                            case "B":
                                switch (await probe.ExpectNextOrErrorAsync())
                                {
                                    case Exception ex:
                                        ex.Should().BeOfType<TestException>()
                                            .Which.Message.Should().Be("Boom at C");  // fine
                                        return;
                                    case string s:
                                        Assert.Fail($"Got [{s}] yet it caused an exception, should not have happened!");
                                        return;
                                }
                                return;
                            case var unexpected:
                                Assert.Fail($"Unexpected {unexpected}");
                                return;
                        }
                    case var unexpected:
                        Assert.Fail($"Unexpected {unexpected}");
                        return;
                }
            }, Materializer);
        }

        [Fact(DisplayName = "A Flow with SelectAsync that failed mid-stream MUST skip element (resume strategy)")]
        public async Task A_Flow_with_SelectAsync_must_signal_error_from_SelectAsync_MidStream_Result()
        {
            var tsa = new TaskCompletionSource<string>();
            var tsb = new TaskCompletionSource<string>();
            var tsc = new TaskCompletionSource<string>();
            var tsd = new TaskCompletionSource<string>();
            var tse = new TaskCompletionSource<string>();
            var tsf = new TaskCompletionSource<string>();

            var input = new[] { tsa, tsb, tsc, tsd, tse, tsf };

            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var task = Source.From(input)
                    .SelectAsync(this, 5, n => n.Task)
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.ResumingDecider))
                    .RunWith(Sink.Seq<string>(), Materializer);

                // the problematic ordering:
                tsa.SetResult("A");
                tsb.SetResult("B");
                tsd.SetResult("D");
                tse.SetResult("E");
                tsf.SetResult("F");
                tsc.SetException(new TestException("Boom at C"));

                var elements = await task;
                elements.Should().BeEquivalentTo(new[] { "A", "B", "D", "E", "F" },
                    options => options.WithStrictOrdering());
            }, Materializer);
        }

        [Fact]
        public async Task A_Flow_with_SelectAsync_must_signal_error_from_SelectAsync()
        {
            await this.AssertAllStagesStoppedAsync(async () => {
                var c = this.CreateManualSubscriberProbe<int>();
                Source.From(Enumerable.Range(1, 5))
                    .SelectAsync(this, 4, n =>
                    {
                        if (n == 3)
                            throw new TestException("err2");

                        return Task.Run(async () =>
                        {
                            await Task.Delay(10.Seconds());
                            return n;
                        });
                    })
                    .RunWith(Sink.FromSubscriber(c), Materializer);
                var sub = await c.ExpectSubscriptionAsync();
                sub.Request(10);
                (await c.ExpectErrorAsync()).Message.Should().Be("err2");
            }, Materializer);
        }

        [Fact]
        public async Task A_Flow_with_SelectAsync_must_invoke_supervision_strategy_on_task_failure()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var invoked = false;
                var probe = Source.From(Enumerable.Range(1, 5))
                    .SelectAsync(this, 1, n => Task.Run(() =>
                    {
                        if (n == 3)
                            throw new TestException("err3");
                        return n;
                    }))
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(_ =>
                    {
                        invoked = true;
                        return Directive.Stop;
                    }))
                    .RunWith(this.SinkProbe<int>(), Materializer);

                await probe.AsyncBuilder()
                    .Request(10)
                    .ExpectNextN([1, 2])
                    .ExpectErrorAsync();

                invoked.Should().BeTrue();
            }, Materializer);
        }

        [Fact]
        public async Task A_Flow_with_SelectAsync_must_resume_after_task_failure()
        {
            await this.AssertAllStagesStoppedAsync(async () => {
                var c = this.CreateManualSubscriberProbe<int>();
                Source.From(Enumerable.Range(1, 5))
                    .SelectAsync(this, 4, n => Task.Run(() =>
                    {
                        if (n == 3)
                            throw new TestException("err3");
                        return n;
                    }))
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
        public async Task A_Flow_with_SelectAsync_must_resume_when_task_already_failed()
        {
            await this.AssertAllStagesStoppedAsync(async () => {
                var c = this.CreateManualSubscriberProbe<int>();
                Source.From(Enumerable.Range(1, 5))
                    .SelectAsync(this, 4, n => 
                    {
                        var tcs = new TaskCompletionSource<int>();
                        if (n == 3)
                            tcs.TrySetException(new TestException("err3"));
                        else
                            tcs.TrySetResult(n);
                        return tcs.Task;
                    })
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
        public async Task A_Flow_with_SelectAsync_must_resume_after_multiple_failures()
        {
            await this.AssertAllStagesStoppedAsync(() => {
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
                    .SelectAsync(this, 2, x => x)
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.ResumingDecider))
                    .RunWith(Sink.First<string>(), Materializer);

                t.Wait(TimeSpan.FromSeconds(3)).Should().BeTrue();
                t.Result.Should().Be("happy");
                return Task.FromResult(Task.CompletedTask);
            }, Materializer);
        }

        [Fact(DisplayName = "A Flow with SelectAsync must complete without requiring further demand (parallelism = 1)")]
        public async Task CompleteWithoutDemand()
        {
            var probe = Source.Single(1)
                .SelectAsync(this, 1, v => Task.Run(async () =>
                {
                    await Task.Delay(20);
                    return v;
                }))
                .RunWith(this.SinkProbe<int>(), Materializer);

            probe.Request(1);
            await probe.ExpectNextAsync(1);
            await probe.ExpectCompleteAsync();
        }

        [Fact(DisplayName = "A Flow with SelectAsync must complete without requiring further demand with completed task (parallelism = 1)")]
        public async Task CompleteWithoutDemandCompletedTask()
        {
            var probe = Source.Single(1)
                .SelectAsync(this, 1, Task.FromResult)
                .RunWith(this.SinkProbe<int>(), Materializer);

            probe.Request(1);
            await probe.ExpectNextAsync(1);
            await probe.ExpectCompleteAsync();
        }

        [Fact(DisplayName = "A Flow with SelectAsync must complete without requiring further demand (parallelism = 2)")]
        public async Task CompleteWithoutDemandP2()
        {
            var probe = Source.From(new[] { 1, 2 })
                .SelectAsync(this, 2, v => Task.Run(async () =>
                {
                    await Task.Delay(20);
                    return v;
                }))
                .RunWith(this.SinkProbe<int>(), Materializer);

            probe.Request(2);
            await probe.ExpectNextNAsync(2).ToListAsync();
            await probe.ExpectCompleteAsync();
        }

        [Fact(DisplayName = "A Flow with SelectAsync must complete without requiring further demand with completed task (parallelism = 2)")]
        public async Task CompleteWithoutDemandCompletedTaskP2()
        {
            var probe = Source.From(new[] { 1, 2 })
                .SelectAsync(this, 2, Task.FromResult)
                .RunWith(this.SinkProbe<int>(), Materializer);

            probe.Request(2);
            await probe.ExpectNextNAsync(2).ToListAsync();
            await probe.ExpectCompleteAsync();
        }
        
        [Fact]
        public async Task A_Flow_with_SelectAsync_must_finish_after_task_failure()
        {
            await this.AssertAllStagesStoppedAsync(async() =>
            {
                var t = Source.From(Enumerable.Range(1, 3))
                    .SelectAsync(this, 1, n => Task.Run(() =>
                    {
                        if (n == 3)
                            throw new TestException("err3b");
                        return n;
                    }))
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.ResumingDecider))
                    .Grouped(10)
                    .RunWith(Sink.First<IEnumerable<int>>(), Materializer);
                
                var complete = await t.WaitAsync(3.Seconds());
                complete.Should().BeEquivalentTo(new[] { 1, 2 });
            }, Materializer);
        }

        [Fact]
        public async Task A_Flow_with_SelectAsync_must_resume_after_task_cancels()
        {
            var c = this.CreateManualSubscriberProbe<int>();
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                Source.From(Enumerable.Range(1, 5))
                    .SelectAsync(this, 4, async n =>
                    {
                        await MaybeCancels(n);
                        return n;
                    })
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
        public async Task A_Flow_with_SelectAsync_must_resume_when_SelectAsync_throws()
        {
            var c = this.CreateManualSubscriberProbe<int>();
            Source.From(Enumerable.Range(1, 5))
                .SelectAsync(this, 4, n =>
                {
                    if (n == 3)
                        throw new TestException("err4");
                    return Task.FromResult(n);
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
        public async Task A_Flow_with_SelectAsync_must_restart_after_task_throws()
        {
            var c = this.CreateManualSubscriberProbe<int>();
            Source.From(Enumerable.Range(1, 5))
                .Select(n => n)
                .SelectAsync(this, 4, n => Task.Run(async () =>
                {
                    await Task.Yield();
                    if(n == 3)
                        throw new TestException("err3");
                    return n;
                }))
                .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.RestartingDecider))
                .RunWith(Sink.FromSubscriber(c), Materializer);
            var sub = await c.ExpectSubscriptionAsync();
            sub.Request(10);
            foreach (var i in new[] { 1, 2, 4, 5})
                await c.ExpectNextAsync(i);
        }

        [Fact]
        public async Task A_Flow_with_SelectAsync_must_restart_when_SelectAsync_task_cancelled()
        {
            var c = this.CreateManualSubscriberProbe<int>();
            Source.From(Enumerable.Range(1, 5))
                .Select(n => n)
                .SelectAsync(this, 4, async n =>
                {
                    await MaybeCancels(n);
                    return n;
                })
                .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.RestartingDecider))
                .RunWith(Sink.FromSubscriber(c), Materializer);
            var sub = await c.ExpectSubscriptionAsync();
            sub.Request(10);
            foreach (var i in new[] { 1, 2, 4, 5})
                await c.ExpectNextAsync(i);
        }

        private static Task<int> MaybeCancels(int n)
        {
            var tcs = new TaskCompletionSource<int>();
            Task.Run(async () =>
            {
                await Task.Yield();
                if (n == 3)
                    tcs.TrySetCanceled();
                else
                    tcs.TrySetResult(n);
            });
            return tcs.Task;
        }
        
        [Fact]
        public async Task A_Flow_with_SelectAsync_must_signal_NPE_when_task_is_completed_with_null()
        {
            var c = this.CreateManualSubscriberProbe<string>();

            Source.From(["a", "b"])
                .SelectAsync(this, 4, _ => Task.FromResult<string>(null))
                .To(Sink.FromSubscriber(c)).Run(Materializer);

            var sub = await c.ExpectSubscriptionAsync();
            sub.Request(10);
            (await c.ExpectErrorAsync()).Message.Should().StartWith(ReactiveStreamsCompliance.ElementMustNotBeNullMsg);
        }

        /// <summary>
        /// A task that returns null, either right away or after the stage has started waiting for it.
        /// </summary>
        private static async Task<string> Null(bool alreadyCompleted)
        {
            if (!alreadyCompleted)
                await Task.Delay(20);

            return null;
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_Flow_with_SelectAsync_must_fail_on_a_null_result_without_waiting_for_earlier_tasks(bool alreadyCompleted)
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var first = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                var probe = Source.From(["a", "b"])
                    .SelectAsync(this, 2, s => s == "a" ? first.Task : Null(alreadyCompleted))
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.StoppingDecider))
                    .RunWith(this.SinkProbe<string>(), Materializer);

                await probe.RequestAsync(2);

                // the first task is still pending here, so the error cannot have waited for it
                (await probe.ExpectErrorAsync()).Message.Should().StartWith(ReactiveStreamsCompliance.ElementMustNotBeNullMsg);
                first.SetResult("a");
            }, Materializer);
        }

        // ValueTask is a struct, so this only concerns the Task version, which FlowSelectValueTaskAsyncSpec does not replace
        [Fact]
        public async Task A_Flow_with_SelectAsync_must_pass_a_NullReferenceException_to_the_decider_when_the_function_returns_no_task()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var probe = Source.From(Enumerable.Range(1, 3))
                    .SelectAsync(4, n => n == 2 ? null : Task.FromResult(n))
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(
                        cause => cause is NullReferenceException ? Directive.Resume : Directive.Stop))
                    .RunWith(this.SinkProbe<int>(), Materializer);

                await probe.RequestAsync(3);
                await probe.ExpectNextAsync(1);
                await probe.ExpectNextAsync(3);
                await probe.ExpectCompleteAsync();
            }, Materializer);
        }

        [Fact]
        public async Task A_Flow_with_SelectAsync_must_resume_when_task_is_completed_with_null()
        {
            var c = this.CreateManualSubscriberProbe<string>();
            Source.From(["a", "b", "c"])
                .SelectAsync(this, 4, s => s.Equals("b") ? Task.FromResult<string>(null) : Task.FromResult(s))
                .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.ResumingDecider))
                .To(Sink.FromSubscriber(c)).Run(Materializer);
            var sub = await c.ExpectSubscriptionAsync();
            sub.Request(10);
            await c.ExpectNextAsync("a");
            await c.ExpectNextAsync("c");
            await c.ExpectCompleteAsync();
        }

        [Fact(DisplayName = "A Flow with SelectAsync must continue emitting after a sequence of nulls")]
        public async Task SelectAsyncNullSequence()
        {
            var task = Source.From(Enumerable.Range(0, 103))
                .SelectAsync(this, 3, v => v is 0 or >= 100 
                    ? Task.FromResult(v.ToString()) 
                    : Task.FromResult<string>(null))
                .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.ResumingDecider))
                .RunWith(Sink.Seq<string>(), Materializer);

            var result = await task;
            result.Should().BeEquivalentTo(new[]{"0", "100", "101", "102"}, o => o.WithStrictOrdering());
        }

        [Fact(DisplayName = "A Flow with SelectAsync must complete without emitting any elements after a sequence of nulls only")]
        public async Task SelectAsyncAllNullSequence()
        {
            var task = Source.From(Enumerable.Range(0, 10))
                .SelectAsync(this, 3, _ => Task.FromResult<string>(null))
                .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.ResumingDecider))
                .RunWith(Sink.Seq<string>(), Materializer);

            var result = await task;
            result.Should().BeEmpty();
        }

        [Fact(DisplayName = "A Flow with SelectAsync must complete if future task returning null completed last")]
        public async Task SelectAsyncNullLast()
        {
            var ts1 = new TaskCompletionSource<string>();
            var ts2 = new TaskCompletionSource<string>();
            var ts3 = new TaskCompletionSource<string>();
            var taskSources = new[] { ts1, ts2, ts3 };

            var task = Source.From(taskSources)
                .SelectAsync(this, 2, t => t.Task)
                .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.ResumingDecider))
                .RunWith(Sink.Seq<string>(), Materializer);

            ts1.TrySetResult("1");
            ts3.TrySetResult("3");
            ts2.TrySetResult(null);

            var result = await task;
            result.Should().BeEquivalentTo(new[]{"1", "3"}, o => o.WithStrictOrdering());
        }
        
        [Fact]
        public async Task A_Flow_with_SelectAsync_must_handle_cancel_properly()
        {
            await this.AssertAllStagesStoppedAsync(async() => {
                var pub = this.CreateManualPublisherProbe<int>();
                var sub = this.CreateManualSubscriberProbe<int>();

                Source.FromPublisher(pub)
                    .SelectAsync(this, 4, _ => Task.FromResult(0))
                    .RunWith(Sink.FromSubscriber(sub), Materializer);

                var upstream = await pub.ExpectSubscriptionAsync();
                await upstream.ExpectRequestAsync();

                (await sub.ExpectSubscriptionAsync()).Cancel();

                await upstream.ExpectCancellationAsync();
            }, Materializer);
        }

        [Fact]
        public async Task A_Flow_with_SelectAsync_must_not_run_more_futures_than_configured()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                const int parallelism = 8;
                const int n = 10000;
                var counter = new AtomicCounter();

                var result = await Source.From(Enumerable.Range(1, n))
                    .SelectAsync(this, parallelism, async _ =>
                    {
                        if (counter.IncrementAndGet() > parallelism)
                            throw new Exception("Parallelism exceeded");

                        await Task.Delay(50_000.Nanoseconds());
                        counter.Decrement();
                        return 1;
                    })
                    .RunAggregate(0, (acc, i) => acc + i, Materializer)
                    .WaitAsync(3.Seconds());

                result.Should().Be(n);
            }, Materializer);
        }

        [Fact(DisplayName = "A Flow with SelectAsync must not invoke the decider twice when SelectAsync throws")]
        public async Task SelectAsyncDeciderFailingSelectAsync()
        {
            var failCount = new AtomicCounter(0);
            var result = await Source.From(new[]{true, false})
                .SelectAsync(this, 1, elem => 
                {
                    if (elem)
                        throw new TestException("this has gone too far");
                    return Task.FromResult(elem);
                })
                .AddAttributes(ActorAttributes.CreateSupervisionStrategy(cause =>
                {
                    switch (cause)
                    {
                        case TestException:
                            failCount.IncrementAndGet();
                            return Directive.Resume;
                        default:
                            return Directive.Stop;
                    }
                }))
                .RunWith(Sink.Seq<bool>(), Materializer);

            result.Count.Should().Be(1);
            result[0].Should().BeFalse();
            failCount.Current.Should().Be(1);
        }
        
        [Theory(DisplayName = "SelectAsync with restart decider should restart")]
        [ClassData(typeof(FailingTaskData<ImmutableList<int>>))]
        public async Task SelectAsyncFailingTaskTest(Func<ImmutableList<int>, Task<NotUsed>> mapFunc)
        {
            var materializer = ActorMaterializer.Create(Sys);
        
            var queue = Source
                .Queue<int>(bufferSize: 5000, overflowStrategy: OverflowStrategy.DropNew)
                .BatchWeighted(
                    max: 100,
                    costFunction: i => i,
                    seed: r => ImmutableList.Create([r]),
                    aggregate: (oldRows, i) => oldRows.Add(i))
                .SelectAsync(this,
                    parallelism: 3,
                    asyncMapper: mapFunc)
                .AddAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.RestartingDecider))
                .ToMaterialized(Sink.Ignore<NotUsed>(), Keep.Left)
                .Run(materializer);

            Assert.IsType<QueueOfferResult.Enqueued>(await queue.OfferAsync(1));

            await Task.Delay(500.Milliseconds());
            
            // Materializer should stay alive
            Assert.False(materializer.IsShutdown);
        
            // Stream should still work, it should not throw a `StreamDetachedException` 
            Assert.IsType<QueueOfferResult.Enqueued>(await queue.OfferAsync(1));
        }

        /// <summary>
        /// A task that fails, either right away or after the stage has started waiting for it.
        /// </summary>
        private static async Task<T> Failed<T>(bool alreadyCompleted)
        {
            if (!alreadyCompleted)
                await Task.Delay(20);

            throw new TestException("failed");
        }

        [Theory]
        [InlineData(true, Directive.Resume)]
        [InlineData(false, Directive.Resume)]
        [InlineData(true, Directive.Restart)]
        [InlineData(false, Directive.Restart)]
        public async Task A_Flow_with_SelectAsync_must_complete_without_further_demand_when_the_last_element_is_dropped(bool alreadyCompleted, Directive directive)
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var probe = Source.From(Enumerable.Range(1, 2))
                    .SelectAsync(this, 2, n => n == 2 ? Failed<int>(alreadyCompleted) : Task.FromResult(n))
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(_ => directive))
                    .RunWith(this.SinkProbe<int>(), Materializer);

                await probe.RequestAsync(1);
                await probe.ExpectNextAsync(1);
                await probe.ExpectCompleteAsync();
            }, Materializer);
        }

        [Fact]
        public async Task A_Flow_with_SelectAsync_must_complete_without_further_demand_when_the_last_element_is_null()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var probe = Source.From(["a", "b"])
                    .SelectAsync(this, 2, s => Task.FromResult(s == "b" ? null : s))
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.ResumingDecider))
                    .RunWith(this.SinkProbe<string>(), Materializer);

                await probe.RequestAsync(1);
                await probe.ExpectNextAsync("a");
                await probe.ExpectCompleteAsync();
            }, Materializer);
        }

        [Fact]
        public async Task A_Flow_with_SelectAsync_must_complete_without_further_demand_when_dropped_elements_wait_behind_the_last_one()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var first = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                var dropped = new AtomicCounter(0);
                var probe = Source.From(Enumerable.Range(1, 3))
                    .SelectAsync(this, 3, n => n == 1 ? first.Task : Failed<int>(true))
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
        public async Task A_Flow_with_SelectAsync_must_keep_a_result_until_there_is_demand()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var probe = Source.From(Enumerable.Range(1, 4))
                    .SelectAsync(this, 4, n => n % 2 == 0 ? Failed<int>(true) : Task.FromResult(n))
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

#nullable enable
        [Theory(DisplayName = "SelectAsync should stop mapping when downstream demand is exhausted and tasks fail")]
        [InlineData(Directive.Resume)]
        [InlineData(Directive.Restart)]
        public async Task Should_Backpressure_When_DownstreamHasNoDemandAndTasksFail(Directive directive)
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                const int parallelism = 4;
                const int last = parallelism + 2;
                var mapped = new AtomicCounter(0);
                var dropped = new AtomicCounter(0);
                var failure = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                var probe = Source.From(Enumerable.Range(1, last))
                    .SelectAsync(this, parallelism, n =>
                    {
                        mapped.IncrementAndGet();
                        return n is 1 or last ? Task.FromResult(n) : failure.Task;
                    })
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(_ =>
                    {
                        dropped.IncrementAndGet();
                        return directive;
                    }))
                    .RunWith(this.SinkProbe<int>(), Materializer);

                await probe.RequestAsync(1);
                await probe.ExpectNextAsync(1);
                await AwaitConditionAsync(() => Task.FromResult(mapped.Current >= last - 1), 3.Seconds());
                failure.SetException(new TestException("failed"));
                await AwaitConditionAsync(() => Task.FromResult(dropped.Current == parallelism), 3.Seconds());
                await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(200));
                mapped.Current.Should().Be(last - 1);

                await probe.RequestAsync(1);
                await probe.ExpectNextAsync(last);
                await probe.ExpectCompleteAsync();
            }, Materializer);
        }
#nullable restore

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_Flow_with_SelectAsync_must_fail_when_the_decider_throws(bool alreadyCompleted)
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var calls = new AtomicCounter(0);
                var probe = Source.From(Enumerable.Range(1, 3))
                    .SelectAsync(this, 1, _ => Failed<int>(alreadyCompleted))
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(_ =>
                        calls.IncrementAndGet() == 1 ? throw new TestException("decider") : Directive.Resume))
                    .RunWith(this.SinkProbe<int>(), Materializer);

                await probe.RequestAsync(1);
                (await probe.ExpectErrorAsync()).Message.Should().Be("decider");
                calls.Current.Should().Be(1);
            }, Materializer);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_Flow_with_SelectAsync_must_call_the_decider_once_per_failure(bool alreadyCompleted)
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var calls = new AtomicCounter(0);
                var result = await Source.From(Enumerable.Range(1, 5))
                    .SelectAsync(this, 2, n => n switch
                    {
                        2 => Failed<string>(alreadyCompleted),
                        4 => Task.FromResult<string>(null),
                        _ => Task.FromResult(n.ToString())
                    })
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(_ =>
                    {
                        calls.IncrementAndGet();
                        return Directive.Resume;
                    }))
                    .RunWith(Sink.Seq<string>(), Materializer)
                    .WaitAsync(3.Seconds());

                result.Should().Equal("1", "3", "5");
                calls.Current.Should().Be(2);
            }, Materializer);
        }

        /// <summary>
        /// A cancelled task, either right away or after the stage has started waiting for it.
        /// </summary>
        private static async Task<int> Cancelled(bool alreadyCompleted)
        {
            if (!alreadyCompleted)
                await Task.Delay(20);
            throw new OperationCanceledException("cancelled");
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_Flow_with_SelectAsync_must_fail_when_a_task_is_cancelled(bool alreadyCompleted)
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var probe = Source.From(Enumerable.Range(1, 3))
                    .SelectAsync(this, 1, n => n == 2 ? Cancelled(alreadyCompleted) : Task.FromResult(n))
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
        public async Task A_Flow_with_SelectAsync_must_drop_a_cancelled_task_when_the_decider_continues(bool alreadyCompleted, Directive directive)
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var causes = new List<Exception>();
                var result = await Source.From(Enumerable.Range(1, 5))
                    .SelectAsync(this, 4, n => n == 3 ? Cancelled(alreadyCompleted) : Task.FromResult(n))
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
    }

    internal static class FlowSelectAsyncSpecExtensions
    {
        /// <summary>
        /// Applies the operator that <paramref name="spec"/> tests.
        /// </summary>
        public static Source<TOut, TMat> SelectAsync<TIn, TOut, TMat>(this Source<TIn, TMat> source, FlowSelectAsyncSpec spec, int parallelism, Func<TIn, Task<TOut>> asyncMapper)
            => spec.ApplySelectAsync(source, parallelism, asyncMapper);
    }
}
