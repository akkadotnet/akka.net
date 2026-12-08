//-----------------------------------------------------------------------
// <copyright file="CircuitBreakerSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Akka.Pattern;
using Akka.TestKit;
using Akka.Util.Internal;
using FluentAssertions;
using Xunit;

namespace Akka.Tests.Pattern
{
    public class ASynchronousCircuitBreakerThatIsClosed : CircuitBreakerSpecBase
    {
        [Fact(DisplayName = "A synchronous circuit breaker that is closed must allow calls through")]
        public void Must_allow_calls_through()
        {
            var breaker = SyncOneFailureCb();
            breaker.Instance.WithSyncCircuitBreaker(SayHi).ShouldBe("hi");
        }

        [Fact(DisplayName = "A synchronous circuit breaker that is closed must increment failure count on failure")]
        public void Must_increment_failure_count_on_failure()
        {
            var breaker = SyncOneFailureCb();
            breaker.Instance.CurrentFailureCount.ShouldBe(0);
            InterceptException<TestException>(() => breaker.Instance.WithSyncCircuitBreaker(ThrowException));
            Assert.True(CheckLatch(breaker.OpenLatch));
            breaker.Instance.CurrentFailureCount.ShouldBe(1);
        }

        [Fact(DisplayName = "A synchronous circuit breaker that is closed must increment failure count on fail method")]
        public void Must_increment_failure_count_on_fail_method()
        {
            var breaker = LongCallTimeoutCb();
            breaker.Instance.CurrentFailureCount.ShouldBe(0);
            breaker.Instance.Fail();
            Assert.True(CheckLatch(breaker.OpenLatch));
            breaker.Instance.CurrentFailureCount.ShouldBe(1);
        }

        [Fact(DisplayName = "A synchronous circuit breaker that is closed must invoke onOpen if call fails and breaker transits to open state")]
        public void Must_invoke_onOpen_if_call_fails_and_breaker_transits_to_open_state()
        {
            var breaker = SyncOneFailureCb();
            InterceptException<TestException>(() => breaker.Instance.WithSyncCircuitBreaker(ThrowException));
            Assert.True(CheckLatch(breaker.OpenLatch));
        }

        [Fact(DisplayName = "A synchronous circuit breaker that is closed must reset failure count after success")]
        public void Must_reset_failure_count_after_success()
        {
            var breaker = SyncMultiFailureCb();
            breaker.Instance.CurrentFailureCount.ShouldBe(0);
            InterceptException<TestException>(() => breaker.Instance.WithSyncCircuitBreaker(ThrowException));
            breaker.Instance.CurrentFailureCount.ShouldBe(1);
            breaker.Instance.WithSyncCircuitBreaker(SayHi);
            breaker.Instance.CurrentFailureCount.ShouldBe(0);
        }

        [Fact(DisplayName = "A synchronous circuit breaker that is closed must reset failure count after success method")]
        public void Must_reset_failure_count_after_success_method()
        {
            var breaker = SyncMultiFailureCb();
            breaker.Instance.CurrentFailureCount.ShouldBe(0);
            InterceptException<TestException>(() => breaker.Instance.WithSyncCircuitBreaker(ThrowException));
            breaker.Instance.CurrentFailureCount.ShouldBe(1);
            breaker.Instance.Succeed();
            breaker.Instance.CurrentFailureCount.ShouldBe(0);
        }

