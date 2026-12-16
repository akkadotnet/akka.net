//-----------------------------------------------------------------------
// <copyright file="SchedulerShutdownSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Dispatch;
using Akka.Event;
using Akka.TestKit;
using Akka.TestKit.Extensions;
using Akka.Tests.Util;
using Akka.Util.Internal;
using FluentAssertions;
using Xunit;

#nullable enable
namespace Akka.Tests.Actor.Scheduler
{
    /// <summary>
    /// Need to guarantee that the <see cref="IScheduler"/>, if it implements <see cref="IDisposable"/>, is shutdown.
    /// </summary>
    public class SchedulerShutdownSpec
    {
        private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);
        private static readonly Config SchedulerConfig = ConfigurationFactory.Default();

        private sealed class TickFailureLogger : LoggingAdapterBase
        {
            public readonly TaskCompletionSource<(Exception Cause, object Message)> Failure =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TickFailureLogger() : base(DefaultLogMessageFormatter.Instance) { }

            public override bool IsDebugEnabled => false;
            public override bool IsErrorEnabled => true;
            public override bool IsInfoEnabled => false;
            public override bool IsWarningEnabled => true;
            public bool ShutdownTimedOut { get; private set; }

            protected override void NotifyLog(LogLevel logLevel, object message, Exception? cause)
            {
                if (cause is not null)
                    Failure.TrySetResult((cause, message));
                if (logLevel == LogLevel.WarningLevel &&
                    message.ToString()?.StartsWith("Failed to shutdown scheduler within", StringComparison.Ordinal) == true)
                    ShutdownTimedOut = true;
            }
        }

        private sealed class ThrowOnSecondCancellationCheck(IActionScheduler scheduler, Exception failure)
            : Cancelable(scheduler), ICancelable
        {
            private int _checks;

            // TransferRegistrationsToBuckets reads Cancelled first. Bucket.Execute reads it
            // second and fails the tick. Dispose reads it third and skips the registration.
            bool ICancelable.IsCancellationRequested => Interlocked.Increment(ref _checks) switch
            {
                1 => false,
                2 => throw failure,
                _ => true
            };
        }

        /// <summary>
        /// Runs on the calling thread. Mostly used for testing shutdown behavior.
        /// </summary>
        private class ShutdownScheduler : SchedulerBase, IDisposable
        {
            public readonly AtomicCounter Shutdown = new(0);

            

            protected override DateTimeOffset TimeNow { get; }
            public override TimeSpan MonotonicClock { get; }
            public override TimeSpan HighResMonotonicClock { get; }

            protected override void InternalScheduleTellOnce(TimeSpan delay, ICanTell receiver, object message, IActorRef sender,
                ICancelable cancelable)
            {
                receiver.Tell(message, sender);
            }

            protected override void InternalScheduleTellRepeatedly(TimeSpan initialDelay, TimeSpan interval, ICanTell receiver, object message,
                IActorRef sender, ICancelable cancelable)
            {
                receiver.Tell(message, sender);
            }

            protected override void InternalScheduleOnce(TimeSpan delay, Action action, ICancelable cancelable)
            {
                action();
            }

            protected override void InternalScheduleOnce(TimeSpan delay, IRunnable action, ICancelable cancelable)
            {
                action.Run();
            }

            protected override void InternalScheduleRepeatedly(TimeSpan initialDelay, TimeSpan interval, Action action, ICancelable cancelable)
            {
                action();
            }

            protected override void InternalScheduleRepeatedly(TimeSpan initialDelay, TimeSpan interval, IRunnable action, ICancelable cancelable)
            {
                action.Run();
            }

            public void Dispose()
            {
                Shutdown.IncrementAndGet();
            }

            public ShutdownScheduler(Config scheduler, ILoggingAdapter log) : base(scheduler, log)
            {
            }
        }

        public static readonly Config Config = ConfigurationFactory.ParseString("akka.scheduler.implementation = \""+ typeof(ShutdownScheduler).AssemblyQualifiedName + "\"");

        [Fact]
        public async Task ActorSystem_must_terminate_scheduler_on_shutdown()
        {
            ActorSystem? sys = null;
            try
            {
                sys = ActorSystem.Create("SchedulerShutdownSys1", Config);
                var scheduler = (ShutdownScheduler)sys.Scheduler;
                var currentCounter = scheduler.Shutdown.Current;
                (await sys.Terminate().AwaitWithTimeout(sys.Settings.SchedulerShutdownTimeout)).Should().BeTrue();
                (scheduler.Shutdown.Current).Should().Be(currentCounter + 1);
            }
            finally
            {
                if (sys is not null)
                    await sys.Terminate().AwaitWithTimeout(TimeSpan.FromSeconds(5));
            }
        }

