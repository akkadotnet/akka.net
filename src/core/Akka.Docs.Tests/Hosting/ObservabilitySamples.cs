//-----------------------------------------------------------------------
// <copyright file="ObservabilitySamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Hosting;
using Akka.Event;
using Akka.Hosting;
using Akka.Persistence.Hosting;
using Akka.Remote.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Xunit;
using HostingTestKit = Akka.Hosting.TestKit.TestKit;

// Samples for docs/articles/hosting/health-checks.md and docs/articles/hosting/opentelemetry.md
namespace DocsExamples.Hosting.Observability
{
    // ---------------------------------------------------------------
    // Health checks
    // ---------------------------------------------------------------

    public sealed class OrderProcessorActor : ReceiveActor
    {
        public sealed class SubmitOrder
        {
            public SubmitOrder(string orderId)
            {
                OrderId = orderId;
            }

            public string OrderId { get; }
        }

        public sealed class OrderCompleted
        {
            public OrderCompleted(string orderId)
            {
                OrderId = orderId;
            }

            public string OrderId { get; }
        }

        public sealed class GetStatus
        {
            public static readonly GetStatus Instance = new GetStatus();

            private GetStatus()
            {
            }
        }

        public sealed class StatusReport
        {
            public StatusReport(int pendingOrders)
            {
                PendingOrders = pendingOrders;
            }

            public int PendingOrders { get; }
        }

        private readonly HashSet<string> _pendingOrders = new HashSet<string>();

        public OrderProcessorActor()
        {
            Receive<SubmitOrder>(msg => { _pendingOrders.Add(msg.OrderId); });
            Receive<OrderCompleted>(msg => { _pendingOrders.Remove(msg.OrderId); });
            Receive<GetStatus>(_ => Sender.Tell(new StatusReport(_pendingOrders.Count)));
        }
    }

    #region health-checks-setup
    public static class OrderServiceSetup
    {
        public static IServiceCollection AddOrderService(this IServiceCollection services)
        {
            // registers HealthCheckService - Akka.Hosting adds its checks to it, but won't call this for you
            services.AddHealthChecks();

            services.AddAkka("orders", (builder, sp) =>
            {
                builder
                    .WithRemoting(hostname: "localhost", port: 4053)
                    .WithClustering(new ClusterOptions
                    {
                        SeedNodes = new[] { "akka.tcp://orders@localhost:4053" }
                    })
                    // "akka.actorsystem", tagged: akka, liveness
                    .WithActorSystemLivenessCheck()
                    // "akka.cluster.join", tagged: akka, ready, akka.cluster
                    .WithAkkaClusterReadinessCheck()
                    // "akka.persistence.journal.inmem", tagged: akka, persistence, journal
                    // production journal plugins expose the same WithHealthCheck() on their journal builder
                    .WithInMemoryJournal(journal => journal.WithHealthCheck())
                    .WithInMemorySnapshotStore()
                    .WithOrderProcessor();
            });

            return services;
        }
    }
    #endregion

    #region health-check-predicates
    public static class HealthCheckPredicates
    {
        // "is this process broken beyond repair?" - a failure here gets the container restarted
        public static readonly Func<HealthCheckRegistration, bool> Liveness =
            registration => registration.Tags.Contains("liveness");

        // "should this node receive traffic right now?" - a failure here takes it out of rotation
        public static readonly Func<HealthCheckRegistration, bool> Readiness =
            registration => registration.Tags.Contains("ready");
    }
    #endregion

    #region health-check-di
    public sealed class OrderProcessingSettings
    {
        public int MaxPendingOrders { get; set; } = 1000;
    }

    public sealed class OrderBacklogHealthCheck : IAkkaHealthCheck
    {
        private readonly OrderProcessingSettings _settings;

        // constructor dependencies come from the DI container
        public OrderBacklogHealthCheck(IOptions<OrderProcessingSettings> settings)
        {
            _settings = settings.Value;
        }

        public async Task<HealthCheckResult> CheckHealthAsync(AkkaHealthCheckContext context,
            CancellationToken cancellationToken = default)
        {
            // both calls honor the registration's timeout through the cancellation token
            var processor = await context.ActorRegistry.GetAsync<OrderProcessorActor>(cancellationToken);
            var status = await processor.Ask<OrderProcessorActor.StatusReport>(
                OrderProcessorActor.GetStatus.Instance, cancellationToken);

            var data = new Dictionary<string, object> { ["pending-orders"] = status.PendingOrders };

            return status.PendingOrders > _settings.MaxPendingOrders
                ? HealthCheckResult.Degraded($"{status.PendingOrders} orders pending", data: data)
                : HealthCheckResult.Healthy($"{status.PendingOrders} orders pending", data);
        }
    }
    #endregion

