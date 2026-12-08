//-----------------------------------------------------------------------
// <copyright file="LoggingBus.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Internal;
using Akka.Configuration;
using Akka.Util;

namespace Akka.Event
{
    /// <summary>
    /// This class represents an event bus which subscribes loggers to system <see cref="LogEvent">LogEvents</see>.
    /// </summary>
    public class LoggingBus : ActorEventBus<object, Type>
    {
        private sealed class LoggerStartInfo
        {
            private readonly string _name;
            
            public LoggerStartInfo(string loggerName, Type loggerType, IActorRef actorRef)
            {
                _name = $"{loggerName} [{loggerType.FullName}]";
                ActorRef = actorRef;
            }

            public IActorRef ActorRef { get; }
            
            public override string ToString() => _name;
        }

        private static readonly LogLevel[] AllLogLevels = Enum.GetValues(typeof(LogLevel)).Cast<LogLevel>().ToArray();

        private static int _loggerId;
        // copy-on-write: added from logger-initialization continuations, which run on whichever thread
        // completes each logger's Ask (so concurrently with 2+ loggers), while SetLogLevel and
        // StopDefaultLoggers iterate it from other threads
        private ImmutableList<IActorRef> _loggers = ImmutableList<IActorRef>.Empty;
        
        // Async load support
        private readonly CancellationTokenSource _shutdownCts = new();

        /// <summary>
        /// The minimum log level that this bus will subscribe to, any <see cref="LogEvent">LogEvents</see> with a log level below will not be subscribed to.
        /// </summary>
        public LogLevel LogLevel { get; private set; }

        /// <summary>
        /// Determines whether a specified classifier, <paramref name="child" />, is a subclass of another classifier, <paramref name="parent" />.
        /// </summary>
        /// <param name="parent">The potential parent of the classifier that is being checked.</param>
        /// <param name="child">The classifier that is being checked.</param>
        /// <returns><c>true</c> if the <paramref name="child" /> classifier is a subclass of <paramref name="parent" />; otherwise <c>false</c>.</returns>
        protected override bool IsSubClassification(Type parent, Type child)
        {
            return parent.IsAssignableFrom(child);
        }

        /// <summary>
        /// Publishes the specified event directly to the specified subscriber.
        /// </summary>
        /// <param name="event">The event that is being published.</param>
        /// <param name="subscriber">The subscriber that receives the event.</param>
        protected override void Publish(object @event, IActorRef subscriber)
        {
            subscriber.Tell(@event);
        }

        /// <summary>
        /// Classifies the specified event using the specified classifier.
        /// </summary>
        /// <param name="event">The event that is being classified.</param>
        /// <param name="classifier">The classifier used to classify the event.</param>
        /// <returns><c>true</c> if the classification succeeds; otherwise <c>false</c>.</returns>
        protected override bool Classify(object @event, Type classifier)
        {
            return classifier.IsAssignableFrom(GetClassifier(@event));
        }

        /// <summary>
        /// Retrieves the classifier used to classify the specified event.
        /// </summary>
        /// <param name="event">The event for which to retrieve the classifier.</param>
        /// <returns>The classifier used to classify the event.</returns>
        protected override Type GetClassifier(object @event)
        {
            return @event.GetType();
        }

