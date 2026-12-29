//-----------------------------------------------------------------------
// <copyright file="BusLogging.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using Akka.Actor;

namespace Akka.Event
{
    /// <summary>
    /// A logging adapter implementation publishing log events to the event stream.
    /// </summary>
    public sealed class BusLogging : LoggingAdapterBase, ITraceLoggingAdapter
    {
        /// <summary>
        /// For convenience, this is the destination to which logs are written.
        ///
        /// Typically powered by the <see cref="EventStream"/> on the <see cref="ActorSystem"/>.
        /// </summary>
        public LoggingBus Bus { get; }
        
        /// <summary>
        /// The type responsible for emitting these logs
        /// </summary>
        public Type LogClass { get; }
        
        /// <summary>
        /// The instance of the <see cref="LogClass"/> responsible for emitting these logs.
        /// </summary>
        public string LogSource { get; }
        
        /// <summary>
        /// Initializes a new instance of the <see cref="BusLogging" /> class.
        /// </summary>
        /// <param name="bus">The logging bus instance that messages will be published to.</param>
        /// <param name="logSource">The log source.</param>
        /// <param name="logClass">The log class.</param>
        /// <param name="logMessageFormatter">The log message formatter.</param>
        public BusLogging(LoggingBus bus, string logSource, Type logClass, ILogMessageFormatter logMessageFormatter)
            : base(logMessageFormatter)
        {
            Bus = bus;
            LogSource = logSource;
            LogClass = logClass;

            IsErrorEnabled = bus.LogLevel <= LogLevel.ErrorLevel;
            IsWarningEnabled = bus.LogLevel <= LogLevel.WarningLevel;
            IsInfoEnabled = bus.LogLevel <= LogLevel.InfoLevel;
            IsDebugEnabled = bus.LogLevel <= LogLevel.DebugLevel;
        }

        /// <summary>
        /// Check to determine whether the <see cref="LogLevel.DebugLevel" /> is enabled.
        /// </summary>
        public override bool IsDebugEnabled { get; }

        /// <summary>
        /// Check to determine whether the <see cref="LogLevel.ErrorLevel" /> is enabled.
        /// </summary>
        public override bool IsErrorEnabled { get; }

        /// <summary>
        /// Check to determine whether the <see cref="LogLevel.InfoLevel" /> is enabled.
        /// </summary>
        public override bool IsInfoEnabled { get; }

        /// <summary>
        /// Check to determine whether the <see cref="LogLevel.WarningLevel" /> is enabled.
        /// </summary>
        public override bool IsWarningEnabled { get; }
        
        /// <inheritdoc/>
        public bool IsTraceEnabled => Bus.LogLevel <= LogLevel.TraceLevel;

        private LogEvent CreateLogEvent(LogLevel logLevel, object message, Exception cause = null)
        {
            return logLevel switch
            {
                LogLevel.TraceLevel => new TraceLogEvent(cause, LogSource, LogClass, message),
                LogLevel.DebugLevel => new Debug(cause, LogSource, LogClass, message),
                LogLevel.InfoLevel => new Info(cause, LogSource, LogClass, message),
                LogLevel.WarningLevel => new Warning(cause, LogSource, LogClass, message),
                LogLevel.ErrorLevel => new Error(cause, LogSource, LogClass, message),
                _ => throw new ArgumentOutOfRangeException(nameof(logLevel), logLevel, null)
            };
        }

        protected override void NotifyLog(LogLevel logLevel, object message, Exception cause = null)
        {
            var logEvent = CreateLogEvent(logLevel, message, cause);
            Bus.Publish(logEvent);
        }

        internal void LogWithContext(LogLevel logLevel, Exception cause, object message, KeyValuePair<string, object>[] contextProperties)
        {
            var logEvent = CreateLogEvent(logLevel, message, cause);
            logEvent.SetContextProperties(new LogContextProperties(contextProperties));
            Bus.Publish(logEvent);
        }
    }
}