    public static class OrderProcessorHostingExtensions
    {
        #region health-check-registration
        public static AkkaConfigurationBuilder WithOrderProcessor(this AkkaConfigurationBuilder builder)
        {
            return builder
                .WithActors((system, registry) =>
                {
                    var processor = system.ActorOf(Props.Create(() => new OrderProcessorActor()), "order-processor");
                    registry.Register<OrderProcessorActor>(processor);
                })
                .WithHealthCheck<OrderBacklogHealthCheck>("order-backlog",
                    failureStatus: HealthStatus.Degraded,
                    tags: new[] { "ready" },
                    timeout: TimeSpan.FromSeconds(3));
        }
        #endregion

        #region health-check-delegate
        public static AkkaConfigurationBuilder WithOrderProcessorAliveCheck(this AkkaConfigurationBuilder builder)
        {
            return builder.WithHealthCheck("order-processor-alive", async (system, registry, cancellationToken) =>
                {
                    var processor = await registry.GetAsync<OrderProcessorActor>(cancellationToken);
                    var identity = await processor.Ask<ActorIdentity>(new Identify(null), cancellationToken);

                    return identity.Subject.IsNobody()
                        ? HealthCheckResult.Unhealthy("OrderProcessorActor has stopped")
                        : HealthCheckResult.Healthy("OrderProcessorActor is responsive");
                },
                tags: new[] { "ready" },
                timeout: TimeSpan.FromSeconds(3));
        }
        #endregion
    }

    #region health-check-test
    public sealed class OrderServiceHealthCheckSpecs : HostingTestKit
    {
        public OrderServiceHealthCheckSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        protected override void ConfigureServices(HostBuilderContext context, IServiceCollection services)
        {
            services.AddHealthChecks();
        }

        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            builder
                .WithActorSystemLivenessCheck()
                .WithInMemoryJournal(journal => journal.WithHealthCheck())
                .WithOrderProcessor();
        }

        [Fact]
        public async Task Liveness_endpoint_should_only_run_the_ActorSystem_check()
        {
            var healthChecks = Host.Services.GetRequiredService<HealthCheckService>();

            var report = await healthChecks.CheckHealthAsync(HealthCheckPredicates.Liveness);

            var entry = Assert.Single(report.Entries);
            Assert.Equal("akka.actorsystem", entry.Key);
            Assert.Equal(HealthStatus.Healthy, report.Status);
        }

        [Fact]
        public async Task Readiness_endpoint_should_report_the_order_backlog()
        {
            var healthChecks = Host.Services.GetRequiredService<HealthCheckService>();

            var report = await healthChecks.CheckHealthAsync(HealthCheckPredicates.Readiness);

            var entry = Assert.Single(report.Entries);
            Assert.Equal("order-backlog", entry.Key);
            Assert.Equal(HealthStatus.Healthy, entry.Value.Status);
        }

