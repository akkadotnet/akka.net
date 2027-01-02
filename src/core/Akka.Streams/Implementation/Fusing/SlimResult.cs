//-----------------------------------------------------------------------
// <copyright file="SlimResult.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Threading.Tasks;

#nullable enable

namespace Akka.Streams.Implementation.Fusing;

/// <summary>
/// INTERNAL API
///
/// A struct counterpart of <see cref="Akka.Util.Result{T}"/> that holds either a value or an error, and can
/// also represent an operation that has not finished yet (see <see cref="NotYetReady"/>).
/// </summary>
/// <typeparam name="T">The type of the successful value.</typeparam>
internal readonly struct SlimResult<T>
{
    /// <summary>
    /// The error, or <c>null</c> when the result is successful.
    /// </summary>
    public readonly Exception? Error;

    /// <summary>
    /// The value. Only meaningful when <see cref="IsSuccess"/> returns <c>true</c>.
    /// </summary>
    public readonly T Result;

    /// <summary>
    /// Marks an operation that is still running.
    /// </summary>
    public static readonly SlimResult<T> NotYetReady = ForError(NotYetThereSentinel.Instance);

    private static readonly SlimResult<T> MustNotBeNull =
        ForError(ReactiveStreamsCompliance.ElementMustNotBeNullException);

    /// <summary>
    /// Consumes a completed <see cref="ValueTask{TResult}"/>. A faulted or cancelled task becomes an error holding
    /// the exception that awaiting the task would throw, so cancellation is never mistaken for success.
    /// </summary>
    /// <param name="task">A completed task. It must not be used again after this call.</param>
    /// <returns>The outcome of <paramref name="task"/>.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="task"/> has not completed.</exception>
    public static SlimResult<T> FromValueTask(ValueTask<T> task)
    {
        if (!task.IsCompleted)
            throw new ArgumentException("Task is not completed. Only completed tasks are accepted.", nameof(task));

        try
        {
            return ForSuccess(task.GetAwaiter().GetResult());
        }
        catch (Exception e)
        {
            return ForError(e);
        }
    }

    /// <summary>
    /// Creates a result from an error or a value. A <c>null</c> value without an error becomes an
    /// "element must not be null" error.
    /// </summary>
    /// <param name="errorOrSentinel">The error, or <c>null</c> to use <paramref name="result"/>.</param>
    /// <param name="result">The value, ignored when <paramref name="errorOrSentinel"/> is set.</param>
    public SlimResult(Exception? errorOrSentinel, T result)
    {
        if (result == null || errorOrSentinel != null)
        {
            Error = errorOrSentinel ?? ReactiveStreamsCompliance.ElementMustNotBeNullException;
            Result = default!;
        }
        else
        {
            Error = null;
            Result = result;
        }
    }

    private SlimResult(Exception error)
    {
        Error = error;
        Result = default!;
    }

    private SlimResult(T result)
    {
        Error = null;
        Result = result;
    }

    /// <summary>
    /// Creates a failed result.
    /// </summary>
    /// <param name="errorOrSentinel">The error. It must not be <c>null</c>, which would read as success.</param>
    /// <returns>A result holding <paramref name="errorOrSentinel"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="errorOrSentinel"/> is <c>null</c>.</exception>
    public static SlimResult<T> ForError(Exception errorOrSentinel)
    {
        ArgumentNullException.ThrowIfNull(errorOrSentinel);
        return new SlimResult<T>(errorOrSentinel);
    }

    /// <summary>
    /// Creates a successful result, or an "element must not be null" error when <paramref name="result"/> is <c>null</c>.
    /// </summary>
    /// <param name="result">The value.</param>
    /// <returns>A result holding <paramref name="result"/>.</returns>
    public static SlimResult<T> ForSuccess(T result)
    {
        return result == null ? MustNotBeNull : new SlimResult<T>(result);
    }

    /// <summary>
    /// Tells whether this result holds a value.
    /// </summary>
    /// <returns><c>true</c> when there is no error.</returns>
    public bool IsSuccess() => Error == null;

    /// <summary>
    /// Tells whether the operation has finished, successfully or not.
    /// </summary>
    /// <returns><c>false</c> only for <see cref="NotYetReady"/>.</returns>
    public bool IsDone() => Error != NotYetThereSentinel.Instance;
}

/// <summary>
/// INTERNAL API
///
/// Marks a <see cref="SlimResult{T}"/> whose operation has not finished yet. It is never thrown.
/// </summary>
internal sealed class NotYetThereSentinel : Exception
{
    /// <summary>
    /// The only instance that is compared against.
    /// </summary>
    public static readonly NotYetThereSentinel Instance = new();
}