        [Fact(DisplayName = "A synchronous circuit breaker that is closed must increment failure count on callTimeout before call finishes")]
        public async Task Must_increment_failure_count_on_callTimeout_before_call_finishes()
        {
            var breaker = ShortCallTimeoutCb();

            // WithSyncCircuitBreaker blocks its calling thread (GetAwaiter().GetResult()) while the body
            // itself needs a second thread-pool thread. Driving it from the thread pool therefore makes this
            // test depend on the pool having threads to spare: under starvation the call may not start for
            // seconds, CurrentFailureCount stays 0, and the test fails. LongRunning gives it a dedicated
            // thread instead, so the call always starts promptly regardless of pool pressure, and the
            // expected timeout failure is captured by the returned Task rather than thrown on a loose thread.
            var started = new TaskCompletionSource<Done>(TaskCreationOptions.RunContinuationsAsynchronously);
            var call = Task.Factory.StartNew(() =>
            {
                started.TrySetResult(Done.Instance);
                breaker.Instance.WithSyncCircuitBreaker(() => Thread.Sleep(Dilated(TimeSpan.FromSeconds(1))));
            }, TaskCreationOptions.LongRunning);
            await started.Task;

            // The 50ms call-timeout fires long before the 1s call returns, recording the failure. Wait for it
            // with the framework's default AwaitAssert budget (event-based retry) rather than inside a
            // hand-padded wall-clock window a loaded OS scheduler can blow past.
            await AwaitAssertAsync(() => breaker.Instance.CurrentFailureCount.ShouldBe(1));

            // Observe the protected call's expected timeout failure (AtomicState.CallThrough awaits the body
            // with .WaitAsync(callTimeout), so it throws once the 50ms budget elapses).
            var callFailure = await Record.ExceptionAsync(() => call);
            callFailure.Should().BeOfType<TimeoutException>();
        }
    }

    public class ASynchronousCircuitBreakerThatIsHalfOpen : CircuitBreakerSpecBase
    {
        [Fact(DisplayName = "A synchronous circuit breaker that is half open must pass through next call and close on success")]
        public void Must_pass_through_call_and_close_on_success()
        {
            var breaker = SyncShortResetTimeoutCb();
            InterceptException<TestException>(() => breaker.Instance.WithSyncCircuitBreaker(ThrowException));
            Assert.True(CheckLatch(breaker.HalfOpenLatch));
            Assert.True("hi" == breaker.Instance.WithSyncCircuitBreaker(SayHi));
            Assert.True(CheckLatch(breaker.ClosedLatch));
        }

        [Fact(DisplayName = "A synchronous circuit breaker that is half open must open on exception in call")]
        public void Must_open_on_exception_in_call()
        {
            var breaker = SyncShortResetTimeoutCb();
            InterceptException<TestException>(() => breaker.Instance.WithSyncCircuitBreaker(ThrowException));
            Assert.True(CheckLatch(breaker.HalfOpenLatch));
            breaker.OpenLatch.Reset();
            InterceptException<TestException>(() => breaker.Instance.WithSyncCircuitBreaker(ThrowException));
            Assert.True(CheckLatch(breaker.OpenLatch));
        }

        [Fact(DisplayName = "A synchronous circuit breaker that is half open on calling fail method")]
        public void Must_open_on_calling_fail_method()
        {
            var breaker = SyncShortResetTimeoutCb();
            InterceptException<TestException>(() => breaker.Instance.WithSyncCircuitBreaker(ThrowException));
            Assert.True(CheckLatch(breaker.HalfOpenLatch));
            breaker.OpenLatch.Reset();
            breaker.Instance.Fail();
            Assert.True(CheckLatch(breaker.OpenLatch));
        }

        [Fact(DisplayName = "A synchronous circuit breaker that is half open on calling success method")]
        public void Must_open_on_calling_success_method()
        {
            var breaker = SyncShortResetTimeoutCb();
            InterceptException<TestException>(() => breaker.Instance.WithSyncCircuitBreaker(ThrowException));
            Assert.True(CheckLatch(breaker.HalfOpenLatch));
            breaker.Instance.Succeed();
            Assert.True(CheckLatch(breaker.ClosedLatch));
        }

        [Fact(DisplayName = "A synchronous circuit breaker that is half open must close on calling success method")]
        public void Must_close_on_calling_success_method()
        {
            var breaker = SyncShortResetTimeoutCb();

            InterceptException<TestException>(() => breaker.Instance.WithSyncCircuitBreaker(ThrowException));
            Assert.True(CheckLatch(breaker.HalfOpenLatch));
            breaker.Instance.Succeed();
            Assert.True(CheckLatch(breaker.ClosedLatch));
        }
    }

