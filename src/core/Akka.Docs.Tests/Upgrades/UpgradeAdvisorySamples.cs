//-----------------------------------------------------------------------
// <copyright file="UpgradeAdvisorySamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

// Samples for docs/community/whats-new/akkadotnet-v1.5-upgrade-advisories.md
// Nothing here opens a socket or forms a cluster: the cluster and singleton samples only compile,
// and the tests at the bottom run against a plain local ActorSystem.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka;
using Akka.Actor;
using Akka.Cluster;
using Akka.Cluster.Tools.Singleton;
using Akka.Event;
using Akka.Hosting;
using Akka.IO;
using Akka.Persistence;
using Akka.Persistence.Journal;
using Akka.TestKit.Xunit;
using Xunit;

namespace DocsExamples.Upgrades
{
    // ---------------------------------------------------------------
    // v1.5.42: Akka.IO.Tcp
    // ---------------------------------------------------------------

    public static class TcpManagerLookup
    {
        #region tcp-manager-lookup
        public static IActorRef GetTcpManager(ActorSystem system)
        {
            // replaces Tcp.Instance.Apply(system).Manager, which was removed in v1.5.42
            return system.Tcp();
        }
        #endregion
    }

    // ---------------------------------------------------------------
    // v1.5.42: persistence plugin API
    // ---------------------------------------------------------------

    // stand-in for a database driver, so the journal below compiles without one
    public interface IEventStoreClient
    {
        Task AppendAsync(string persistenceId, IReadOnlyList<IPersistentRepresentation> events,
            CancellationToken cancellationToken);

        Task<IReadOnlyList<IPersistentRepresentation>> ReadAsync(string persistenceId, long fromSequenceNr,
            long toSequenceNr, long max);

        Task<long> ReadHighestSequenceNrAsync(string persistenceId, CancellationToken cancellationToken);

        Task DeleteToAsync(string persistenceId, long toSequenceNr, CancellationToken cancellationToken);
    }

    public sealed class InMemoryEventStoreClient : IEventStoreClient
    {
        private readonly Dictionary<string, List<IPersistentRepresentation>> _events = new();
        private readonly object _lock = new();

        public Task AppendAsync(string persistenceId, IReadOnlyList<IPersistentRepresentation> events,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                if (!_events.TryGetValue(persistenceId, out var stream))
                {
                    stream = new List<IPersistentRepresentation>();
                    _events[persistenceId] = stream;
                }

                stream.AddRange(events);
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<IPersistentRepresentation>> ReadAsync(string persistenceId, long fromSequenceNr,
            long toSequenceNr, long max)
        {
            lock (_lock)
            {
                IReadOnlyList<IPersistentRepresentation> result = _events.TryGetValue(persistenceId, out var stream)
                    ? stream
                        .Where(e => e.SequenceNr >= fromSequenceNr && e.SequenceNr <= toSequenceNr)
                        .Take(max > int.MaxValue ? int.MaxValue : (int)max)
                        .ToList()
                    : new List<IPersistentRepresentation>();
                return Task.FromResult(result);
            }
        }

        public Task<long> ReadHighestSequenceNrAsync(string persistenceId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                var highest = _events.TryGetValue(persistenceId, out var stream) && stream.Count > 0
                    ? stream.Max(e => e.SequenceNr)
                    : 0L;
                return Task.FromResult(highest);
            }
        }

        public Task DeleteToAsync(string persistenceId, long toSequenceNr, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                if (_events.TryGetValue(persistenceId, out var stream))
                    stream.RemoveAll(e => e.SequenceNr <= toSequenceNr);
            }