        /// <summary>
        /// Starts the loggers from a <see cref="LoggerSetup"/> plus those in <c>akka.loggers</c> (additive).
        /// Each logger type starts once; the <see cref="LoggerSetup"/> entry wins, as with <c>ExtensionsSetup</c>.
        /// </summary>
        /// <param name="system">The system that the loggers need to start monitoring.</param>
        /// <exception cref="ConfigurationException">
        /// This exception is thrown if the logger specified in the <paramref name="system"/> configuration could not be found or loaded.
        /// </exception>
        /// <exception cref="LoggerInitializationException">
        /// This exception is thrown if the logger doesn't respond with a <see cref="LoggerInitialized"/> message when initialized.
        /// </exception>
        internal void StartDefaultLoggers(ActorSystemImpl system)
        {
            var logName = SimpleName(this) + "(" + system.Name + ")";
            var timeout = system.Settings.LoggerStartTimeout;
            var shouldRemoveStandardOutLogger = true;

            LogLevel = Logging.LogLevelFor(system.Settings.LogLevel);

            var loggerSetupOpt = system.Settings.Setup.Get<LoggerSetup>();

            // Resolve every akka.loggers entry before starting anything: a name that cannot be resolved throws,
            // and a logger already started by then would be left constructing in a system that failed to start.
            // Creating a Props starts nothing, and keeping Props (not Type) preserves the trim annotations.
            var hoconLoggers = new List<Props>();
            foreach (var strLoggerType in system.Settings.Loggers)
            {
                var loggerType = GetBuiltInLoggerType(strLoggerType) ?? GetFirstPartyLoggerType(strLoggerType);
                if (loggerType == null)
                {
                    if (!AkkaFeatures.IsDynamicTypeLoadingSupported)
                    {
                        // The LoggerSetup loggers started below already cover a type the name points at, so there is
                        // nothing left to resolve. This is how a library that ships its logger in default HOCON,
                        // like Akka.TestKit, keeps that HOCON valid with the switch off.
                        if (loggerSetupOpt.HasValue && IsRegisteredByLoggerSetup(loggerSetupOpt.Value, strLoggerType))
                            continue;

                        throw new ConfigurationException(AkkaFeatures.NotBuiltIn(
                            "akka.loggers", strLoggerType, "one of the built-in loggers, or a logger registered through LoggerSetup"));
                    }

                    loggerType = ResolveLoggerType(strLoggerType);
                    if (loggerType == null)
                        throw new ConfigurationException($@"Logger specified in config cannot be found: ""{strLoggerType}""");
                }

                if (typeof(MinimalLogger).IsAssignableFrom(loggerType))
                {
                    shouldRemoveStandardOutLogger = false;
                    continue;
                }

                hoconLoggers.Add(Props.Create(loggerType));
            }

            var taskInfos = new Dictionary<Task, string>();
            // LoggerSetup first, so it wins when both name the same type
            var startedTypes = new HashSet<Type>();

            if (loggerSetupOpt.HasValue)
            {
                foreach (var props in loggerSetupOpt.Value.Loggers)
                {
                    var loggerType = props.Type;

                    if (typeof(MinimalLogger).IsAssignableFrom(loggerType))
                    {
                        shouldRemoveStandardOutLogger = false;
                        continue;
                    }

                    if (!startedTypes.Add(loggerType))
                        continue;

                    var (task, name) = AddLogger(system, props, logName);
                    taskInfos[task] = name;
                }
            }

            foreach (var props in hoconLoggers)
            {
                if (!startedTypes.Add(props.Type))
                    continue;

                var (task, name) = AddLogger(system, props, logName);
                taskInfos[task] = name;
            }

            if (!Task.WaitAll(taskInfos.Keys.ToArray(), timeout))
            {
                foreach (var kvp in taskInfos)
                {
                    if (!kvp.Key.IsCompleted)
                    {
                        Publish(new Warning(logName, GetType(),
                            $"Logger {kvp.Value} did not respond within {timeout} to InitializeLogger(bus), " +
                            $"{nameof(LoggingBus)} will try and wait until it is ready. Since it start up is delayed, " +
                            "this logger may not capture all startup events correctly."));
                    }
                }
            }

            if (system.Settings.DebugUnhandledMessage)
            {
                var forwarder = system.SystemActorOf(Props.Create(typeof(UnhandledMessageForwarder)), "UnhandledMessageForwarder");
                Subscribe(forwarder, typeof(UnhandledMessage));
            }

            if (shouldRemoveStandardOutLogger)
            {
                var stdOutLogger = system.Settings.StdoutLogger;
                Publish(new Debug(logName, GetType(), $"{Logging.SimpleName(stdOutLogger)} being removed"));
                Unsubscribe(stdOutLogger);
            }

            Publish(new Debug(logName, GetType(), "Default Loggers started"));
        }

        /// <summary>
        /// Stops the loggers defined in the system configuration.
        /// </summary>
        /// <param name="system">The system that the loggers need to stop monitoring.</param>
        internal void StopDefaultLoggers(ActorSystem system)
        {
            var level = LogLevel; // volatile access before reading loggers
            if (!Volatile.Read(ref _loggers).Any(c => c is MinimalLogger))
            {
                SetUpStdoutLogger(system.Settings);
                Publish(new Debug(SimpleName(this), GetType(), $"Shutting down: {Logging.SimpleName(system.Settings.StdoutLogger)} started"));
            }

            // Cancel all pending logger initialization tasks
            _shutdownCts.Cancel(false);
            _shutdownCts.Dispose();
            
            // Stop all currently running loggers
            foreach (var logger in Volatile.Read(ref _loggers))
            {
                RemoveLogger(logger);
            }

            Publish(new Debug(SimpleName(this), GetType(), "All default loggers stopped"));
        }

