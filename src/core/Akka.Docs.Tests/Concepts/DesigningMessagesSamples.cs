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
            // a checked-out cart refuses every command
            Receive<AddItem>(_ => _checkedOut, cmd => RejectCheckedOut(cmd.CartId));
            Receive<RemoveItem>(_ => _checkedOut, cmd => RejectCheckedOut(cmd.CartId));
            Receive<CheckOut>(_ => _checkedOut, cmd => RejectCheckedOut(cmd.CartId));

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

        private void RejectCheckedOut(string cartId) =>
            Sender.Tell(new CommandRejected(cartId, "cart is already checked out"));
    }
    #endregion

    #region correlation-ids
    public static class PaymentProtocol
    {
        // the PaymentId ties each reply to the request that caused it
        public sealed record ChargeCard(Guid PaymentId, string CartId, decimal Amount);

        public sealed record CardCharged(Guid PaymentId);

        public sealed record CardDeclined(Guid PaymentId, string Reason);

        public sealed record RefundCard(Guid PaymentId);
    }

    public static class CheckoutProtocol
    {
        public sealed record PayForCart(string CartId, decimal Amount);

        public sealed record PaymentCompleted(string CartId);

        public sealed record PaymentFailed(string CartId, string Reason);

        // no answer in time: the card may or may not have been charged
        public sealed record PaymentUnconfirmed(string CartId);
    }

    public sealed class CheckoutActor : ReceiveActor, IWithTimers
    {
        private sealed record PendingPayment(string CartId, IActorRef ReplyTo, bool TimedOut);

        private sealed record PaymentTimedOut(Guid PaymentId);

        // several payments can be in flight at once, and replies can arrive in any order
        private readonly Dictionary<Guid, PendingPayment> _pending = new();

        public ITimerScheduler Timers { get; set; }

        public CheckoutActor(IActorRef payments, TimeSpan paymentTimeout)
        {
            Receive<CheckoutProtocol.PayForCart>(pay =>
            {
                var paymentId = Guid.NewGuid();
                _pending[paymentId] = new PendingPayment(pay.CartId, Sender, TimedOut: false);
                payments.Tell(new PaymentProtocol.ChargeCard(paymentId, pay.CartId, pay.Amount));

                // don't keep the requester waiting forever
                Timers.StartSingleTimer(paymentId, new PaymentTimedOut(paymentId), paymentTimeout);
            });

            Receive<PaymentProtocol.CardCharged>(charged =>
            {
                if (!TryComplete(charged.PaymentId, out var pending))
                    return;

                // charged after we stopped waiting: the checkout didn't go through, so give the money back
                if (pending.TimedOut)
                    payments.Tell(new PaymentProtocol.RefundCard(charged.PaymentId));
                else
                    pending.ReplyTo.Tell(new CheckoutProtocol.PaymentCompleted(pending.CartId));
            });

            Receive<PaymentProtocol.CardDeclined>(declined =>
            {
                if (TryComplete(declined.PaymentId, out var pending) && !pending.TimedOut)
                    pending.ReplyTo.Tell(new CheckoutProtocol.PaymentFailed(pending.CartId, declined.Reason));
            });

            Receive<PaymentTimedOut>(timedOut =>
            {
                if (!_pending.TryGetValue(timedOut.PaymentId, out var pending))
                    return;

                // the outcome is unknown, so keep the entry until the payment service answers
                _pending[timedOut.PaymentId] = pending with { TimedOut = true };
                pending.ReplyTo.Tell(new CheckoutProtocol.PaymentUnconfirmed(pending.CartId));
            });
        }

        private bool TryComplete(Guid paymentId, out PendingPayment pending)
        {
            // an ID we aren't waiting for, such as a duplicate reply: ignore it
            if (!_pending.TryGetValue(paymentId, out pending))
                return false;

            _pending.Remove(paymentId);
            Timers.Cancel(paymentId);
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

            cart.Tell(new RemoveItem("cart-1", "sku-1"), TestActor);
            await ExpectMsgAsync<CommandRejected>();

            cart.Tell(new CheckOut("cart-1"), TestActor);
            await ExpectMsgAsync<CommandRejected>();
        }

        [Fact]
        public async Task Correlation_ids_should_route_each_reply_to_the_right_requester()
        {
            var payments = Sys.ActorOf(Props.Create(() => new FakePaymentsActor()));
            var checkout = Sys.ActorOf(Props.Create(() => new CheckoutActor(payments, TimeSpan.FromSeconds(3))));
            var small = CreateTestProbe();
            var large = CreateTestProbe();

            checkout.Tell(new CheckoutProtocol.PayForCart("cart-small", 20m), small.Ref);
            checkout.Tell(new CheckoutProtocol.PayForCart("cart-large", 500m), large.Ref);

            await small.ExpectMsgAsync(new CheckoutProtocol.PaymentCompleted("cart-small"));
            await large.ExpectMsgAsync<CheckoutProtocol.PaymentFailed>(f => f.CartId == "cart-large");
        }

        [Fact]
        public async Task Payment_should_be_unconfirmed_without_a_reply_and_refunded_if_charged_late()
        {
            var payments = CreateTestProbe();
            var requester = CreateTestProbe();
            var checkout = Sys.ActorOf(Props.Create(() =>
                new CheckoutActor(payments.Ref, TimeSpan.FromMilliseconds(200))));

            checkout.Tell(new CheckoutProtocol.PayForCart("cart-1", 20m), requester.Ref);
            var charge = await payments.ExpectMsgAsync<PaymentProtocol.ChargeCard>();

            await requester.ExpectMsgAsync(
                new CheckoutProtocol.PaymentUnconfirmed("cart-1"), TimeSpan.FromSeconds(3));

            // the charge went through after all, so it's refunded, once
            checkout.Tell(new PaymentProtocol.CardCharged(charge.PaymentId), payments.Ref);
            await payments.ExpectMsgAsync(new PaymentProtocol.RefundCard(charge.PaymentId));
            checkout.Tell(new PaymentProtocol.CardCharged(charge.PaymentId), payments.Ref);
            await payments.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));
            await requester.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(300));
        }
    }
}
