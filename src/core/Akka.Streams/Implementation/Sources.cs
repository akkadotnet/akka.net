//-----------------------------------------------------------------------
// <copyright file="Sources.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Channels;
using System.Threading.Tasks;
using Akka.Annotations;
using Akka.Event;
using Akka.Pattern;
using Akka.Streams.Dsl;
using Akka.Streams.Implementation.Fusing;
using Akka.Streams.Implementation.Stages;
using Akka.Streams.Stage;
using Akka.Streams.Supervision;
using Akka.Util;
using Akka.Util.Internal;
using Debug = System.Diagnostics.Debug;

namespace Akka.Streams.Implementation
{
    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="TOut">The type of elements offered to and emitted by the queue source.</typeparam>
    #nullable enable
    [InternalApi]
    public sealed class QueueSource<TOut> : GraphStageWithMaterializedValue<SourceShape<TOut>, ISourceQueueWithComplete<TOut>>
    {
        #region internal classes

        /// <summary>
        /// Marker interface for messages submitted to the queue source's stage logic.
        /// </summary>
        public interface IInput { }

        /// <summary>
        /// Represents an element offer and the task that receives its queue offer result.
        /// </summary>
        /// <typeparam name="T">The type of the offered element.</typeparam>
        internal sealed class Offer<T> : IInput
        {
            /// <summary>
            /// Creates an element offer with its completion source.
            /// </summary>
            /// <param name="element">The element being offered.</param>
            /// <param name="completionSource">Completes with the result of the offer.</param>
            public Offer(T element, TaskCompletionSource<IQueueOfferResult> completionSource)
            {
                Element = element;
                CompletionSource = completionSource;
            }

            /// <summary>
            /// The element being offered.
            /// </summary>
            public T Element { get; }

            /// <summary>
            /// Completes with the result of the offer.
            /// </summary>
            public TaskCompletionSource<IQueueOfferResult> CompletionSource { get; }
        }

        /// <summary>
        /// Represents a request to complete the queue source after accepted elements have been emitted.
        /// </summary>
        internal sealed class Completion : IInput
        {
            /// <summary>
            /// The singleton completion request.
            /// </summary>
            public static Completion Instance { get; } = new();

            private Completion()
            {
            }
        }

        /// <summary>
        /// Represents a request to fail the queue source.
        /// </summary>
        internal sealed class Failure : IInput
        {
            /// <summary>
            /// Creates a failure request.
            /// </summary>
            /// <param name="ex">The failure to signal.</param>
            public Failure(Exception ex)
            {
                Ex = ex;
            }

            /// <summary>
            /// The failure to signal.
            /// </summary>
            public Exception Ex { get; }
        }

        /// <summary>
        /// INTERNAL API
        /// </summary>
        internal sealed class CancelOffer : IInput
        {
            /// <summary>
            /// INTERNAL API
            /// </summary>
            /// <param name="target">The offer to cancel if it is still pending.</param>
            /// <param name="cancellationToken">The token that canceled the offer.</param>
            public CancelOffer(Offer<TOut> target, CancellationToken cancellationToken)
            {
                Target = target;
                CancellationToken = cancellationToken;
            }

            /// <summary>
            /// INTERNAL API
            /// </summary>
            public Offer<TOut> Target { get; }

            /// <summary>
            /// INTERNAL API
            /// </summary>
            public CancellationToken CancellationToken { get; }
        }

        #endregion

        private sealed class Logic : GraphStageLogicWithCallbackWrapper<IInput>, IOutHandler
        {
            private readonly TaskCompletionSource<object> _completion;
            private readonly QueueSource<TOut> _stage;
            private IBuffer<TOut>? _buffer;
            private Offer<TOut>? _pendingOffer;
            private bool _terminating;

            public Logic(QueueSource<TOut> stage, TaskCompletionSource<object> completion) : base(stage.Shape)
            {
                _completion = completion;
                _stage = stage;

                SetHandler(stage.Out, this);
            }

            public void OnPull()
            {
                if (_buffer is null)
                {
                    if (_pendingOffer != null)
                    {
                        Push(_stage.Out, _pendingOffer.Element);
                        _pendingOffer.CompletionSource.NonBlockingTrySetResult(QueueOfferResult.Enqueued.Instance);
                        _pendingOffer = null;
                        if (_terminating)
                        {
                            _completion.SetResult(new object());
                            CompleteStage();
                        }
                    }
                }
                else
                {
                    if (_buffer.NonEmpty)
                    {
                        Push(_stage.Out, _buffer.Dequeue());
                        if (_pendingOffer != null)
                        {
                            EnqueueAndSuccess(_pendingOffer);
                            _pendingOffer = null;
                        }
                    }
                    if (_terminating && _buffer.IsEmpty)
                    {
                        _completion.SetResult(new object());
                        CompleteStage();
                    }
                }
            }

            public void OnDownstreamFinish(Exception cause)
            {
                if (_pendingOffer != null)
                {
                    _pendingOffer.CompletionSource.NonBlockingTrySetResult(QueueOfferResult.QueueClosed.Instance);
                    _pendingOffer = null;
                }
                _terminating = true;
                _completion.SetResult(new object());
                CompleteStage();
            }

            public override void PreStart()
            {
                if (_stage._maxBuffer > 0)
                    _buffer = Buffer.Create<TOut>(_stage._maxBuffer, Materializer);
                InitCallback(Callback());
            }

            public override void PostStop()
            {
                var exception = new StreamDetachedException();
                if (_completion.TrySetException(exception))
                {
                    // See #8210: Source.Queue can fault this internal task even when WatchCompletionAsync() was never called.
                    // Observe the fault here so shutdown does not leak an UnobservedTaskException.
                    _ = _completion.Task.Exception;
                }
                StopCallback(input =>
                {
                    if (!(input is Offer<TOut> offer)) return;
                    var promise = offer.CompletionSource;
                    promise.NonBlockingTrySetException(exception);
                });
            }

