//-----------------------------------------------------------------------
// <copyright file="TaskHelperExts.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System.Threading.Tasks;

namespace Akka.Streams.Tests.TestHelpers;

/// <summary>
/// Turns the tasks of shared specs into the <see cref="ValueTask"/>s that the operators under test expect.
/// </summary>
internal static class TaskHelperExts
{
    /// <summary>
    /// A task that has completed successfully becomes a <see cref="ValueTask{TResult}"/> that holds just the value,
    /// so that both kinds are covered.
    /// </summary>
    public static ValueTask<T> ToValueTask<T>(this Task<T> task)
        => task.IsCompletedSuccessfully ? new ValueTask<T>(task.Result) : new ValueTask<T>(task);

    /// <summary>
    /// Converts a <see cref="Task{Done}"/> into a <see cref="ValueTask"/> without a result.
    /// </summary>
    public static ValueTask ToValueTask(this Task<Done> task)
        => task.IsCompletedSuccessfully ? default : new ValueTask(task);
}
