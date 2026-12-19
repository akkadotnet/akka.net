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
    private readonly PooledAwaitOutGraphStageLogic<T> _parent;
    private readonly Action _continuation;
    private ValueTask<T> _pending;

    public UnsafeSlimHolder(PooledAwaitOutGraphStageLogic<T> logic)
    {
        _parent = logic;
        _continuation = OnTaskCompleted;
    }

    /// <summary>
    /// Passes the outcome of <paramref name="task"/> to the owning stage once it completes.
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
        _parent.RunIfSame(this, SlimResult<T>.FromValueTask(task));
    }
}