            private void EnqueueAndSuccess(Offer<TOut> offer)
            {
                Debug.Assert(_buffer != null, nameof(_buffer) + " != null");
                
                _buffer!.Enqueue(offer.Element);
                offer.CompletionSource.NonBlockingTrySetResult(QueueOfferResult.Enqueued.Instance);
            }

            private void BufferElement(Offer<TOut> offer)
            {
                Debug.Assert(_buffer != null, nameof(_buffer) + " != null");
                
                if (!_buffer!.IsFull)
                    EnqueueAndSuccess(offer);
                else
                {
                    switch (_stage._overflowStrategy)
                    {
                        case OverflowStrategy.DropHead:
                            _buffer.DropHead();
                            EnqueueAndSuccess(offer);
                            break;
                        case OverflowStrategy.DropTail:
                            _buffer.DropTail();
                            EnqueueAndSuccess(offer);
                            break;
                        case OverflowStrategy.DropBuffer:
                            _buffer.Clear();
                            EnqueueAndSuccess(offer);
                            break;
                        case OverflowStrategy.DropNew:
                            offer.CompletionSource.NonBlockingTrySetResult(QueueOfferResult.Dropped.Instance);
                            break;
                        case OverflowStrategy.Fail:
                            var bufferOverflowException =
                                new BufferOverflowException($"Buffer overflow (max capacity was: {_stage._maxBuffer})!");
                            offer.CompletionSource.NonBlockingTrySetResult(new QueueOfferResult.Failure(bufferOverflowException));
                            _terminating = true;
                            _completion.SetException(bufferOverflowException);
                            FailStage(bufferOverflowException);
                            break;
                        case OverflowStrategy.Backpressure:
                            if (_pendingOffer != null)
                                offer.CompletionSource.NonBlockingTrySetException(
                                    new IllegalStateException(
                                        "You have to wait for previous offer to be resolved to send another request."));
                            else
                                _pendingOffer = offer;
                            break;
                        default:
                            throw new IndexOutOfRangeException($"Unknown {nameof(OverflowStrategy)}: {_stage._overflowStrategy}");
                    }
                }
            }

            private Action<IInput> Callback()
            {
                return GetAsyncCallback<IInput>(
                    input =>
                    {
                        if (input is Offer<TOut> offer)
                        {
                            if (_terminating)
                            {
                                offer.CompletionSource.NonBlockingTrySetResult(QueueOfferResult.Dropped.Instance);
                                return;
                            }

                            if (_buffer is not null)
                            {
                                BufferElement(offer);
                                if (IsAvailable(_stage.Out))
                                    Push(_stage.Out, _buffer.Dequeue());
                            }
                            else if (IsAvailable(_stage.Out))
                            {
                                Push(_stage.Out, offer.Element);
                                offer.CompletionSource.NonBlockingTrySetResult(QueueOfferResult.Enqueued.Instance);
                            }
                            else if (_pendingOffer == null)
                                _pendingOffer = offer;
                            else
                            {
                                switch (_stage._overflowStrategy)
                                {
                                    case OverflowStrategy.DropHead:
                                    case OverflowStrategy.DropBuffer:
                                        _pendingOffer.CompletionSource.NonBlockingTrySetResult(QueueOfferResult.Dropped.Instance);
                                        _pendingOffer = offer;
                                        break;
                                    case OverflowStrategy.DropTail:
                                    case OverflowStrategy.DropNew:
                                        offer.CompletionSource.NonBlockingTrySetResult(QueueOfferResult.Dropped.Instance);
                                        break;
                                    case OverflowStrategy.Backpressure:
                                        offer.CompletionSource.NonBlockingTrySetException(
                                            new IllegalStateException(
                                                "You have to wait for previous offer to be resolved to send another request"));
                                        break;
                                    case OverflowStrategy.Fail:
                                        var bufferOverflowException =
                                            new BufferOverflowException(
                                                $"Buffer overflow (max capacity was: {_stage._maxBuffer})!");
                                        offer.CompletionSource.NonBlockingTrySetResult(new QueueOfferResult.Failure(bufferOverflowException));
                                        _terminating = true;
                                        _completion.SetException(bufferOverflowException);
                                        FailStage(bufferOverflowException);
                                        break;
                                    default:
                                        throw new ArgumentOutOfRangeException();
                                }
                            }
                        }

                        if (input is Completion)
                        {
                            if (_buffer is not null && _buffer.NonEmpty || _pendingOffer != null)
                                _terminating = true;
                            else
                            {
                                _completion.SetResult(new object());
                                CompleteStage();
                            }
                        }

                        if (input is Failure failure)
                        {
                            _terminating = true;
                            _completion.SetException(failure.Ex);
                            FailStage(failure.Ex);
                        }

                        if (input is CancelOffer cancelOffer)
                        {
                            if (!_terminating && _pendingOffer != null && ReferenceEquals(_pendingOffer, cancelOffer.Target))
                            {
                                _pendingOffer.CompletionSource.NonBlockingTrySetCanceled(cancelOffer.CancellationToken);
                                _pendingOffer = null;
                            }
                        }
                    });
            }

            internal void Invoke(IInput offer) => InvokeCallbacks(offer);
        }

        /// <summary>
        /// Exposes the queue stage's offer and completion operations to the materialized stream API.
        /// </summary>
        public sealed class Materialized : ISourceQueueWithComplete<TOut>
        {
            private readonly Action<IInput> _invokeLogic;
            private readonly TaskCompletionSource<object> _completion;

            /// <summary>
            /// Creates the materialized queue operations backed by stage callbacks and a completion task.
            /// </summary>
            /// <param name="invokeLogic">Sends queue inputs to the stage logic.</param>
            /// <param name="completion">Completes when the stream completes, fails, or detaches.</param>
            public Materialized(Action<IInput> invokeLogic, TaskCompletionSource<object> completion)
            {
                _invokeLogic = invokeLogic;
                _completion = completion;
            }