        [Fact]
        public async Task Full_report_should_include_the_journal_check()
        {
            var healthChecks = Host.Services.GetRequiredService<HealthCheckService>();

            var report = await healthChecks.CheckHealthAsync();

            Assert.True(report.Entries.ContainsKey("akka.persistence.journal.inmem"));
            Assert.Equal(HealthStatus.Healthy, report.Status);
        }
    }
    #endregion

    // ---------------------------------------------------------------
    // OpenTelemetry trace correlation
    // ---------------------------------------------------------------

    #region otel-logging-setup
    public static class OrderServiceTelemetry
    {
        public static IHostApplicationBuilder AddOrderServiceTelemetry(this IHostApplicationBuilder builder)
        {
            builder.Logging.AddOpenTelemetry(options =>
            {
                options.SetResourceBuilder(ResourceBuilder.CreateDefault().AddService("order-service"));
                options.IncludeFormattedMessage = true;

                // must be registered before any exporter
                options.AddAkkaTraceCorrelation();

                // add your exporter after it, e.g. AddOtlpExporter() from OpenTelemetry.Exporter.OpenTelemetryProtocol
            });

            builder.Services.AddAkka("orders", akka =>
            {
                // route ILoggingAdapter output through ILogger, and from there into OpenTelemetry
                akka.ConfigureLoggers(loggers =>
                {
                    loggers.ClearLoggers();
                    loggers.AddLoggerFactory();
                });
            });

            return builder;
        }
    }
    #endregion

    #region otel-actor-span
    public sealed class PaymentActor : ReceiveActor
    {
        public const string ActivitySourceName = "OrderService.Payments";
        private static readonly ActivitySource Source = new ActivitySource(ActivitySourceName);

        private readonly ILoggingAdapter _log = Context.GetLogger();

        public PaymentActor()
        {
            Receive<ChargeCard>(msg =>
            {
                // null when nothing listens to this source
                using var activity = Source.StartActivity("charge-card");
                activity?.SetTag("order.id", msg.OrderId);

                // captures this span's TraceId / SpanId now, even though the logger writes it later
                _log.Info("Charging card for order {OrderId}", msg.OrderId);

                Sender.Tell(new CardCharged(msg.OrderId));
            });
        }

        public sealed class ChargeCard
        {
            public ChargeCard(string orderId)
            {
                OrderId = orderId;
            }

            public string OrderId { get; }
        }

        public sealed class CardCharged
        {
            public CardCharged(string orderId)
            {
                OrderId = orderId;
            }

            public string OrderId { get; }
        }
    }
    #endregion

    #region otel-correlation-test
    public sealed class TraceCorrelationSpecs
    {
        [Fact]
        public async Task Actor_log_should_carry_the_TraceId_of_the_span_it_was_written_in()
        {
            var spans = new SpanCapture("charge-card");
            var logs = new LogCapture("order-42");

            // listening to the actor's ActivitySource makes StartActivity return a real span
            using var tracerProvider = Sdk.CreateTracerProviderBuilder()
                .AddSource(PaymentActor.ActivitySourceName)
                .AddProcessor(spans)
                .Build();

            var builder = Host.CreateApplicationBuilder();
            builder.Logging.ClearProviders();
            builder.Logging.AddOpenTelemetry(options =>
            {
                options.IncludeFormattedMessage = true;
                options.AddAkkaTraceCorrelation();
                options.AddProcessor(logs); // stands in for the exporter
            });

            builder.Services.AddAkka("trace-correlation", akka =>
            {
                akka
                    .ConfigureLoggers(loggers => loggers.AddLoggerFactory())
                    .WithActors((system, registry) =>
                        registry.Register<PaymentActor>(
                            system.ActorOf(Props.Create(() => new PaymentActor()), "payments")));
            });

            using var host = builder.Build();
            await host.StartAsync();
            try
            {
                var payments = host.Services.GetRequiredService<ActorRegistry>().Get<PaymentActor>();
                await payments.Ask<PaymentActor.CardCharged>(
                    new PaymentActor.ChargeCard("order-42"), TimeSpan.FromSeconds(5));

                var span = await WithTimeout(spans.Captured);
                var log = await WithTimeout(logs.Captured);

                Assert.Equal(span.TraceId, log.TraceId);
                Assert.Equal(span.SpanId, log.SpanId);
            }
            finally
            {
                await host.StopAsync();
            }
        }

        private static async Task<T> WithTimeout<T>(Task<T> task)
        {
            var winner = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.Same(task, winner);
            return await task;
        }
    }
    #endregion

    /// <summary>
    /// Records the trace context of the first span with a matching operation name.
    /// </summary>
    public sealed class SpanCapture : BaseProcessor<Activity>
    {
        private readonly string _operationName;

        private readonly TaskCompletionSource<(ActivityTraceId TraceId, ActivitySpanId SpanId)> _captured =
            new TaskCompletionSource<(ActivityTraceId TraceId, ActivitySpanId SpanId)>(
                TaskCreationOptions.RunContinuationsAsynchronously);

        public SpanCapture(string operationName)
        {
            _operationName = operationName;
        }

        public Task<(ActivityTraceId TraceId, ActivitySpanId SpanId)> Captured => _captured.Task;

        public override void OnEnd(Activity data)
        {
            if (data.OperationName == _operationName)
                _captured.TrySetResult((data.TraceId, data.SpanId));
        }
    }

    /// <summary>
    /// Records the trace context of the first log record whose formatted message contains a marker.
    /// Values are copied out because the SDK reuses <see cref="LogRecord"/> instances.
    /// </summary>
    public sealed class LogCapture : BaseProcessor<LogRecord>
    {
        private readonly string _marker;

        private readonly TaskCompletionSource<(ActivityTraceId TraceId, ActivitySpanId SpanId)> _captured =
            new TaskCompletionSource<(ActivityTraceId TraceId, ActivitySpanId SpanId)>(
                TaskCreationOptions.RunContinuationsAsynchronously);

        public LogCapture(string marker)
        {
            _marker = marker;
        }

        public Task<(ActivityTraceId TraceId, ActivitySpanId SpanId)> Captured => _captured.Task;

        public override void OnEnd(LogRecord data)
        {
            if (data.FormattedMessage != null && data.FormattedMessage.Contains(_marker))
                _captured.TrySetResult((data.TraceId, data.SpanId));
        }
    }
}
