//-----------------------------------------------------------------------
// <copyright file="TaskExtensions.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using Akka.Annotations;

namespace Akka.Util.Internal
{
    /// <summary>
    /// INTERNAL API
    ///
    /// Extensions for working with <see cref="Task"/> types
    /// </summary>
    [InternalApi]
    internal static class TaskExtensions
    {
        /// <summary>
        /// Returns the task which completes with result of original task if cancellation token not canceled it before completion.
        /// </summary>
        /// <param name="task">The original task.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The task which completes with result of original task or with cancelled state.</returns>
        public static Task WithCancellation(this Task task, CancellationToken cancellationToken)
        {
            if (task.IsCompleted || !cancellationToken.CanBeCanceled)
                return task;

            var tcs = new TaskCompletionSource<object>();
            var r = cancellationToken.Register(() => { tcs.SetCanceled(); }, false);

            return Task.WhenAny(task, tcs.Task)
                // Dispose subscription to cancellation token
                .ContinueWith(_ => { r.Dispose(); }, TaskContinuationOptions.ExecuteSynchronously)
                // Check cancellation, to return task in cancelled state instead of completed
                .ContinueWith(_ => { }, cancellationToken, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        /// <summary>
        /// When this Task is completed, either through an exception, cancellation or a value, invoke the provided function.
        /// If the Task has already been completed, this will either be applied immediately or be scheduled asynchronously.
        /// </summary>
        /// <param name="source">The task whose completion is observed.</param>
        /// <param name="f">The function to be executed when this Task completes</param>
        public static Task OnComplete(this Task source, Action<Try<Done>> f)
        {
            return source.ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    var exception = t.Exception?.InnerExceptions != null && t.Exception.InnerExceptions.Count == 1
                        ? t.Exception.InnerExceptions[0]
                        : t.Exception;

                    f(new Try<Done>(exception));
                }
                else if (t.IsCanceled)
                {
                    f(new Try<Done>(GetCancellation(t)));
                }
                else
                {
                    f(new Try<Done>(Done.Instance));
                }
            });
        }

        /// <summary>
        /// When this Task is completed, either through an exception, cancellation or a value, invoke the provided function.
        /// If the Task has already been completed, this will either be applied immediately or be scheduled asynchronously.
        /// </summary>
        /// <param name="source">The task whose completion and result are observed.</param>
        /// <param name="f">The function to be executed when this Task completes</param>
        public static Task OnComplete<TSource>(this Task<TSource> source, Action<Try<TSource>> f)
        {
            return source.ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    var exception = t.Exception?.InnerExceptions != null && t.Exception.InnerExceptions.Count == 1
                        ? t.Exception.InnerExceptions[0]
                        : t.Exception;

                    f(new Try<TSource>(exception));
                }
                else if (t.IsCanceled)
                {
                    f(new Try<TSource>(GetCancellation(t)));
                }
                else
                {
                    f(new Try<TSource>(t.Result));
                }
            });
        }

        /// <summary>
        /// Gets the exception that awaiting a cancelled task throws, which is the one it was cancelled with if it has one.
        /// </summary>
        private static Exception GetCancellation(Task cancelled)
        {
            try
            {
                cancelled.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException ex)
            {
                return ex;
            }

            return new TaskCanceledException(cancelled);
        }
    }
}
