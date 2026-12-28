//-----------------------------------------------------------------------
// <copyright file="EventSourcingDocSpecs.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Pattern;
using Akka.Persistence;
using Akka.TestKit.Xunit;
using Xunit;

namespace DocsExamples.Persistence.EventSourcing
{
    #region es-persist-async
    public sealed class PersistAsyncActor : ReceivePersistentActor
    {
        public override string PersistenceId => "persist-async-sample";

        public PersistAsyncActor()
        {
            RecoverAny(_ => { });

            Command<string>(cmd =>
            {
                Sender.Tell(cmd);

                // no stashing: the next command can run before these handlers do
                PersistAsync($"evt-{cmd}-1", evt => Sender.Tell(evt));
                PersistAsync($"evt-{cmd}-2", evt => Sender.Tell(evt));
            });
        }
    }
    #endregion

    #region es-defer
    public sealed class DeferActor : ReceivePersistentActor
    {
        public override string PersistenceId => "defer-sample";

        public DeferActor()
        {
            RecoverAny(_ => { });

            Command<string>(cmd =>
            {
                Sender.Tell(cmd);
                Persist($"evt-{cmd}-1", evt => Sender.Tell(evt));
                Persist($"evt-{cmd}-2", evt => Sender.Tell(evt));

                // never written to the journal; runs after the two handlers above
                DeferAsync($"evt-{cmd}-3", evt => Sender.Tell(evt));
            });
        }
    }
    #endregion

    #region es-nested-persist
    public sealed class NestedPersistActor : ReceivePersistentActor
    {
        public override string PersistenceId => "nested-persist-sample";

        public NestedPersistActor()
        {
            RecoverAny(_ => { });

            Command<string>(cmd =>
            {
                Sender.Tell(cmd);

                Persist($"{cmd}-outer-1", outer =>
                {
                    Sender.Tell(outer);
                    Persist($"{cmd}-inner-1", inner => Sender.Tell(inner));
                });

                Persist($"{cmd}-outer-2", outer =>
                {
                    Sender.Tell(outer);
                    Persist($"{cmd}-inner-2", inner => Sender.Tell(inner));
                });
            });
        }
    }
    #endregion

    #region es-async-handlers
    public interface ICartReadModel
    {
        Task UpsertAsync(string cartId, CartState state);
    }

    public sealed record AddItems(string CartId, IReadOnlyDictionary<string, int> Items) : ICartCommand;

    public sealed class ProjectingCartActor : ReceivePersistentActor
    {
        private readonly ICartReadModel _readModel;
        private CartState _state = CartState.Empty;

        public ProjectingCartActor(string cartId, ICartReadModel readModel)
        {
            CartId = cartId;
            PersistenceId = "cart-" + cartId;
            _readModel = readModel;

            Recover<ICartEvent>(evt => _state = _state.Apply(evt));

            Command<AddItems>(cmd =>
            {
                var events = cmd.Items.Select(i => new ItemAdded(i.Key, i.Value)).ToList();

                // all events are written atomically; commands stay stashed until onCompleteAsync finishes
                PersistAll(events,
                    handler: evt => { _state = _state.Apply(evt); },
                    onCompleteAsync: async () =>
                    {
                        var sender = Sender;
                        await _readModel.UpsertAsync(CartId, _state);
                        sender.Tell(new CommandAck(CartId));
                    });
            });

            Command<Checkout>(_ =>
            {
                // an async handler: the actor processes nothing else until the task completes
                Persist<ICartEvent>(new CheckedOut(), async evt =>
                {
                    var sender = Sender;
                    _state = _state.Apply(evt);
                    await _readModel.UpsertAsync(CartId, _state);
                    sender.Tell(new CommandAck(CartId));
                });
            });
        }

        public string CartId { get; }

        public override string PersistenceId { get; }
    }
    #endregion

    #region es-safe-shutdown
    public sealed class Shutdown
    {
        public static readonly Shutdown Instance = new();

        private Shutdown()
        {
        }
    }

    public sealed class SafePersistentActor : ReceivePersistentActor
    {
        public override string PersistenceId => "safe-shutdown-sample";

        public SafePersistentActor()
        {
            RecoverAny(_ => { });

            Command<string>(cmd => Persist($"handled-{cmd}", evt => Sender.Tell(evt)));

            // Shutdown is an ordinary message, so it waits in the internal stash behind "a" and "b"
            Command<Shutdown>(_ => Context.Stop(Self));
        }
    }
    #endregion

