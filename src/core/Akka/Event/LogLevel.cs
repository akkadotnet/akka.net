//-----------------------------------------------------------------------
// <copyright file="LogLevel.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

namespace Akka.Event
{
    /// <summary>
    /// Enumeration representing the various log levels in the system.
    /// </summary>
    public enum LogLevel
    {
        /// <summary>
        /// The debug log level.
        /// </summary>
        DebugLevel = 0,

        /// <summary>
        /// The information log level.
        /// </summary>
        InfoLevel = 1,

        /// <summary>
        /// The warning log level.
        /// </summary>
        WarningLevel = 2,

        /// <summary>
        /// The error log level.
        /// </summary>
        ErrorLevel = 3,

        /// <summary>
        /// Detailed diagnostics below Debug. Negative to preserve existing numeric values.
        /// </summary>
        TraceLevel = -1,
    }
}