            /// <summary>
            /// Offers an element to the queue without a cancellation token.
            /// </summary>
            /// <param name="element">The element to offer.</param>
            /// <returns>A task that completes with an enqueue, drop, closed-queue, or failure result; the task may also fault if an offer cannot be accepted.</returns>
            public Task<IQueueOfferResult> OfferAsync(TOut element)
                => OfferAsync(element, CancellationToken.None);

            /// <summary>
            /// Cancellable variant of <see cref="OfferAsync(TOut)"/>.
            /// </summary>
            /// <param name="element">Element to send to a stream.</param>
            /// <param name="cancellationToken">Token used to cancel a pending offer.</param>
            /// <returns>A task that completes with the offer result, fails, or is canceled.</returns>
            public Task<IQueueOfferResult> OfferAsync(TOut element, CancellationToken cancellationToken)
            {
                if (cancellationToken.IsCancellationRequested)
                    return Task.FromCanceled<IQueueOfferResult>(cancellationToken);

                var promise = TaskEx.NonBlockingTaskCompletionSource<IQueueOfferResult>(); // new TaskCompletionSource<IQueueOfferResult>();
                var offer = new Offer<TOut>(element, promise);
                _invokeLogic(offer);

                if (cancellationToken.CanBeCanceled)
                {
                    var registration = cancellationToken.Register(() => _invokeLogic(new CancelOffer(offer, cancellationToken)));
                    promise.Task.ContinueWith(_ => registration.Dispose(), TaskContinuationOptions.ExecuteSynchronously);
                }

                return promise.Task;
            }

            /// <summary>
            /// Returns the task that completes when the queue source terminates. It succeeds after normal completion or downstream cancellation and faults if the source fails or detaches.
            /// </summary>
            /// <returns>The queue source's termination task.</returns>
            public Task WatchCompletionAsync() => _completion.Task;

            /// <summary>
            /// Requests normal completion after queued and pending offers have been handled.
            /// </summary>
            public void Complete() => _invokeLogic(Completion.Instance);

            /// <summary>
            /// Requests failure of the queue source with the supplied exception.
            /// </summary>
            /// <param name="ex">The failure to signal.</param>
            public void Fail(Exception ex) => _invokeLogic(new Failure(ex));
        }

        private readonly int _maxBuffer;
        private readonly OverflowStrategy _overflowStrategy;

        /// <summary>
        /// Creates a queue source with the specified buffer capacity and overflow policy.
        /// </summary>
        /// <param name="maxBuffer">The maximum number of elements buffered when positive; zero disables the element buffer.</param>
        /// <param name="overflowStrategy">The policy used when the buffer is full.</param>
        public QueueSource(int maxBuffer, OverflowStrategy overflowStrategy)
        {
            _maxBuffer = maxBuffer;
            _overflowStrategy = overflowStrategy;
            Shape = new SourceShape<TOut>(Out);
        }

        /// <summary>
        /// The outlet that emits offered elements.
        /// </summary>
        public Outlet<TOut> Out { get; } = new("queueSource.out");

        /// <summary>
        /// The source shape containing <see cref="Out"/>.
        /// </summary>
        public override SourceShape<TOut> Shape { get; }

        /// <summary>
        /// Creates stage logic and a materialized queue for offering elements and observing source termination.
        /// </summary>
        /// <param name="inheritedAttributes">The attributes inherited by the stage.</param>
        /// <returns>The stage logic and its source queue.</returns>
        public override ILogicAndMaterializedValue<ISourceQueueWithComplete<TOut>> CreateLogicAndMaterializedValue(Attributes inheritedAttributes)
        {
            var completion = TaskEx.NonBlockingTaskCompletionSource<object>();
            var logic = new Logic(this, completion);
            return new LogicAndMaterializedValue<ISourceQueueWithComplete<TOut>>(logic, new Materialized(t => logic.Invoke(t), completion));
        }
    }
    #nullable restore

    /// <summary>
    /// INTERNAL API
    /// </summary>
    [InternalApi]
    public sealed class UnfoldResourceSource<TOut, TSource> : GraphStage<SourceShape<TOut>>
    {
        #region Logic

        private sealed class Logic : OutGraphStageLogic
        {
            private readonly UnfoldResourceSource<TOut, TSource> _stage;
            private readonly Lazy<Decider> _decider;
            private TSource _blockingStream;
            private bool _open;

            public Logic(UnfoldResourceSource<TOut, TSource> stage, Attributes inheritedAttributes) : base(stage.Shape)
            {
                _stage = stage;
                _decider = new Lazy<Decider>(() =>
                {
                    var strategy = inheritedAttributes.GetAttribute<ActorAttributes.SupervisionStrategy>(null);
                    return strategy != null ? strategy.Decider : Deciders.StoppingDecider;
                });

                SetHandler(stage.Out, this);
            }

            public override void OnPull()
            {
                var stop = false;
                while (!stop)
                {
                    try
                    {
                        var data = _stage._readData(_blockingStream);
                        if (data.HasValue)
                            Push(_stage.Out, data.Value);
                        else
                            CloseStage();

                        break;
                    }
                    catch (Exception ex)
                    {
                        var directive = _decider.Value(ex);
                        switch (directive)
                        {
                            case Directive.Stop:
                                _open = false;
                                _stage._close(_blockingStream);
                                FailStage(ex);
                                stop = true;
                                break;
                            case Directive.Restart:
                                RestartState();
                                break;
                            case Directive.Resume:
                                break;
                            default:
                                throw new ArgumentOutOfRangeException();
                        }
                    }
                }
            }

            public override void OnDownstreamFinish(Exception cause) => CloseStage();

            public override void PreStart()
            {
                _blockingStream = _stage._create();
                _open = true;
            }

            private void RestartState()
            {
                _open = false;
                _stage._close(_blockingStream);
                _blockingStream = _stage._create();
                _open = true;
            }

            private void CloseStage()
            {
                try
                {
                    _stage._close(_blockingStream);
                    _open = false;
                    CompleteStage();
                }
                catch (Exception ex)
                {
                    FailStage(ex);
                }
            }

