//-----------------------------------------------------------------------
// <copyright file="LoggingSamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Event;
using Akka.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;
using AkkaLogLevel = Akka.Event.LogLevel;
using HostingTestKit = Akka.Hosting.TestKit.TestKit;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;

// Samples for docs/articles/hosting/logging.md
namespace DocsExamples.Hosting.LoggingSetup
{
    // ---------------------------------------------------------------
    // Messages (not shown on the page)
    // ---------------------------------------------------------------

    public sealed class ChargeCard
    {
        public ChargeCard(string orderId, decimal amount)
        {
            OrderId = orderId;
            Amount = amount;
        }

        public string OrderId { get; }
        public decimal Amount { get; }
    }

    public sealed class RefundCard
    {
        public RefundCard(string orderId, decimal amount)
        {
            OrderId = orderId;
            Amount = amount;
        }

        public string OrderId { get; }
        public decimal Amount { get; }
    }

    #region logging-actor
    public sealed class PaymentActor : ReceiveActor
    {
        private const decimal RefundLimit = 500m;
        private readonly ILoggingAdapter _log = Context.GetLogger();

        public PaymentActor()
        {
            Receive<ChargeCard>(charge =>
            {
                // named placeholders become structured properties: Amount and OrderId
                _log.Info("Charged {Amount} for order {OrderId}", charge.Amount, charge.OrderId);
            });

            Receive<RefundCard>(refund =>
            {
                // WithContext attaches OrderId to every event logged through this adapter
                var log = _log.WithContext("OrderId", refund.OrderId);

                if (refund.Amount > RefundLimit)
                {
                    log.Warning("Refund of {Amount} exceeds the {RefundLimit} limit", refund.Amount, RefundLimit);
                    return;
                }

                log.Info("Refunded {Amount}", refund.Amount);
            });
        }
    }
    #endregion

    public static class LoggingProgram
    {
        #region logging-program
        public static IHost BuildHost(string[] args)
        {
            // CreateApplicationBuilder configures console logging and reads the
            // "Logging" section of appsettings.json, like any other .NET app
            var builder = Host.CreateApplicationBuilder(args);

            builder.Services.AddAkka("OrderSystem", (akka, serviceProvider) =>
            {
                akka
                    .ConfigureLoggers(setup =>
                    {
                        // Akka.NET's own filter: events below this level are never created
                        setup.LogLevel = AkkaLogLevel.InfoLevel;

                        // replace the default stdout logger with the ILoggerFactory bridge
                        setup.ClearLoggers();
                        setup.AddLoggerFactory();
                    })
                    .WithActors((system, registry) =>
                    {
                        var payments = system.ActorOf(Props.Create(() => new PaymentActor()), "payments");
                        registry.Register<PaymentActor>(payments);
                    });
            });

            return builder.Build();
        }
        #endregion
    }

    #region logging-production
    public static class AkkaLoggingConfiguration
    {
        public static AkkaConfigurationBuilder AddProductionLogging(
            this AkkaConfigurationBuilder builder, IConfiguration configuration)
        {
            // read the same key Microsoft.Extensions.Logging uses for the "Akka" category,
            // so Akka.NET doesn't create events that the host is going to throw away
            var level = ToAkkaLogLevel(configuration["Logging:LogLevel:Akka"]);

            return builder.ConfigureLoggers(setup =>
            {
                setup.LogLevel = level;
                setup.ClearLoggers();
                setup.AddLoggerFactory();

                // drop a chatty actor's events before they reach the ILoggerFactory
                setup.WithLogFilter(filter =>
                    filter.ExcludeSourceContaining("/user/order-import"));
            });
        }

        private static AkkaLogLevel ToAkkaLogLevel(string configured)
        {
            if (!Enum.TryParse(configured, ignoreCase: true, out MsLogLevel level))
                return AkkaLogLevel.InfoLevel;

            return level switch
            {
                MsLogLevel.Trace or MsLogLevel.Debug => AkkaLogLevel.DebugLevel,
                MsLogLevel.Information => AkkaLogLevel.InfoLevel,
                MsLogLevel.Warning => AkkaLogLevel.WarningLevel,
                _ => AkkaLogLevel.ErrorLevel
            };
        }
    }
    #endregion

