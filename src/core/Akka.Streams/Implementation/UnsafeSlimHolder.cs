//-----------------------------------------------------------------------
// <copyright file="UnsafeSlimHolder.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Akka.Streams.Implementation.Fusing;

#nullable enable

namespace Akka.Streams.Implementation;

/// <summary>
/// INTERNAL API
///
/// Reusable <see cref="ValueTask{TResult}"/> continuation used by <see cref="PooledAwaitOutGraphStageLogic{T}"/>.
/// </summary>
/// <remarks>
/// There are no guards against overlapping use: the owning stage must have at most one pending task at a time.
/// </remarks>
/// <typeparam name="T">The result type of the awaited tasks.</typeparam>
internal sealed class UnsafeSlimHolder<T>
{
    private readonly Action<UnsafeSlimHolder<T>> _callback;
    private readonly Action _continuation;
    private ValueTask<T> _pending;
    private SlimResult<T> _completed;

    /// <param name="callback">The stage's async callback, called with this holder when a task completes.</param>
    public UnsafeSlimHolder(Action<UnsafeSlimHolder<T>> callback)
    {
        _callback = callback;
        _continuation = OnTaskCompleted;
    }

    /// <summary>
    /// Notifies the owning stage once <paramref name="task"/> completes. The stage then calls <see cref="TakeCompleted"/>.
    /// </summary>
    /// <param name="task">The task to wait for.</param>
    public void SetContinuation(ValueTask<T> task)
    {
        _pending = task;
        task.GetAwaiter().OnCompleted(_continuation);
    }

    private void OnTaskCompleted()
    {
        var task = _pending;
        _pending = default;
        // always consume the task, so that a fault is observed even when the stage no longer wants the result
        _completed = SlimResult<T>.FromValueTask(task);
        // async callbacks take their argument as an object, so passing the result itself would box it every time
        _callback(this);
    }

    /// <summary>
    /// Returns the outcome of the completed task and clears it. Only to be called from the stage's async callback.
    /// </summary>
    public SlimResult<T> TakeCompleted()
    {
        var completed = _completed;
        _completed = default;
        return completed;
    }
}
