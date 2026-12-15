//-----------------------------------------------------------------------
// <copyright file="HashedWheelTimerScheduler.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor.Scheduler;
using Akka.Configuration;
using Akka.Dispatch;
using Akka.Event;

#nullable enable
namespace Akka.Actor
{
    /// <summary>
    /// This <see cref="IScheduler"/> implementation is built using a revolving wheel of buckets
    /// with each bucket belonging to a specific time resolution. As the "clock" of the scheduler ticks it advances
    /// to the next bucket in the circle and processes the items in it, and optionally reschedules recurring
    /// tasks into the future into the next relevant bucket.
    ///
    /// There are `akka.scheduler.ticks-per-wheel` initial buckets (we round up to the nearest power of 2) with 512
    /// being the initial default value. The timings are approximated and are still limited by the ceiling of the operating
    /// system's clock resolution.
    ///
    /// Further reading: http://www.cs.columbia.edu/~nahum/w6998/papers/sosp87-timing-wheels.pdf
    /// Presentation: http://www.cse.wustl.edu/~cdgill/courses/cs6874/TimingWheels.ppt
    /// </summary>
    public sealed class HashedWheelTimerScheduler : SchedulerBase, IDateTimeOffsetNowTimeProvider, IDisposable
    {
        private readonly TimeSpan _shutdownTimeout;
        private readonly TimeSpan _timerDuration;
        private readonly long _tickDuration; // a timespan expressed as ticks

        static HashedWheelTimerScheduler()
        {
            // Kickstart the monotonic clock as soon as possible
            Util.MonotonicClock.GetTicksHighRes();
        }
        
        /// <summary>
        /// Initializes a new <see cref="HashedWheelTimerScheduler"/> using values from the
        /// <c>akka.scheduler</c> HOCON configuration section: <c>ticks-per-wheel</c>,
        /// <c>tick-duration</c>, and <c>shutdown-timeout</c>.
        /// </summary>
        /// <param name="scheduler">The HOCON configuration section for this scheduler.</param>
        /// <param name="log">The logging adapter used to emit scheduler diagnostics.</param>
        /// <exception cref="ArgumentOutOfRangeException">
        /// Thrown when <c>ticks-per-wheel</c> is not between 1 and 2^30,
        /// <c>tick-duration</c> is less than 10 ms, or the computed wheel size would cause overflow.
        /// </exception>
        public HashedWheelTimerScheduler(Config scheduler, ILoggingAdapter log) : base(scheduler, log)
        {
            if (SchedulerConfig.IsNullOrEmpty())
                throw ConfigurationException.NullOrEmptyConfig<HashedWheelTimerScheduler>();

            if (!Util.MonotonicClock.IsHighResolution)
                Log.Warning("HashedWheelTimerScheduler depends on the availability of high resolution performance counter which is not available in this system");
            
            var ticksPerWheel = SchedulerConfig.GetInt("akka.scheduler.ticks-per-wheel");
            // ReSharper disable NotResolvedInText
            if (ticksPerWheel <= 0)
                throw new ArgumentOutOfRangeException("akka.scheduler.ticks-per-wheel", ticksPerWheel, "Must be greater than 0.");
            if (ticksPerWheel > 1073741824)
                throw new ArgumentOutOfRangeException("akka.scheduler.ticks-per-wheel", ticksPerWheel,
                    "Cannot be greater than 2^30.");
            // ReSharper restore NotResolvedInText
            
            _timerDuration = SchedulerConfig.GetTimeSpan("akka.scheduler.tick-duration", TimeSpan.Zero);
            if (_timerDuration.TotalMilliseconds < 10.0d)
            {
                // ReSharper disable NotResolvedInText
                throw new ArgumentOutOfRangeException("akka.scheduler.tick-duration", _timerDuration.TotalMilliseconds,
                    "minimum supported akka.scheduler.tick-duration on Windows is 10ms");
                // ReSharper restore NotResolvedInText
            }

            // convert tick-duration to ticks
            _tickDuration = _timerDuration.Ticks;

            // Normalize ticks per wheel to power of two and create the wheel
            _wheel = CreateWheel(ticksPerWheel, log);
            _mask = _wheel.Length - 1;

            // prevent overflow
            if (_tickDuration >= long.MaxValue / _wheel.Length)
            {
                // ReSharper disable NotResolvedInText
                throw new ArgumentOutOfRangeException("akka.scheduler.tick-duration", _tickDuration,
                    $"akka.scheduler.tick-duration: {_tickDuration} (expected: 0 < tick-duration in ticks < {long.MaxValue / _wheel.Length}");
                // ReSharper restore NotResolvedInText
            }

            _shutdownTimeout = SchedulerConfig.GetTimeSpan("akka.scheduler.shutdown-timeout", TimeSpan.Zero);
        }

