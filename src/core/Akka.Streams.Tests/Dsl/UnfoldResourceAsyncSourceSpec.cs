//-----------------------------------------------------------------------
// <copyright file="UnfoldResourceAsyncSourceSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Pattern;
using Akka.Streams.Dsl;
using Akka.Streams.Implementation;
using Akka.Streams.Supervision;
using Akka.Streams.TestKit;
using Akka.TestKit;
using Akka.TestKit.Extensions;
using Akka.Util;
using Akka.Util.Internal;
using FluentAssertions.Extensions;
using FluentAssertions;
using Xunit;
using Directive = Akka.Streams.Supervision.Directive;

namespace Akka.Streams.Tests.Dsl
{
    public class UnfoldResourceAsyncSourceSpec : AkkaSpec
    {
        private class ResourceDummy<T>
        {
            private readonly IEnumerator<T> _iterator;
            private readonly Task<Done> _createFuture;
            private readonly Task<Done> _firstReadFuture;
            private readonly Task<Done> _closeFuture;

            private readonly TaskCompletionSource<Done> _createdPromise = new();
            private readonly TaskCompletionSource<Done> _closedPromise = new();
            private readonly TaskCompletionSource<Done> _firstReadPromise = new();

            // these can be used to observe when the resource calls has happened
            public Task<Done> Created => _createdPromise.Task;
            public Task<Done> FirstElementRead => _firstReadPromise.Task;
            public Task<Done> Closed => _closedPromise.Task;

            public ResourceDummy(IEnumerable<T> values, Task<Done> createFuture = default, Task<Done> firstReadFuture = default, Task<Done> closeFuture = default)
            {
                _iterator = values.GetEnumerator();
                _createFuture = createFuture ?? Task.FromResult(Done.Instance);
                _firstReadFuture = firstReadFuture ?? Task.FromResult(Done.Instance);
                _closeFuture = closeFuture ?? Task.FromResult(Done.Instance);
            }

            public Task<ResourceDummy<T>> Create()
            {
                _createdPromise.TrySetResult(Done.Instance);
                return _createFuture.ContinueWith(_ => this);
            }

            public Task<Option<T>> Read()
            {
                if (!_firstReadPromise.Task.IsCompleted)
                    _firstReadPromise.TrySetResult(Done.Instance);

                return _firstReadFuture.ContinueWith(_ => _iterator.MoveNext() ? _iterator.Current : Option<T>.None);
            }

            public Task<Done> Close()
            {
                _closedPromise.TrySetResult(Done.Instance);
                return _closeFuture;
            }
        }

        public UnfoldResourceAsyncSourceSpec(ITestOutputHelper helper)
            : base(Utils.UnboundedMailboxConfig, helper)
        {
            Sys.Settings.InjectTopLevelFallback(ActorMaterializer.DefaultConfig());
            var settings = ActorMaterializerSettings.Create(Sys).WithDispatcher("akka.actor.default-dispatcher");
            Materializer = Sys.Materializer(settings);
        }

        public ActorMaterializer Materializer { get; }

        /// <summary>
        /// Creates the source under test. <see cref="UnfoldResourceValueTaskAsyncSourceSpec"/> runs the same tests with its own.
        /// </summary>
        protected virtual Source<T, NotUsed> UnfoldResourceAsync<T, TSource>(Func<Task<TSource>> create, Func<TSource, Task<Option<T>>> read, Func<TSource, Task<Done>> close)
            => Source.UnfoldResourceAsync(create, read, close);

        protected virtual string ActorName => "unfoldResourceSourceAsync";

        protected virtual string DefaultDispatcher => ActorAttributes.IODispatcher.Name;

        [Fact]
        public async Task A_UnfoldResourceAsyncSource_must_unfold_data_from_a_resource()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var createPromise = new TaskCompletionSource<Done>();
                var closePromise = new TaskCompletionSource<Done>();

                var values = Enumerable.Range(0, 1000).ToList();
                var resource = new ResourceDummy<int>(values, createPromise.Task, closeFuture: closePromise.Task);

                var probe = this.CreateSubscriberProbe<int>();
                UnfoldResourceAsync(
                        () => resource.Create(),
                        r => r.Read(),
                        close: r => r.Close())
                    .RunWith(Sink.FromSubscriber(probe), Materializer);

                await probe.RequestAsync(1);
                await resource.Created.WaitAsync(3.Seconds());
                await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(200));
                createPromise.SetResult(Done.Instance);