        [Fact]
        public async Task ActorSystem_must_terminate_scheduler_with_queued_work_on_shutdown()
        {
            ActorSystem? sys = null;
            try
            {
                var i = 0;
                sys = ActorSystem.Create("SchedulerShutdownSys1", Config);
                var scheduler = (ShutdownScheduler)sys.Scheduler;
                sys.Scheduler.Advanced.ScheduleRepeatedly(TimeSpan.FromMilliseconds(0), TimeSpan.FromMilliseconds(10), () => i++);
                await Task.Delay(100); // give the scheduler a chance to start and run
                var currentCounter = scheduler.Shutdown.Current;
                (await sys.Terminate().AwaitWithTimeout(sys.Settings.SchedulerShutdownTimeout)).Should().BeTrue();
                (scheduler.Shutdown.Current).Should().Be(currentCounter + 1);
                var stoppedValue = i;
                stoppedValue.Should().BeGreaterThan(0, "should have incremented at least once");
                await Task.Delay(100);
                i.Should().Be(stoppedValue, "Scheduler shutdown; should not still be incrementing values.");
            }
            finally
            {
                if (sys is not null)
                    await sys.Terminate().AwaitWithTimeout(TimeSpan.FromSeconds(5));
            }
        }

        [Fact]
        public async Task ActorSystem_default_scheduler_mustbe_able_to_terminate_on_shutdown()
        {
            ActorSystem sys = ActorSystem.Create("SchedulerShutdownSys2");
            Assert.True(sys.Scheduler is IDisposable);
            await sys.Terminate().AwaitWithTimeout(TimeSpan.FromSeconds(5));
        }


        private class MyScheduledActor : ReceiveActor
        {
            private bool _received = false;

            public MyScheduledActor()
            {
                Receive<string>(str => str.Equals("get"), _ =>
                {
                    Sender.Tell(_received);
                });

                Receive<string>(str => str.Equals("set"), _ =>
                {
                    _received = true;
                });
            }
        }

        [Fact]
        public async Task ActorSystem_default_scheduler_must_never_accept_more_work_after_shutdown()
        {
            ActorSystem sys = ActorSystem.Create("SchedulerShutdownSys3");
            var receiver = sys.ActorOf(Props.Create(() => new MyScheduledActor()));
            sys.Scheduler.ScheduleTellOnce(0, receiver, "set", ActorRefs.NoSender);
            await Task.Delay(50); // let the scheduler run
            var received = await receiver.Ask<bool>("get", TimeSpan.FromSeconds(3));
            Assert.True(received);

            var terminated = await sys.Terminate().AwaitWithTimeout(TimeSpan.FromSeconds(5));
            if (!terminated)
                Assert.Fail("Expected ActorSystem to terminate within 5s. Took longer.");

            Assert.Throws<SchedulerException>(() =>
            {
                sys.Scheduler.ScheduleTellOnce(TimeSpan.Zero, receiver, "set", ActorRefs.NoSender);
            });

            var unusedScheduler = new HashedWheelTimerScheduler(sys.Settings.Config, sys.Log);
            unusedScheduler.Dispose();
            var lateSchedule = Task.Run(() => ((IActionScheduler)unusedScheduler).ScheduleOnce(TimeSpan.Zero, () => { }));
            Assert.True(await Assert.ThrowsAsync<SchedulerException>(() => lateSchedule)
                .AwaitWithTimeout(TimeSpan.FromSeconds(5)));
        }

        [Fact(DisplayName = nameof(Should_RejectLaterWork_When_TickBookkeepingFails))]
        public async Task Should_RejectLaterWork_When_TickBookkeepingFails()
        {
            var logger = new TickFailureLogger();
            using var scheduler = new HashedWheelTimerScheduler(SchedulerConfig, logger);
            var actions = (IActionScheduler)scheduler;
            var failure = new InvalidOperationException("Injected cancellation bookkeeping failure.");
            using var cancelable = new ThrowOnSecondCancellationCheck(actions, failure);
            var leftoverRuns = 0;
            actions.ScheduleOnce(TimeSpan.FromDays(1), () => leftoverRuns++);
            actions.ScheduleOnce(TimeSpan.Zero, () => { }, cancelable);

            var (cause, message) = await logger.Failure.Task.WithTimeout(TestTimeout);
            Assert.Same(failure, cause);
            Assert.Throws<SchedulerException>(() => actions.ScheduleOnce(TimeSpan.Zero, () => { }));
            Assert.Contains("The scheduler has stopped and the actor system should be restarted.", message.ToString()!);
            scheduler.Dispose();
            Assert.Equal(1, leftoverRuns);
        }

