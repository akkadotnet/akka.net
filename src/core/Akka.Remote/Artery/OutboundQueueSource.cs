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
            private readonly Action<Exception> _onReadFailure;
            private readonly Action _onWaitCompleted;
            private ValueTask<bool> _pendingWait;

            // The stop, the queue's completion and a failed wait can each end the stage; the first wins.
            private bool _ending;

            public Logic(OutboundQueueSource stage) : base(stage.Shape)
            {
                _stage = stage;
                _reader = stage._reader;
                _onDataAvailable = GetAsyncCallback(ReadOrWait);
                _onNoMoreData = GetAsyncCallback(() => End(null));
                _onReadFailure = GetAsyncCallback<Exception>(End);
                _onWaitCompleted = OnWaitCompleted;
                SetHandler(stage.Out, this);
            }

            public override void PreStart()
            {
                var onStop = GetAsyncCallback<Exception?>(End);
                var onQueueComplete = GetAsyncCallback<Exception?>(End);

                // TaskScheduler.Default: the logic is built on the materializing thread, which may be
                // running on an actor's task scheduler; a continuation queued there is lost when that
                // actor stops.
                _stage._stop.ContinueWith(t => onStop(t.Result),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                _reader.Completion.ContinueWith(t =>
                    {
                        if (t.Exception is { } failure) onQueueComplete(failure);
                        else if (t.IsCanceled) onQueueComplete(new TaskCanceledException(t));
                        else onQueueComplete(null);
                    },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            public override void PostStop() => _stage._stopped.TrySetResult(Done.Instance);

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

                _pendingWait = wait;
                wait.ConfigureAwait(false).GetAwaiter().OnCompleted(_onWaitCompleted);
            }

            private void OnWaitCompleted()
            {
                var wait = _pendingWait;
                _pendingWait = default;
                if (wait.IsCompletedSuccessfully)
                {
                    if (wait.Result) _onDataAvailable();
                    else _onNoMoreData();
                    return;
                }

                var task = wait.AsTask();
                if (task.Exception is { } failure) _onReadFailure(failure);
                else if (task.IsCanceled) _onReadFailure(new TaskCanceledException(task));
                else if (task.Result) _onDataAvailable();
                else _onNoMoreData();
            }
        }
    }
}
