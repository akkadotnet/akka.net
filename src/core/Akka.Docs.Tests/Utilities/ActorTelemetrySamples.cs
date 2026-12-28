//-----------------------------------------------------------------------
// <copyright file="ActorTelemetrySamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

#nullable enable

// Samples for docs/articles/utilities/actor-telemetry.md
namespace DocsExamples.Utilities.ActorTelemetry
{
    #region telemetry-instruments
    /// <summary>
    /// Owns the metric instruments. Register one instance per process.
    /// </summary>
    public sealed class ActorLifecycleMetrics : IDisposable
    {
        public const string DefaultMeterName = "MyCompany.Akka.Actors";

        private readonly Meter _meter;

        public ActorLifecycleMetrics(string meterName = DefaultMeterName)
        {
            _meter = new Meter(meterName);
            Starts = _meter.CreateCounter<long>("akka.actor.starts", "{actor}", "Actors started");
            Stops = _meter.CreateCounter<long>("akka.actor.stops", "{actor}", "Actors stopped");
            Restarts = _meter.CreateCounter<long>("akka.actor.restarts", "{actor}", "Actors restarted by their supervisor");
            Live = _meter.CreateUpDownCounter<long>("akka.actor.live", "{actor}",
                "Actors started minus actors stopped since the subscriber started");
        }

        public string MeterName => _meter.Name;
        public Counter<long> Starts { get; }
        public Counter<long> Stops { get; }
        public Counter<long> Restarts { get; }
        public UpDownCounter<long> Live { get; }

        public void Dispose() => _meter.Dispose();
    }
    #endregion

    #region telemetry-metrics-actor
    /// <summary>
    /// Turns actor lifecycle events from the EventStream into metric measurements.
    /// </summary>
    public sealed class ActorLifecycleMetricsActor : ReceiveActor
    {
        public ActorLifecycleMetricsActor(ActorLifecycleMetrics metrics)
        {
            Receive<ActorStarted>(e =>
            {
                var actorType = ActorTypeTag(e);
                metrics.Starts.Add(1, actorType);
                metrics.Live.Add(1, actorType);
            });

            Receive<ActorStopped>(e =>
            {
                var actorType = ActorTypeTag(e);
                metrics.Stops.Add(1, actorType);
                metrics.Live.Add(-1, actorType);
            });

            Receive<ActorRestarted>(e =>
            {
                metrics.Restarts.Add(1, ActorTypeTag(e),
                    new KeyValuePair<string, object?>("exception.type", e.Reason.GetType().Name));
            });
        }

        // tag by type, never by path: per-entity actor paths make the number of time series unbounded
        private static KeyValuePair<string, object?> ActorTypeTag(IActorTelemetryEvent e)
        {
            // ActorTypeOverride is an empty string unless an instrumentation library set it
            var name = string.IsNullOrEmpty(e.ActorTypeOverride) ? e.ActorType.Name : e.ActorTypeOverride;
            return new KeyValuePair<string, object?>("actor.type", name);
        }

        // no Unsubscribe in PostStop: the EventStream drops terminated subscribers on its own, and the
        // default PreRestart calls PostStop, so unsubscribing there would end the subscription on a restart
    }
    #endregion

    #region telemetry-hosting-setup
    public static class ActorLifecycleMetricsHostingExtensions
    {
        public static AkkaConfigurationBuilder WithActorLifecycleMetrics(
            this AkkaConfigurationBuilder builder, ActorLifecycleMetrics metrics)
        {
            return builder
                // telemetry is off by default - actors publish nothing until this is on
                .AddHocon("akka.actor.telemetry.enabled = on", HoconAddMode.Prepend)
                .WithActors((system, registry) =>
                {
                    var subscriber = system.ActorOf(
                        Props.Create(() => new ActorLifecycleMetricsActor(metrics)), "actor-lifecycle-metrics");

                    // subscribe here, not in PreStart, so no actor created by a later WithActors call is missed
                    system.EventStream.Subscribe(subscriber, typeof(IActorTelemetryEvent));
                    registry.Register<ActorLifecycleMetricsActor>(subscriber);
                });
        }
    }
    #endregion

