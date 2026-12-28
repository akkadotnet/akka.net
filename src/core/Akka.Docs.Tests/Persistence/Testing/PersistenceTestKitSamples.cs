//-----------------------------------------------------------------------
// <copyright file="PersistenceTestKitSamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

// Samples for docs/articles/persistence/persistence-testing.md
namespace DocsExamples.Persistence.Testing
{
    // usings live inside the namespace so that sibling DocsExamples.Persistence.* namespaces
    // can never shadow the Akka.NET types used here
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using Akka.Actor;
    using Akka.Pattern;
    using Akka.Persistence;
    using Akka.Persistence.TestKit;
    using Xunit;

    #region stock-actor
    public sealed record AddStock(int Quantity);

    public sealed record RemoveStock(int Quantity);

    public sealed record StockChanged(int Delta);

    public sealed record StockLevel(string Sku, int Quantity);

    public sealed class GetStock
    {
        public static readonly GetStock Instance = new();

        private GetStock()
        {
        }
    }

    public sealed class StockActor : ReceivePersistentActor
    {
        private int _quantity;

        public StockActor(string sku)
        {
            PersistenceId = $"stock-{sku}";

            Recover<StockChanged>(evt => _quantity += evt.Delta);

            Command<AddStock>(cmd => Change(sku, cmd.Quantity));
            Command<RemoveStock>(cmd => Change(sku, -cmd.Quantity));
            Command<GetStock>(_ => Sender.Tell(new StockLevel(sku, _quantity)));
        }

        public override string PersistenceId { get; }

        private void Change(string sku, int delta)
        {
            if (delta == 0)
            {
                // nothing changed, so there's nothing to persist
                Sender.Tell(new StockLevel(sku, _quantity));
                return;
            }

            Persist(new StockChanged(delta), evt =>
            {
                _quantity += evt.Delta;
                Sender.Tell(new StockLevel(sku, _quantity));
            });
        }
    }
    #endregion

    #region recording-interceptor
    // records every event the journal is asked to write, then lets the write through
    public sealed class RecordingInterceptor : IJournalInterceptor
    {
        private readonly ConcurrentQueue<object> _written = new();

        public IReadOnlyList<object> Written => _written.ToArray();

        public Task InterceptAsync(IPersistentRepresentation message)
        {
            _written.Enqueue(message.Payload);
            return Task.CompletedTask;
        }
    }
    #endregion

    public sealed class StockActorSpecs : Akka.Hosting.TestKit.PersistenceTestKit
    {
        public StockActorSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        #region write-failure-test
        [Fact]
        public async Task Stock_should_stop_when_a_write_fails()
        {
            var stock = Sys.ActorOf(Props.Create(() => new StockActor("sku-1")));
            await WatchAsync(stock);

            await WithJournalWrite(write => write.Fail(), async () =>
            {
                stock.Tell(new AddStock(5), TestActor);

                // OnPersistFailure always stops a persistent actor
                await ExpectTerminatedAsync(stock);
            });
        }
        #endregion

        #region write-rejection-test
        [Fact]
        public async Task Stock_should_keep_running_when_a_write_is_rejected()
        {
            var stock = Sys.ActorOf(Props.Create(() => new StockActor("sku-2")));

            await WithJournalWrite(write => write.Reject(), async () =>
            {
                stock.Tell(new AddStock(5), TestActor);

                // the persist handler never ran, so the change was dropped without a reply
                stock.Tell(GetStock.Instance, TestActor);
                var level = await ExpectMsgAsync<StockLevel>();
                Assert.Equal(0, level.Quantity);
            });

            // the actor is still running, and writes succeed again
            stock.Tell(new AddStock(3), TestActor);
            var after = await ExpectMsgAsync<StockLevel>();
            Assert.Equal(3, after.Quantity);
        }
        #endregion

        #region recovery-failure-test
        [Fact]
        public async Task Stock_should_stop_when_replay_fails()
        {
            var props = Props.Create(() => new StockActor("sku-3"));

            // write one event, then stop the actor
            var stock = Sys.ActorOf(props);
            stock.Tell(new AddStock(5), TestActor);
            await ExpectMsgAsync<StockLevel>();
            await WatchAsync(stock);
            stock.Tell(PoisonPill.Instance);
            await ExpectTerminatedAsync(stock);

            await WithJournalRecovery(recovery => recovery.Fail(), async () =>
            {
                // replaying that event fails, OnRecoveryFailure is called, and the actor stops
                var revived = Sys.ActorOf(props);
                await WatchAsync(revived);
                await ExpectTerminatedAsync(revived);
            });
        }
        #endregion

