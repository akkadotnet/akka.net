//-----------------------------------------------------------------------
// <copyright file="SchedulersSamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

// Samples for docs/articles/actors/schedulers.md

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Event;
using Akka.Hosting;
using Akka.TestKit;
using Akka.TestKit.Xunit;
using FluentAssertions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace DocsExamples.Actors.Schedulers
{
    #region timers-periodic
    public sealed record Reading(string Sensor, double Value);

    public sealed record ReadingBatch(IReadOnlyList<Reading> Readings);

    // buffers readings and writes them downstream in batches
    public sealed class ReadingBatcher : ReceiveActor, IWithTimers
    {
        private sealed class Flush
        {
            public static readonly Flush Instance = new();
        }

        private const string FlushTimerKey = "flush";
        private const int MaxBatchSize = 100;

        private readonly List<Reading> _buffer = new();
        private readonly IActorRef _writer;
        private readonly TimeSpan _flushInterval;

        // populated by Akka.NET before the constructor runs
        public ITimerScheduler Timers { get; set; }

        public ReadingBatcher(IActorRef writer, TimeSpan flushInterval)
        {
            _writer = writer;
            _flushInterval = flushInterval;

            Receive<Reading>(reading =>
            {
                _buffer.Add(reading);
                if (_buffer.Count < MaxBatchSize)
                    return;

                FlushBuffer();

                // same key replaces the running timer, so the next flush is a full interval away
                Timers.StartPeriodicTimer(FlushTimerKey, Flush.Instance, _flushInterval);
            });

            Receive<Flush>(_ => FlushBuffer());
        }

        protected override void PreStart()
        {
            // cancelled automatically when this actor stops or restarts
            Timers.StartPeriodicTimer(FlushTimerKey, Flush.Instance, _flushInterval);
        }

        private void FlushBuffer()
        {
            if (_buffer.Count == 0)
                return;

            _writer.Tell(new ReadingBatch(_buffer.ToArray()));
            _buffer.Clear();
        }
    }
    #endregion

    #region timers-single
    public sealed record FetchQuote(string Symbol);

    public sealed record Quote(string Symbol, decimal Price);

    public sealed record QuoteUnavailable(string Symbol);

    // asks a pricing service for a quote, retrying when no reply arrives in time
    public sealed class QuoteRequester : ReceiveActor, IWithTimers
    {
        private sealed record RequestTimedOut(int Attempt);

        private const string TimeoutKey = "request-timeout";
        private const int MaxAttempts = 3;

        private readonly string _symbol;
        private readonly IActorRef _pricingService;
        private readonly IActorRef _replyTo;
        private readonly TimeSpan _timeout;

        public ITimerScheduler Timers { get; set; }

        public QuoteRequester(string symbol, IActorRef pricingService, IActorRef replyTo, TimeSpan timeout)
        {
            _symbol = symbol;
            _pricingService = pricingService;
            _replyTo = replyTo;
            _timeout = timeout;

            Receive<Quote>(quote =>
            {
                _replyTo.Tell(quote);
                Context.Stop(Self); // also cancels the pending timeout
            });

            Receive<RequestTimedOut>(timedOut =>
            {
                if (timedOut.Attempt >= MaxAttempts)
                {
                    _replyTo.Tell(new QuoteUnavailable(_symbol));
                    Context.Stop(Self);
                    return;
                }

                SendRequest(timedOut.Attempt + 1);
            });
        }

        protected override void PreStart() => SendRequest(1);

        private void SendRequest(int attempt)
        {
            Timers.StartSingleTimer(TimeoutKey, new RequestTimedOut(attempt), _timeout);
            _pricingService.Tell(new FetchQuote(_symbol));
        }
    }
    #endregion

    #region receive-timeout
    public sealed record AddToCart(string CartId, string Sku);

    // health probes shouldn't keep an idle cart alive
    public sealed record CartHealthCheck : INotInfluenceReceiveTimeout;

    public sealed class ShoppingCart : ReceiveActor
    {
        private readonly List<string> _items = new();
        private readonly ILoggingAdapter _log = Context.GetLogger();
        private readonly TimeSpan _idleTimeout;

        public ShoppingCart(TimeSpan idleTimeout)
        {
            _idleTimeout = idleTimeout;

            Receive<AddToCart>(add => _items.Add(add.Sku));
            Receive<CartHealthCheck>(_ => Sender.Tell(_items.Count));

            Receive<ReceiveTimeout>(_ =>
            {
                _log.Info("Cart idle for {0}, stopping", _idleTimeout);
                Context.Stop(Self);
            });
        }

        protected override void PreStart()
        {
            // sliding window: every message except CartHealthCheck resets it
            Context.SetReceiveTimeout(_idleTimeout);
        }
    }
    #endregion

    public sealed class GenerateReport
    {
        public static readonly GenerateReport Instance = new();
    }

    public sealed class ReportGenerator : ReceiveActor
    {
        public ReportGenerator()
        {
            Receive<GenerateReport>(_ => { });
        }
    }

    #region scheduler-hosted-service
    // sends GenerateReport to an actor every 15 minutes, from outside any actor
    public sealed class ReportSchedule : IHostedService
    {
        private readonly ActorSystem _system;
        private readonly IRequiredActor<ReportGenerator> _reportGenerator;
        private ICancelable _schedule;

        public ReportSchedule(ActorSystem system, IRequiredActor<ReportGenerator> reportGenerator)
        {
            _system = system;
            _reportGenerator = reportGenerator;
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            // waits until Akka.Hosting has started the actor
            var reportGenerator = await _reportGenerator.GetAsync(cancellationToken);

            _schedule = _system.Scheduler.ScheduleTellRepeatedlyCancelable(
                initialDelay: TimeSpan.FromMinutes(15),
                interval: TimeSpan.FromMinutes(15),
                receiver: reportGenerator,
                message: GenerateReport.Instance,
                sender: ActorRefs.NoSender);
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            // nothing cancels IScheduler work for you
            _schedule?.Cancel();
            return Task.CompletedTask;
        }
    }
    #endregion

    #region timers-test
    public class QuoteRequesterSpecs : TestKit
    {
        // swap in the virtual-time scheduler for this ActorSystem only
        public QuoteRequesterSpecs(ITestOutputHelper output)
            : base("akka.scheduler.implementation = \"Akka.TestKit.TestScheduler, Akka.TestKit\"", output)
        {
        }

        private TestScheduler Scheduler => (TestScheduler)Sys.Scheduler;

        [Fact]
        public async Task Should_give_up_after_three_unanswered_requests()
        {
            var pricing = CreateTestProbe();
            var timeout = TimeSpan.FromSeconds(10);
            Sys.ActorOf(Props.Create(() => new QuoteRequester("MSFT", pricing, TestActor, timeout)));

            for (var attempt = 1; attempt <= 3; attempt++)
            {
                // waiting for the request also proves the timer has been started
                await pricing.ExpectMsgAsync<FetchQuote>();
                Scheduler.Advance(timeout); // no real waiting
            }

            await ExpectMsgAsync(new QuoteUnavailable("MSFT"));
        }
    }
    #endregion

    public class SchedulersSamples : TestKit
    {
        public SchedulersSamples(ITestOutputHelper output)
            : base("akka.scheduler.implementation = \"Akka.TestKit.TestScheduler, Akka.TestKit\"", output)
        {
        }

        private TestScheduler Scheduler => (TestScheduler)Sys.Scheduler;

        [Fact]
        public async Task ReadingBatcher_should_flush_on_interval()
        {
            var batcher = Sys.ActorOf(Props.Create(() => new ReadingBatcher(TestActor, TimeSpan.FromSeconds(5))));
            batcher.Tell(new Reading("cpu", 0.42));

            // Identify round trip: PreStart has run and the reading is buffered
            await batcher.Ask<ActorIdentity>(new Identify(null), TimeSpan.FromSeconds(3));

            Scheduler.Advance(TimeSpan.FromSeconds(5));
            var batch = await ExpectMsgAsync<ReadingBatch>();
            batch.Readings.Should().ContainSingle();
        }

        [Fact]
        public async Task ReadingBatcher_should_flush_when_full()
        {
            var batcher = Sys.ActorOf(Props.Create(() => new ReadingBatcher(TestActor, TimeSpan.FromMinutes(1))));
            for (var i = 0; i < 100; i++)
                batcher.Tell(new Reading("cpu", i));

            var batch = await ExpectMsgAsync<ReadingBatch>();
            batch.Readings.Should().HaveCount(100);
        }

        [Fact]
        public async Task QuoteRequester_should_reply_with_quote()
        {
            var pricing = CreateTestProbe();
            Sys.ActorOf(Props.Create(() => new QuoteRequester("MSFT", pricing, TestActor, TimeSpan.FromSeconds(10))));

            await pricing.ExpectMsgAsync<FetchQuote>();
            pricing.Reply(new Quote("MSFT", 420m));

            await ExpectMsgAsync(new Quote("MSFT", 420m));
        }

        [Fact]
        public async Task ShoppingCart_should_stop_when_idle()
        {
            var cart = Sys.ActorOf(Props.Create(() => new ShoppingCart(TimeSpan.FromMinutes(30))));
            Watch(cart);

            cart.Tell(new AddToCart("cart-1", "sku-1"));

            // health checks don't reset the idle window
            var count = await cart.Ask<int>(new CartHealthCheck(), TimeSpan.FromSeconds(3));
            count.Should().Be(1);

            Scheduler.Advance(TimeSpan.FromMinutes(30));
            await ExpectTerminatedAsync(cart);
        }
    }
}