            public override void PostStop()
            {
                if (_open)
                    _stage._close(_blockingStream);
            }
        }

        #endregion

        private readonly Func<TSource> _create;
        private readonly Func<TSource, Option<TOut>> _readData;
        private readonly Action<TSource> _close;


        /// <summary>
        /// Creates a source that opens a resource, reads elements on demand, and closes the resource when reading ends
        /// or the stream stops.
        /// </summary>
        /// <param name="create">Opens and returns the resource used for reading.</param>
        /// <param name="readData">Reads the next element, or returns <see cref="Option{T}.None"/> when the resource is exhausted.</param>
        /// <param name="close">Closes a resource opened by <paramref name="create"/>.</param>
        public UnfoldResourceSource(Func<TSource> create, Func<TSource, Option<TOut>> readData, Action<TSource> close)
        {
            _create = create;
            _readData = readData;
            _close = close;

            Shape = new SourceShape<TOut>(Out);
        }

        /// <summary>
        /// The default attributes for this resource source.
        /// </summary>
        protected override Attributes InitialAttributes { get; } = DefaultAttributes.UnfoldResourceSource;

        /// <summary>
        /// The outlet that emits values read from the resource.
        /// </summary>
        public Outlet<TOut> Out { get; } = new("UnfoldResourceSource.out");

        /// <summary>
        /// The source shape containing <see cref="Out"/>.
        /// </summary>
        public override SourceShape<TOut> Shape { get; }

        /// <summary>
        /// Creates stage logic that opens the resource at startup, reads on demand, and applies the inherited
        /// supervision strategy to read failures.
        /// </summary>
        /// <param name="inheritedAttributes">The attributes used to select the supervision strategy.</param>
        /// <returns>The stage logic for this source.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this, inheritedAttributes);

        /// <summary>
        /// Returns the diagnostic name of this source.
        /// </summary>
        /// <returns><c>UnfoldResourceSource</c>.</returns>
        public override string ToString() => "UnfoldResourceSource";
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="TOut">The type of elements read from the resource.</typeparam>
    /// <typeparam name="TSource">The type representing the asynchronously opened resource.</typeparam>
    [InternalApi]
    public sealed class UnfoldResourceSourceAsync<TOut, TSource> : GraphStage<SourceShape<TOut>>
    {
        #region Logic

        private sealed class Logic : OutGraphStageLogic
        {
            private readonly UnfoldResourceSourceAsync<TOut, TSource> _stage;
            private readonly Lazy<Decider> _decider;
            private readonly Lazy<IAsyncCallback<Try<TSource>>> _createdCallback;
            private Option<TSource> _state = Option<TSource>.None;

            public Logic(UnfoldResourceSourceAsync<TOut, TSource> stage, Attributes inheritedAttributes)
                : base(stage.Shape)
            {
                _stage = stage;
                _decider = new Lazy<Decider>(() =>
                {
                    var strategy = inheritedAttributes.GetAttribute<ActorAttributes.SupervisionStrategy>(null);
                    return strategy != null ? strategy.Decider : Deciders.StoppingDecider;
                });

                _createdCallback = new Lazy<IAsyncCallback<Try<TSource>>>(() =>
                    GetTypedAsyncCallback<Try<TSource>>(resource =>
                    {
                        if (resource.IsSuccess)
                        {
                            _state = resource.Success;
                            if (IsAvailable(_stage.Out)) OnPull();
                        }
                        else FailStage(resource.Failure.Value);
                    }));

                SetHandler(_stage.Out, this);
            }

            private IAsyncCallback<Try<TSource>> CreatedCallback => _createdCallback.Value;

            private void ErrorHandler(Exception ex)
            {
                switch (_decider.Value(ex))
                {
                    case Directive.Stop:
                        FailStage(ex);
                        break;
                    case Directive.Restart:
                        try
                        {
                            RestartResource();
                        }
                        catch (Exception ex1)
                        {
                            FailStage(ex1);
                        }
                        break;
                    case Directive.Resume:
                        OnPull();
                        break;
                    default:
                        throw new ArgumentOutOfRangeException();
                }
            }

            private Action<Try<Option<TOut>>> ReadCallback => GetAsyncCallback<Try<Option<TOut>>>(read =>
            {
                if (read.IsSuccess)
                {
                    var data = read.Success.Value;
                    if (data.HasValue)
                    {
                        var some = data.Value;
                        Push(_stage.Out, some);
                    }
                    else
                    {
                        // end of resource reached, lets close it
                        if (_state.HasValue)
                            CloseResource(CompleteStage);
                        else
                        {
                            // cannot happen, but for good measure
                            throw new InvalidOperationException("Reached end of data but there is no open resource");
                        }
                    }
                }
                else ErrorHandler(read.Failure.Value);
            });

            public override void PreStart() => CreateResource();

            public override void OnPull()
            {
                if (_state.HasValue)
                {
                    try
                    {
                        var resource = _state.Value;
                        _stage._readData(resource).OnComplete(ReadCallback);
                    }
                    catch (Exception ex)
                    {
                        // Handled asynchronously, like a failed task, so that a resource that keeps throwing with a
                        // resuming decider does not recurse through ErrorHandler
                        ReadCallback(new Try<Option<TOut>>(ex));
                    }
                }
                else
                {
                    // we got a pull but there is no open resource, we are either
                    // currently creating/restarting then the read will be triggered when creating the
                    // resource completes, or shutting down and then the pull does not matter anyway
                }
            }

            public override void PostStop()
            {
                if (_state.HasValue)
                    _ = CloseAfterStop(_state.Value, Log);
            }

            // Stopping does not wait for the resource to close, and nobody else is left to see it fail
            private async Task CloseAfterStop(TSource resource, ILoggingAdapter log)
            {
                try
                {
                    await _stage._close(resource).ConfigureAwait(false);
                }
                catch (Exception ex) // including cancellation, and a close function that throws instead of returning a task
                {
                    LogCloseFailure(ex, log);
                }
            }

