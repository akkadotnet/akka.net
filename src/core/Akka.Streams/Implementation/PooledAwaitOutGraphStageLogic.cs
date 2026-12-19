//-----------------------------------------------------------------------
// <copyright file="PooledAwaitOutGraphStageLogic.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using Akka.Streams.Implementation.Fusing;
using Akka.Streams.Stage;

#nullable enable

namespace Akka.Streams.Implementation;

/// <summary>
/// INTERNAL API
///
/// Helper base for <see cref="OutGraphStageLogic"/> that reuses one continuation for all the
/// <see cref="ValueTask{TResult}"/>s a stage waits for.
/// <para/>
/// Inheritors are expected to call <see cref="SetPooledCompletionCallback"/> in their constructor
/// and `base.PreStart()` in their `PreStart`.
/// <para/>
/// Inheritors that abandon a pending task, for example in their own restart logic, should call
/// <see cref="ResetHolder"/> so that its late completion is ignored.
/// </summary>
/// <typeparam name="T">The result type of the awaited tasks.</typeparam>
internal abstract class PooledAwaitOutGraphStageLogic<T> : OutGraphStageLogic
{
    private UnsafeSlimHolder<T>? _unsafeSlimHolder;
    private Action<SlimResult<T>> _completedCallback;

    protected PooledAwaitOutGraphStageLogic(Shape shape) : base(shape)
    {
        _completedCallback = GetAsyncCallback<SlimResult<T>>(_ =>
        {
            FailStage(new InvalidOperationException("Callback was not set!"));
        });
    }

    /// <summary>
    /// Sets the handler that receives the outcome of every task passed to <see cref="SetContinuation"/>.
    /// It runs inside the stage, so it can safely use the stage's state.
    /// </summary>
    /// <param name="completedCallback">The handler.</param>
    protected void SetPooledCompletionCallback(Action<SlimResult<T>> completedCallback)
    {
        ArgumentNullException.ThrowIfNull(completedCallback);
        _completedCallback = GetAsyncCallback(completedCallback);
    }

    public override void PreStart()
    {
        ResetHolder();
    }

    /// <summary>
    /// Waits for <paramref name="valueTask"/> and passes its outcome to the handler set with
    /// <see cref="SetPooledCompletionCallback"/>. If no handler was set, the stage fails.
    /// Only one task may be pending at a time.
    /// </summary>
    /// <param name="valueTask">The task to wait for.</param>
    protected void SetContinuation(ValueTask<T> valueTask)
    {
        _unsafeSlimHolder!.SetContinuation(valueTask);
    }

    /// <summary>
    /// Installs a fresh continuation. The outcome of a task that is still pending is ignored.
    /// </summary>
    protected void ResetHolder()
    {
        Interlocked.Exchange(ref _unsafeSlimHolder, new UnsafeSlimHolder<T>(this));
    }

    internal void RunIfSame(UnsafeSlimHolder<T> unsafeSlimHolder, SlimResult<T> result)
    {
        if (ReferenceEquals(Volatile.Read(ref _unsafeSlimHolder), unsafeSlimHolder))
            _completedCallback(result);
    }
}