                foreach (var i in values)
                {
                    await resource.FirstElementRead.WaitAsync(3.Seconds());
                    (await probe.ExpectNextAsync()).ShouldBe(i);
                    await probe.RequestAsync(1);
                }

                await resource.Closed.WaitAsync(3.Seconds());
                closePromise.SetResult(Done.Instance);

                await probe.ExpectCompleteAsync();
            }, Materializer);
        }

        [Fact]
        public async Task A_UnfoldResourceAsyncSource_must_close_resource_successfully_right_after_open()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var probe = this.CreateSubscriberProbe<int>();
                var firtRead = new TaskCompletionSource<Done>();
                var resource = new ResourceDummy<int>(new[] { 1 }, firstReadFuture: firtRead.Task);

                UnfoldResourceAsync(
                        create: () => resource.Create(),
                        read: reader => reader.Read(),
                        close: reader => reader.Close())
                    .RunWith(Sink.FromSubscriber(probe), Materializer);

                await probe.RequestAsync(1L);
                await resource.FirstElementRead.WaitAsync(3.Seconds());
                // we cancel before we complete first read (racy)
                await probe.CancelAsync();
                await Task.Delay(100);
                firtRead.SetResult(Done.Instance);

                await resource.Closed.WaitAsync(3.Seconds());
            }, Materializer);
        }

        [Fact]
        public async Task A_UnfoldResourceAsyncSource_must_fail_when_create_throws_exception()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var probe = this.CreateSubscriberProbe<Task>();
                var testException = new TestException("create failed");

                UnfoldResourceAsync<Task, Task>(
                        create: () => throw testException,
                        read: _ => default,
                        close: _ => default)
                    .RunWith(Sink.FromSubscriber(probe), Materializer);

                await probe.EnsureSubscriptionAsync();
                (await probe.ExpectErrorAsync()).ShouldBe(testException);
            }, Materializer);
        }

        [Fact]
        public async Task A_UnfoldResourceAsyncSource_must_fail_when_create_returns_failed_future()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var probe = this.CreateSubscriberProbe<Task>();
                var testException = new TestException("create failed");

                UnfoldResourceAsync<Task, Task>(
                        create: () => Task.FromException<Task>(testException),
                        read: _ => default,
                        close: _ => default)
                    .RunWith(Sink.FromSubscriber(probe), Materializer);

                await probe.EnsureSubscriptionAsync();
                (await probe.ExpectErrorAsync()).ShouldBe(testException);
            }, Materializer);
        }

        [Fact]
        public async Task A_UnfoldResourceAsyncSource_must_fail_when_close_throws_exception()
        {
            var closeCalls = 0;
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var probe = this.CreateSubscriberProbe<Task>();
                var testException = new TestException("close-error");

                UnfoldResourceAsync(
                        () => Task.FromResult(Task.CompletedTask),
                        _ => Task.FromResult(Option<Task>.None),
                        _ =>
                        {
                            Interlocked.Increment(ref closeCalls);
                            throw testException;
                        })
                    .RunWith(Sink.FromSubscriber(probe), Materializer);

                await probe.EnsureSubscriptionAsync();
                await probe.RequestAsync(1L);
                (await probe.ExpectErrorAsync()).Should().BeSameAs(testException);
            }, Materializer);

            // the stage has stopped by now, so this includes a second call from PostStop
            closeCalls.Should().Be(1);
        }

        [Fact]
        public async Task A_UnfoldResourceAsyncSource_must_fail_when_close_returns_failed_future()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var probe = this.CreateSubscriberProbe<Task>();
                var testException = new TestException("create failed");

                UnfoldResourceAsync(
                        () => Task.FromResult(Task.CompletedTask),
                        _ => Task.FromResult(Option<Task>.None),
                        _ => Task.FromException<Done>(testException))
                    .RunWith(Sink.FromSubscriber(probe), Materializer);

                await probe.EnsureSubscriptionAsync();
                await probe.RequestAsync(1L);
                await probe.ExpectErrorAsync();
            }, Materializer);
        }

        [Fact]
        public async Task A_UnfoldResourceAsyncSource_must_continue_when_strategy_is_resume_and_read_throws()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var result = UnfoldResourceAsync(
                        () => Task.FromResult(new object[] { 1, 2, new TestException("read-error"), 3 }.GetEnumerator()),
                        iterator =>
                        {
                            if (iterator.MoveNext())
                            {
                                var next = iterator.Current;
                                switch (next)
                                {
                                    case int n:
                                        return Task.FromResult(Option<int>.Create(n));
                                    case TestException e:
                                        throw e;
                                    default:
                                        throw new Exception($"Unexpected: {next}");
                                }
                            }

                            return Task.FromResult(Option<int>.None);
                        },
                        _ => Task.FromResult(Done.Instance))
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.ResumingDecider))
                    .RunWith(Sink.Seq<int>(), Materializer);

                var r = await result.WaitAsync(3.Seconds());
                r.ShouldBe(new[] { 1, 2, 3 });
            }, Materializer);
        }

        [Fact]
        public async Task A_UnfoldResourceAsyncSource_must_continue_when_strategy_is_resume_and_read_returns_failed_future()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var result = UnfoldResourceAsync(
                        () => Task.FromResult(new object[] { 1, 2, new TestException("read-error"), 3 }.GetEnumerator()),
                        iterator =>
                        {
                            if (iterator.MoveNext())
                            {
                                var next = iterator.Current;
                                switch (next)
                                {
                                    case int n:
                                        return Task.FromResult(Option<int>.Create(n));
                                    case TestException e:
                                        return Task.FromException<Option<int>>(e);
                                    default:
                                        throw new Exception($"Unexpected: {next}");
                                }
                            }

                            return Task.FromResult(Option<int>.None);
                        },
                        _ => Task.FromResult(Done.Instance))
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.ResumingDecider))
                    .RunWith(Sink.Seq<int>(), Materializer);

                var r = await result.WaitAsync(3.Seconds());
                r.ShouldBe(new[] { 1, 2, 3 });
            }, Materializer);
        }

        [Fact]
        public async Task A_UnfoldResourceAsyncSource_must_close_and_open_stream_again_when_strategy_is_restart_and_read_throws()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var failed = false;
                var startCount = new AtomicCounter(0);

                var result = UnfoldResourceAsync(
                        () =>
                        {
                            startCount.IncrementAndGet();
                            return Task.FromResult(new[] { 1, 2, 3 }.GetEnumerator());
                        },
                        reader =>
                        {
                            if (!failed)
                            {
                                failed = true;
                                throw new TestException("read-error");
                            }

                            return reader.MoveNext() && reader.Current != null
                                ? Task.FromResult(Option<int>.Create((int)reader.Current))
                                : Task.FromResult(Option<int>.None);
                        },
                        _ => Task.FromResult(Done.Instance))
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.RestartingDecider))
                    .RunWith(Sink.Seq<int>(), Materializer);

                var r = await result.WaitAsync(3.Seconds());
                r.ShouldBe(new[] { 1, 2, 3 });
                startCount.Current.ShouldBe(2);
            }, Materializer);
        }

        [Fact]
        public async Task A_UnfoldResourceAsyncSource_must_close_and_open_stream_again_when_strategy_is_restart_and_read_returns_failed_future()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var failed = false;
                var startCount = new AtomicCounter(0);

                var result = UnfoldResourceAsync(
                        () =>
                        {
                            startCount.IncrementAndGet();
                            return Task.FromResult(new[] { 1, 2, 3 }.GetEnumerator());
                        },
                        reader =>
                        {
                            if (!failed)
                            {
                                failed = true;
                                return Task.FromException<Option<int>>(new TestException("read-error"));
                            }

                            return reader.MoveNext() && reader.Current != null
                                ? Task.FromResult(Option<int>.Create((int)reader.Current))
                                : Task.FromResult(Option<int>.None);
                        },
                        _ => Task.FromResult(Done.Instance))
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.RestartingDecider))
                    .RunWith(Sink.Seq<int>(), Materializer);

                var r = await result.WaitAsync(3.Seconds());
                r.ShouldBe(new[] { 1, 2, 3 });
                startCount.Current.ShouldBe(2);
            }, Materializer);
        }

        [Fact]
        public async Task A_UnfoldResourceAsyncSource_must_fail_when_restarting_and_close_throws()
        {
            var closeCalls = 0;
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var probe = this.CreateSubscriberProbe<int>();
                var testException = new TestException("close-error");
                UnfoldResourceAsync<int, IEnumerator>(
                        () => Task.FromResult(new[] { 1, 2, 3 }.GetEnumerator()),
                        _ => throw new TestException("read-error"),
                        _ =>
                        {
                            Interlocked.Increment(ref closeCalls);
                            throw testException;
                        })
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.RestartingDecider))
                    .RunWith(Sink.FromSubscriber(probe), Materializer);

                await probe.RequestAsync(1L);
                (await probe.ExpectErrorAsync()).Should().BeSameAs(testException);
            }, Materializer);

            // the stage has stopped by now, so this includes a second call from PostStop
            closeCalls.Should().Be(1);
        }

        [Fact]
        public async Task A_UnfoldResourceAsyncSource_must_fail_when_restarting_and_close_returns_failed_future()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var probe = this.CreateSubscriberProbe<int>();
                UnfoldResourceAsync<int, IEnumerator>(
                        () => Task.FromResult(new[] { 1, 2, 3 }.GetEnumerator()),
                        _ => throw new TestException("read-error"),
                        _ => Task.FromException<Done>(new TestException("close-error")))
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.RestartingDecider))
                    .RunWith(Sink.FromSubscriber(probe), Materializer);

                await probe.RequestAsync(1L);
                (await probe.ExpectErrorAsync()).Message.ShouldBe("close-error");
            }, Materializer);
        }

        [Fact]
        public async Task A_UnfoldResourceAsyncSource_must_fail_when_restarting_and_start_throws()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var probe = this.CreateSubscriberProbe<int>();
                var startCounter = new AtomicCounter(0);

                UnfoldResourceAsync<int, IEnumerator>(
                        () =>
                        {
                            return startCounter.IncrementAndGet() < 2 ?
                                Task.FromResult(new[] { 1, 2, 3 }.GetEnumerator()) :
                                throw new TestException("start-error");
                        },
                        _ => throw new TestException("read-error"),
                        _ => Task.FromResult(Done.Instance))
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.RestartingDecider))
                    .RunWith(Sink.FromSubscriber(probe), Materializer);

                await probe.RequestAsync(1L);
                (await probe.ExpectErrorAsync()).Message.ShouldBe("start-error");
            }, Materializer);
        }

        [Fact]
        public async Task A_UnfoldResourceAsyncSource_must_fail_when_restarting_and_start_returns_failed_future()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var probe = this.CreateSubscriberProbe<int>();
                var startCounter = new AtomicCounter(0);

                UnfoldResourceAsync<int, IEnumerator>(
                        () =>
                        {
                            return startCounter.IncrementAndGet() < 2 ?
                                Task.FromResult(new[] { 1, 2, 3 }.GetEnumerator()) :
                                Task.FromException<IEnumerator>(new TestException("start-error"));
                        },
                        _ => throw new TestException("read-error"),
                        _ => Task.FromResult(Done.Instance))
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.RestartingDecider))
                    .RunWith(Sink.FromSubscriber(probe), Materializer);

                await probe.RequestAsync(1L);
                (await probe.ExpectErrorAsync()).Message.ShouldBe("start-error");
            }, Materializer);
        }

        [Fact]
        public async Task A_UnfoldResourceAsyncSource_must_use_its_own_default_dispatcher()
        {
            // use a separate materializer to ensure we know what child is our stream
            var materializer = Sys.Materializer();
            
            await this.AssertAllStagesStoppedAsync(() => {
                var tcs = new TaskCompletionSource<Task>();
                try
                {
                    var t = UnfoldResourceAsync<string, Task>(
                            () => tcs.Task, // never complete
                            _ => default,
                            _ => default)
                        .RunWith(Sink.Ignore<string>(), materializer);

                    ((ActorMaterializerImpl)materializer).Supervisor.Tell(StreamSupervisor.GetChildren.Instance,
                        TestActor);
                    var @ref = ExpectMsg<StreamSupervisor.Children>().Refs
                        .Single(c => c.Path.ToString().EndsWith(ActorName));
                    Utils.AssertDispatcher(@ref, DefaultDispatcher);
                }
                finally
                {
                    tcs.TrySetResult(Task.CompletedTask);
                }

                return Task.CompletedTask;
            }, materializer);
        }

        // Could not use AssertAllStagesStoppedAsync because materializer is shut down inside the test.
        [Fact]
        public async Task A_UnfoldResourceAsyncSource_must_close_resource_when_stream_is_abruptly_terminated()
        {
            var closePromise = new TaskCompletionSource<string>();
            var materializer = ActorMaterializer.Create(Sys);
            var p = UnfoldResourceAsync(
                    () => Task.FromResult(closePromise),
                    // a slow trickle of elements that never ends
                    _ => FutureTimeoutSupport.After(TimeSpan.FromMilliseconds(100), Sys.Scheduler, () => Task.FromResult(Option<string>.Create("element"))),
                    tcs =>
                    {
                        tcs.SetResult("Closed");
                        return Task.FromResult(Done.Instance);
                    })
                .RunWith(Sink.AsPublisher<string>(false), materializer);

            var c = this.CreateManualSubscriberProbe<string>();
            p.Subscribe(c);
            await c.ExpectSubscriptionAsync();
            
            materializer.Shutdown();
            materializer.IsShutdown.Should().BeTrue();
            
            var r = await closePromise.Task.WaitAsync(3.Seconds());
            r.Should().Be("Closed");
        }

        [Fact]
        public async Task A_UnfoldResourceAsyncSource_must_close_resource_when_stream_is_quickly_cancelled()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var closePromise = new TaskCompletionSource<string>();
                var probe = UnfoldResourceAsync(
                        () => Task.FromResult(closePromise),
                        _ => Task.FromResult(Option<string>.Create("whatever")),
                        tcs =>
                        {
                            tcs.SetResult("Closed");
                            return Task.FromResult(Done.Instance);
                        })
                    .RunWith(this.SinkProbe<string>(), Materializer);

                await probe.CancelAsync();
                
                var r = await closePromise.Task.WaitAsync(3.Seconds());
                r.Should().Be("Closed");
            }, Materializer);
        }

        [Fact]
        public async Task A_UnfoldResourceAsyncSource_must_close_resource_when_stream_is_quickly_cancelled_reproducer_2()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var closePromise = new TaskCompletionSource<string>();
                UnfoldResourceAsync(
                        () => Task.FromResult(new[] { "a", "b", "c" }.GetEnumerator()),
                        m => Task.FromResult(m.MoveNext() && m.Current != null ? (string)m.Current : Option<string>.None),
                        _ =>
                        {
                            closePromise.SetResult("Closed");
                            return Task.FromResult(Done.Instance);
                        })
                    .Select(m =>
                    {
                        Output.WriteLine($"Elem=> {m}");
                        return m;
                    })
                    .RunWith(Sink.Cancelled<string>(), Materializer);

                var r = await closePromise.Task.WaitAsync(3.Seconds());
                r.Should().Be("Closed");
            }, Materializer);
        }

        [Fact]
        public async Task A_UnfoldResourceAsyncSource_close_the_resource_when_reading_an_element_returns_a_failed_future()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var closePromise = new TaskCompletionSource<string>();
                var probe = this.CreateSubscriberProbe<Task>();

                UnfoldResourceAsync(
                        () => Task.FromResult(closePromise),
                        _ => Task.FromException<Option<Task>>(new TestException("read failed")),
                        tcs =>
                        {
                            tcs.TrySetResult("Closed");
                            return Task.FromResult(Done.Instance);
                        })
                    .RunWith(Sink.FromSubscriber(probe), Materializer);

                await probe.EnsureSubscriptionAsync();
                await probe.RequestAsync(1L);
                await probe.ExpectErrorAsync();

                var r = await closePromise.Task.WaitAsync(3.Seconds());
                r.Should().Be("Closed");
            }, Materializer);
        }

        [Fact]
        public async Task A_UnfoldResourceAsyncSource_close_the_resource_when_reading_an_element_throws()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var closePromise = new TaskCompletionSource<string>();
                var probe = this.CreateSubscriberProbe<Task>();

                Task<Option<Task>> Fail(TaskCompletionSource<string> _) => throw new TestException("read failed");

                UnfoldResourceAsync(
                        () => Task.FromResult(closePromise),
                        Fail,
                        tcs =>
                        {
                            tcs.SetResult("Closed");
                            return Task.FromResult(Done.Instance);
                        })
                    .RunWith(Sink.FromSubscriber(probe), Materializer);

                await probe.EnsureSubscriptionAsync();
                await probe.RequestAsync(1L);
                await probe.ExpectErrorAsync();

                var r = await closePromise.Task.WaitAsync(3.Seconds());
                r.Should().Be("Closed");
            }, Materializer);
        }

        private static Task<Option<int>> ReadNext(IEnumerator<int> iterator)
            => Task.FromResult(iterator.MoveNext() ? iterator.Current : Option<int>.None);

        /// <summary>
        /// A cancelled task, either right away or after the stage has started waiting for it.
        /// </summary>
        private static async Task<T> Cancelled<T>(bool alreadyCompleted)
        {
            if (!alreadyCompleted)
                await Task.Delay(20);

            throw new OperationCanceledException("cancelled");
        }

        [Fact]
        public async Task A_UnfoldResourceAsyncSource_must_not_recurse_when_strategy_is_resume_and_read_keeps_throwing()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                const int failures = 20_000;
                var reads = 0;
                var stackRanLow = false;
                var result = await UnfoldResourceAsync(
                        () => Task.FromResult(Enumerable.Range(1, 3).GetEnumerator()),
                        iterator =>
                        {
                            // stop throwing before a stack overflow takes down the test process
                            stackRanLow |= !RuntimeHelpers.TryEnsureSufficientExecutionStack();
                            return ++reads <= failures && !stackRanLow ? throw new TestException("read-error") : ReadNext(iterator);
                        },
                        _ => Task.FromResult(Done.Instance))
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.ResumingDecider))
                    .RunWith(Sink.Seq<int>(), Materializer)
                    .WaitAsync(10.Seconds());

                result.Should().Equal(1, 2, 3);
                stackRanLow.Should().BeFalse("retrying a read that throws must not use up the stack");
            }, Materializer);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_UnfoldResourceAsyncSource_must_fail_when_create_is_cancelled(bool alreadyCompleted)
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var probe = UnfoldResourceAsync(
                        () => Cancelled<IEnumerator<int>>(alreadyCompleted),
                        ReadNext,
                        _ => Task.FromResult(Done.Instance))
                    .RunWith(this.SinkProbe<int>(), Materializer);

                await probe.RequestAsync(1);
                (await probe.ExpectErrorAsync()).Should().BeAssignableTo<OperationCanceledException>()
                    .Which.Message.Should().Be("cancelled");
            }, Materializer);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_UnfoldResourceAsyncSource_must_fail_and_close_the_resource_when_read_is_cancelled(bool alreadyCompleted)
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var closed = new TaskCompletionSource<Done>(TaskCreationOptions.RunContinuationsAsynchronously);
                var probe = UnfoldResourceAsync(
                        () => Task.FromResult(Enumerable.Range(1, 3).GetEnumerator()),
                        _ => Cancelled<Option<int>>(alreadyCompleted),
                        _ =>
                        {
                            closed.TrySetResult(Done.Instance);
                            return Task.FromResult(Done.Instance);
                        })
                    .RunWith(this.SinkProbe<int>(), Materializer);

                await probe.RequestAsync(1);
                (await probe.ExpectErrorAsync()).Should().BeAssignableTo<OperationCanceledException>();
                await closed.Task.WaitAsync(3.Seconds());
            }, Materializer);
        }

        [Theory]
        [InlineData(true, Directive.Resume)]
        [InlineData(false, Directive.Resume)]
        [InlineData(true, Directive.Restart)]
        [InlineData(false, Directive.Restart)]
        public async Task A_UnfoldResourceAsyncSource_must_apply_the_supervision_strategy_when_read_is_cancelled(bool alreadyCompleted, Directive directive)
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var reads = 0;
                var result = await UnfoldResourceAsync(
                        () => Task.FromResult(Enumerable.Range(1, 3).GetEnumerator()),
                        iterator => ++reads == 2 ? Cancelled<Option<int>>(alreadyCompleted) : ReadNext(iterator),
                        _ => Task.FromResult(Done.Instance))
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(_ => directive))
                    .RunWith(Sink.Seq<int>(), Materializer)
                    .WaitAsync(3.Seconds());

                if (directive == Directive.Resume)
                    result.Should().Equal(1, 2, 3);
                else
                    result.Should().Equal(1, 1, 2, 3);
            }, Materializer);
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        [InlineData(false, true)]
        public async Task A_UnfoldResourceAsyncSource_must_fail_when_close_is_cancelled(bool alreadyCompleted, bool restarting)
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var probe = UnfoldResourceAsync(
                        () => Task.FromResult(Enumerable.Empty<int>().GetEnumerator()),
                        iterator => restarting ? throw new TestException("read-error") : ReadNext(iterator),
                        _ => Cancelled<Done>(alreadyCompleted))
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.RestartingDecider))
                    .RunWith(this.SinkProbe<int>(), Materializer);

                await probe.RequestAsync(1);
                (await probe.ExpectErrorAsync()).Should().BeAssignableTo<OperationCanceledException>();
            }, Materializer);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_UnfoldResourceAsyncSource_must_log_a_failed_close_when_the_stream_is_cancelled(bool alreadyCompleted)
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var close = new TaskCompletionSource<Done>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (alreadyCompleted)
                    close.SetException(new TestException("close-error"));

                var (done, probe) = UnfoldResourceAsync(
                        // more elements than the buffer behind the source holds, so that it is still open when cancelled
                        () => Task.FromResult(Enumerable.Range(1, 10_000).GetEnumerator()),
                        ReadNext,
                        _ => close.Task)
                    .WatchTermination(Keep.Right)
                    .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                    .Run(Materializer);

                await probe.RequestAsync(1);
                await probe.ExpectNextAsync(1);

                await EventFilter.Exception<TestException>("close-error").ExpectOneAsync(async () =>
                {
                    await probe.CancelAsync();
                    await done.WaitAsync(3.Seconds()); // stopping does not wait for the close task
                    close.TrySetException(new TestException("close-error"));
                });
            }, Materializer);
        }

        // ValueTask is a struct, so this only concerns the Task version, which UnfoldResourceValueTaskAsyncSourceSpec does not replace
        [Fact]
        public async Task A_UnfoldResourceAsyncSource_must_pass_a_NullReferenceException_to_the_decider_when_read_returns_no_task()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var reads = 0;
                var probe = Source.UnfoldResourceAsync<int, string>(
                        () => Task.FromResult("resource"),
                        _ => ++reads switch
                        {
                            2 => null,
                            4 => Task.FromResult(Option<int>.None),
                            _ => Task.FromResult<Option<int>>(reads)
                        },
                        _ => Task.FromResult(Done.Instance))
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(
                        cause => cause is NullReferenceException ? Directive.Resume : Directive.Stop))
                    .RunWith(this.SinkProbe<int>(), Materializer);

                await probe.RequestAsync(3);
                await probe.ExpectNextAsync(1);
                await probe.ExpectNextAsync(3);
                await probe.ExpectCompleteAsync();
            }, Materializer);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_UnfoldResourceAsyncSource_must_fail_when_create_returns_null(bool alreadyCompleted)
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                async Task<string> CreateNull()
                {
                    if (!alreadyCompleted)
                        await Task.Delay(20);

                    return null;
                }

                var result = UnfoldResourceAsync(
                        CreateNull,
                        _ => Task.FromResult(Option<int>.None),
                        _ => Task.FromResult(Done.Instance))
                    .RunWith(Sink.Seq<int>(), Materializer);

                (await FluentActions.Awaiting(() => result.WaitAsync(3.Seconds())).Should().ThrowAsync<InvalidOperationException>())
                    .WithMessage("*returned null*");
            }, Materializer);
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task A_UnfoldResourceAsyncSource_must_log_a_failed_close_when_the_stream_is_cancelled_while_closing(bool restarting, bool closeIsCancelled)
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var closeCalled = new TaskCompletionSource<Done>(TaskCreationOptions.RunContinuationsAsynchronously);
                var close = new TaskCompletionSource<Done>(TaskCreationOptions.RunContinuationsAsynchronously);
                var (done, probe) = UnfoldResourceAsync(
                        () => Task.FromResult(Enumerable.Empty<int>().GetEnumerator()),
                        iterator => restarting ? throw new TestException("read-error") : ReadNext(iterator),
                        _ =>
                        {
                            closeCalled.TrySetResult(Done.Instance);
                            return close.Task;
                        })
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.RestartingDecider))
                    .WatchTermination(Keep.Right)
                    .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                    .Run(Materializer);

                await probe.RequestAsync(1);
                await closeCalled.Task.WaitAsync(3.Seconds());
                await probe.CancelAsync();
                await done.WaitAsync(3.Seconds());

                await EventFilter.Error(contains: "Failed to close the resource").ExpectOneAsync(() =>
                {
                    if (closeIsCancelled)
                        close.SetCanceled();
                    else
                        close.SetException(new TestException("close-error"));
                    return Task.CompletedTask;
                });
            }, Materializer);
        }

        public enum CloseFailure
        {
            Throws,
            Faults,
            IsCancelled
        }

        [Theory]
        [InlineData(CloseFailure.Throws)]
        [InlineData(CloseFailure.Faults)]
        [InlineData(CloseFailure.IsCancelled)]
        public async Task A_UnfoldResourceAsyncSource_must_log_a_failed_close_when_the_resource_is_created_after_the_stream_is_cancelled(CloseFailure failure)
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var create = new TaskCompletionSource<IEnumerator<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
                var (done, probe) = UnfoldResourceAsync(
                        () => create.Task,
                        ReadNext,
                        _ => failure switch
                        {
                            CloseFailure.Throws => throw new TestException("close-error"),
                            CloseFailure.Faults => Task.FromException<Done>(new TestException("close-error")),
                            _ => Cancelled<Done>(true)
                        })
                    .WatchTermination(Keep.Right)
                    .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                    .Run(Materializer);

                await EventFilter.Error(contains: "Failed to close the resource").ExpectOneAsync(async () =>
                {
                    await probe.RequestAsync(1);
                    await probe.CancelAsync();
                    await done.WaitAsync(3.Seconds());
                    // enough elements that the source cannot reach the end and close normally before the cancellation reaches it
                    create.SetResult(Enumerable.Range(1, 10_000).GetEnumerator());
                });
            }, Materializer);
        }

        [Fact]
        public async Task A_UnfoldResourceAsyncSource_must_not_apply_the_supervision_strategy_when_close_throws()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var probe = UnfoldResourceAsync(
                        () => Task.FromResult(Enumerable.Empty<int>().GetEnumerator()),
                        ReadNext,
                        _ => throw new TestException("close-error"))
                    .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.ResumingDecider))
                    .RunWith(this.SinkProbe<int>(), Materializer);

                await probe.RequestAsync(1);
                (await probe.ExpectErrorAsync()).Message.Should().Be("close-error");
            }, Materializer);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_UnfoldResourceAsyncSource_must_not_leave_an_unobserved_exception_when_a_callback_throws(bool whenRestarting)
        {
            var testException = new TestException("thrown");
            var unobserved = new AtomicBoolean();

            void OnUnobserved(object sender, UnobservedTaskExceptionEventArgs args)
            {
                // other tests run at the same time, so only look at the exception of this one
                if (args.Exception.Flatten().InnerExceptions.Contains(testException))
                    unobserved.GetAndSet(true);
            }

            TaskScheduler.UnobservedTaskException += OnUnobserved;
            try
            {
                await this.AssertAllStagesStoppedAsync(async () =>
                {
                    var created = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var creates = 0;
                    var probe = UnfoldResourceAsync<int, string>(
                            // the second call, made once the resource is closed for a restart, throws
                            () => Interlocked.Increment(ref creates) == 1 ? created.Task : throw testException,
                            _ => whenRestarting
                                ? Task.FromException<Option<int>>(new TestException("read failed"))
                                : Task.FromResult(Option<int>.None),
                            _ => whenRestarting ? Task.FromResult(Done.Instance) : throw testException)
                        .WithAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.RestartingDecider))
                        .RunWith(this.SinkProbe<int>(), Materializer);

                    // demand first, so that the read runs inside the callback that delivers the resource
                    await probe.RequestAsync(1);
                    created.SetResult("resource");
                    (await probe.ExpectErrorAsync()).Should().BeSameAs(testException);
                }, Materializer);

                // an unobserved exception is only reported once its task has been finalized
                for (var i = 0; i < 10 && !unobserved.Value; i++)
                {
                    await Task.Delay(20);
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                }

                unobserved.Value.Should().BeFalse();
            }
            finally
            {
                TaskScheduler.UnobservedTaskException -= OnUnobserved;
            }
        }

        [Fact]
        public async Task A_UnfoldResourceAsyncSource_must_close_a_resource_that_is_created_after_the_stream_stopped()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var created = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                var closed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

                var (done, probe) = UnfoldResourceAsync(
                        () => created.Task,
                        _ => Task.FromResult(Option<int>.None),
                        resource =>
                        {
                            closed.TrySetResult(resource);
                            return Task.FromResult(Done.Instance);
                        })
                    .WatchTermination(Keep.Right)
                    .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                    .Run(Materializer);

                await probe.CancelAsync();
                await done.WaitAsync(3.Seconds());
                created.SetResult("late");

                (await closed.Task.WaitAsync(3.Seconds())).Should().Be("late");
            }, Materializer);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_UnfoldResourceAsyncSource_must_report_all_errors_of_a_failed_task(bool alreadyCompleted)
        {
            var errors = new Exception[] { new TestException("first"), new TestException("second") };
            var read = new TaskCompletionSource<Option<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (alreadyCompleted)
                read.SetException(errors);

            var probe = Source.UnfoldResourceAsync(
                    () => Task.FromResult("resource"),
                    _ => read.Task,
                    _ => Task.FromResult(Done.Instance))
                .RunWith(this.SinkProbe<int>(), Materializer);

            await probe.RequestAsync(1);
            read.TrySetException(errors);
            (await probe.ExpectErrorAsync()).Should().BeOfType<AggregateException>()
                .Which.InnerExceptions.Should().Equal(errors);
        }
    }
}