            private static void LogCloseFailure(Exception ex, ILoggingAdapter log)
                => log.Error(ex, "Failed to close the resource of a stopped UnfoldResourceAsync");

            private void RestartResource()
            {
                if (_state.HasValue)
                    CloseResource(CreateResource); // wait for the resource to close before restarting
                else
                    CreateResource();
            }

            private void CloseResource(Action onClosed)
            {
                var log = Log; // not safe to get from the callback below, which does not run inside the stage
                var closedCallback = GetTypedAsyncCallback<Try<Done>>(done =>
                {
                    if (done.IsSuccess) onClosed();
                    else FailStage(done.Failure.Value);
                });

                // cleared first, so that PostStop does not close the resource again if this throws
                var resource = _state.Value;
                _state = Option<TSource>.None;
                _stage._close(resource).OnComplete(done =>
                {
                    async Task InvokeCallback()
                    {
                        try
                        {
                            await closedCallback.InvokeWithFeedback(done);
                        }
                        catch (StreamDetachedException)
                        {
                            // stream stopped while the resource was closing, so the stage can no longer fail with the error
                            if (!done.IsSuccess)
                                LogCloseFailure(done.Failure.Value, log);
                        }
                    }

                    _ = InvokeCallback();
                });
            }

            private void CreateResource()
            {
                var log = Log; // not safe to get from the callback below, which does not run inside the stage
                _stage._create().OnComplete(resource =>
                {
                    // a Try holding null is neither a success nor a failure
                    if (!resource.IsSuccess && !resource.Failure.HasValue)
                        resource = new Try<TSource>(new InvalidOperationException("The create function of UnfoldResourceAsync returned null instead of a resource"));

                    async Task InvokeCallback()
                    {
                        try
                        {
                            await CreatedCallback.InvokeWithFeedback(resource);
                        }
                        catch (StreamDetachedException)
                        {
                            // stream stopped before created callback could be invoked, we need
                            // to close the resource if it is was opened, to not leak it
                            if (resource.IsSuccess)
                            {
                                await CloseAfterStop(resource.Success.Value, log);
                            }
                            else
                            {
                                // failed to open but stream is stopped already
                                throw resource.Failure.Value;
                            }
                        }
                    }

                    _ = InvokeCallback();
                });
            }
        }

        #endregion

        private readonly Func<Task<TSource>> _create;
        private readonly Func<TSource, Task<Option<TOut>>> _readData;
        private readonly Func<TSource, Task> _close;

        /// <summary>
        /// Creates a source that asynchronously opens a resource and reads elements on demand. It awaits the close
        /// task when reading ends; if the stage stops while the resource is open, it invokes the close function without
        /// awaiting its completion as part of stopping.
        /// </summary>
        /// <param name="create">Asynchronously opens and returns the resource used for reading.</param>
        /// <param name="readData">Asynchronously reads the next element, or returns <see cref="Option{T}.None"/> when exhausted.</param>
        /// <param name="close">Asynchronously closes a resource opened by <paramref name="create"/>.</param>
        public UnfoldResourceSourceAsync(Func<Task<TSource>> create, Func<TSource, Task<Option<TOut>>> readData, Func<TSource, Task> close)
        {
            _create = create;
            _readData = readData;
            _close = close;

            Shape = new SourceShape<TOut>(Out);
        }

        /// <summary>
        /// The default attributes for this asynchronous resource source.
        /// </summary>
        protected override Attributes InitialAttributes => DefaultAttributes.UnfoldResourceSourceAsync;

        /// <summary>
        /// The outlet that emits values read from the resource.
        /// </summary>
        public Outlet<TOut> Out { get; } = new("UnfoldResourceSourceAsync.out");

        /// <summary>
        /// The source shape containing <see cref="Out"/>.
        /// </summary>
        public override SourceShape<TOut> Shape { get; }

        /// <summary>
        /// Creates stage logic that opens and reads the resource asynchronously, applying the inherited supervision
        /// strategy to asynchronous read failures.
        /// </summary>
        /// <param name="inheritedAttributes">The attributes used to select the supervision strategy.</param>
        /// <returns>The stage logic for this source.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this, inheritedAttributes);

        /// <summary>
        /// Returns the diagnostic name of this source.
        /// </summary>
        /// <returns><c>UnfoldResourceSourceAsync</c>.</returns>
        public override string ToString() => "UnfoldResourceSourceAsync";
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="TOut">The type of elements read from the resource.</typeparam>
    /// <typeparam name="TCreateState">The type of state passed to the function that opens the resource.</typeparam>
    /// <typeparam name="TSource">The type representing the asynchronously opened resource.</typeparam>
    [InternalApi]
    public sealed class UnfoldResourceSourceValueTaskAsync<TOut, TCreateState, TSource> : GraphStage<SourceShape<TOut>>
    {
        #region Logic

        private sealed class Logic : PooledAwaitOutGraphStageLogic<Option<TOut>>
        {
            private readonly UnfoldResourceSourceValueTaskAsync<TOut, TCreateState, TSource> _stage;
            private readonly Lazy<Decider> _decider;
            private readonly IAsyncCallback<Try<TSource>> _createdCallback;
            private Option<TSource> _state = Option<TSource>.None;

            public Logic(UnfoldResourceSourceValueTaskAsync<TOut, TCreateState, TSource> stage, Attributes inheritedAttributes)
                : base(stage.Shape)
            {
                _stage = stage;
                _decider = new Lazy<Decider>(() =>
                {
                    var strategy = inheritedAttributes.GetAttribute<ActorAttributes.SupervisionStrategy>(null);
                    return strategy != null ? strategy.Decider : Deciders.StoppingDecider;
                });

                _createdCallback = GetTypedAsyncCallback<Try<TSource>>(resource =>
                {
                    if (resource.IsSuccess)
                    {
                        _state = resource.Success;
                        if (IsAvailable(_stage.Out)) OnPull();
                    }
                    else FailStage(resource.Failure.Value);
                });

                SetPooledCompletionCallback(OnRead);
                SetHandler(_stage.Out, this);
            }