        private void RemoveLogger(IActorRef logger)
        {
            if (!(logger is MinimalLogger))
            {
                Unsubscribe(logger);
                if (logger is IInternalActorRef internalActorRef)
                {
                    internalActorRef.Stop();
                }
            }
        }

        // Matching the name and returning the type happen inside one method with an annotated return on purpose.
        // A Dictionary<string, Type> would read better, but it cannot carry DynamicallyAccessedMembers on its
        // values: the type coming back out of TryGetValue arrives unannotated, and the trimmer then drops the
        // constructor Props needs - IL2067 here, MissingMethodException on the first log event at run time.
        // Keyed by bare type name; TypeExtensions.ToBuiltInAkkaTypeName normalizes what HOCON carries.
        [return: DynamicallyAccessedMembers(Props.ActorTypeMembers)]
        private static Type GetBuiltInLoggerType(string loggerTypeName)
        {
            // Util. qualifies this: System.Reflection.TypeExtensions is in scope here too.
            var name = Util.TypeExtensions.ToBuiltInAkkaTypeName(loggerTypeName);

            return name switch
            {
                "Akka.Event.DefaultLogger" => typeof(DefaultLogger),
                "Akka.Event.StandardOutLogger" => typeof(StandardOutLogger),
                "Akka.Event.TraceLogger" => typeof(TraceLogger),
                _ => null
            };
        }

#nullable enable
        // Akka's own loggers outside Akka.dll. Type name and assembly must both match, so nothing else is probed;
        // each arm passes its own literal so the trimmer keeps that type. throwOnError defaults to false, so a
        // missing Akka.Hosting returns null here; a broken dll still throws and that exception should surface.
        [return: DynamicallyAccessedMembers(Props.ActorTypeMembers)]
        private static Type? GetFirstPartyLoggerType(string loggerTypeName)
        {
            if (!Util.TypeExtensions.TrySplitTypeName(loggerTypeName, out var name, out var assembly))
                return null;

            return name switch
            {
                "Akka.Hosting.Logging.LoggerFactoryLogger" when string.Equals(assembly, "Akka.Hosting", StringComparison.OrdinalIgnoreCase)
                    => Type.GetType("Akka.Hosting.Logging.LoggerFactoryLogger, Akka.Hosting"),
                _ => null
            };
        }

