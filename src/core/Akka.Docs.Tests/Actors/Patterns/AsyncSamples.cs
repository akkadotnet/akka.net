//-----------------------------------------------------------------------
// <copyright file="AsyncSamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

// Samples for docs/articles/actors/async-and-long-running-work.md

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace DocsExamples.Actors.Patterns.Async
{
    #region stock-messages
    public interface IStockService
    {
        Task<int> GetStockAsync(string sku, CancellationToken cancellationToken = default);
    }

    public sealed record CheckStock(string Sku);

    public sealed record StockLevel(string Sku, int Quantity);

    public sealed record StockCheckFailed(string Sku, string Reason);

    public sealed class Ping
    {
        public static readonly Ping Instance = new();
        private Ping() { }
    }

    public sealed class Pong
    {
        public static readonly Pong Instance = new();
        private Pong() { }
    }
    #endregion

    #region receive-async
    public sealed class AwaitingStockActor : ReceiveActor
    {
        public AwaitingStockActor(IStockService stock)
        {
            ReceiveAsync<CheckStock>(async check =>
            {
                // capture before the first await - see "Capturing Sender and Self" below
                var sender = Sender;

                // the mailbox is suspended until this handler returns
                var quantity = await stock.GetStockAsync(check.Sku);
                sender.Tell(new StockLevel(check.Sku, quantity));
            });

            Receive<Ping>(_ => Sender.Tell(Pong.Instance));
        }
    }
    #endregion

    #region pipe-to
    public sealed class PipingStockActor : ReceiveActor
    {
        // the result of the lookup, plus who asked for it
        private sealed record StockLookedUp(string Sku, int Quantity, IActorRef ReplyTo);

        private sealed record StockLookupFailed(string Sku, Exception Cause, IActorRef ReplyTo);

        private readonly Dictionary<string, int> _lastKnown = new();

        public PipingStockActor(IStockService stock)
        {
            Receive<CheckStock>(check =>
            {
                // read Sender now, while it still belongs to this message
                var replyTo = Sender;

                // start the lookup and return right away - the mailbox keeps flowing
                stock.GetStockAsync(check.Sku).PipeTo(
                    Self,
                    success: quantity => new StockLookedUp(check.Sku, quantity, replyTo),
                    failure: ex => new StockLookupFailed(check.Sku, ex, replyTo));
            });

            // the result comes back as an ordinary message, so updating state here is safe
            Receive<StockLookedUp>(result =>
            {
                _lastKnown[result.Sku] = result.Quantity;
                result.ReplyTo.Tell(new StockLevel(result.Sku, result.Quantity));
            });

            Receive<StockLookupFailed>(failed =>
                failed.ReplyTo.Tell(new StockCheckFailed(failed.Sku, failed.Cause.Message)));

            Receive<Ping>(_ => Sender.Tell(Pong.Instance));
        }
    }
    #endregion

    #region export-messages
    public interface IReportPageWriter
    {
        Task WritePageAsync(int page, CancellationToken cancellationToken);
    }

    public sealed record StartExport(int Pages);

    public sealed record ExportStarted(Guid RunId);

    public sealed record ExportRejected(string Reason);

    public sealed class CancelExport
    {
        public static readonly CancelExport Instance = new();
        private CancelExport() { }
    }

    public sealed class GetExportStatus
    {
        public static readonly GetExportStatus Instance = new();
        private GetExportStatus() { }
    }

    public sealed record ExportStatus(bool Running, int PagesDone, int TotalPages, string LastOutcome);
    #endregion

    #region long-running
    public sealed class ReportExportActor : ReceiveActor
    {
        // progress and completion are messages from the background task back to the actor
        private sealed record ExportProgress(Guid RunId, int PagesDone);

        private sealed record ExportFinished(Guid RunId, string Outcome);

        private readonly IReportPageWriter _writer;

        // owned by the actor: any handler can cancel it, and PostStop always does
        private CancellationTokenSource _exportCts;
        private Guid _runId;
        private bool _running;
        private int _pagesDone;
        private int _totalPages;
        private string _lastOutcome = "none";

        public ReportExportActor(IReportPageWriter writer)
        {
            _writer = writer;

            Receive<StartExport>(Start);
            Receive<CancelExport>(_ => CancelCurrentExport("cancelled"));
            Receive<GetExportStatus>(_ =>
                Sender.Tell(new ExportStatus(_running, _pagesDone, _totalPages, _lastOutcome)));

            // only accept news from the run that's still current
            Receive<ExportProgress>(p => _running && p.RunId == _runId, p => _pagesDone = p.PagesDone);
            Receive<ExportFinished>(f => _running && f.RunId == _runId, f =>
            {
                _running = false;
                _lastOutcome = f.Outcome;
                DisposeCts();
            });

            // anything else is from a run we already cancelled
            Receive<ExportProgress>(_ => { });
            Receive<ExportFinished>(_ => { });
        }

        private void Start(StartExport start)
        {
            if (_running)
            {
                Sender.Tell(new ExportRejected("An export is already running"));
                return;
            }

            // a new ID per run, so news from an older run can't be mistaken for this one - even after a restart
            _runId = Guid.NewGuid();
            _running = true;
            _pagesDone = 0;
            _totalPages = start.Pages;
            _exportCts = new CancellationTokenSource();

            // the task gets copies of everything it needs and never touches the actor's fields
            var writer = _writer;
            var runId = _runId;
            var pages = start.Pages;
            var self = Self;
            var token = _exportCts.Token;

            // Task.Run moves the whole job off the actor's thread, including the part before its first await
            Task.Run(() => RunExportAsync(writer, runId, pages, self, token)).PipeTo(Self);

            Sender.Tell(new ExportStarted(_runId));
        }

        private static async Task<ExportFinished> RunExportAsync(
            IReportPageWriter writer, Guid runId, int pages, IActorRef self, CancellationToken token)
        {
            try
            {
                for (var page = 1; page <= pages; page++)
                {
                    token.ThrowIfCancellationRequested();
                    await writer.WritePageAsync(page, token);

                    // report progress as a message - never by writing to the actor's fields
                    self.Tell(new ExportProgress(runId, page));
                }

                return new ExportFinished(runId, "completed");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // we asked for this - not an error
                return new ExportFinished(runId, "cancelled");
            }
            catch (Exception ex)
            {
                return new ExportFinished(runId, "failed: " + ex.Message);
            }
        }

        private void CancelCurrentExport(string outcome)
        {
            if (!_running)
                return;

            _running = false;
            _lastOutcome = outcome;
            _exportCts?.Cancel();
            DisposeCts();
        }

        private void DisposeCts()
        {
            _exportCts?.Dispose();
            _exportCts = null;
        }

        protected override void PostStop()
        {
            // the actor can stop without a CancelExport: a parent stopping, a restart, shutdown
            _exportCts?.Cancel();
            DisposeCts();
            base.PostStop();
        }
    }
    #endregion

    #region async-hosting
    public static class StockConfiguration
    {
        public static AkkaConfigurationBuilder AddStockActors(this AkkaConfigurationBuilder builder)
        {
            return builder.WithActors((system, registry, resolver) =>
            {
                // resolver.Props<T> fills constructor parameters from the DI container
                registry.Register<AwaitingStockActor>(
                    system.ActorOf(resolver.Props<AwaitingStockActor>(), "stock-awaiting"));
                registry.Register<PipingStockActor>(
                    system.ActorOf(resolver.Props<PipingStockActor>(), "stock-piping"));
                registry.Register<ReportExportActor>(
                    system.ActorOf(resolver.Props<ReportExportActor>(), "report-export"));
            });
        }
    }
    #endregion

    // test double: a stock lookup that finishes only when the test says so
    public sealed class ControlledStockService : IStockService
    {
        private readonly TaskCompletionSource<int> _result =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource<string> _called =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string> Called => _called.Task;

        public bool IsCompleted => _result.Task.IsCompleted;

        public Task<int> GetStockAsync(string sku, CancellationToken cancellationToken = default)
        {
            _called.TrySetResult(sku);
            return _result.Task;
        }

        public void Complete(int quantity) => _result.TrySetResult(quantity);
    }

    // test double: writes pages instantly until it reaches BlockOnPage, then waits to be cancelled
    public sealed class BlockingPageWriter : IReportPageWriter
    {
        private readonly TaskCompletionSource<int> _blocked =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource<int> _cancelled =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int BlockOnPage { get; set; } = 3;

        public Task<int> Blocked => _blocked.Task;

        public Task<int> Cancelled => _cancelled.Task;

        public Task WritePageAsync(int page, CancellationToken cancellationToken)
        {
            if (page < BlockOnPage)
                return Task.CompletedTask;

            var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            cancellationToken.Register(() =>
            {
                _cancelled.TrySetResult(page);
                pending.TrySetCanceled(cancellationToken);
            });
            _blocked.TrySetResult(page);
            return pending.Task;
        }
    }

    public class AsyncWorkSpecs : Akka.Hosting.TestKit.TestKit
    {
        private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);

        private readonly ControlledStockService _stock = new();
        private readonly BlockingPageWriter _writer = new();

        public AsyncWorkSpecs(ITestOutputHelper output) : base(nameof(AsyncWorkSpecs), output)
        {
        }

        protected override void ConfigureServices(HostBuilderContext context, IServiceCollection services)
        {
            services.AddSingleton<IStockService>(_stock);
            services.AddSingleton<IReportPageWriter>(_writer);
        }

        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            builder.AddStockActors();
        }

        [Fact]
        public async Task ReceiveAsync_should_hold_other_messages_until_the_task_finishes()
        {
            var actor = await ActorRegistry.GetAsync<AwaitingStockActor>();
            var probe = CreateTestProbe();

            actor.Tell(new CheckStock("sku-1"), probe);
            await WithTimeout(_stock.Called);
            actor.Tell(Ping.Instance, probe);

            // the Ping waits in the mailbox behind the suspended handler
            await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(300));

            _stock.Complete(7);

            // replies arrive in mailbox order: the lookup first, then the Ping
            var level = await probe.ExpectMsgAsync<StockLevel>(WaitLimit);
            Assert.Equal(7, level.Quantity);
            await probe.ExpectMsgAsync<Pong>(WaitLimit);
        }

        [Fact]
        public async Task PipeTo_should_keep_processing_messages_while_the_task_runs()
        {
            var actor = await ActorRegistry.GetAsync<PipingStockActor>();
            var probe = CreateTestProbe();

            actor.Tell(new CheckStock("sku-1"), probe);
            await WithTimeout(_stock.Called);
            actor.Tell(Ping.Instance, probe);

            // the lookup is still pending, yet the actor answers the Ping
            await probe.ExpectMsgAsync<Pong>(WaitLimit);
            Assert.False(_stock.IsCompleted);

            _stock.Complete(7);

            var level = await probe.ExpectMsgAsync<StockLevel>(WaitLimit);
            Assert.Equal(7, level.Quantity);
        }

        [Fact]
        public async Task Long_running_work_should_report_progress_and_be_cancelled_when_the_actor_stops()
        {
            var actor = await ActorRegistry.GetAsync<ReportExportActor>();
            var probe = CreateTestProbe();

            actor.Tell(new StartExport(10), probe);
            await probe.ExpectMsgAsync<ExportStarted>(WaitLimit);

            // pages 1 and 2 are done and the task is now waiting on page 3
            Assert.Equal(3, await WithTimeout(_writer.Blocked));

            // the task reported pages 1 and 2 before it blocked on page 3, so that progress is ahead of this query
            actor.Tell(GetExportStatus.Instance, probe);
            var status = await probe.ExpectMsgAsync<ExportStatus>(WaitLimit);
            Assert.True(status.Running);
            Assert.Equal(2, status.PagesDone);

            // the mailbox is free, so a second start is rejected right away
            actor.Tell(new StartExport(5), probe);
            await probe.ExpectMsgAsync<ExportRejected>(WaitLimit);

            probe.Watch(actor);
            actor.Tell(PoisonPill.Instance);
            await probe.ExpectTerminatedAsync(actor, WaitLimit);

            // PostStop cancelled the token the background task was waiting on
            Assert.Equal(3, await WithTimeout(_writer.Cancelled));
        }

        private static async Task<T> WithTimeout<T>(Task<T> task)
        {
            var winner = await Task.WhenAny(task, Task.Delay(WaitLimit));
            if (winner != task)
                throw new TimeoutException($"Task did not complete within {WaitLimit}");
            return await task;
        }
    }
}