        private long _startTime;
        private long _tick;
        private readonly int _mask;
        private readonly ConcurrentQueue<SchedulerRegistration> _registrations = new();
        private readonly Bucket[] _wheel;
        private readonly object _startStopLock = new();

        private int _disposed;
        private volatile int _workerThreadId;

        // Test-only hook for pausing before or after the registration is enqueued.
        internal Action<Action>? EnqueueHook;

        // ReSharper disable InconsistentNaming
        private const int WORKER_STATE_INIT = 0;
        private const int WORKER_STATE_STARTED = 1;
        private const int WORKER_STATE_SHUTDOWN = 2;
        // ReSharper restore InconsistentNaming

        /// <summary>
        /// 0 - init, 1 - started, 2 - shutdown
        /// </summary>
        private int _workerState = WORKER_STATE_INIT;

        private static Bucket[] CreateWheel(int ticksPerWheel, ILoggingAdapter log)
        {
            ticksPerWheel = NormalizeTicksPerWheel(ticksPerWheel);
            var wheel = new Bucket[ticksPerWheel];
            for (var i = 0; i < wheel.Length; i++)
                wheel[i] = new Bucket(log);
            return wheel;
        }

        /// <summary>
        /// Normalize a wheel size to the nearest power of 2.
        /// </summary>
        /// <param name="ticksPerWheel">The original input per wheel.</param>
        /// <returns><paramref name="ticksPerWheel"/> normalized to the nearest power of 2.</returns>
        private static int NormalizeTicksPerWheel(int ticksPerWheel)
        {
            var normalizedTicksPerWheel = 1;
            while (normalizedTicksPerWheel < ticksPerWheel)
                normalizedTicksPerWheel <<= 1;
            return normalizedTicksPerWheel;
        }

        private readonly HashSet<SchedulerRegistration> _rescheduleRegistrations = new();

#if NET6_0_OR_GREATER
        private PeriodicTimer? _timer;
        private readonly CancellationTokenSource _cts = new();
#endif

