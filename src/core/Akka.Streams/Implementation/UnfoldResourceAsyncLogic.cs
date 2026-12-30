//-----------------------------------------------------------------------
// <copyright file="UnfoldResourceAsyncLogic.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Akka.Event;
using Akka.Streams.Implementation.Fusing;
using Akka.Streams.Stage;
using Akka.Streams.Supervision;
using Akka.Util;

namespace Akka.Streams.Implementation;

/// <summary>
/// INTERNAL API
///
/// The resource handling and supervision of <see cref="UnfoldResourceSourceAsync{TOut,TSource}"/> and
/// <see cref="UnfoldResourceSourceValueTaskAsync{TOut,TCreateState,TSource}"/>, which only differ in the functions they call.
/// </summary>
/// <typeparam name="TOut">The type of elements read from the resource.</typeparam>
/// <typeparam name="TSource">The type of the resource.</typeparam>
internal abstract class UnfoldResourceAsyncLogic<TOut, TSource> : PooledAwaitOutGraphStageLogic<Option<TOut>>
{
    private readonly Outlet<TOut> _out;
    private readonly string _operatorName;
    private readonly Lazy<Decider> _decider;
    private readonly IAsyncCallback<Try<TSource>> _createdCallback;
    private Option<TSource> _state = Option<TSource>.None;

    /// <param name="shape">The shape of the stage.</param>
    /// <param name="inheritedAttributes">The attributes used to select the supervision strategy.</param>
    /// <param name="operatorName">The name of the operator, for log and error messages.</param>
    protected UnfoldResourceAsyncLogic(SourceShape<TOut> shape, Attributes inheritedAttributes, string operatorName)
        : base(shape)
    {
        _out = shape.Outlet;
        _operatorName = operatorName;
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
                if (IsAvailable(_out)) OnPull();
            }
            else FailStage(resource.Failure.Value);
        });

        SetPooledCompletionCallback(OnRead);
        SetHandler(_out, this);
    }

    /// <summary>
    /// Opens the resource.
    /// </summary>
    protected abstract ValueTask<TSource> Create();

    /// <summary>
    /// Reads the next element, or <see cref="Option{T}.None"/> at the end of the resource.
    /// </summary>
    protected abstract ValueTask<Option<TOut>> Read(TSource resource);

    /// <summary>
    /// Closes the resource. Called once for every resource that was opened.
    /// </summary>
    protected abstract ValueTask Close(TSource resource);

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
            Push(_out, read.Result.Value);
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
                task = Read(_state.Value);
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
            await Close(resource).ConfigureAwait(false);
        }
        catch (Exception ex) // including cancellation
        {
            LogCloseFailure(ex, log);
        }
    }

    private void LogCloseFailure(Exception ex, ILoggingAdapter log)
        => log.Error(ex, "Failed to close the resource of a stopped {0}", _operatorName);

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

        // cleared first, so that PostStop does not close the resource again if this throws
        var resource = _state.Value;
        _state = Option<TSource>.None;
        _ = NotifyClosed(Close(resource), closedCallback, Log);
    }

    private async Task NotifyClosed(ValueTask closing, IAsyncCallback<Try<Done>> closedCallback, ILoggingAdapter log)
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
        catch (Exception) // slopwatch-ignore: SW003 thrown by the callback itself, and the interpreter has already failed the stream with it
        {
        }
    }

    // the logger is taken here because NotifyCreated continues outside the stage, where getting it is not safe
    private void CreateResource() => _ = NotifyCreated(Create(), Log);

    private async Task NotifyCreated(ValueTask<TSource> creating, ILoggingAdapter log)
    {
        Try<TSource> resource;
        try
        {
            var created = await creating.ConfigureAwait(false);
            // a Try holding null is neither a success nor a failure
            resource = created is null
                ? new Try<TSource>(new InvalidOperationException($"The create function of {_operatorName} returned null instead of a resource"))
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
        catch (Exception) // slopwatch-ignore: SW003 thrown by the callback itself, and the interpreter has already failed the stream with it
        {
        }
    }
}