        // True when loggerTypeName names a type that setup already carries. Type name and assembly must both match,
        // the same rule the first-party tables use; a bare name only matches a type from Akka itself, which is all
        // Type.GetType would have found for it.
        private static bool IsRegisteredByLoggerSetup(LoggerSetup setup, string loggerTypeName)
        {
            if (!Util.TypeExtensions.TrySplitTypeName(loggerTypeName, out var name, out var assembly))
                return false;

            foreach (var props in setup.Loggers)
            {
                var type = props.Type;
                if (!string.Equals(type.FullName, name, StringComparison.Ordinal))
                    continue;

                if (assembly is null
                        ? type.Assembly == typeof(LoggingBus).Assembly
                        : string.Equals(assembly, type.Assembly.GetName().Name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }
#nullable restore

        [RequiresUnreferencedCode("Loads the [akka.loggers] type by name. The trimmer cannot tell which type that is, so it may have been trimmed away.")]
        [return: DynamicallyAccessedMembers(Props.ActorTypeMembers)]
        private static Type ResolveLoggerType(string loggerTypeName)
        {
            return Type.GetType(loggerTypeName);
        }

        // every logger runs on the loggers dispatcher, whatever its Props said
        private (Task task, string name) AddLogger(ActorSystemImpl system, Props props, string loggingBusName)
        {
            props = props.WithDispatcher(system.Settings.LoggersDispatcher);
            var loggerType = props.Type;
            var loggerName = CreateLoggerName(loggerType);
            var fullLoggerName = $"{loggerName} [{loggerType.FullName}]";
            var logger = system.SystemActorOf(props, loggerName);
            return StartLogger(logger, fullLoggerName, loggingBusName);
        }

        private (Task task, string name) StartLogger(IActorRef logger, string fullLoggerName, string loggingBusName)
        {
            var askTask = logger.Ask(new InitializeLogger(this), Timeout.InfiniteTimeSpan, _shutdownCts.Token);

            // Return the continuation task, not the ask task, so callers wait for
            // the full initialization sequence including the "Logger started" message
            var continuationTask = askTask.ContinueWith(t =>
                {
                    // _shutdownCts was cancelled while this logger is still loading
                    if (t.IsCanceled)
                    {
                        Publish(new Warning(loggingBusName, GetType(),
                            $"Logger {fullLoggerName} startup have been cancelled because of system shutdown. Stopping logger."));
                        RemoveLogger(logger);
                        return;
                    }

                    // Ask operation failed with an exception
                    if (t.IsFaulted)
                    {
                        Publish(new Error(t.Exception, loggingBusName, GetType(),
                            $"Logger {fullLoggerName} failed to respond to initialization request. Stopping logger."));
                        RemoveLogger(logger);
                        return;
                    }

                    // Task ran to completion successfully
                    var response = t.Result;
                    if (response is not LoggerInitialized)
                    {
                        // Malformed logger, logger did not send a proper ack.
                        Publish(new Error(null, loggingBusName, GetType(),
                            $"Logger {fullLoggerName} did not respond with {nameof(LoggerInitialized)}, sent instead {response.GetType()}. Stopping logger."));
                        RemoveLogger(logger);
                        return;
                    }

                    // Logger initialized successfully
                    ImmutableInterlocked.Update(ref _loggers, (loggers, l) => loggers.Add(l), logger);
                    SubscribeLogLevelAndAbove(LogLevel, logger);
                    Publish(new Debug(loggingBusName, GetType(), $"Logger {fullLoggerName} started"));
                }, TaskContinuationOptions.ExecuteSynchronously);
            return (continuationTask, fullLoggerName);
        }

        private string CreateLoggerName(Type actorClass)
        {
            var id = Interlocked.Increment(ref _loggerId);
            // a generic type's name has a backtick (MyLogger`1), which isn't legal in an actor path
            var simpleName = SimpleName(actorClass).Replace('`', '_');
            var name = "log" + id + "-" + simpleName;
            return name;
        }

        /// <summary>
        /// Starts the <see cref="MinimalLogger"/> logger.
        /// </summary>
        /// <param name="config">The configuration used to configure the <see cref="MinimalLogger"/>.</param>
        public void StartStdoutLogger(Settings config)
        {
            SetUpStdoutLogger(config);
            Publish(new Debug(SimpleName(this), GetType(), "StandardOutLogger started"));
        }

        private void SetUpStdoutLogger(Settings config)
        {
            var logLevel = Logging.LogLevelFor(config.StdoutLogLevel);
            SubscribeLogLevelAndAbove(logLevel, config.StdoutLogger);
        }

        /// <summary>
        /// Sets the minimum log level for this bus, any <see cref="LogEvent">LogEvents</see> below this level are ignored.
        /// </summary>
        /// <param name="logLevel">The new log level in which to listen.</param>
        public void SetLogLevel(LogLevel logLevel)
        {
            LogLevel = logLevel;

            foreach (var logger in Volatile.Read(ref _loggers))
            {
                //subscribe to given log level and above
                SubscribeLogLevelAndAbove(LogLevel, logger);

                //unsubscribe to all levels below log level
                foreach (var level in AllLogLevels.Where(l => l < logLevel))
                {
                    Unsubscribe(logger, level.ClassFor());
                }
            }
        }

        private void SubscribeLogLevelAndAbove(LogLevel logLevel, IActorRef logger)
        {
            //subscribe to given log level and above
            foreach (var level in AllLogLevels.Where(l => l >= logLevel))
            {
                Subscribe(logger, level.ClassFor());
            }
        }

        private class UnhandledMessageForwarder : ActorBase
        {
            protected override bool Receive(object message)
            {
                if (!(message is UnhandledMessage msg)) 
                    return false;

                Context.System.EventStream.Publish(ToDebug(msg));
                return true;
            }

            private static Debug ToDebug(UnhandledMessage message)
            {
                // avoid NREs when we have ActorRefs.NoSender
                var sender = Equals(message.Sender, ActorRefs.NoSender) ? "NoSender" : message.Sender.Path.ToString();

                var msg = string.Format(
                    CultureInfo.InvariantCulture, "Unhandled message from {0} : {1}",
                    sender,
                    message.Message
                    );

                return new Debug(message.Recipient.Path.ToString(), message.Recipient.GetType(), msg);
            }
        }
    }
}