        private void Start()
        {
            if (Volatile.Read(ref _workerState) == WORKER_STATE_STARTED)
                return;

            lock (_startStopLock)
            {
                if (_workerState == WORKER_STATE_STARTED)
                    return;
                if (_workerState == WORKER_STATE_SHUTDOWN)
                    throw new SchedulerException("cannot enqueue after timer shutdown");

#if NET6_0_OR_GREATER
                var timer = new PeriodicTimer(_timerDuration);
                _timer = timer;
                _startTime = Util.MonotonicClock.GetTicksHighRes();
                var token = _cts.Token;
                Task.Run(() => RunAsync(timer, token));
#else
                _startTime = HighResMonotonicClock.Ticks;
                new Thread(Run) { IsBackground = true }.Start();
#endif
                Volatile.Write(ref _workerState, WORKER_STATE_STARTED);
            }
        }

#if NET6_0_OR_GREATER
        private async Task RunAsync(PeriodicTimer timer, CancellationToken token)
        {
            try
            {
                while (await timer.WaitForNextTickAsync(token))
                {
                    // The async loop can resume on a different thread after each wait.
                    _workerThreadId = Environment.CurrentManagedThreadId;
                    var deadline = Util.MonotonicClock.GetTicksHighRes() - _startTime;
                    var clockDrift = deadline - _tickDuration * _tick;
                    
                    // Catch up with any missed ticks
                    while(clockDrift >= _tickDuration)
                    {
                        var idx = (int)(_tick & _mask);
                        var bucket = _wheel[idx];
                        TransferRegistrationsToBuckets();
                        bucket.Execute(deadline);

                        _tick++; // it will take 2^64 * 10ms for this to overflow

                        bucket.ClearReschedule(_rescheduleRegistrations);
                        ProcessReschedule(deadline - clockDrift);
                        
                        clockDrift = deadline - _tickDuration * _tick;
                    }

                    _workerThreadId = 0;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // ignore
            }
            catch (Exception ex)
            {
                FailWorker(ex);
            }
            finally
            {
                _workerThreadId = 0;
                timer.Dispose();
                CompleteShutdown();
            }
        }

        private void ProcessReschedule(long now)
        {
            foreach (var schedule in _rescheduleRegistrations)
            {
                schedule.Deadline = now + schedule.Offset;
                PlaceInBucket(schedule);
            }

            _rescheduleRegistrations.Clear();
        }

#else
        /// <summary>
        /// Scheduler thread entry method
        /// </summary>
        private void Run()
        {
            // This loop owns its thread for its whole life.
            _workerThreadId = Environment.CurrentManagedThreadId;
            try
            {
                while (Volatile.Read(ref _workerState) != WORKER_STATE_SHUTDOWN)
                {
                    var deadline = WaitForNextTick();
                    if (deadline > 0)
                    {
                        var idx = (int)(_tick & _mask);
                        var bucket = _wheel[idx];
                        TransferRegistrationsToBuckets();
                        bucket.Execute(deadline);
                        _tick++; // it will take 2^64 * 10ms for this to overflow

                        bucket.ClearReschedule(_rescheduleRegistrations);
                        ProcessReschedule();
                    }
                }
            }
            catch (Exception ex)
            {
                FailWorker(ex);
            }
            finally
            {
                _workerThreadId = 0;
                CompleteShutdown();
            }
        }

        private void ProcessReschedule()
        {
            foreach (var sched in _rescheduleRegistrations)
            {
                var nextDeadline = HighResMonotonicClock.Ticks - _startTime + sched.Offset;
                sched.Deadline = nextDeadline;
                PlaceInBucket(sched);
            }

            _rescheduleRegistrations.Clear();
        }

        private long WaitForNextTick()
        {
            var deadline = _tickDuration * (_tick + 1);
            unchecked // just to avoid trouble with long-running applications
            {
                for (;;)
                {
                    long currentTime = HighResMonotonicClock.Ticks - _startTime;
                    var sleepMs = ((deadline - currentTime + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond);

                    if (sleepMs <= 0) // no need to sleep
                    {
                        if (currentTime == long.MinValue) // wrap-around
                            return -long.MaxValue;
                        return currentTime;
                    }

                    lock (_startStopLock)
                    {
                        if (_workerState == WORKER_STATE_SHUTDOWN)
                            return 0;

                        Monitor.Wait(_startStopLock, TimeSpan.FromMilliseconds(sleepMs));
                    }
                }
            }
        }
#endif

        private void TransferRegistrationsToBuckets()
        {
            // Bound transfers per tick so continuous enqueues cannot stall the timer loop.
            for (var i = 0; i < 100000; i++)
            {
                if (!_registrations.TryDequeue(out var reg))
                {
                    // all processed
                    break;
                }

                if (!reg.TryTake() || reg.Cancelled)
                {
                    // cancelled before we could process it
                    continue;
                }

                PlaceInBucket(reg);
            }
        }

        private void PlaceInBucket(SchedulerRegistration reg)
        {
            var calculated = reg.Deadline / _tickDuration;
            reg.RemainingRounds = (calculated - _tick) / _wheel.Length;

            var ticks = Math.Max(calculated, _tick); // Ensure we don't schedule for the past
            var stopIndex = (int)(ticks & _mask);

            var bucket = _wheel[stopIndex];
            bucket.AddRegistration(reg);
        }


        /// <inheritdoc/>
        protected override DateTimeOffset TimeNow => DateTimeOffset.UtcNow;

        /// <inheritdoc/>
        public override TimeSpan MonotonicClock => Util.MonotonicClock.Elapsed;

        /// <inheritdoc/>
        public override TimeSpan HighResMonotonicClock => Util.MonotonicClock.ElapsedHighRes;

        /// <inheritdoc/>
        protected override void InternalScheduleTellOnce(TimeSpan delay, ICanTell receiver, object message,
            IActorRef sender,
            ICancelable cancelable)
        {
            InternalSchedule(delay, TimeSpan.Zero, new ScheduledTell(receiver, message, sender), cancelable);
        }

        private void InternalSchedule(TimeSpan delay, TimeSpan interval, IRunnable action, ICancelable cancelable)
        {
            Start();
            var deadline = HighResMonotonicClock.Ticks + delay.Ticks - _startTime;
            var offset = interval.Ticks;
            var reg = new SchedulerRegistration(action, cancelable) { Deadline = deadline, Offset = offset };
            if (EnqueueHook is { } hook)
                EnqueueWithHook(hook, reg);
            else
                _registrations.Enqueue(reg);

            // ConcurrentQueue.Enqueue reserves its slot with an interlocked operation.
            // TryDequeue waits for reserved slots to be published.
            // That fence orders the reservation before this read. The shutdown exchange orders
            // closing admission before the final drain. If we read STARTED, the drain must see
            // our reservation unless the worker already dequeued it. If we read SHUTDOWN, the
            // producer and the consumer settle ownership with a CAS on this registration.
            if (Volatile.Read(ref _workerState) == WORKER_STATE_SHUTDOWN && reg.TryReject())
                throw new SchedulerException("cannot enqueue after timer shutdown");
        }

        private void EnqueueWithHook(Action<Action> hook, SchedulerRegistration registration)
            => hook(() => _registrations.Enqueue(registration));

        /// <inheritdoc/>
        protected override void InternalScheduleTellRepeatedly(TimeSpan initialDelay, TimeSpan interval,
            ICanTell receiver, object message,
            IActorRef sender, ICancelable cancelable)
        {
            InternalSchedule(initialDelay, interval, new ScheduledTell(receiver, message, sender), cancelable);
        }

        /// <inheritdoc/>
        protected override void InternalScheduleOnce(TimeSpan delay, Action action, ICancelable cancelable)
        {
            InternalScheduleOnce(delay, new ActionRunnable(action), cancelable);
        }

        protected override void InternalScheduleOnce(TimeSpan delay, IRunnable action, ICancelable cancelable)
        {
            InternalSchedule(delay, TimeSpan.Zero, action, cancelable);
        }

        /// <inheritdoc/>
        protected override void InternalScheduleRepeatedly(TimeSpan initialDelay, TimeSpan interval, Action action,
            ICancelable cancelable)
        {
            InternalSchedule(initialDelay, interval, new ActionRunnable(action), cancelable);
        }

        protected override void InternalScheduleRepeatedly(TimeSpan initialDelay, TimeSpan interval, IRunnable action,
            ICancelable cancelable)
        {
            InternalSchedule(initialDelay, interval, action, cancelable);
        }

        private readonly TaskCompletionSource<HashSet<SchedulerRegistration>> _stopped = new();

        private int BeginShutdown()
        {
            lock (_startStopLock)
            {
                var previousState = Interlocked.Exchange(ref _workerState, WORKER_STATE_SHUTDOWN);
#if !NET6_0_OR_GREATER
                Monitor.PulseAll(_startStopLock);
#endif
                return previousState;
            }
        }

        private void FailWorker(Exception ex)
        {
            // A failed tick may have partially updated the wheel. Close admission before logging.
            BeginShutdown();
            Log.Error(ex, "HashedWheelTimerScheduler loop terminated unexpectedly. The scheduler has stopped and the actor system should be restarted.");
        }

        private void CompleteShutdown()
        {
            var unprocessed = new HashSet<SchedulerRegistration>(_rescheduleRegistrations);
            _rescheduleRegistrations.Clear();
            foreach (var bucket in _wheel)
                bucket.Drain(unprocessed);

            while (_registrations.TryDequeue(out var registration))
            {
                if (registration.TryTake())
                    unprocessed.Add(registration);
            }

            _stopped.TrySetResult(unprocessed);
        }

        /// <summary>
        /// Stops the scheduler and runs outstanding work. When called from a scheduled action, or when the
        /// shutdown wait times out, outstanding work runs on the thread pool once the timer loop exits, which
        /// can be after this method returns. Concurrent callers return immediately.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try
            {
                var previousState = BeginShutdown();
                if (previousState == WORKER_STATE_INIT)
                    return;

#if NET6_0_OR_GREATER
                if (previousState == WORKER_STATE_STARTED)
                    _cts.Cancel();
#endif

                if (_workerThreadId == Environment.CurrentManagedThreadId)
                {
                    RunOutstandingWorkAfterStop();
                    return;
                }

                var stopped = _stopped.Task;
                if (!stopped.Wait(_shutdownTimeout))
                {
                    RunOutstandingWorkAfterStop();
                    Log.Warning("Failed to shutdown scheduler within {0}", _shutdownTimeout);
                    return;
                }

                RunOutstandingWork(stopped.GetAwaiter().GetResult());
            }
            finally
            {
#if NET6_0_OR_GREATER
                _timer?.Dispose();
                _cts.Dispose();
#endif
            }
        }

        private void RunOutstandingWorkAfterStop()
        {
            _ = _stopped.Task.ContinueWith(stopped => RunOutstandingWork(stopped.GetAwaiter().GetResult()),
                TaskScheduler.Default);
        }

        private void RunOutstandingWork(HashSet<SchedulerRegistration> unprocessed)
        {
            try
            {
                foreach (var task in unprocessed)
                {
                    try
                    {
                        if (!task.Cancelled)
                            task.Run();
                    }
                    catch (SchedulerException) // slopwatch-ignore: SW003 the target actor has already terminated, so there is nothing to deliver to
                    {
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "Exception while executing timer task.");
                    }
                    finally
                    {
                        // free the object from bucket
                        task.Reset();
                    }
                }
            }
            finally
            {
                unprocessed.Clear();
            }
        }

