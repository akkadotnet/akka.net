//-----------------------------------------------------------------------
// <copyright file="LoggingDocSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Event;
using Akka.Hosting;
using Akka.TestKit.Xunit;
using Xunit;
using AkkaLogLevel = Akka.Event.LogLevel;

// Samples for docs/articles/utilities/logging.md
namespace DocsExamples.Utilities.LoggingBasics
{
    // ---------------------------------------------------------------
    // Messages (not shown on the page)
    // ---------------------------------------------------------------

    public sealed class ImportFile
    {
        public ImportFile(string path) => Path = path;
        public string Path { get; }
    }

    public sealed class ImportFailed
    {
        public ImportFailed(string path, Exception cause)
        {
            Path = path;
            Cause = cause;
        }

        public string Path { get; }
        public Exception Cause { get; }
    }

    #region log-in-actor
    public sealed class ImportActor : ReceiveActor
    {
        // LogSource is this actor's path, so every line says which actor wrote it
        private readonly ILoggingAdapter _log = Context.GetLogger();

        public ImportActor()
        {
            Receive<ImportFile>(import =>
            {
                _log.Debug("Starting import of {Path}", import.Path);
                _log.Info("Imported {Path}", import.Path);
            });

            Receive<ImportFailed>(failed =>
            {
                // pass the exception first: loggers record it as the event's Cause
                _log.Error(failed.Cause, "Import of {Path} failed", failed.Path);
            });
        }
    }
    #endregion

    public static class LoggingSetup
    {
        #region configure-loggers
        public static AkkaConfigurationBuilder AddAppLogging(this AkkaConfigurationBuilder builder)
        {
            return builder.ConfigureLoggers(setup =>
            {
                // events below this level are never created
                setup.LogLevel = AkkaLogLevel.InfoLevel;

                // replace the default stdout logger with the ILoggerFactory bridge;
                // for Akka.Logger.Serilog or Akka.Logger.NLog, call AddLogger<SerilogLogger>()
                // or AddLogger<NLogLogger>() instead
                setup.ClearLoggers();
                setup.AddLoggerFactory();
            });
        }
        #endregion

        #region log-filter-hosting
        public static AkkaConfigurationBuilder AddFilteredDebugLogging(this AkkaConfigurationBuilder builder)
        {
            return builder.ConfigureLoggers(setup =>
            {
                setup.LogLevel = AkkaLogLevel.DebugLevel;
                setup.WithLogFilter(filter => filter
                    // cheap: decided from the LogSource alone
                    .ExcludeSourceContaining("/user/order-import")
                    // costs more: every message is formatted before it's checked
                    .ExcludeMessageContaining("heartbeat"));
            });
        }
        #endregion
    }

    public static class LogFilterWithoutHosting
    {
        #region log-filter-setup
        public static ActorSystem CreateActorSystem()
        {
            LogFilterSetup filters = new LogFilterBuilder()
                .ExcludeSourceContaining("/user/order-import")
                .ExcludeMessageContaining("heartbeat")
                .Build();

            // log filters are an ActorSystemSetup, not a HOCON setting
            var setup = ActorSystemSetup.Create(BootstrapSetup.Create(), filters);
            return ActorSystem.Create("OrderSystem", setup);
        }
        #endregion
    }

    #region custom-formatter
    // caps rendered log messages at 4 KB, so one message with a huge ToString()
    // can't flood the console or the log pipeline
    public sealed class TruncatingLogMessageFormatter : ILogMessageFormatter
    {
        public const int MaxLength = 4096;

        // delegate the template handling to the default formatter
        public string Format(string format, params object[] args)
            => Truncate(SemanticLogMessageFormatter.Instance.Format(format, args));

        public string Format(string format, IEnumerable<object> args)
            => Truncate(SemanticLogMessageFormatter.Instance.Format(format, args));

        private static string Truncate(string message)
            => message.Length <= MaxLength ? message : message.Substring(0, MaxLength) + "...[truncated]";
    }
    #endregion

    #region log-receive
    // ILogReceive logs every message this actor handles, at Debug level,
    // when akka.actor.debug.receive is on
    public sealed class AuditedActor : ReceiveActor, ILogReceive
    {
        public AuditedActor()
        {
            Receive<string>(_ => Sender.Tell("ok"));
        }
    }
    #endregion

    public class LoggingDocSpecs : TestKit
    {
        public LoggingDocSpecs(ITestOutputHelper output)
            : base(@"
                akka.loglevel = DEBUG
                akka.actor.debug.receive = on", output)
        {
        }

        [Fact]
        public async Task ImportActor_should_log_failures_with_the_exception()
        {
            var importer = Sys.ActorOf(Props.Create(() => new ImportActor()));

            await EventFilter.Exception<InvalidOperationException>(start: "Import of {Path} failed")
                .ExpectOneAsync(() =>
                {
                    importer.Tell(new ImportFailed("orders.csv", new InvalidOperationException("bad header")));
                    return Task.CompletedTask;
                });
        }

        [Fact]
        public void TruncatingLogMessageFormatter_should_cap_long_messages()
        {
            var formatter = new TruncatingLogMessageFormatter();

            Assert.Equal("Imported orders.csv", formatter.Format("Imported {Path}", "orders.csv"));

            var rendered = formatter.Format("Payload {Payload}", new string('x', 10_000));
            Assert.Equal(TruncatingLogMessageFormatter.MaxLength + "...[truncated]".Length, rendered.Length);
        }

        [Fact]
        public async Task LogFilterSetup_should_reach_the_ActorSystem()
        {
            var system = LogFilterWithoutHosting.CreateActorSystem();
            try
            {
                Assert.NotSame(LogFilterEvaluator.NoFilters, system.Settings.LogFilter);
            }
            finally
            {
                await system.Terminate();
            }
        }

        [Fact]
        public async Task ILogReceive_should_log_handled_messages()
        {
            var audited = Sys.ActorOf(Props.Create(() => new AuditedActor()));

            await EventFilter.Debug(contains: "received handled message hello").ExpectOneAsync(() =>
            {
                audited.Tell("hello");
                return Task.CompletedTask;
            });

            await ExpectMsgAsync("ok");
        }
    }
}