            private void ErrorHandler(Exception ex)
            {
                switch (_decider.Value(ex))
                {
                    case Directive.Stop:
                        FailStage(ex);
                        break;
                    case Directive.Restart:
                        try
                        {
                            RestartResource();
                        }
                        catch (Exception ex1)
                        {
                            FailStage(ex1);
                        }
                        break;
                    case Directive.Resume:
                        OnPull();
                        break;
                    default:
                        throw new ArgumentOutOfRangeException();
                }
            }

            private void OnRead(SlimResult<Option<TOut>> read)
            {
                if (!read.IsSuccess())
                    ErrorHandler(read.Error);
                else if (read.Result.HasValue)
                    Push(_stage.Out, read.Result.Value);
                else if (_state.HasValue)
                    CloseResource(CompleteStage); // end of resource reached, lets close it
                else
                    // cannot happen, but for good measure
                    throw new InvalidOperationException("Reached end of data but there is no open resource");
            }

            public override void PreStart()
            {
                base.PreStart();
                CreateResource();
            }

            public override void OnPull()
            {
                if (_state.HasValue)
                {
                    ValueTask<Option<TOut>> task;
                    try
                    {
                        task = _stage._readData(_state.Value);
                    }
                    catch (Exception ex)
                    {
                        task = ValueTask.FromException<Option<TOut>>(ex);
                    }

                    // Failures always take the asynchronous path, so that a resource that keeps failing with a
                    // resuming decider does not recurse through ErrorHandler
                    if (task.IsCompletedSuccessfully)
                        OnRead(SlimResult<Option<TOut>>.FromValueTask(task));
                    else
                        SetContinuation(task);
                }
                else
                {
                    // we got a pull but there is no open resource, we are either
                    // currently creating/restarting then the read will be triggered when creating the
                    // resource completes, or shutting down and then the pull does not matter anyway
                }
            }

            public override void PostStop()
            {
                if (_state.HasValue)
                    _ = CloseAfterStop(_state.Value, Log);
            }

            // Stopping does not wait for the resource to close, but the task still has to be consumed: it may be
            // pooled, and nobody else is left to see it fail
            private async Task CloseAfterStop(TSource resource, ILoggingAdapter log)
            {
                try
                {
                    await _stage._close(resource).ConfigureAwait(false);
                }
                catch (Exception ex) // including cancellation
                {
                    LogCloseFailure(ex, log);
                }
            }

            private static void LogCloseFailure(Exception ex, ILoggingAdapter log)
                => log.Error(ex, "Failed to close the resource of a stopped UnfoldResourceValueTaskAsync");

            private void RestartResource()
            {
                if (_state.HasValue)
                    CloseResource(CreateResource); // wait for the resource to close before restarting
                else
                    CreateResource();
            }

            private void CloseResource(Action onClosed)
            {
                var closedCallback = GetTypedAsyncCallback<Try<Done>>(done =>
                {
                    if (done.IsSuccess) onClosed();
                    else FailStage(done.Failure.Value);
                });

                // if this throws the stage fails with the resource still open, and PostStop tries to close it again
                var closing = _stage._close(_state.Value);
                _state = Option<TSource>.None;
                _ = NotifyClosed(closing, closedCallback, Log);
            }

            private static async Task NotifyClosed(ValueTask closing, IAsyncCallback<Try<Done>> closedCallback, ILoggingAdapter log)
            {
                Try<Done> result;
                try
                {
                    await closing.ConfigureAwait(false);
                    result = new Try<Done>(Done.Instance);
                }
                catch (Exception ex) // including cancellation
                {
                    result = new Try<Done>(ex);
                }

                try
                {
                    await closedCallback.InvokeWithFeedback(result).ConfigureAwait(false);
                }
                catch (StreamDetachedException)
                {
                    // stream stopped while the resource was closing, so the stage can no longer fail with the error
                    if (!result.IsSuccess)
                        LogCloseFailure(result.Failure.Value, log);
                }
            }

            // the logger is taken here because NotifyCreated continues outside the stage, where getting it is not safe
            private void CreateResource() => _ = NotifyCreated(_stage._create(_stage._createState), Log);

            private async Task NotifyCreated(ValueTask<TSource> creating, ILoggingAdapter log)
            {
                Try<TSource> resource;
                try
                {
                    var created = await creating.ConfigureAwait(false);
                    // a Try holding null is neither a success nor a failure
                    resource = created is null
                        ? new Try<TSource>(new InvalidOperationException("The create function of UnfoldResourceValueTaskAsync returned null instead of a resource"))
                        : new Try<TSource>(created);
                }
                catch (Exception ex) // including cancellation
                {
                    resource = new Try<TSource>(ex);
                }

                try
                {
                    await _createdCallback.InvokeWithFeedback(resource).ConfigureAwait(false);
                }
                catch (StreamDetachedException)
                {
                    // stream stopped before created callback could be invoked, we need
                    // to close the resource if it is was opened, to not leak it
                    if (resource.IsSuccess)
                        await CloseAfterStop(resource.Success.Value, log).ConfigureAwait(false);
                }
            }
        }

        #endregion

        private readonly Func<TCreateState, ValueTask<TSource>> _create;
        private readonly Func<TSource, ValueTask<Option<TOut>>> _readData;
        private readonly Func<TSource, ValueTask> _close;
        private readonly TCreateState _createState;

