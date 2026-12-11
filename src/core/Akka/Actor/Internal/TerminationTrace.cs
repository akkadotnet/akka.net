//-----------------------------------------------------------------------
// <copyright file="TerminationTrace.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Threading;

namespace Akka.Actor.Internal
{
    internal static class TerminationTrace
    {
        internal static readonly bool Enabled = Environment.GetEnvironmentVariable("AKKA_DEBUG_TERMINATION") == "1";

        internal static void Write(string message)
        {
            var thread = Thread.CurrentThread;
            Console.Error.WriteLine($"[DEBUG TERMINATION] [{DateTime.UtcNow:O}] [pid={Environment.ProcessId} thread={thread.ManagedThreadId} IsThreadPoolThread={thread.IsThreadPoolThread}] {message}");
        }
    }
}