    public sealed class SkipSnapshotsActor : ReceivePersistentActor
    {
        public SkipSnapshotsActor()
        {
            RecoverAny(_ => { });
            CommandAny(_ => { });
        }

        public override string PersistenceId => "skip-snapshots-sample";

        #region es-recovery-skip-snapshots
        // ignore every snapshot and rebuild from the full event history
        public override Recovery Recovery => new(SnapshotSelectionCriteria.None);
        #endregion
    }

    public sealed class PointInTimeActor : ReceivePersistentActor
    {
        public PointInTimeActor()
        {
            RecoverAny(_ => { });
            CommandAny(_ => { });
        }

        public override string PersistenceId => "point-in-time-sample";

        #region es-recovery-point-in-time
        // state as of sequence number 457: the newest snapshot at or before 457,
        // then the events up to and including 457
        public override Recovery Recovery => new(SnapshotSelectionCriteria.Latest, toSequenceNr: 457);
        #endregion
    }

    public sealed class NoRecoveryActor : ReceivePersistentActor
    {
        public NoRecoveryActor()
        {
            RecoverAny(_ => { });
            CommandAny(_ => { });
        }

        public override string PersistenceId => "no-recovery-sample";

        #region es-recovery-none
        // replay nothing; new events still continue from the highest stored sequence number
        public override Recovery Recovery => Recovery.None;
        #endregion
    }

    public static class CartSupervision
    {
        public static Props SupervisedCart(string cartId)
        {
            #region es-backoff-supervisor
            var cartProps = Props.Create(() => new ShoppingCartActor(cartId));

            // restart the cart 3s, 6s, 12s ... (capped at 30s) after each stop, forever
            var supervisorProps = BackoffSupervisor.Props(
                Backoff.OnStop(
                    cartProps,
                    childName: "cart-" + cartId,
                    minBackoff: TimeSpan.FromSeconds(3),
                    maxBackoff: TimeSpan.FromSeconds(30),
                    randomFactor: 0.2,
                    maxNrOfRetries: -1));
            #endregion

            return supervisorProps;
        }
    }

    public class EventSourcingDocSpecs : TestKit
    {
        private static readonly Config Config = @"
            akka.persistence.journal.plugin = ""akka.persistence.journal.inmem""
            akka.persistence.snapshot-store.plugin = ""akka.persistence.snapshot-store.inmem""
        ";

        public EventSourcingDocSpecs(ITestOutputHelper output) : base(Config, output: output)
        {
        }

        [Fact]
        public async Task ShoppingCart_should_recover_its_state_after_a_restart()
        {
            var cart = Sys.ActorOf(Props.Create(() => new ShoppingCartActor("recover-1")));
            cart.Tell(new AddItem("recover-1", "sku-1", 2), TestActor);
            await ExpectMsgAsync<CommandAck>();
            cart.Tell(new AddItem("recover-1", "sku-2", 1), TestActor);
            await ExpectMsgAsync<CommandAck>();

            Watch(cart);
            Sys.Stop(cart);
            await ExpectTerminatedAsync(cart);

            // same PersistenceId, so the new incarnation replays both events
            var recovered = Sys.ActorOf(Props.Create(() => new ShoppingCartActor("recover-1")));
            recovered.Tell(new GetCart("recover-1"), TestActor);
            var state = await ExpectMsgAsync<CartState>();

            Assert.Equal(2, state.Items["sku-1"]);
            Assert.Equal(1, state.Items["sku-2"]);
        }

        [Fact]
        public async Task ShoppingCart_should_reject_commands_after_checkout()
        {
            var cart = Sys.ActorOf(Props.Create(() => new ShoppingCartActor("checkout-1")));
            cart.Tell(new AddItem("checkout-1", "sku-1", 1), TestActor);
            await ExpectMsgAsync<CommandAck>();
            cart.Tell(new Checkout("checkout-1"), TestActor);
            await ExpectMsgAsync<CommandAck>();

            cart.Tell(new AddItem("checkout-1", "sku-2", 1), TestActor);
            await ExpectMsgAsync<CommandRejected>();
        }