        #region custom-interceptor-test
        [Fact]
        public async Task Stock_should_not_persist_empty_changes()
        {
            var recorder = new RecordingInterceptor();
            await Journal.OnWrite.SetInterceptorAsync(recorder);

            var stock = Sys.ActorOf(Props.Create(() => new StockActor("sku-4")));
            stock.Tell(new AddStock(5), TestActor);
            await ExpectMsgAsync<StockLevel>();
            stock.Tell(new AddStock(0), TestActor);
            await ExpectMsgAsync<StockLevel>();

            // the reply is sent after the write, so the recorder has already seen it
            var written = Assert.Single(recorder.Written);
            Assert.Equal(new StockChanged(5), written);
        }
        #endregion

        #region hung-journal-test
        [Fact]
        public async Task Stock_should_answer_once_a_hung_journal_responds()
        {
            using var outage = new CancellationTokenSource();

            // every journal operation waits until the outage ends (or a minute passes), then goes through
            await Journal.OnConnect.SetInterceptorAsync(new ConnectionInterceptors.CancelableDelay(
                TimeSpan.FromMinutes(1),
                ConnectionInterceptors.Noop.Instance,
                outage.Token));

            var stock = Sys.ActorOf(Props.Create(() => new StockActor("sku-7")));
            stock.Tell(GetStock.Instance, TestActor);

            // recovery can't finish, so the actor stashes the request and the caller hears nothing
            await ExpectNoMsgAsync(TimeSpan.FromMilliseconds(300));

            // the journal responds again: recovery completes and the stashed request is answered
            outage.Cancel();
            var level = await ExpectMsgAsync<StockLevel>();
            Assert.Equal(0, level.Quantity);
        }
        #endregion

        #region snapshot-connection-test
        [Fact]
        public async Task Stock_should_stop_when_the_snapshot_store_is_unreachable()
        {
            await Snapshots.OnConnect.Fail();

            var stock = Sys.ActorOf(Props.Create(() => new StockActor("sku-5")));
            await WatchAsync(stock);

            // recovery starts by loading a snapshot, and snapshot-is-optional = false by default,
            // so a snapshot store that can't be reached fails recovery even though no snapshot exists
            await ExpectTerminatedAsync(stock);
        }
        #endregion
    }

    #region connection-outage-test
    public sealed class StockOutageSpecs : Akka.Hosting.TestKit.PersistenceTestKit
    {
        private volatile bool _databaseDown = true;
        private int _journalCalls;

        public StockOutageSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        [Fact]
        public async Task Stock_should_come_back_after_a_journal_outage()
        {
            // runs before every journal operation: fail them all while the "database" is down
            await Journal.OnConnect.FailIf(() =>
            {
                Interlocked.Increment(ref _journalCalls);
                return _databaseDown;
            });

            var stockProps = Props.Create(() => new StockActor("sku-6"));
            var supervisor = Sys.ActorOf(BackoffSupervisor.Props(Backoff.OnStop(
                stockProps,
                childName: "stock-sku-6",
                minBackoff: TimeSpan.FromMilliseconds(100),
                maxBackoff: TimeSpan.FromSeconds(1),
                randomFactor: 0.2,
                maxNrOfRetries: -1)));

            // recovery fails, the actor stops, and the supervisor starts it again
            await AwaitConditionAsync(
                () => Volatile.Read(ref _journalCalls) >= 2,
                TimeSpan.FromSeconds(10),
                "the supervisor should have restarted the actor at least once");

            // the outage ends
            _databaseDown = false;

            // a later incarnation recovers and answers again
            await AwaitAssertAsync(async () =>
            {
                var level = await supervisor.Ask<StockLevel>(GetStock.Instance, TimeSpan.FromMilliseconds(500));
                Assert.Equal(0, level.Quantity);
            }, TimeSpan.FromSeconds(10));
        }
    }
    #endregion
}
