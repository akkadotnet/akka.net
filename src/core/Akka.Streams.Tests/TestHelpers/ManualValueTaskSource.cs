//-----------------------------------------------------------------------
// <copyright file="ManualValueTaskSource.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace Akka.Streams.Tests.TestHelpers;

/// <summary>
/// An operation that the test completes and that counts how often its result is taken. A pooled operation can only
/// be reused after its result has been taken, and taking it twice would read the result of somebody else's operation.
/// </summary>
internal sealed class ManualValueTaskSource<T> : IValueTaskSource<T>, IValueTaskSource
{
    private readonly TaskCompletionSource _awaited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _consumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ManualResetValueTaskSourceCore<T> _core;
    private int _results;
    private int _starts;

    /// <summary>
    /// Completes when somebody starts waiting for the operation.
    /// </summary>
    public Task Awaited => _awaited.Task;

    /// <summary>
    /// Completes when the result is taken for the first time.
    /// </summary>
    public Task Consumed => _consumed.Task;

    /// <summary>
    /// How often the result was taken.
    /// </summary>
    public int Results => Volatile.Read(ref _results);

    public ValueTask<T> Start() => new(this, _core.Version);

    /// <summary>
    /// Starts the next operation on this instance, the way a pool hands out the same source again. Throws if the result
    /// of every earlier operation was not taken exactly once.
    /// </summary>
    public ValueTask<T> StartNext()
    {
        if (Results != _starts)
            throw new InvalidOperationException($"{_starts} operations were started, but results were taken {Results} times");

        if (_starts++ > 0)
            _core.Reset();

        return Start();
    }

    /// <summary>
    /// Starts the next operation, see <see cref="StartNext()"/>, and completes it right away or on another thread.
    /// </summary>
    public ValueTask<T> StartNext(T result, bool alreadyCompleted, Exception error = null)
    {
        var task = StartNext();
        if (alreadyCompleted)
            Complete(result, error);
        else
            ThreadPool.QueueUserWorkItem(_ => Complete(result, error));

        return task;
    }

    public ValueTask StartWithoutResult() => new(this, _core.Version);

    /// <summary>
    /// Completes the operation and runs whatever waits for it before returning.
    /// </summary>
    public void Complete(T result, Exception error = null)
    {
        if (error == null)
            _core.SetResult(result);
        else
            _core.SetException(error);
    }

    public T GetResult(short token)
    {
        Interlocked.Increment(ref _results);
        _consumed.TrySetResult();
        return _core.GetResult(token);
    }

    void IValueTaskSource.GetResult(short token) => GetResult(token);

    public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

    public void OnCompleted(Action<object> continuation, object state, short token, ValueTaskSourceOnCompletedFlags flags)
    {
        // ignore the scheduler that waits, so that the continuation has run when Complete returns
        _core.OnCompleted(continuation, state, token, flags & ~ValueTaskSourceOnCompletedFlags.UseSchedulingContext);
        _awaited.TrySetResult();
    }
}