        [Fact]
        public async Task ShoppingCartManager_should_route_by_cart_id()
        {
            var manager = Sys.ActorOf(Props.Create(() => new ShoppingCartManager()));
            manager.Tell(new AddItem("routed-1", "sku-1", 3), TestActor);
            await ExpectMsgAsync<CommandAck>();

            manager.Tell(new GetCart("routed-1"), TestActor);
            var state = await ExpectMsgAsync<CartState>();
            Assert.Equal(3, state.Items["sku-1"]);
        }

        [Fact]
        public async Task PersistAsync_should_run_handlers_in_persist_order()
        {
            var actor = Sys.ActorOf(Props.Create(() => new PersistAsyncActor()));
            actor.Tell("a", TestActor);
            actor.Tell("b", TestActor);

            var received = new List<string>();
            for (var i = 0; i < 6; i++)
                received.Add(await ExpectMsgAsync<string>());

            // handler order is guaranteed; how it interleaves with commands is not
            Assert.True(received.IndexOf("a") < received.IndexOf("evt-a-1"));
            Assert.True(received.IndexOf("evt-a-1") < received.IndexOf("evt-a-2"));
            Assert.True(received.IndexOf("evt-a-2") < received.IndexOf("evt-b-1"));
            Assert.True(received.IndexOf("evt-b-1") < received.IndexOf("evt-b-2"));
        }

        [Fact]
        public async Task DeferAsync_should_run_after_pending_handlers()
        {
            var actor = Sys.ActorOf(Props.Create(() => new DeferActor()));
            actor.Tell("a", TestActor);
            actor.Tell("b", TestActor);

            var received = new List<string>();
            for (var i = 0; i < 8; i++)
                received.Add(await ExpectMsgAsync<string>());

            // Persist stashes "b" until evt-a-2 has been handled; DeferAsync does not stash,
            // so "b" may run before evt-a-3, but evt-a-3 always runs before b's events
            Assert.True(received.IndexOf("a") < received.IndexOf("evt-a-1"));
            Assert.True(received.IndexOf("evt-a-1") < received.IndexOf("evt-a-2"));
            Assert.True(received.IndexOf("evt-a-2") < received.IndexOf("evt-a-3"));
            Assert.True(received.IndexOf("evt-a-2") < received.IndexOf("b"));
            Assert.True(received.IndexOf("evt-a-3") < received.IndexOf("evt-b-1"));
            Assert.True(received.IndexOf("evt-b-2") < received.IndexOf("evt-b-3"));
        }

        [Fact]
        public async Task Nested_Persist_should_keep_stashing_until_inner_handlers_run()
        {
            var actor = Sys.ActorOf(Props.Create(() => new NestedPersistActor()));
            actor.Tell("a", TestActor);
            actor.Tell("b", TestActor);

            foreach (var expected in new[]
                     {
                         "a", "a-outer-1", "a-outer-2", "a-inner-1", "a-inner-2",
                         "b", "b-outer-1", "b-outer-2", "b-inner-1", "b-inner-2"
                     })
                await ExpectMsgAsync(expected);
        }

        [Fact]
        public async Task Async_handlers_should_update_the_read_model_before_replying()
        {
            var readModel = new InMemoryCartReadModel();
            var cart = Sys.ActorOf(Props.Create(() => new ProjectingCartActor("projected-1", readModel)));

            cart.Tell(new AddItems("projected-1", new Dictionary<string, int> { ["sku-1"] = 1, ["sku-2"] = 4 }), TestActor);
            await ExpectMsgAsync<CommandAck>();
            Assert.Equal(4, readModel.Carts["projected-1"].Items["sku-2"]);

            cart.Tell(new Checkout("projected-1"), TestActor);
            await ExpectMsgAsync<CommandAck>();
            Assert.True(readModel.Carts["projected-1"].IsCheckedOut);
        }

        [Fact]
        public async Task Shutdown_message_should_let_stashed_commands_finish()
        {
            var actor = Sys.ActorOf(Props.Create(() => new SafePersistentActor()));
            Watch(actor);

            actor.Tell("a", TestActor);
            actor.Tell("b", TestActor);
            actor.Tell(EventSourcing.Shutdown.Instance, TestActor);

            await ExpectMsgAsync("handled-a");
            await ExpectMsgAsync("handled-b");
            await ExpectTerminatedAsync(actor);
        }

        private sealed class InMemoryCartReadModel : ICartReadModel
        {
            public ConcurrentDictionary<string, CartState> Carts { get; } = new();

            public async Task UpsertAsync(string cartId, CartState state)
            {
                await Task.Yield();
                Carts[cartId] = state;
            }
        }
    }
}