        /// <summary>
        /// INTERNAL API.
        /// </summary>
        private sealed class ScheduledTell : IRunnable
        {
            private readonly ICanTell _receiver;
            private readonly object _message;
            private readonly IActorRef _sender;

            public ScheduledTell(ICanTell receiver, object message, IActorRef sender)
            {
                _receiver = receiver;
                _message = receiver is not ActorRefWithCell 
                    ? message 
                    : message is INotInfluenceReceiveTimeout 
                        ? new ScheduledTellMsgNoInfluenceReceiveTimeout(message) 
                        : new ScheduledTellMsg(message);
                _sender = sender;
            }

            public void Run()
            {
                _receiver.Tell(_message, _sender);
            }

            public override string ToString()
            {
                return $"[{_receiver}.Tell({_message}, {_sender})]";
            }

#if NET6_0_OR_GREATER
            public void Execute()
            {
                Run();
            }
#endif
        }

        private sealed class SchedulerRegistration
        {
            private const int Pending = 0;
            private const int Taken = 1;
            private const int Rejected = 2;
            private int _claim;
            private ICancelable? _cancellation;
            private IRunnable? _action;

            /*
             * The timer worker owns all linked list mutations, so this
             * implementation does not need to be synchronized or implement CAS semantics.
             */
            public SchedulerRegistration? Next;
            public SchedulerRegistration? Prev;