    #region telemetry-hosting-program
    public static class BatchServiceProgram
    {
        public static IHost BuildHost(string[] args)
        {
            var builder = Host.CreateApplicationBuilder(args);

            builder.Services.AddSingleton(_ => new ActorLifecycleMetrics());

            builder.Services.AddAkka("batch-service", (akka, sp) =>
            {
                akka
                    // first, so it counts every actor the calls below create
                    .WithActorLifecycleMetrics(sp.GetRequiredService<ActorLifecycleMetrics>())
                    .WithActors((system, registry) =>
                    {
                        var batches = system.ActorOf(Props.Create(() => new BatchSupervisor(8)), "batches");
                        registry.Register<BatchSupervisor>(batches);
                    });
            });

            return builder.Build();
        }
    }
    #endregion

    /// <summary>
    /// Parent that owns a fixed number of workers.
    /// </summary>
    public sealed class BatchSupervisor : ReceiveActor
    {
        public sealed class CrashWorker
        {
            public static readonly CrashWorker Instance = new();
            private CrashWorker() { }
        }

        public BatchSupervisor(int workers)
        {
            for (var i = 0; i < workers; i++)
                Context.ActorOf(Props.Create(() => new BatchWorker()), $"worker-{i}");

            Receive<CrashWorker>(msg => Context.Child("worker-0").Forward(msg));
        }
    }

    public sealed class BatchWorker : ReceiveActor
    {
        public BatchWorker()
        {
            Receive<BatchSupervisor.CrashWorker>(_ => { throw new InvalidOperationException("Corrupt batch"); });
        }
    }

    #region telemetry-metrics-test
    public class ActorLifecycleMetricsSpecs : Akka.Hosting.TestKit.TestKit
    {
        // a meter name per test instance, so tests running in parallel can't see each other's measurements
        private readonly ActorLifecycleMetrics _metrics = new($"DocsExamples.Telemetry.{Guid.NewGuid():N}");
        private readonly MetricsRecorder _recorder;

        public ActorLifecycleMetricsSpecs(ITestOutputHelper output) : base(nameof(ActorLifecycleMetricsSpecs), output)
        {
            _recorder = new MetricsRecorder(_metrics.MeterName);
        }

        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            // the same extension method the production host uses
            builder.WithActorLifecycleMetrics(_metrics);
        }

        [Fact]
        public async Task Lifecycle_events_should_be_recorded_as_metrics()
        {
            var batches = Sys.ActorOf(Props.Create(() => new BatchSupervisor(3)), "batches");

            await AwaitAssertAsync(() =>
            {
                Assert.Equal(3, _recorder.Total("akka.actor.starts", nameof(BatchWorker)));
                Assert.Equal(3, _recorder.Total("akka.actor.live", nameof(BatchWorker)));
            });

            batches.Tell(BatchSupervisor.CrashWorker.Instance);

            await AwaitAssertAsync(() =>
                Assert.Equal(1, _recorder.Total("akka.actor.restarts", nameof(BatchWorker))));

            // a restart isn't a stop followed by a start, so the live count doesn't move
            Assert.Equal(3, _recorder.Total("akka.actor.live", nameof(BatchWorker)));
            Assert.Equal(3, _recorder.Total("akka.actor.starts", nameof(BatchWorker)));

            await batches.GracefulStop(TimeSpan.FromSeconds(5));

            await AwaitAssertAsync(() =>
            {
                Assert.Equal(3, _recorder.Total("akka.actor.stops", nameof(BatchWorker)));
                Assert.Equal(0, _recorder.Total("akka.actor.live", nameof(BatchWorker)));
            });
        }

        protected override async Task AfterAllAsync()
        {
            await base.AfterAllAsync();
            _recorder.Dispose();
            _metrics.Dispose();
        }
    }
    #endregion

    /// <summary>
    /// Sums every measurement from one meter, keyed by instrument name and actor type.
    /// </summary>
    public sealed class MetricsRecorder : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentDictionary<(string Instrument, string ActorType), long> _totals = new();

        public MetricsRecorder(string meterName)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == meterName)
                    listener.EnableMeasurementEvents(instrument);
            };

            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, state) =>
            {
                foreach (var tag in tags)
                {
                    if (tag.Key == "actor.type" && tag.Value is string actorType)
                        _totals.AddOrUpdate((instrument.Name, actorType), value, (key, total) => total + value);
                }
            });

            _listener.Start();
        }

        public long Total(string instrument, string actorType)
        {
            return _totals.TryGetValue((instrument, actorType), out var total) ? total : 0;
        }

        public void Dispose() => _listener.Dispose();
    }
}