        [Fact(DisplayName = nameof(Should_RejectEnqueue_When_ShutdownFinishesAfterStart))]
        public void Should_RejectEnqueue_When_ShutdownFinishesAfterStart()
        {
            using var scheduler = new HashedWheelTimerScheduler(SchedulerConfig, NoLogger.Instance);
            scheduler.EnqueueHook = enqueue =>
            {
                scheduler.Dispose();
                enqueue();
            };

            var runs = 0;
            Assert.Throws<SchedulerException>(() =>
                ((IActionScheduler)scheduler).ScheduleOnce(TimeSpan.FromDays(1), () => runs++));
            Assert.Equal(0, runs);
        }

        [Fact(DisplayName = nameof(Should_RunEnqueuedWork_When_ShutdownFinishesBeforeProducerReturns))]
        public void Should_RunEnqueuedWork_When_ShutdownFinishesBeforeProducerReturns()
        {
            using var scheduler = new HashedWheelTimerScheduler(SchedulerConfig, NoLogger.Instance);
            var runs = 0;
            scheduler.EnqueueHook = enqueue =>
            {
                enqueue();
                scheduler.Dispose();
                Assert.Equal(1, runs);
            };

            ((IActionScheduler)scheduler).ScheduleOnce(TimeSpan.FromDays(1), () => runs++);
            scheduler.Dispose();
            Assert.Equal(1, runs);
        }

        [Theory(DisplayName = nameof(Should_RunLeftovers_When_DisposeCannotWaitForWorker))]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Should_RunLeftovers_When_DisposeCannotWaitForWorker(bool disposeFromWorker)
        {
            var config = ConfigurationFactory.ParseString("akka.scheduler.shutdown-timeout = 0ms")
                .WithFallback(SchedulerConfig);
            var logger = new TickFailureLogger();
            using var scheduler = new HashedWheelTimerScheduler(config, logger);
            var actions = (IActionScheduler)scheduler;
            var workerReached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var resumeWorker = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var leftoverRan = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            actions.ScheduleOnce(TimeSpan.FromDays(1), () => leftoverRan.SetResult(true));
            actions.ScheduleOnce(TimeSpan.Zero, () =>
            {
                if (disposeFromWorker)
                    scheduler.Dispose();

                workerReached.SetResult(true);
                if (!disposeFromWorker)
                    resumeWorker.Task.WaitAsync(TestTimeout).GetAwaiter().GetResult();
            });

            try
            {
                await workerReached.Task.WaitAsync(TestTimeout);
                if (!disposeFromWorker)
                    scheduler.Dispose();

                if (disposeFromWorker)
                    Assert.False(logger.ShutdownTimedOut, "Dispose should return to the scheduled action without waiting for the worker.");
                else
                    Assert.True(logger.ShutdownTimedOut, "Dispose should time out while the scheduled action holds the worker.");

                Assert.Throws<SchedulerException>(() => actions.ScheduleOnce(TimeSpan.Zero, () => { }));
            }
            finally
            {
                resumeWorker.SetResult(true);
            }

            Assert.True(await leftoverRan.Task.AwaitWithTimeout(TestTimeout), "The accepted callback should run during shutdown.");
        }

        [Fact(DisplayName = nameof(Should_RunEachLeftoverOnce_When_DisposeCallsOverlap))]
        public async Task Should_RunEachLeftoverOnce_When_DisposeCallsOverlap()
        {
            using var scheduler = new HashedWheelTimerScheduler(SchedulerConfig, NoLogger.Instance);
            using var resumeDrain = new ManualResetEventSlim();
            var drainStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var runs = new int[16];
            for (var i = 0; i < runs.Length; i++)
            {
                var index = i;
                ((IActionScheduler)scheduler).ScheduleOnce(TimeSpan.FromDays(1), () =>
                {
                    Interlocked.Increment(ref runs[index]);
                    if (drainStarted.TrySetResult(true))
                        resumeDrain.Wait(TestTimeout);
                });
            }

            var firstDispose = Task.Run(scheduler.Dispose);
            try
            {
                Assert.True(await drainStarted.Task.AwaitWithTimeout(TestTimeout));
                var calls = Enumerable.Range(0, 16).Select(_ => Task.Run(scheduler.Dispose));
                Assert.True(await Task.WhenAll(calls).AwaitWithTimeout(TestTimeout));
            }
            finally
            {
                resumeDrain.Set();
                Assert.True(await firstDispose.AwaitWithTimeout(TestTimeout));
            }

            Assert.All(runs, count => Assert.Equal(1, count));
        }
    }
}

