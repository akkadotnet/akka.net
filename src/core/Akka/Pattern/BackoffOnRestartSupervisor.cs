//-----------------------------------------------------------------------
// <copyright file="BackoffOnRestartSupervisor.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using Akka.Actor;
using Akka.Event;

namespace Akka.Pattern
{
    /// <summary>
    /// Back-off supervisor that stops and starts a child actor when the child actor restarts. 
    /// This back-off supervisor is created by using <see cref="BackoffSupervisor.Props(Props, string, TimeSpan, TimeSpan, double)">BackoffSupervisor.Props</see>
    /// with <see cref="Backoff.OnFailure(Props, string, TimeSpan, TimeSpan, double)">Backoff.OnFailure</see>
    /// </summary>
    internal sealed class BackoffOnRestartSupervisor : BackoffSupervisorBase, IWithTimers
    {
        private sealed class RetryWindowElapsed : INoSerializationVerificationNeeded
        {
            public static readonly RetryWindowElapsed Instance = new();
        }

        public ITimerScheduler Timers { get; set; } = null!;

        private readonly TimeSpan _minBackoff;
        private readonly TimeSpan _maxBackoff;
        private readonly double _randomFactor;
        private readonly OneForOneStrategy _strategy;
        private readonly ILoggingAdapter _log = Context.GetLogger();
        private readonly TimeSpan _retryWindow;
        private TimeSpan? _retryDeadline;

        /// <devremarks>
        /// If the arguments here change, you -must- change the invocation in <see cref="BackoffOptions"/> accordingly!
        /// Expression based props are too slow for many scenarios, so we must drop compile time safety for that sake.
        /// </devremarks>
        public BackoffOnRestartSupervisor(
            Props childProps,
            string childName,
            TimeSpan minBackoff,
            TimeSpan maxBackoff,
            IBackoffReset reset,
            double randomFactor,
            OneForOneStrategy strategy,
            object? replyWhileStopped = null,
            Func<object, bool>? finalStopMessage = null) : base(childProps, childName, reset, replyWhileStopped, finalStopMessage)
        {
            _minBackoff = minBackoff;
            _maxBackoff = maxBackoff;
            _randomFactor = randomFactor;
            _strategy = strategy;
            _retryWindow = TimeSpan.FromMilliseconds(strategy.WithinTimeRangeMilliseconds);
        }

        protected override SupervisorStrategy SupervisorStrategy()
        {
            return new OneForOneStrategy(_strategy.MaxNumberOfRetries, _strategy.WithinTimeRangeMilliseconds,
                ex =>
                {
                    var directive = _strategy.Decider?.Decide(ex) ?? Actor.SupervisorStrategy.DefaultStrategy.Decider.Decide(ex);

                    // Whatever the final Directive is, we will translate all Restarts
                    // to our own Restarts, which involves stopping the child.
                    if (directive == Directive.Restart)
                    {
                        var now = _retryWindow > TimeSpan.Zero
                            ? Context.System.Scheduler.MonotonicClock
                            : TimeSpan.Zero;
                        if (_retryDeadline is { } deadline && now >= deadline)
                            ResetRetryWindow();

                        var restartCount = RestartCountN;
                        var nextRestartCount = restartCount + 1;
                        var childRef = Sender;
                        if (_strategy.MaxNumberOfRetries >= 0 && nextRestartCount > _strategy.MaxNumberOfRetries)
                        {
                            // If we've exceeded the maximum # of retries allowed by the Strategy, die.
                            _log.Debug("Terminating on restart #{0} which exceeds max allowed restarts ({1})", nextRestartCount, _strategy.MaxNumberOfRetries);
                            Become(Receive);
                            Context.Stop(Self);
                        }
                        else
                        {
                            if (restartCount == 0 && _retryWindow > TimeSpan.Zero)
                            {
                                _retryDeadline = now + _retryWindow;
                                var elapsed = RetryWindowElapsed.Instance;
                                Timers.StartSingleTimer(elapsed, elapsed, _retryWindow);
                            }

                            var retryDeadline = _retryDeadline;
                            Become(message => WaitChildTerminatedBeforeBackoff(message, childRef, restartCount, retryDeadline)
                                              || HandleSupervisorMessage(message));
                        }

                        return Directive.Stop;
                    }
                    return directive;
                });
        }

        protected override bool Receive(object message)
        {
            return OnTerminated(message) || HandleSupervisorMessage(message);
        }

        private bool HandleSupervisorMessage(object message)
        {
            if (message is RetryWindowElapsed)
            {
                ResetRetryWindow();
                return true;
            }

            return HandleBackoff(message);
        }

        private void ResetRetryWindow()
        {
            _retryDeadline = null;
            RestartCountN = 0;
        }

        private bool WaitChildTerminatedBeforeBackoff(object message, IActorRef childRef, int restartCount,
            TimeSpan? retryDeadline)
        {
            switch (message)
            {
                case Terminated terminated when terminated.ActorRef.Equals(childRef):
                    {
                        Become(Receive);
                        Child = null;
                        var scheduler = Context.System.Scheduler;
                        var windowExpired = retryDeadline is { } deadline
                                            && (_retryDeadline != deadline || scheduler.MonotonicClock >= deadline);
                        var delayCount = windowExpired ? restartCount : RestartCountN;
                        var restartDelay = BackoffSupervisor.CalculateDelay(delayCount, _minBackoff, _maxBackoff, _randomFactor);
                        scheduler.ScheduleTellOnce(restartDelay, Self, BackoffSupervisor.StartChild.Instance, Self);
                        // A child that stops after the deadline does not consume a retry in the next window.
                        if (windowExpired)
                            ResetRetryWindow();
                        else
                            RestartCountN++;

                        break;
                    }
                case BackoffSupervisor.StartChild _:
                    // Ignore it, we will schedule a new one once current child terminated.
                    break;
                default:
                    return false;
            }

            return true;
        }

        private bool OnTerminated(object message)
        {
            if (message is Terminated terminated && terminated.ActorRef.Equals(Child))
            {
                _log.Debug($"Terminating, because child {Child} terminated itself");
                Context.Stop(Self);
                return true;
            }

            return false;
        }
    }
}