        /// <summary>
        /// Creates a source that asynchronously opens a resource and reads elements on demand. It awaits the close
        /// task when reading ends; if the stage stops while the resource is open, it invokes the close function without
        /// awaiting its completion as part of stopping.
        /// </summary>
        /// <param name="createState">The state passed to <paramref name="create"/>.</param>
        /// <param name="create">Asynchronously opens and returns the resource used for reading.</param>
        /// <param name="readData">Asynchronously reads the next element, or returns <see cref="Option{T}.None"/> when exhausted.</param>
        /// <param name="close">Asynchronously closes a resource opened by <paramref name="create"/>.</param>
        public UnfoldResourceSourceValueTaskAsync(TCreateState createState,
            Func<TCreateState, ValueTask<TSource>> create,
            Func<TSource, ValueTask<Option<TOut>>> readData,
            Func<TSource, ValueTask> close)
        {
            _createState = createState;
            _create = create;
            _readData = readData;
            _close = close;

            Shape = new SourceShape<TOut>(Out);
        }

        /// <summary>
        /// The default attributes for this asynchronous resource source.
        /// </summary>
        protected override Attributes InitialAttributes => DefaultAttributes.UnfoldResourceSourceValueTaskAsync;

        /// <summary>
        /// The outlet that emits values read from the resource.
        /// </summary>
        public Outlet<TOut> Out { get; } = new("UnfoldResourceSourceValueTaskAsync.out");

        /// <summary>
        /// The source shape containing <see cref="Out"/>.
        /// </summary>
        public override SourceShape<TOut> Shape { get; }

        /// <summary>
        /// Creates stage logic that opens and reads the resource asynchronously, applying the inherited supervision
        /// strategy to read failures.
        /// </summary>
        /// <param name="inheritedAttributes">The attributes used to select the supervision strategy.</param>
        /// <returns>The stage logic for this source.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this, inheritedAttributes);

        /// <summary>
        /// Returns the diagnostic name of this source.
        /// </summary>
        /// <returns><c>UnfoldResourceSourceValueTaskAsync</c>.</returns>
        public override string ToString() => "UnfoldResourceSourceValueTaskAsync";
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    [InternalApi]
    public sealed class LazySource<TOut, TMat> : GraphStageWithMaterializedValue<SourceShape<TOut>, Task<TMat>>
    {
        #region Logic

        private sealed class Logic : OutGraphStageLogic
        {
            private readonly LazySource<TOut, TMat> _stage;
            private readonly TaskCompletionSource<TMat> _completion;
            private readonly Attributes _inheritedAttributes;

            public Logic(LazySource<TOut, TMat> stage, TaskCompletionSource<TMat> completion, Attributes inheritedAttributes) : base(stage.Shape)
            {
                _stage = stage;
                _completion = completion;
                _inheritedAttributes = inheritedAttributes;

                SetHandler(stage.Out, this);
            }

            public override void OnDownstreamFinish(Exception cause)
            {
                _completion.SetException(new Exception("Downstream canceled without triggering lazy source materialization", cause));
                CompleteStage();
            }

#nullable enable
            public override void OnPull()
            {
                var subSink = new SubSinkInlet<TOut>(this, "LazySource");
                subSink.Pull();

                SetHandler(_stage.Out, () => subSink.Pull(), cause =>
                {
                    subSink.Cancel(cause);
                    InternalOnDownstreamFinish(cause);
                });

                subSink.SetHandler(new LambdaInHandler(() => Push(_stage.Out, subSink.Grab())));

                try
                {
                    var source = _stage._sourceFactory();
                    var value = SubFusingMaterializer.Materialize(source.ToMaterialized(subSink.Sink, Keep.Left),
                        _inheritedAttributes);
                    _completion.SetResult(value);
                }
                catch (Exception e)
                {
                    subSink.Cancel(e);
                    FailStage(e);
                    _completion.TrySetException(e);
                }
            }
#nullable restore

            public override void PostStop() => _completion.TrySetException(
                new Exception("LazySource stopped without completing the materialized task"));
        }

        #endregion

        private readonly Func<Source<TOut, TMat>> _sourceFactory;

        /// <summary>
        /// Creates a new <see cref="LazySource{TOut,TMat}"/>
        /// </summary>
        /// <param name="sourceFactory">The factory that generates the source when needed</param>
        public LazySource(Func<Source<TOut, TMat>> sourceFactory)
        {
            _sourceFactory = sourceFactory;
            Shape = new SourceShape<TOut>(Out);
        }

        /// <summary>
        /// The outlet that emits elements from the lazily created source.
        /// </summary>
        public Outlet<TOut> Out { get; } = new("LazySource.out");

        /// <summary>
        /// The source shape containing <see cref="Out"/>.
        /// </summary>
        public override SourceShape<TOut> Shape { get; }

        /// <summary>
        /// The default attributes for this lazy source.
        /// </summary>
        protected override Attributes InitialAttributes { get; } = DefaultAttributes.LazySource;

        /// <summary>
        /// Creates stage logic that invokes the source factory on the first downstream pull and completes the
        /// materialized task with the created source's materialized value.
        /// </summary>
        public override ILogicAndMaterializedValue<Task<TMat>> CreateLogicAndMaterializedValue(Attributes inheritedAttributes)
        {
            var completion = TaskEx.NonBlockingTaskCompletionSource<TMat>();
            var logic = new Logic(this, completion, inheritedAttributes);

            return new LogicAndMaterializedValue<Task<TMat>>(logic, completion.Task);
        }

        /// <summary>
        /// Returns the string representation of the <see cref="LazySource{TOut,TMat}"/>
        /// </summary>
        public override string ToString() => "LazySource";
    }

    /// <summary>
    /// API for the <see cref="LazySource{TOut,TMat}"/>
    /// </summary>
    public static class LazySource
    {
        /// <summary>
        /// Creates a new <see cref="LazySource{TOut,TMat}"/> for the given <paramref name="create"/> factory
        /// </summary>
        public static LazySource<TOut, TMat> Create<TOut, TMat>(Func<Source<TOut, TMat>> create) => new(create);
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    public sealed class EmptySource<TOut> : GraphStage<SourceShape<TOut>>
    {
        private sealed class Logic : OutGraphStageLogic
        {
            public Logic(EmptySource<TOut> stage) : base(stage.Shape) => SetHandler(stage.Out, this);

            public override void OnPull() => CompleteStage();

            public override void PreStart() => CompleteStage();
        }

        public EmptySource()
        {
            Shape = new SourceShape<TOut>(Out);
        }

        public Outlet<TOut> Out { get; } = new("EmptySource.out");

        public override SourceShape<TOut> Shape { get; }

        protected override Attributes InitialAttributes => DefaultAttributes.LazySource;

        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this);