            public long RemainingRounds;

            /// <summary>
            /// Used to determine the delay for repeatable sends
            /// </summary>
            public long Offset;

            /// <summary>
            /// The deadline for determining when to execute
            /// </summary>
            public long Deadline;

            public SchedulerRegistration(IRunnable action, ICancelable? cancellation)
            {
                _action = action;
                _cancellation = cancellation;
            }

            public bool TryTake() => Interlocked.CompareExchange(ref _claim, Taken, Pending) == Pending;

            public bool TryReject()
            {
                if (Interlocked.CompareExchange(ref _claim, Rejected, Pending) != Pending)
                    return false;

                // The final drain may have already passed this slot. Release the rejected work
                // even if the queue will keep the registration itself until the scheduler is collected.
                _action = null;
                _cancellation = null;
                return true;
            }

            public void Run() => _action!.Run(); // Only the consumer that took the registration can run it.

            /// <summary>
            /// Determines if this task will need to be re-scheduled according to its <see cref="Offset"/>.
            /// </summary>
            public bool Repeat => Offset > 0;

            /// <summary>
            /// If <c>true</c>, we skip execution of this task.
            /// </summary>
            public bool Cancelled => _cancellation?.IsCancellationRequested ?? false;

            /// <summary>
            /// The <see cref="Bucket"/> to which this registration belongs.
            /// </summary>
            public Bucket? Bucket;

            /// <summary>
            /// Resets all of the fields so this registration object can be used again
            /// </summary>
            public void Reset()
            {
                Next = null;
                Prev = null;
                Bucket = null;
                Deadline = 0;
                RemainingRounds = 0;
            }

            public override string ToString()
            {
                return
                    $"ScheduledWork(Deadline={Deadline}, RepeatEvery={Offset}, Cancelled={Cancelled}, Work={_action})";
            }
        }

        private sealed class Bucket
        {
            private readonly ILoggingAdapter _log;

            /*
             * Endpoints of our doubly linked list
             */
            private SchedulerRegistration? _head;
            private SchedulerRegistration? _tail;

            private SchedulerRegistration? _rescheduleHead;
            private SchedulerRegistration? _rescheduleTail;

            public Bucket(ILoggingAdapter log)
            {
                _log = log;
            }

            /// <summary>
            /// Adds a <see cref="SchedulerRegistration"/> to this bucket.
            /// </summary>
            /// <param name="reg">The scheduled task.</param>
            public void AddRegistration(SchedulerRegistration reg)
            {
                System.Diagnostics.Debug.Assert(reg.Bucket == null);
                reg.Bucket = this;
                if (_head == null) // first time the bucket has been used
                {
                    _head = _tail = reg;
                }
                else
                {
                    _tail!.Next = reg;
                    reg.Prev = _tail;
                    _tail = reg;
                }
            }