    public static class TroubleshootingLogging
    {
        #region logging-troubleshooting
        public static AkkaConfigurationBuilder AddTroubleshootingLogging(this AkkaConfigurationBuilder builder)
        {
            return builder.ConfigureLoggers(setup =>
            {
                setup.LogLevel = AkkaLogLevel.DebugLevel;

                // dump the final, merged HOCON at startup: shows exactly what Akka.Hosting produced
                setup.LogConfigOnStart = true;

                // log every dead letter instead of the first 10 every 5 minutes
                setup.DeadLetterOptions = new DeadLetterOptions { ShouldLog = TriStateValue.All };

                // debug-level events for actor lifecycle changes and unhandled messages
                setup.DebugOptions = new DebugOptions
                {
                    LifeCycle = true,
                    Unhandled = true
                };

                setup.ClearLoggers();
                setup.AddLoggerFactory();
            });
        }
        #endregion
    }

    // ---------------------------------------------------------------
    // Verifying what reaches Microsoft.Extensions.Logging
    // ---------------------------------------------------------------

    public sealed class CapturedLog
    {
        public CapturedLog(string category, MsLogLevel level, string message, IReadOnlyDictionary<string, object> state)
        {
            Category = category;
            Level = level;
            Message = message;
            State = state;
        }

        public string Category { get; }
        public MsLogLevel Level { get; }
        public string Message { get; }
        public IReadOnlyDictionary<string, object> State { get; }
    }

    // records every log entry, including its structured state
    public sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<CapturedLog> Entries { get; } = new ConcurrentQueue<CapturedLog>();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, Entries);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger : ILogger
        {
            private readonly string _category;
            private readonly ConcurrentQueue<CapturedLog> _entries;

            public CapturingLogger(string category, ConcurrentQueue<CapturedLog> entries)
            {
                _category = category;
                _entries = entries;
            }

            IDisposable ILogger.BeginScope<TState>(TState state) => null;

            bool ILogger.IsEnabled(MsLogLevel logLevel) => true;

            void ILogger.Log<TState>(MsLogLevel logLevel, EventId eventId, TState state, Exception exception,
                Func<TState, Exception, string> formatter)
            {
                var properties = new Dictionary<string, object>();
                if (state is IEnumerable<KeyValuePair<string, object>> pairs)
                {
                    foreach (var pair in pairs)
                        properties[pair.Key] = pair.Value;
                }

                _entries.Enqueue(new CapturedLog(_category, logLevel, formatter(state, exception), properties));
            }
        }
    }

    public class StructuredLoggingSpecs : HostingTestKit
    {
        private readonly CapturingLoggerProvider _provider = new CapturingLoggerProvider();

        public StructuredLoggingSpecs(ITestOutputHelper output) : base(nameof(StructuredLoggingSpecs), output)
        {
        }

        protected override void ConfigureServices(HostBuilderContext context, IServiceCollection services)
        {
            services.AddSingleton<ILoggerProvider>(_provider);
        }

        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            builder
                .ConfigureLoggers(setup =>
                {
                    setup.ClearLoggers();
                    setup.AddLoggerFactory();
                })
                .WithActors((system, registry) =>
                {
                    var payments = system.ActorOf(Props.Create(() => new PaymentActor()), "payments");
                    registry.Register<PaymentActor>(payments);
                });
        }

        private async Task<CapturedLog> WaitForEntryAsync(string template)
        {
            CapturedLog Find() => _provider.Entries.ToArray().FirstOrDefault(e =>
                e.State.TryGetValue("{OriginalFormat}", out var format) && string.Equals(format as string, template));

            await AwaitConditionAsync(() => Find() != null, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(100));
            return Find();
        }

        [Fact]
        public async Task Named_placeholders_should_arrive_as_structured_properties()
        {
            var payments = await ActorRegistry.GetAsync<PaymentActor>();
            payments.Tell(new ChargeCard("order-7", 42.50m));

            var entry = await WaitForEntryAsync("Charged {Amount} for order {OrderId}");

            // every Akka.NET event is logged under the ActorSystem category
            Assert.Equal("Akka.Actor.ActorSystem", entry.Category);
            Assert.Equal(MsLogLevel.Information, entry.Level);
            Assert.Equal(42.50m, entry.State["Amount"]);
            Assert.Equal("order-7", entry.State["OrderId"]);
            Assert.Equal(payments.Path.ToString(), entry.State["LogSource"]);
        }

        [Fact]
        public async Task WithContext_properties_should_arrive_as_structured_properties()
        {
            var payments = await ActorRegistry.GetAsync<PaymentActor>();
            payments.Tell(new RefundCard("order-8", 900m));

            var entry = await WaitForEntryAsync("Refund of {Amount} exceeds the {RefundLimit} limit");

            Assert.Equal(MsLogLevel.Warning, entry.Level);
            Assert.Equal("order-8", entry.State["OrderId"]);
            Assert.Equal(900m, entry.State["Amount"]);
        }
    }
}
