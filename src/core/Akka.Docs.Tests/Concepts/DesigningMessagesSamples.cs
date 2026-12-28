//-----------------------------------------------------------------------
// <copyright file="DesigningMessagesSamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

// Samples for docs/articles/concepts/designing-messages.md

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.TestKit.Xunit;
using Xunit;
using static DocsExamples.Concepts.DesigningMessages.CartCommands;
using static DocsExamples.Concepts.DesigningMessages.CartEvents;
using static DocsExamples.Concepts.DesigningMessages.CartQueries;

namespace DocsExamples.Concepts.DesigningMessages
{
    #region cart-protocol
    // every cart message carries the ID of the cart it's for
    public interface IWithCartId
    {
        string CartId { get; }
    }

    // commands: ask the cart to do something, which it may refuse
    public static class CartCommands
    {
        public sealed record AddItem(string CartId, string Sku, int Quantity) : IWithCartId;

        public sealed record RemoveItem(string CartId, string Sku) : IWithCartId;

        public sealed record CheckOut(string CartId) : IWithCartId;
    }

    // events: facts about what already happened, named in the past tense
    public static class CartEvents
    {
        public sealed record ItemAdded(string CartId, string Sku, int Quantity) : IWithCartId;

        public sealed record ItemRemoved(string CartId, string Sku) : IWithCartId;

        public sealed record CartCheckedOut(string CartId, ImmutableDictionary<string, int> Items) : IWithCartId;

        public sealed record CommandRejected(string CartId, string Reason) : IWithCartId;
    }

    // queries: read state without changing it, and the replies that answer them
    public static class CartQueries
    {
        public sealed record GetCart(string CartId) : IWithCartId;

        public sealed record CartContents(string CartId, ImmutableDictionary<string, int> Items) : IWithCartId;
    }
    #endregion

    #region cart-actor
    public sealed class CartActor : ReceiveActor
    {
        // private state can be mutable: only this actor ever touches it
        private readonly Dictionary<string, int> _items = new();
        private bool _checkedOut;

        public CartActor(string cartId)
        {
            Receive<AddItem>(cmd => _checkedOut, cmd =>
                Sender.Tell(new CommandRejected(cmd.CartId, "cart is already checked out")));

            Receive<AddItem>(cmd => cmd.Quantity <= 0, cmd =>
                Sender.Tell(new CommandRejected(cmd.CartId, "quantity must be positive")));

            Receive<AddItem>(cmd =>
            {
                _items[cmd.Sku] = (_items.TryGetValue(cmd.Sku, out var current) ? current : 0) + cmd.Quantity;
                Sender.Tell(new ItemAdded(cmd.CartId, cmd.Sku, cmd.Quantity));
            });

            Receive<RemoveItem>(cmd =>
            {
                _items.Remove(cmd.Sku);
                Sender.Tell(new ItemRemoved(cmd.CartId, cmd.Sku));
            });

            Receive<CheckOut>(cmd =>
            {
                _checkedOut = true;
                Sender.Tell(new CartCheckedOut(cmd.CartId, _items.ToImmutableDictionary()));
            });

            // copy the state into an immutable collection before it leaves the actor
            Receive<GetCart>(query =>
                Sender.Tell(new CartContents(cartId, _items.ToImmutableDictionary())));
        }
    }
    #endregion

    #region correlation-ids
    public static class PaymentProtocol
    {
        // the PaymentId ties each reply to the request that caused it
        public sealed record ChargeCard(Guid PaymentId, string CartId, decimal Amount);

        public sealed record CardCharged(Guid PaymentId);

        public sealed record CardDeclined(Guid PaymentId, string Reason);
    }

    public static class CheckoutProtocol
    {
        public sealed record PayForCart(string CartId, decimal Amount);

        public sealed record PaymentCompleted(string CartId);

        public sealed record PaymentFailed(string CartId, string Reason);
    }

    public sealed class CheckoutActor : ReceiveActor
    {
        private sealed record PendingPayment(string CartId, IActorRef ReplyTo);

        // several payments can be in flight at once, and replies can arrive in any order
        private readonly Dictionary<Guid, PendingPayment> _pending = new();