            return Task.CompletedTask;
        }
    }

    #region journal-cancellation-token
    public sealed class ExampleJournal : AsyncWriteJournal
    {
        private readonly IEventStoreClient _store;

        public ExampleJournal() : this(new InMemoryEventStoreClient())
        {
        }

        public ExampleJournal(IEventStoreClient store)
        {
            _store = store;
        }

        // the circuit breaker cancels this token when the call times out or fails,
        // so pass it to every driver call that accepts one
        protected override async Task<IImmutableList<Exception>> WriteMessagesAsync(
            IEnumerable<AtomicWrite> messages, CancellationToken cancellationToken)
        {
            foreach (var write in messages)
            {
                var events = (IImmutableList<IPersistentRepresentation>)write.Payload;
                await _store.AppendAsync(write.PersistenceId, events, cancellationToken);
            }

            return null; // null == every write succeeded
        }

        protected override Task DeleteMessagesToAsync(string persistenceId, long toSequenceNr,
            CancellationToken cancellationToken)
            => _store.DeleteToAsync(persistenceId, toSequenceNr, cancellationToken);

        public override Task<long> ReadHighestSequenceNrAsync(string persistenceId, long fromSequenceNr,
            CancellationToken cancellationToken)
            => _store.ReadHighestSequenceNrAsync(persistenceId, cancellationToken);

        // replay didn't change in v1.5.42: it has no token
        public override async Task ReplayMessagesAsync(IActorContext context, string persistenceId,
            long fromSequenceNr, long toSequenceNr, long max, Action<IPersistentRepresentation> recoveryCallback)
        {
            var events = await _store.ReadAsync(persistenceId, fromSequenceNr, toSequenceNr, max);
            foreach (var e in events)
                recoveryCallback(e);
        }
    }
    #endregion

    // ---------------------------------------------------------------
    // v1.5.72: non-blocking cluster startup
    // ---------------------------------------------------------------

    #region cluster-member-up
    public static class ClusterStartupGate
    {
        // Cluster.Get returns before the cluster's internal actors exist,
        // so wait for this node to reach Up instead of treating Get as "started"
        public static async Task WaitUntilUpAsync(ActorSystem system, CancellationToken cancellationToken = default)
        {
            var up = new TaskCompletionSource<Done>(TaskCreationOptions.RunContinuationsAsynchronously);

            using (cancellationToken.Register(() => up.TrySetCanceled(cancellationToken)))
            {
                // runs right away if this node is already Up
                Cluster.Get(system).RegisterOnMemberUp(() => up.TrySetResult(Done.Instance));
                await up.Task.ConfigureAwait(false);
            }
        }
    }
    #endregion

    // ---------------------------------------------------------------
    // v1.5.72: remember-entities write timeout
    // ---------------------------------------------------------------

    public static class ShardingTimeoutSamples
    {
        #region sharding-updating-state-timeout
        public static AkkaConfigurationBuilder WithSlowRememberEntitiesStore(this AkkaConfigurationBuilder akka)
        {
            // since v1.5.72 remember-entities writes are bounded by updating-state-timeout (default 5s)
            return akka.AddHocon("akka.cluster.sharding.updating-state-timeout = 15s", HoconAddMode.Prepend);
        }
        #endregion
    }

    // ---------------------------------------------------------------
    // v1.5.32: ClusterSingleton.Init deprecation
    // ---------------------------------------------------------------

    public sealed class Increment
    {
        public static readonly Increment Instance = new();
        private Increment() { }
    }

    public sealed class StopCounter
    {
        public static readonly StopCounter Instance = new();
        private StopCounter() { }
    }

    public sealed class GlobalCounter : ReceiveActor
    {
        private int _count;

        public GlobalCounter()
        {
            Receive<Increment>(_ =>
            {
                _count++;
                Sender.Tell(_count);
            });
            Receive<StopCounter>(_ => Context.Stop(Self));
        }

        public static Props CreateProps() => Props.Create(() => new GlobalCounter());
    }

    public static class SingletonMigration
    {
        #region singleton-manager-proxy
        public static IActorRef StartGlobalCounter(ActorSystem system)
        {
            var managerSettings = ClusterSingletonManagerSettings.Create(system)
                .WithSingletonName("GlobalCounter");

            // keep the "singletonManager{singletonName}" name so old and new nodes find the same singleton
            system.ActorOf(
                ClusterSingletonManager.Props(
                    singletonProps: GlobalCounter.CreateProps(),
                    terminationMessage: StopCounter.Instance,
                    settings: managerSettings),
                "singletonManagerGlobalCounter");

            var proxySettings = ClusterSingletonProxySettings.Create(system)
                .WithSingletonName("GlobalCounter");

            return system.ActorOf(
                ClusterSingletonProxy.Props(
                    singletonManagerPath: "/user/singletonManagerGlobalCounter",
                    settings: proxySettings),
                "singletonProxyGlobalCounter");
        }
        #endregion
    }

    // ---------------------------------------------------------------
    // v1.4 to v1.5: logging more than 6 arguments
    // ---------------------------------------------------------------

    public static class ShipmentLogging
    {
        #region log-many-arguments
        public static void LogShipment(ILoggingAdapter log, string orderId, string origin, string destination,
            string carrier, DateTime shippedOn, double weightKg, string customerId)
        {
            // past 6 arguments there are no generic overloads, so pass an explicit object[]
            log.Info("Order {0} shipped from {1} to {2} via {3} on {4:d}, {5} kg, customer {6}",
                new object[] { orderId, origin, destination, carrier, shippedOn, weightKg, customerId });
        }
        #endregion
    }

    // ---------------------------------------------------------------
    // Tests: local ActorSystem only
    // ---------------------------------------------------------------

    public class UpgradeAdvisorySpecs : TestKit
    {
        [Fact]
        public void Tcp_extension_method_returns_the_TCP_manager()
        {
            Assert.Equal(Tcp.Manager(Sys), TcpManagerLookup.GetTcpManager(Sys));
        }

        [Fact]
        public async Task More_than_six_arguments_are_logged()
        {
            await EventFilter.Info(contains: "Order order-1 shipped from Oslo to Austin").ExpectOneAsync(() =>
            {
                ShipmentLogging.LogShipment(Sys.Log, "order-1", "Oslo", "Austin", "DHL",
                    new DateTime(2025, 1, 2), 12.5, "customer-9");
                return Task.CompletedTask;
            });
        }
    }

    public sealed class GetHistory
    {
        public static readonly GetHistory Instance = new();
        private GetHistory() { }
    }

    public sealed class OrderHistoryActor : ReceivePersistentActor
    {
        private readonly List<string> _history = new();

        public OrderHistoryActor(string orderId)
        {
            PersistenceId = orderId;

            Recover<string>(evt => _history.Add(evt));

            Command<GetHistory>(_ => Sender.Tell(string.Join(",", _history)));
            Command<string>(evt => Persist(evt, e =>
            {
                _history.Add(e);
                Sender.Tell(Done.Instance);
            }));
        }

        public override string PersistenceId { get; }
    }

    public class ExampleJournalSpecs : TestKit
    {
        private const string JournalConfig = @"
            akka.persistence.journal.plugin = ""akka.persistence.journal.example""
            akka.persistence.journal.example {
                class = ""DocsExamples.Upgrades.ExampleJournal, Akka.Docs.Tests""
                plugin-dispatcher = ""akka.actor.default-dispatcher""
            }
            akka.persistence.snapshot-store.plugin = ""akka.persistence.snapshot-store.inmem""
        ";

        public ExampleJournalSpecs() : base(JournalConfig)
        {
        }

        [Fact]
        public async Task Example_journal_recovers_persisted_events()
        {
            var first = Sys.ActorOf(Props.Create(() => new OrderHistoryActor("order-1")));
            first.Tell("created");
            await ExpectMsgAsync<Done>();
            first.Tell("paid");
            await ExpectMsgAsync<Done>();

            Watch(first);
            first.Tell(PoisonPill.Instance);
            await ExpectTerminatedAsync(first);

            // a new incarnation replays both events through the journal
            var second = Sys.ActorOf(Props.Create(() => new OrderHistoryActor("order-1")));
            second.Tell(GetHistory.Instance);
            Assert.Equal("created,paid", await ExpectMsgAsync<string>());
        }
    }
}
