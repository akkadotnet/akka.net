//-----------------------------------------------------------------------
// <copyright file="TraceLogEvent.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;

namespace Akka.Event;

/// <summary>A log event for detailed diagnostics below Debug.</summary>
public sealed class TraceLogEvent : LogEvent
{
    /// <summary>Creates a trace event without an exception.</summary>
    public TraceLogEvent(string logSource, Type logClass, object message)
        : this(null, logSource, logClass, message)
    {
    }

    /// <summary>Creates a trace event with an optional exception.</summary>
    public TraceLogEvent(Exception? cause, string logSource, Type logClass, object message)
    {
        Cause = cause;
        LogSource = logSource;
        LogClass = logClass;
        Message = message;
    }

    /// <inheritdoc/>
    public override LogLevel LogLevel() => Event.LogLevel.TraceLevel;
}