    public class ASynchronousCircuitBreakerThatIsOpen : CircuitBreakerSpecBase
    {
        [Fact(DisplayName = "A synchronous circuit breaker that is open must throw exceptions when called before reset timeout")]
        public void Must_throw_exceptions_before_reset_timeout()
        {
            var breaker = SyncLongResetTimeoutCb();

            InterceptException<TestException>(() => breaker.Instance.WithSyncCircuitBreaker(ThrowException));
            Assert.True(CheckLatch(breaker.OpenLatch));

            var e = InterceptException<OpenCircuitException>(() => breaker.Instance.WithSyncCircuitBreaker(ThrowException));
            e.RemainingDuration.ShouldBeGreaterThan(TimeSpan.Zero);
            e.RemainingDuration.ShouldBeLessOrEqualTo(Dilated(SyncOpenResetTimeout));
        }

        [Fact(DisplayName = "A synchronous circuit breaker that is open must transition to half-open on reset timeout")]
        public void Must_transition_to_half_open_on_reset_timeout()
        {
            var breaker = SyncShortResetTimeoutCb();
            InterceptException<TestException>(() => breaker.Instance.WithSyncCircuitBreaker(ThrowException));
            Assert.True(CheckLatch(breaker.HalfOpenLatch));
        }

        [Fact(DisplayName = "A synchronous circuit breaker that is open must still be in open state after calling success method")]
        public void Must_still_be_in_open_state_after_calling_success_method()
        {
            var breaker = SyncLongResetTimeoutCb();
            InterceptException<TestException>(() => breaker.Instance.WithSyncCircuitBreaker(ThrowException));
            Assert.True(CheckLatch(breaker.OpenLatch));
            breaker.Instance.Succeed();
            breaker.Instance.IsOpen.ShouldBeTrue();
        }

        [Fact(DisplayName = "A synchronous circuit breaker that is open must still be in open state after calling fail method")]
        public void Must_still_be_in_open_state_after_calling_fail_method()
        {
            var breaker = SyncLongResetTimeoutCb();
            InterceptException<TestException>(() => breaker.Instance.WithSyncCircuitBreaker(ThrowException));
            Assert.True(CheckLatch(breaker.OpenLatch));
            breaker.Instance.Fail();
            breaker.Instance.IsOpen.ShouldBeTrue();
        }
    }

    public class ACircuitBreakerWithExponentialBackoff : CircuitBreakerSpecBase
    {
        public ACircuitBreakerWithExponentialBackoff(ITestOutputHelper output) : base(output)
        {
        }

        private CircuitBreaker OpenedBreaker(TimeSpan resetTimeout, TimeSpan maxResetTimeout, double factor, double randomFactor)
        {
            var breaker = new CircuitBreaker(Sys.Scheduler, 1, TimeSpan.FromSeconds(1), resetTimeout, maxResetTimeout, factor, randomFactor);
            breaker.Fail(); // Closed -> Open computes the next reset timeout
            breaker.IsOpen.ShouldBeTrue();
            return breaker;
        }

        [Fact(DisplayName = "Should_GrowTheResetTimeoutByTheExactFactor_When_TheFactorIsFractional")]
        public void Should_GrowTheResetTimeoutByTheExactFactor_When_TheFactorIsFractional()
        {
            var breaker = OpenedBreaker(TimeSpan.FromSeconds(10), TimeSpan.FromDays(1), 1.5, 0.0);
            breaker.CurrentResetTimeout.Should().Be(TimeSpan.FromSeconds(15));
        }

