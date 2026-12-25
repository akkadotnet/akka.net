//-----------------------------------------------------------------------
// <copyright file="OutboundQueueSource.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Akka.Streams;
using Akka.Streams.Stage;

namespace Akka.Remote.Artery
{
    /// <summary>
    /// INTERNAL API.
    ///
    /// The head of an outbound chain: reads the association's queue for one stream, and is where a
    /// stop of the run takes effect (design.md group 9, note 6 of the differences from Pekko). When
    /// the run stops, the source stops reading and fails with the run's reason, so the failure flows
    /// down from the head and every stage downstream gets the element in transit to it before the
    /// failure. This is what a kill switch at the head did, without a stage of its own between the
    /// queue and the next stage on every message.
    /// </summary>
    /// <remarks>
    /// The reading follows <c>Akka.Streams.Implementation.ChannelSourceLogic</c>: read while there is
    /// demand, wait asynchronously when the queue is empty, complete when the queue completes.
    /// </remarks>
    internal sealed class OutboundQueueSource : GraphStage<SourceShape<IOutboundEnvelope>>
    {
        private readonly ChannelReader<IOutboundEnvelope> _reader;
        private readonly Task<Exception?> _stop;
        private readonly TaskCompletionSource<Done> _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <param name="reader">The queue this chain reads.</param>
        /// <param name="stop">
        /// Completes when the run stops: with the reason to fail with, or <see langword="null"/> to
        /// complete instead.
        /// </param>
        public OutboundQueueSource(ChannelReader<IOutboundEnvelope> reader, Task<Exception?> stop)
        {
            _reader = reader;
            _stop = stop;
            Shape = new SourceShape<IOutboundEnvelope>(Out);
        }

        public Outlet<IOutboundEnvelope> Out { get; } = new("OutboundQueueSource.out");

        public override SourceShape<IOutboundEnvelope> Shape { get; }

        /// <summary>Completes once the source has stopped and reads the queue no more.</summary>
        public Task Stopped => _stopped.Task;

        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this);

        private sealed class Logic : OutGraphStageLogic
        {
            private readonly OutboundQueueSource _stage;
            private readonly ChannelReader<IOutboundEnvelope> _reader;
            private readonly Action _onDataAvailable;
            private readonly Action _onNoMoreData;
            private readonly Action<Exception?> _onEnd;
            private readonly Wakeups _wakeups;
            private readonly CancellationTokenSource _unregister = new();

            // The stop, the queue's completion and a failed wait can each end the stage; the first wins.
            private bool _ending;

            public Logic(OutboundQueueSource stage) : base(stage.Shape)
            {
                _stage = stage;
                _reader = stage._reader;
                _onDataAvailable = GetAsyncCallback(ReadOrWait);
                _onNoMoreData = GetAsyncCallback(() => End(null));
                _onEnd = GetAsyncCallback<Exception?>(End);
                _wakeups = new Wakeups(this);
                SetHandler(stage.Out, this);
            }

            public override void PreStart()
            {
                // TaskScheduler.Default: the logic is built on the materializing thread, which may be
                // running on an actor's task scheduler; a continuation queued there is lost when that
                // actor stops.
                _stage._stop.ContinueWith(static (t, state) => ((Action<Exception?>)state!)(t.Result), _onEnd,
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

                // The queue completes only at shutdown, and it lives as long as the association, so this
                // is unregistered in PostStop. Without it a completed queue would go unnoticed while
                // nothing below pulls (the handshake stage holding an element, a connection in backoff).
                _reader.Completion.ContinueWith(static (t, state) => ((Wakeups)state!).QueueCompleted(t), _wakeups,
                    _unregister.Token, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            public override void PostStop()
            {
                // Nothing the association's queue holds may keep this run's graph reachable: a wait left
                // pending and the completion watch now reach only the detached wake-ups.
                _wakeups.Detach();
                _unregister.Cancel();
                _unregister.Dispose();
                _stage._stopped.TrySetResult(Done.Instance);
            }

            public override void OnPull() => ReadOrWait();

            private void ReadOrWait()
            {
                if (_reader.TryRead(out var element))
                    Push(_stage.Out, element);
                else
                    WaitForData();
            }

            private void End(Exception? reason)
            {
                if (_ending)
                    return;

                _ending = true;

                if (reason is null)
                    CompleteStage();
                else
                    FailStage(reason);
            }

            private void WaitForData()
            {
                var wait = _reader.WaitToReadAsync();
                if (wait.IsCompletedSuccessfully)
                {
                    if (!wait.GetAwaiter().GetResult())
                    {
                        End(null);
                        return;
                    }

                    if (_reader.TryRead(out var element))
                    {
                        Push(_stage.Out, element);
                        return;
                    }

                    wait = _reader.WaitToReadAsync();
                }

                _wakeups.Await(wait);
            }

            private void Woken(bool dataAvailable, Exception? failure)
            {
                if (failure is not null) _onEnd(failure);
                else if (dataAvailable) _onDataAvailable();
                else _onNoMoreData();
            }

            /// <summary>
            /// What the queue holds on to between runs: the continuation of a pending wait and the
            /// completion watch. It reaches the stage logic only until the stage stops.
            /// </summary>
            private sealed class Wakeups
            {
                private readonly Action _onWaitCompleted;
                private Logic? _logic;

                // The pending wait; written before its continuation is registered, read once by it.
                private ValueTask<bool> _pendingWait;

                public Wakeups(Logic logic)
                {
                    _logic = logic;
                    _onWaitCompleted = OnWaitCompleted;
                }

                public void Detach() => Volatile.Write(ref _logic, null);

                public void Await(ValueTask<bool> wait)
                {
                    _pendingWait = wait;
                    wait.ConfigureAwait(false).GetAwaiter().OnCompleted(_onWaitCompleted);
                }

                public void QueueCompleted(Task completion)
                {
                    Exception? failure = completion.Exception;
                    if (failure is null && completion.IsCanceled)
                        failure = new TaskCanceledException(completion);
                    if (Volatile.Read(ref _logic) is { } logic)
                        logic._onEnd(failure);
                }

                private void OnWaitCompleted()
                {
                    // The result is taken even after a detach: the channel reuses its waiter only once
                    // the result of the last wait has been taken.
                    var wait = _pendingWait;
                    _pendingWait = default;
                    var dataAvailable = false;
                    Exception? failure = null;
                    if (wait.IsCompletedSuccessfully)
                        dataAvailable = wait.Result;
                    else
                    {
                        var task = wait.AsTask();
                        if (task.Exception is { } exception) failure = exception;
                        else if (task.IsCanceled) failure = new TaskCanceledException(task);
                        else dataAvailable = task.Result;
                    }

                    Volatile.Read(ref _logic)?.Woken(dataAvailable, failure);
                }
            }
        }
    }
}