        public CheckoutActor(IActorRef payments)
        {
            Receive<CheckoutProtocol.PayForCart>(pay =>
            {
                var paymentId = Guid.NewGuid();
                _pending[paymentId] = new PendingPayment(pay.CartId, Sender);
                payments.Tell(new PaymentProtocol.ChargeCard(paymentId, pay.CartId, pay.Amount));
            });

            Receive<PaymentProtocol.CardCharged>(charged =>
            {
                if (TryComplete(charged.PaymentId, out var pending))
                    pending.ReplyTo.Tell(new CheckoutProtocol.PaymentCompleted(pending.CartId));
            });

            Receive<PaymentProtocol.CardDeclined>(declined =>
            {
                if (TryComplete(declined.PaymentId, out var pending))
                    pending.ReplyTo.Tell(new CheckoutProtocol.PaymentFailed(pending.CartId, declined.Reason));
            });
        }

        private bool TryComplete(Guid paymentId, out PendingPayment pending)
        {
            // an unknown ID is a duplicate or a reply that arrived after we gave up: ignore it
            if (!_pending.TryGetValue(paymentId, out pending))
                return false;

            _pending.Remove(paymentId);
            return true;
        }
    }
    #endregion

    // test double: declines any charge over 100
    public sealed class FakePaymentsActor : ReceiveActor
    {
        public FakePaymentsActor()
        {
            Receive<PaymentProtocol.ChargeCard>(charge =>
            {
                if (charge.Amount > 100m)
                    Sender.Tell(new PaymentProtocol.CardDeclined(charge.PaymentId, "limit exceeded"));
                else
                    Sender.Tell(new PaymentProtocol.CardCharged(charge.PaymentId));
            });
        }
    }

    public class DesigningMessagesSpecs : TestKit
    {
        public DesigningMessagesSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        [Fact]
        public void Records_with_the_same_values_should_be_equal()
        {
            // records compare by value, which makes test assertions on replies straightforward
            Assert.Equal(new AddItem("cart-1", "sku-1", 2), new AddItem("cart-1", "sku-1", 2));
        }

        [Fact]
        public async Task Cart_contents_reply_should_not_change_when_the_cart_changes()
        {
            var cart = Sys.ActorOf(Props.Create(() => new CartActor("cart-1")));

            cart.Tell(new AddItem("cart-1", "sku-1", 2), TestActor);
            await ExpectMsgAsync(new ItemAdded("cart-1", "sku-1", 2));

            cart.Tell(new GetCart("cart-1"), TestActor);
            var before = await ExpectMsgAsync<CartContents>();

            cart.Tell(new AddItem("cart-1", "sku-2", 1), TestActor);
            await ExpectMsgAsync<ItemAdded>();

            // the earlier reply is a snapshot, not a live view of the actor's dictionary
            Assert.Single(before.Items);
            Assert.Equal(2, before.Items["sku-1"]);
        }

        [Fact]
        public async Task Cart_should_reject_commands_after_checkout()
        {
            var cart = Sys.ActorOf(Props.Create(() => new CartActor("cart-1")));

            cart.Tell(new CheckOut("cart-1"), TestActor);
            await ExpectMsgAsync<CartCheckedOut>();

            cart.Tell(new AddItem("cart-1", "sku-1", 1), TestActor);
            await ExpectMsgAsync<CommandRejected>();
        }

        [Fact]
        public async Task Correlation_ids_should_route_each_reply_to_the_right_requester()
        {
            var payments = Sys.ActorOf(Props.Create(() => new FakePaymentsActor()));
            var checkout = Sys.ActorOf(Props.Create(() => new CheckoutActor(payments)));
            var small = CreateTestProbe();
            var large = CreateTestProbe();

            checkout.Tell(new CheckoutProtocol.PayForCart("cart-small", 20m), small.Ref);
            checkout.Tell(new CheckoutProtocol.PayForCart("cart-large", 500m), large.Ref);

            await small.ExpectMsgAsync(new CheckoutProtocol.PaymentCompleted("cart-small"));
            await large.ExpectMsgAsync<CheckoutProtocol.PaymentFailed>(f => f.CartId == "cart-large");
        }
    }
}
