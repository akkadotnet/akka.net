//-----------------------------------------------------------------------
// <copyright file="ChannelSources.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Akka.Streams.Stage;
using Akka.Util.Internal;

#nullable enable

namespace Akka.Streams.Implementation
{
    sealed class ChannelSourceLogic<T> : OutGraphStageLogic
    {
        private readonly Outlet<T> _outlet;
        private readonly ChannelReader<T> _reader;
        private readonly Action<bool> _onValueRead;
        private readonly Action _onDataAvailable;
        private readonly Action _onNoMoreData;
        private readonly Action<Exception> _onValueReadFailure;
        private readonly Action<Exception?> _onReaderComplete;
        private readonly Action _onWaitCompleted;
        // The pending WaitToReadAsync; written before its continuation is registered, read once by it.
        private ValueTask<bool> _pendingWait;

        // Flag to prevent race condition between OnReaderComplete and OnValueRead
        // when channel completion and WaitToReadAsync fire simultaneously (issue #7940)
        private int _completing;

        public ChannelSourceLogic(SourceShape<T> source, Outlet<T> outlet,
            ChannelReader<T> reader) : base(source)
        {
            _outlet = outlet;
            _reader = reader;
            _onValueRead = GetAsyncCallback<bool>(OnValueRead);
            // Argument-free callbacks: the per-wait bool would otherwise be boxed on every invocation.
            _onDataAvailable = GetAsyncCallback(() => OnValueRead(true));
            _onNoMoreData = GetAsyncCallback(() => OnValueRead(false));
            _onValueReadFailure =
                GetAsyncCallback<Exception>(OnValueReadFailure);
            _onReaderComplete = GetAsyncCallback<Exception?>(OnReaderComplete);
            _onWaitCompleted = OnWaitCompleted;
            // TaskScheduler.Default: the logic is built on the materializing thread, which may be
            // running on an actor's task scheduler; a continuation queued there is lost when that
            // actor stops.
            _reader.Completion.ContinueWith(t =>
            {
                if (t.Exception is { } failure) _onReaderComplete(failure.UnwrapSingle());
                else if (t.IsCanceled)
                    _onReaderComplete(new TaskCanceledException(t));
                else _onReaderComplete(null);
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

            SetHandler(_outlet, this);
        }

        private void OnReaderComplete(Exception? reason)
        {
            // Use atomic compare-exchange to ensure only one completion path runs
            // This prevents race with OnValueRead when both fire simultaneously
            if (Interlocked.CompareExchange(ref _completing, 1, 0) != 0)
                return; // Already completing from another path

            if (reason is null)
                CompleteStage();
            else
                FailStage(reason);
        }

        private void OnValueReadFailure(Exception reason)
        {
            // Use atomic compare-exchange to ensure only one completion path runs
            if (Interlocked.CompareExchange(ref _completing, 1, 0) != 0)
                return; // Already completing from another path

            FailStage(reason);
        }

        private void OnValueRead(bool dataAvailable)
        {
            if (!dataAvailable)
            {
                OnNoMoreData();
                return;
            }

            if (_reader.TryRead(out var element))
                Push(_outlet, element);
            else
                // data was signalled, but a competing reader of the same channel took it: the channel is
                // still open, so wait again instead of treating this as the end of the data
                WaitForData();
        }

        private void OnNoMoreData()
        {
            // Use atomic compare-exchange to ensure only one completion path runs
            // This prevents race with OnReaderComplete when both fire simultaneously
            if (Interlocked.CompareExchange(ref _completing, 1, 0) != 0)
                return; // Already completing from another path

            CompleteStage();
        }

        public override void OnPull()
        {
            if (_reader.TryRead(out var element))
                Push(_outlet, element);
            else
                WaitForData();
        }

        /// <summary>
        /// Waits until the reader signals data or the end of the data. Only a <c>false</c> result of
        /// <see cref="ChannelReader{T}.WaitToReadAsync"/> (or the reader's completion) ends the stream:
        /// <c>true</c> followed by a failed <see cref="ChannelReader{T}.TryRead"/> just means another
        /// reader won the race for the item.
        /// </summary>
        private void WaitForData()
        {
            var continuation = _reader.WaitToReadAsync();
            if (continuation.IsCompletedSuccessfully)
            {
                if (!continuation.GetAwaiter().GetResult())
                {
                    OnNoMoreData();
                    return;
                }

                if (_reader.TryRead(out var element))
                {
                    Push(_outlet, element);
                    return;
                }

                // Lost the race to a competing reader: wait again. Retrying asynchronously (the continuation
                // re-enters through an async callback) keeps a contended reader from spinning the stage.
                continuation = _reader.WaitToReadAsync();
            }

            // Await the ValueTask directly with a cached continuation instead of
            // AsTask().ContinueWith(...), which allocates two tasks per wait.
            _pendingWait = continuation;
            continuation.ConfigureAwait(false).GetAwaiter().OnCompleted(_onWaitCompleted);
        }

        private void OnWaitCompleted()
        {
            var continuation = _pendingWait;
            _pendingWait = default;
            if (continuation.IsCompletedSuccessfully)
            {
                if (continuation.Result) _onDataAvailable();
                else _onNoMoreData();
            }
            else
                ContinueAsyncRead(continuation.AsTask());
        }

        private void ContinueAsyncRead(Task<bool> t)
        {
            if (t.Exception is { } failure)
                _onValueReadFailure(failure.UnwrapSingle());
            else if (t.IsCanceled)
                _onValueReadFailure(new TaskCanceledException(t));
            else
                _onValueRead(t.Result);
        }
    }

    internal sealed class ChannelReaderWithMaterializedWriterSource<T> :
        GraphStageWithMaterializedValue<SourceShape<T>, ChannelWriter<T>>
    {
        private readonly int _bufferSize;
        private readonly bool _singleWriter;
        private readonly BoundedChannelFullMode _fullMode;

        public ChannelReaderWithMaterializedWriterSource(int bufferSize,
            bool singleWriter = false,
            BoundedChannelFullMode fullMode = BoundedChannelFullMode.Wait)
        {
            _bufferSize = bufferSize;
            _singleWriter = singleWriter;
            _fullMode = fullMode;
            Outlet = new Outlet<T>("channelReader.out");
            Shape = new SourceShape<T>(Outlet);
        }

        public Outlet<T> Outlet { get; }
        public override SourceShape<T> Shape { get; }

        public override ILogicAndMaterializedValue<ChannelWriter<T>>
            CreateLogicAndMaterializedValue(
                Attributes inheritedAttributes)
        {

            var channel = Channel.CreateBounded<T>(
                new BoundedChannelOptions(_bufferSize)
                {
                    SingleWriter = _singleWriter,
                    AllowSynchronousContinuations = false,
                    SingleReader = true,
                    FullMode = _fullMode
                });
            return new LogicAndMaterializedValue<ChannelWriter<T>>(
                new ChannelSourceLogic<T>(this.Shape, this.Outlet,
                    channel.Reader), channel);
        }
    }

    internal sealed class ChannelReaderSource<T> : GraphStage<SourceShape<T>>
    {

        private readonly ChannelReader<T> _reader;

        public ChannelReaderSource(ChannelReader<T> reader)
        {
            _reader = reader;
            Outlet = new Outlet<T>("channelReader.out");
            Shape = new SourceShape<T>(Outlet);
        }

        public Outlet<T> Outlet { get; }
        public override SourceShape<T> Shape { get; }

        protected override GraphStageLogic
            CreateLogic(Attributes inheritedAttributes) =>
            new ChannelSourceLogic<T>(Shape, Outlet, _reader);
    }
}