        [Fact(DisplayName = "Should_RandomizeTheNextResetTimeout_When_ARandomFactorIsSet")]
        public void Should_RandomizeTheNextResetTimeout_When_ARandomFactorIsSet()
        {
            var timeouts = Enumerable.Range(0, 20)
                .Select(_ => OpenedBreaker(TimeSpan.FromSeconds(10), TimeSpan.FromDays(1), 1.0, 1.0).CurrentResetTimeout)
                .ToList();

            // factor 1.0 and random factor 1.0 => 10s * [1.0, 2.0)
            timeouts.Should().OnlyContain(t => t >= TimeSpan.FromSeconds(10) && t < TimeSpan.FromSeconds(20));
            timeouts.Distinct().Count().Should().BeGreaterThan(1, "the random factor must add jitter");
        }

        [Fact(DisplayName = "Should_KeepTheCurrentResetTimeout_When_TheNextOneWouldReachMaxResetTimeout")]
        public void Should_KeepTheCurrentResetTimeout_When_TheNextOneWouldReachMaxResetTimeout()
        {
            var breaker = OpenedBreaker(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15), 1.5, 0.0);
            breaker.CurrentResetTimeout.Should().Be(TimeSpan.FromSeconds(10));
        }

        [Fact(DisplayName = "Should_KeepTheCurrentResetTimeout_When_TheNextOneWouldOverflow")]
        public void Should_KeepTheCurrentResetTimeout_When_TheNextOneWouldOverflow()
        {
            var breaker = OpenedBreaker(TimeSpan.FromSeconds(10), TimeSpan.MaxValue, 1e300, 0.0);
            breaker.CurrentResetTimeout.Should().Be(TimeSpan.FromSeconds(10));
        }
    }

    public class AnAsynchronousCircuitBreakerThatIsClosed : CircuitBreakerSpecBase
    {
        [Fact(DisplayName = "An asynchronous circuit breaker that is closed must allow calls through")]
        public async Task Must_allow_calls_through()
        {
            var breaker = LongCallTimeoutCb();
            var result = await breaker.Instance.WithCircuitBreaker(ct => Task.Run(SayHi, ct)).WaitAsync(AwaitTimeout);
            Assert.Equal("hi", result);
        }

        [Fact(DisplayName = "An asynchronous circuit breaker that is closed must increment failure count on exception")]
        public async Task Must_increment_failure_count_on_exception()
        {
            var breaker = LongCallTimeoutCb();
            await InterceptException<TestException>(() =>
                breaker.Instance.WithCircuitBreaker(ct => Task.Run(ThrowException, ct)).WaitAsync(AwaitTimeout));
            await CheckLatchAsync(breaker.OpenLatch);
            breaker.Instance.CurrentFailureCount.ShouldBe(1);
        }

        [Fact(DisplayName = "An asynchronous circuit breaker that is closed must increment failure count on async failure")]
        public async Task Must_increment_failure_count_on_async_failure()
        {
            var breaker = LongCallTimeoutCb();
            // Await the failing call rather than firing it and hoping the thread pool schedules it. The
            // breaker cannot record the failure - and so cannot trip any latch - until this call actually
            // runs, so a detached call left every assertion below racing pool scheduling.
            await InterceptException<TestException>(() =>
                breaker.Instance.WithCircuitBreaker(ct => Task.Run(ThrowException, ct)));
            await CheckLatchAsync(breaker.OpenLatch);
            breaker.Instance.CurrentFailureCount.ShouldBe(1);
        }

        [Fact(DisplayName = "An asynchronous circuit breaker that is closed must reset failure count after success")]
        public async Task Must_reset_failure_count_after_success()
        {
            var breaker = MultiFailureCb();
            await WaitForTaskToBeScheduled(breaker.Instance.WithCircuitBreaker(ct => Task.Run(SayHi, ct)));
            await WaitForTaskToBeScheduled(Enumerable.Range(1, 4).Select(_ => breaker.Instance.WithCircuitBreaker(ct => Task.Run(ThrowException, ct))).ToList());
            await AwaitAssertAsync(() => breaker.Instance.CurrentFailureCount.ShouldBe(4), AwaitTimeout);
            await WaitForTaskToBeScheduled(breaker.Instance.WithCircuitBreaker(ct => Task.Run(SayHi, ct)));
            await AwaitAssertAsync(() => breaker.Instance.CurrentFailureCount.ShouldBe(0), AwaitTimeout);
        }

        [Fact(DisplayName = "An asynchronous circuit breaker that is closed must increment failure count on callTimeout")]
        public async Task Must_increment_failure_count_on_callTimeout()
        {
            var breaker = ShortCallTimeoutCb();

            var future = breaker.Instance.WithCircuitBreaker(async ct =>
            {
                await Task.Delay(Dilated(TimeSpan.FromSeconds(1)), ct);
                ThrowException();
            });

            await CheckLatchAsync(breaker.OpenLatch);
            breaker.Instance.CurrentFailureCount.ShouldBe(1);

            // Since the timeout should have happened before the inner code finishes
            // we expect a timeout, not TestException
            await InterceptException<TimeoutException>(() => future.WaitAsync(AwaitTimeout));
        }

        [Fact(DisplayName = "An asynchronous circuit breaker that is closed must invoke onOpen if call fails and breaker transits to open state")]
        public async Task Must_invoke_onOpen_if_call_fails_and_breaker_transits_to_open_state()
        {
            var breaker = ShortCallTimeoutCb();
            await InterceptException<TestException>(() =>
                breaker.Instance.WithCircuitBreaker(ct => Task.Run(ThrowException, ct)));
            await CheckLatchAsync(breaker.OpenLatch);
        }
    }

    public class AnAsynchronousCircuitBreakerThatIsHalfOpen : CircuitBreakerSpecBase
    {
        [Fact(DisplayName = "An asynchronous circuit breaker that is half open must pass through next call and close on success")]
        public async Task Must_pass_through_next_call_and_close_on_success()
        {
            var breaker = ShortResetTimeoutCb();
            await InterceptException<TestException>(() =>
                breaker.Instance.WithCircuitBreaker(ct => Task.Run(ThrowException, ct)));
            await CheckLatchAsync(breaker.HalfOpenLatch);
            var result = await breaker.Instance.WithCircuitBreaker(ct => Task.Run(SayHi, ct)).WaitAsync(AwaitTimeout);
            Assert.Equal("hi", result);
            await CheckLatchAsync(breaker.ClosedLatch);
        }

        [Fact(DisplayName = "An asynchronous circuit breaker that is half open must re-open on exception in call")]
        public async Task Must_reopen_on_exception_in_call()
        {
            var breaker = ShortResetTimeoutCb();
            await InterceptException<TestException>(() =>
                breaker.Instance.WithCircuitBreaker(ct => Task.Run(ThrowException, ct)));
            await CheckLatchAsync(breaker.HalfOpenLatch);
            breaker.OpenLatch.Reset();
            await InterceptException<TestException>(() =>
                breaker.Instance.WithCircuitBreaker(ct => Task.Run(ThrowException, ct)).WaitAsync(AwaitTimeout));
            await CheckLatchAsync(breaker.OpenLatch);
        }

        [Fact(DisplayName = "An asynchronous circuit breaker that is half open must re-open on async failure")]
        public async Task Must_reopen_on_async_failure()
        {
            var breaker = ShortResetTimeoutCb();
            await InterceptException<TestException>(() =>
                breaker.Instance.WithCircuitBreaker(ct => Task.Run(ThrowException, ct)));
            await CheckLatchAsync(breaker.HalfOpenLatch);

            breaker.OpenLatch.Reset();
            await InterceptException<TestException>(() =>
                breaker.Instance.WithCircuitBreaker(ct => Task.Run(ThrowException, ct)));
            await CheckLatchAsync(breaker.OpenLatch);
        }
    }

    public class AnAsynchronousCircuitBreakerThatIsOpen : CircuitBreakerSpecBase
    {
        [Fact(DisplayName = "An asynchronous circuit breaker that is open must throw exceptions when called before reset timeout")]
        public async Task Must_throw_exceptions_when_called_before_reset_timeout()
        {
            var breaker = LongResetTimeoutCb();
            await InterceptException<TestException>(() =>
                breaker.Instance.WithCircuitBreaker(ct => Task.Run(ThrowException, ct)));

            await CheckLatchAsync(breaker.OpenLatch);

            await InterceptException<OpenCircuitException>(
                () => breaker.Instance.WithCircuitBreaker(ct => Task.Run(SayHi, ct)).WaitAsync(AwaitTimeout));
        }

        [Fact(DisplayName = "An asynchronous circuit breaker that is open must transition to half-open on reset timeout")]
        public async Task Must_transition_to_half_open_on_reset_timeout()
        {
            var breaker = ShortResetTimeoutCb();
            await InterceptException<TestException>(() =>
                breaker.Instance.WithCircuitBreaker(ct => Task.Run(ThrowException, ct)));
            await CheckLatchAsync(breaker.HalfOpenLatch);
        }

        [Fact(DisplayName = "An asynchronous circuit breaker that is open must increase the reset timeout after it transits to open again")]
        public async Task Must_increase_reset_timeout_after_it_transits_to_open_again()
        {
            var breaker = NonOneFactorCb();
            await InterceptException<TestException>(() =>
                breaker.Instance.WithCircuitBreaker(ct => Task.Run(ThrowException, ct)));
            await CheckLatchAsync(breaker.OpenLatch);

            var e1 = await InterceptException<OpenCircuitException>(
                () => breaker.Instance.WithCircuitBreaker(ct => Task.Run(ThrowException, ct)));
            var shortRemainingDuration = e1.RemainingDuration;

            await Task.Delay(Dilated(TimeSpan.FromMilliseconds(1000)));
            await CheckLatchAsync(breaker.HalfOpenLatch);

            // transit to open again
            breaker.OpenLatch.Reset();
            await InterceptException<TestException>(() =>
                breaker.Instance.WithCircuitBreaker(ct => Task.Run(ThrowException, ct)));
            await CheckLatchAsync(breaker.OpenLatch);

            var e2 = await InterceptException<OpenCircuitException>(() =>
                breaker.Instance.WithCircuitBreaker(_ => Task.FromResult(SayHi())));
            var longRemainingDuration = e2.RemainingDuration;

            shortRemainingDuration.ShouldBeLessThan(longRemainingDuration);
        }
    }

    public class CircuitBreakerSpecBase : AkkaSpec
    {
        public CircuitBreakerSpecBase()
        {
        }

        public CircuitBreakerSpecBase(ITestOutputHelper output) : base(output)
        {
        }

        /// <summary>
        /// Undilated budget for latch and call waits. <see cref="AwaitTimeout"/> dilates it for the
        /// raw waits that need it; TestKit methods dilate it themselves, so they get this one.
        /// </summary>
        private static readonly TimeSpan LatchTimeout = TimeSpan.FromSeconds(2);

        public TimeSpan AwaitTimeout => Dilated(LatchTimeout);

        public bool CheckLatch(CountdownEvent latch) => latch.Wait(AwaitTimeout);

        /// <summary>
        /// Awaits a breaker-transition latch <b>without blocking the calling thread</b>.
        /// The breaker signals these latches from callbacks dispatched to the thread pool, and the
        /// half-open transition additionally waits on the scheduler's reset timer firing there.
        /// Blocking the test thread inside <see cref="CheckLatch"/>'s <c>CountdownEvent.Wait()</c>
        /// can starve the very work that sets the latch, so the test ends up holding the thread its
        /// own signal needs. Polling <c>IsSet</c> yields between checks, and a miss reports which
        /// condition timed out instead of a bare <c>Assert.True(false)</c>.
        /// </summary>
        /// <remarks>
        /// This passes the undilated <see cref="LatchTimeout"/> because <c>AwaitConditionAsync</c>
        /// runs its <c>max</c> through <c>RemainingOrDilated</c>. Handing it the already-dilated
        /// <see cref="AwaitTimeout"/> would square the timefactor.
        /// </remarks>
        public async Task CheckLatchAsync(CountdownEvent latch)
            => await AwaitConditionAsync(
                () => latch.IsSet,
                LatchTimeout,
                TimeSpan.FromMilliseconds(50),
                "Timed out waiting for the circuit breaker latch to be signaled");

        public Task WaitForTaskToBeScheduled(Task childTask)
        {
            return AwaitConditionAsync(() => childTask.Status >= TaskStatus.Running);
        }
        
        public Task WaitForTaskToBeScheduled(IReadOnlyCollection<Task> childTasks)
        {
            return AwaitConditionAsync(() => childTasks.All(t => t.Status >= TaskStatus.Running));
        }

        [DebuggerStepThrough]
        public static void ThrowException() => throw new TestException("Test Exception");

        public static string SayHi() => "hi";

        protected T InterceptException<T>(Action actionThatThrows) where T : Exception =>
            Intercept<T>(actionThatThrows);

        protected static async Task<T> InterceptException<T>(Func<Task> actionThatThrows)
            where T : Exception
        {
            return (await actionThatThrows.Should().ThrowExactlyAsync<T>()).And;
        }

        public TestBreaker ShortCallTimeoutCb() =>
            new(new CircuitBreaker(Sys.Scheduler, 1, Dilated(TimeSpan.FromMilliseconds(50)), Dilated(TimeSpan.FromMilliseconds(500))));

        public TestBreaker ShortResetTimeoutCb() =>
            new(new CircuitBreaker(Sys.Scheduler, 1, Dilated(TimeSpan.FromMilliseconds(1000)), Dilated(TimeSpan.FromMilliseconds(50))));

        public TestBreaker LongCallTimeoutCb() =>
            new(new CircuitBreaker(Sys.Scheduler, 1, TimeSpan.FromSeconds(5), Dilated(TimeSpan.FromMilliseconds(500))));

        public TimeSpan LongResetTimeout = TimeSpan.FromSeconds(5);
        public TimeSpan SyncOpenResetTimeout = TimeSpan.FromHours(1);
        public TestBreaker LongResetTimeoutCb() =>
            new(new CircuitBreaker(Sys.Scheduler, 1, Dilated(TimeSpan.FromMilliseconds(100)), Dilated(LongResetTimeout)));

        public TestBreaker MultiFailureCb() =>
            new(new CircuitBreaker(Sys.Scheduler, 5, Dilated(TimeSpan.FromMilliseconds(200)), Dilated(TimeSpan.FromMilliseconds(500))));

        // The synchronous API runs its body through Task.Run and waits on it with the breaker's call
        // timeout. A scheduling stall at least as long as that timeout makes the timeout win over the
        // body's TestException, so the sync tests that don't assert on call timeouts use breakers with
        // no call timeout. Failure counts and reset timeouts match the helpers they stand in for.
        private TestBreaker SyncCb(int maxFailures, TimeSpan resetTimeout) =>
            new(new CircuitBreaker(Sys.Scheduler, maxFailures, Timeout.InfiniteTimeSpan, resetTimeout));

        public TestBreaker SyncShortResetTimeoutCb() => SyncCb(1, Dilated(TimeSpan.FromMilliseconds(50)));

        public TestBreaker SyncOneFailureCb() => SyncCb(1, Dilated(TimeSpan.FromMilliseconds(500)));

        public TestBreaker SyncLongResetTimeoutCb() => SyncCb(1, Dilated(SyncOpenResetTimeout));

        public TestBreaker SyncMultiFailureCb() => SyncCb(5, Dilated(TimeSpan.FromMilliseconds(500)));

        public TestBreaker NonOneFactorCb() =>
            new(new CircuitBreaker(Sys.Scheduler, 1, Dilated(TimeSpan.FromMilliseconds(2000)), Dilated(TimeSpan.FromMilliseconds(1000)), Dilated(TimeSpan.FromDays(1)), 5, 0));
    }

    internal class TestException : Exception
    {
        public TestException()
        {
        }

        public TestException(string message)
            : base(message)
        {
        }

        public TestException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }
}
