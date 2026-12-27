//-----------------------------------------------------------------------
// <copyright file="TraceLoggingExtensions.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;

namespace Akka.Event;

/// <summary>
/// Optional capability for adapters that accept <see cref="LogLevel.TraceLevel"/>
/// in their Log and IsEnabled methods.
/// </summary>
public interface ITraceLoggingAdapter : ILoggingAdapter
{
    /// <summary>Whether the adapter currently accepts trace events.</summary>
    bool IsTraceEnabled { get; }
}

public static partial class LoggingExtensions
{
    /// <summary>Returns false for adapters without trace support.</summary>
    public static bool IsTraceEnabled(this ILoggingAdapter log)
        => log is ITraceLoggingAdapter { IsTraceEnabled: true };

    /// <summary>Logs a trace message when enabled.</summary>
    public static void Trace(this ILoggingAdapter log, string format)
    {
        if (log.IsTraceEnabled())
            log.Log(LogLevel.TraceLevel, null, format);
    }

    /// <summary>Logs a trace message with an optional exception when enabled.</summary>
    public static void Trace(this ILoggingAdapter log, Exception? cause, string format)
    {
        if (log.IsTraceEnabled())
            log.Log(LogLevel.TraceLevel, cause, format);
    }

    /// <summary>Logs a trace message when enabled.</summary>
    public static void Trace<T1>(this ILoggingAdapter log, string format, T1 arg1)
    {
        if (log.IsTraceEnabled())
            log.Log(LogLevel.TraceLevel, null, format, arg1);
    }

    /// <summary>Logs a trace message with an optional exception when enabled.</summary>
    public static void Trace<T1>(this ILoggingAdapter log, Exception? cause, string format, T1 arg1)
    {
        if (log.IsTraceEnabled())
            log.Log(LogLevel.TraceLevel, cause, format, arg1);
    }

    /// <summary>Logs a trace message when enabled.</summary>
    public static void Trace<T1, T2>(this ILoggingAdapter log, string format, T1 arg1, T2 arg2)
    {
        if (log.IsTraceEnabled())
            log.Log(LogLevel.TraceLevel, null, format, arg1, arg2);
    }

    /// <summary>Logs a trace message with an optional exception when enabled.</summary>
    public static void Trace<T1, T2>(this ILoggingAdapter log, Exception? cause, string format, T1 arg1, T2 arg2)
    {
        if (log.IsTraceEnabled())
            log.Log(LogLevel.TraceLevel, cause, format, arg1, arg2);
    }

    /// <summary>Logs a trace message when enabled.</summary>
    public static void Trace<T1, T2, T3>(this ILoggingAdapter log, string format, T1 arg1, T2 arg2, T3 arg3)
    {
        if (log.IsTraceEnabled())
            log.Log(LogLevel.TraceLevel, null, format, arg1, arg2, arg3);
    }

    /// <summary>Logs a trace message with an optional exception when enabled.</summary>
    public static void Trace<T1, T2, T3>(this ILoggingAdapter log, Exception? cause, string format, T1 arg1, T2 arg2, T3 arg3)
    {
        if (log.IsTraceEnabled())
            log.Log(LogLevel.TraceLevel, cause, format, arg1, arg2, arg3);
    }

    /// <summary>Logs a trace message when enabled.</summary>
    public static void Trace<T1, T2, T3, T4>(this ILoggingAdapter log, string format, T1 arg1, T2 arg2, T3 arg3, T4 arg4)
    {
        if (log.IsTraceEnabled())
            log.Log(LogLevel.TraceLevel, null, format, arg1, arg2, arg3, arg4);
    }

    /// <summary>Logs a trace message with an optional exception when enabled.</summary>
    public static void Trace<T1, T2, T3, T4>(this ILoggingAdapter log, Exception? cause, string format, T1 arg1, T2 arg2, T3 arg3, T4 arg4)
    {
        if (log.IsTraceEnabled())
            log.Log(LogLevel.TraceLevel, cause, format, arg1, arg2, arg3, arg4);
    }

    /// <summary>Logs a trace message when enabled.</summary>
    public static void Trace<T1, T2, T3, T4, T5>(this ILoggingAdapter log, string format, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5)
    {
        if (log.IsTraceEnabled())
            log.Log(LogLevel.TraceLevel, null, format, arg1, arg2, arg3, arg4, arg5);
    }

    /// <summary>Logs a trace message with an optional exception when enabled.</summary>
    public static void Trace<T1, T2, T3, T4, T5>(this ILoggingAdapter log, Exception? cause, string format, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5)
    {
        if (log.IsTraceEnabled())
            log.Log(LogLevel.TraceLevel, cause, format, arg1, arg2, arg3, arg4, arg5);
    }

    /// <summary>Logs a trace message when enabled.</summary>
    public static void Trace<T1, T2, T3, T4, T5, T6>(this ILoggingAdapter log, string format, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6)
    {
        if (log.IsTraceEnabled())
            log.Log(LogLevel.TraceLevel, null, format, arg1, arg2, arg3, arg4, arg5, arg6);
    }

    /// <summary>Logs a trace message with an optional exception when enabled.</summary>
    public static void Trace<T1, T2, T3, T4, T5, T6>(this ILoggingAdapter log, Exception? cause, string format, T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6)
    {
        if (log.IsTraceEnabled())
            log.Log(LogLevel.TraceLevel, cause, format, arg1, arg2, arg3, arg4, arg5, arg6);
    }

    /// <summary>Logs a trace message when enabled.</summary>
    public static void Trace(this ILoggingAdapter log, string format, object[] args)
    {
        if (log.IsTraceEnabled())
            log.Log(LogLevel.TraceLevel, null, format, args);
    }

    /// <summary>Logs a trace message with an optional exception when enabled.</summary>
    public static void Trace(this ILoggingAdapter log, Exception? cause, string format, object[] args)
    {
        if (log.IsTraceEnabled())
            log.Log(LogLevel.TraceLevel, cause, format, args);
    }
}