        public override string ToString() => "EmptySource";
    }

    internal sealed class EventWrapper<TDelegate, TEventArgs> : IObservable<TEventArgs>
    {
        #region disposer

        private class Disposer : IDisposable
        {
            private readonly EventWrapper<TDelegate, TEventArgs> _observable;
            private readonly TDelegate _handler;

            public Disposer(EventWrapper<TDelegate, TEventArgs> observable, TDelegate handler)
            {
                _observable = observable;
                _handler = handler;
            }

            public void Dispose()
            {
                _observable._removeHandler(_handler);
            }
        }

        #endregion

        private readonly Action<TDelegate> _addHandler;
        private readonly Action<TDelegate> _removeHandler;
        private readonly Func<Action<TEventArgs>, TDelegate> _conversion;

        /// <summary>
        /// Creates a new instance of EventWrapper - an object wrapping C# events with an observable object.
        /// </summary>
        /// <param name="conversion">Function used to convert given event handler to delegate compatible with underlying .NET event.</param>
        /// <param name="addHandler">Action which attaches given event handler to the underlying .NET event.</param>
        /// <param name="removeHandler">Action which detaches given event handler to the underlying .NET event.</param>
        public EventWrapper(Action<TDelegate> addHandler, Action<TDelegate> removeHandler, Func<Action<TEventArgs>, TDelegate> conversion)
        {
            _addHandler = addHandler;
            _removeHandler = removeHandler;
            _conversion = conversion;
        }

        public IDisposable Subscribe(IObserver<TEventArgs> observer)
        {
            var handler = _conversion(observer.OnNext);
            _addHandler(handler);
            return new Disposer(this, handler);
        }
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="T"></typeparam>
    internal sealed class ObservableSourceStage<T> : GraphStage<SourceShape<T>>
    {
        #region internal classes

        private sealed class Logic : GraphStageLogic, IObserver<T>
        {
            private readonly ObservableSourceStage<T> _stage;
            private readonly LinkedList<T> _buffer;
            private readonly Action<T> _onOverflow;
            private readonly Action<T> _onEvent;
            private readonly Action<Exception> _onError;
            private readonly Action<Exception> _onCompleted;

            private IDisposable _disposable;

            public Logic(ObservableSourceStage<T> stage) : base(stage.Shape)
            {
                _stage = stage;
                _buffer = new LinkedList<T>();
                var bufferCapacity = stage._maxBufferCapacity;
                _onEvent = GetAsyncCallback<T>(e =>
                {
                    if (IsAvailable(_stage.Outlet))
                    {
                        Push(_stage.Outlet, e);
                    }
                    else
                    {
                        if (_buffer.Count >= bufferCapacity) _onOverflow(e);
                        else Enqueue(e);
                    }
                });
                _onError = GetAsyncCallback<Exception>(e => Fail(_stage.Outlet, e));
                _onCompleted = GetAsyncCallback<Exception>(InternalOnDownstreamFinish);
                _onOverflow = SetupOverflowStrategy(stage._overflowStrategy);

                SetHandler(stage.Outlet, onPull: () =>
                {
                    if (_buffer.Count > 0)
                    {
                        var element = Dequeue();
                        Push(_stage.Outlet, element);
                    }
                }, onDownstreamFinish: OnCompleted);
            }

            public void OnNext(T value) => _onEvent(value);
            public void OnError(Exception error) => _onError(error);
            public void OnCompleted() => _onCompleted(SubscriptionWithCancelException.StageWasCompleted.Instance);
            public void OnCompleted(Exception cause) => _onCompleted(cause);

            public override void PreStart()
            {
                base.PreStart();
                _disposable = _stage._observable.Subscribe(this);
            }

            public override void PostStop()
            {
                _disposable?.Dispose();
                _buffer.Clear();
                base.PostStop();
            }

            private void Enqueue(T e) => _buffer.AddLast(e);

            private T Dequeue()
            {
                var element = _buffer.First.Value;
                _buffer.RemoveFirst();
                return element;
            }

            private Action<T> SetupOverflowStrategy(OverflowStrategy overflowStrategy)
            {
                switch (overflowStrategy)
                {
                    case OverflowStrategy.DropHead:
                        return message =>
                        {
                            _buffer.RemoveFirst();
                            Enqueue(message);
                        };
                    case OverflowStrategy.DropTail:
                        return message =>
                        {
                            _buffer.RemoveLast();
                            Enqueue(message);
                        };
                    case OverflowStrategy.DropNew:
                        return _ =>
                        {
                            /* do nothing */
                        };
                    case OverflowStrategy.DropBuffer:
                        return message =>
                        {
                            _buffer.Clear();
                            Enqueue(message);
                        };
                    case OverflowStrategy.Fail:
                        return _ => FailStage(new BufferOverflowException($"{_stage.Outlet} buffer has been overflown"));
                    case OverflowStrategy.Backpressure:
                        return _ => throw new NotSupportedException("OverflowStrategy.Backpressure is not supported");
                    default: throw new NotSupportedException($"Unknown option: {overflowStrategy}");
                }
            }
        }

        #endregion

        private readonly IObservable<T> _observable;
        private readonly int _maxBufferCapacity;
        private readonly OverflowStrategy _overflowStrategy;

        public ObservableSourceStage(IObservable<T> observable, int maxBufferCapacity, OverflowStrategy overflowStrategy)
        {
            _observable = observable;
            _maxBufferCapacity = maxBufferCapacity;
            _overflowStrategy = overflowStrategy;

            Shape = new SourceShape<T>(Outlet);
        }

        public Outlet<T> Outlet { get; } = new("observable.out");
        public override SourceShape<T> Shape { get; }
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this);
    }
}
