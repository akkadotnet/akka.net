//-----------------------------------------------------------------------
// <copyright file="EventSourcingCart.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Immutable;
using Akka.Actor;
using Akka.Event;
using Akka.Persistence;

namespace DocsExamples.Persistence.EventSourcing
{
    #region es-cart-protocol
    // commands: requests that the actor validates and may reject
    public interface ICartCommand
    {
        string CartId { get; }
    }

    public sealed record AddItem(string CartId, string Sku, int Quantity) : ICartCommand;

    public sealed record Checkout(string CartId) : ICartCommand;

    // queries read state and never produce events
    public sealed record GetCart(string CartId) : ICartCommand;

    // events: facts that already passed validation
    public interface ICartEvent
    {
    }

    public sealed record ItemAdded(string Sku, int Quantity) : ICartEvent;

    public sealed record CheckedOut() : ICartEvent;

    // replies
    public sealed record CommandAck(string CartId);

    public sealed record CommandRejected(string CartId, string Reason);

    // state is an immutable value; Apply is the only way it changes
    public sealed record CartState(ImmutableDictionary<string, int> Items, bool IsCheckedOut)
    {
        public static readonly CartState Empty = new(ImmutableDictionary<string, int>.Empty, false);

        public CartState Apply(ICartEvent evt)
        {
            switch (evt)
            {
                case ItemAdded added:
                    var current = Items.TryGetValue(added.Sku, out var qty) ? qty : 0;
                    return this with { Items = Items.SetItem(added.Sku, current + added.Quantity) };
                case CheckedOut:
                    return this with { IsCheckedOut = true };
                default:
                    return this;
            }
        }
    }
    #endregion

    #region es-cart-actor
    public sealed class ShoppingCartActor : ReceivePersistentActor
    {
        private const int SnapshotInterval = 100;
        private readonly ILoggingAdapter _log = Context.GetLogger();
        private CartState _state = CartState.Empty;

        public ShoppingCartActor(string cartId)
        {
            CartId = cartId;

            // the "cart-" prefix keeps these ids distinct from other entity types in the same journal
            PersistenceId = "cart-" + cartId;

            // recovery: rebuild state from the latest snapshot plus the events after it
            Recover<SnapshotOffer>(offer =>
            {
                if (offer.Snapshot is CartState state)
                    _state = state;
            });
            Recover<ICartEvent>(evt => _state = _state.Apply(evt));
            Recover<RecoveryCompleted>(_ =>
                _log.Debug("Cart {0} recovered with {1} line items", CartId, _state.Items.Count));

            // commands: validate against current state, then persist what happened
            Command<AddItem>(cmd =>
            {
                if (_state.IsCheckedOut)
                    Sender.Tell(new CommandRejected(CartId, "cart is already checked out"));
                else if (cmd.Quantity <= 0)
                    Sender.Tell(new CommandRejected(CartId, "quantity must be positive"));
                else
                    Persist<ICartEvent>(new ItemAdded(cmd.Sku, cmd.Quantity), Handle);
            });

            Command<Checkout>(_ =>
            {
                if (_state.IsCheckedOut || _state.Items.IsEmpty)
                    Sender.Tell(new CommandRejected(CartId, "nothing to check out"));
                else
                    Persist<ICartEvent>(new CheckedOut(), Handle);
            });

            Command<GetCart>(_ => Sender.Tell(_state));

            Command<SaveSnapshotSuccess>(_ => { });
            Command<SaveSnapshotFailure>(failure =>
                _log.Warning(failure.Cause, "Snapshot failed for {0}; recovery will replay more events", PersistenceId));
        }

        public string CartId { get; }

        public override string PersistenceId { get; }

        // runs only after the journal confirms the write
        private void Handle(ICartEvent evt)
        {
            _state = _state.Apply(evt);

            // Sender is still the sender of the command that produced this event
            Sender.Tell(new CommandAck(CartId));

            if (LastSequenceNr % SnapshotInterval == 0)
                SaveSnapshot(_state);
        }
    }
    #endregion

    #region es-cart-parent
    // creates one ShoppingCartActor per cart id and forwards commands to it;
    // in a cluster, a Cluster.Sharding ShardRegion takes this job
    public sealed class ShoppingCartManager : ReceiveActor
    {
        public ShoppingCartManager()
        {
            Receive<ICartCommand>(cmd =>
            {
                var name = Uri.EscapeDataString(cmd.CartId);
                var cart = Context.Child(name);
                if (cart.IsNobody())
                    cart = Context.ActorOf(Props.Create(() => new ShoppingCartActor(cmd.CartId)), name);

                cart.Forward(cmd);
            });
        }
    }
    #endregion
}