            /// <summary>
            /// Slot a repeating task into the "reschedule" linked list.
            /// </summary>
            /// <param name="reg">The registration scheduled for repeating</param>
            public void Reschedule(SchedulerRegistration reg)
            {
                if (_rescheduleHead == null)
                {
                    _rescheduleHead = _rescheduleTail = reg;
                }
                else
                {
                    _rescheduleTail!.Next = reg;
                    reg.Prev = _rescheduleTail;
                    _rescheduleTail = reg;
                }
            }

            /// <summary>
            /// Empty this bucket
            /// </summary>
            /// <param name="registrations">A set of registrations to populate.</param>
            public void Drain(HashSet<SchedulerRegistration> registrations)
            {
                while (Poll() is { } registration)
                    registrations.Add(registration);
                while (PollReschedule() is { } reschedule)
                    registrations.Add(reschedule);
            }

            /// <summary>
            /// Reset the reschedule list for this bucket
            /// </summary>
            /// <param name="registrations">A set of registrations to populate.</param>
            public void ClearReschedule(HashSet<SchedulerRegistration> registrations)
            {
                for (;;)
                {
                    var reg = PollReschedule();
                    if (reg == null)
                        return;
                    if (reg.Cancelled)
                        continue;
                    registrations.Add(reg);
                }
            }

            /// <summary>
            /// Execute all <see cref="SchedulerRegistration"/>s that are due by or after <paramref name="deadline"/>.
            /// </summary>
            /// <param name="deadline">The execution time.</param>
            public void Execute(long deadline)
            {
                var current = _head;

                // process all registrations
                while (current != null)
                {
                    var remove = false;
                    if (current.Cancelled) // check for cancellation first
                    {
                        remove = true;
                    }
                    else if (current.RemainingRounds <= 0)
                    {
                        if (current.Deadline <= deadline)
                        {
                            try
                            {
                                // Execute the scheduled work
                                current.Run();
                            }
                            catch (Exception ex)
                            {
                                try
                                {
                                    _log.Error(ex, "Error while executing scheduled task {0}", current);
                                    var nextErrored = current.Next;
                                    Remove(current);
                                    current = nextErrored;
                                    continue; // don't reschedule any failed actions
                                }
                                catch
                                {
                                    // suppress any errors thrown during logging
                                } 
                            }

                            remove = true;
                        }
                        else
                        {
                            // Registration was placed into the wrong bucket. This should never happen.
                            throw new InvalidOperationException(
                                $"SchedulerRegistration.Deadline [{current.Deadline}] > Timer.Deadline [{deadline}]");
                        }
                    }
                    else
                    {
                        current.RemainingRounds--;
                    }

                    var next = current!.Next;
                    if (remove)
                    {
                        Remove(current);
                    }

                    if (current.Repeat && remove)
                    {
                        Reschedule(current);
                    }

                    current = next;
                }
            }

            public void Remove(SchedulerRegistration reg)
            {
                var next = reg.Next;

                // Remove work that's already been completed or cancelled
                // Work that is scheduled to repeat will be handled separately
                if (reg.Prev != null)
                {
                    reg.Prev.Next = next;
                }

                if (reg.Next != null)
                {
                    reg.Next.Prev = reg.Prev;
                }

                if (reg == _head)
                {
                    // need to adjust the ends
                    if (reg == _tail)
                    {
                        _tail = null;
                        _head = null;
                    }
                    else
                    {
                        _head = next;
                    }
                }
                else if (reg == _tail)
                {
                    _tail = reg.Prev;
                }

                // detach the node from Linked list so it can be GCed
                reg.Reset();
            }

            private SchedulerRegistration? Poll()
            {
                var head = _head;
                if (head == null)
                {
                    return null;
                }

                var next = head.Next;
                if (next == null)
                {
                    _tail = _head = null;
                }
                else
                {
                    _head = next;
                    next.Prev = null;
                }

                head.Reset();
                return head;
            }

            private SchedulerRegistration? PollReschedule()
            {
                var head = _rescheduleHead;
                if (head == null)
                {
                    return null;
                }

                var next = head.Next;
                if (next == null)
                {
                    _rescheduleTail = _rescheduleHead = null;
                }
                else
                {
                    _rescheduleHead = next;
                    next.Prev = null;
                }

                head.Reset();
                return head;
            }
        }
    }
}
