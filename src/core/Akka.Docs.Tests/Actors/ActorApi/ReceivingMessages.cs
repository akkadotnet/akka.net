//-----------------------------------------------------------------------
// <copyright file="ReceivingMessages.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

// Samples for docs/articles/actors/receive-actor-api.md

using System.Threading.Tasks;
using Akka.Actor;
using Akka.TestKit.Xunit;
using Xunit;

namespace DocsExamples.Actors.ActorApi.Receiving
{
    #region handler-order
    public sealed class OrderedHandlersActor : ReceiveActor
    {
        public OrderedHandlersActor()
        {
            // handlers are tried in registration order and the first match wins
            Receive<string>(s => s.Length > 5, s => Sender.Tell($"long: {s}"));
            Receive<string>(s => Sender.Tell($"short: {s}"));

            // a catch-all must come last: registering a handler after it throws InvalidOperationException
            ReceiveAny(o => Sender.Tell($"other: {o}"));
        }
    }
    #endregion

    #region receive-async
    public interface IInventoryStore
    {
        Task<int> GetStockAsync(string sku);
    }

    public sealed record CheckStock(string Sku);

    public sealed record StockLevel(string Sku, int Quantity);

    public sealed class InventoryActor : ReceiveActor
    {
        public InventoryActor(IInventoryStore store)
        {
            ReceiveAsync<CheckStock>(async check =>
            {
                // no other message is processed until this Task completes
                var quantity = await store.GetStockAsync(check.Sku);

                // Sender still refers to the sender of this message after the await
                Sender.Tell(new StockLevel(check.Sku, quantity));
            });
        }
    }
    #endregion

    #region untyped-run-task
    public sealed class UntypedInventoryActor : UntypedActor
    {
        private readonly IInventoryStore _store;

        public UntypedInventoryActor(IInventoryStore store)
        {
            _store = store;
        }

        protected override void OnReceive(object message)
        {
            switch (message)
            {
                case CheckStock check:
                    // same semantics as ReceiveAsync: the mailbox waits for the Task
                    RunTask(async () =>
                    {
                        var quantity = await _store.GetStockAsync(check.Sku);
                        Sender.Tell(new StockLevel(check.Sku, quantity));
                    });
                    break;
                default:
                    Unhandled(message);
                    break;
            }
        }
    }
    #endregion

    public sealed class FakeInventoryStore : IInventoryStore
    {
        public async Task<int> GetStockAsync(string sku)
        {
            await Task.Delay(10);
            return sku.Length;
        }
    }

    public class ReceivingMessagesSpecs : TestKit
    {
        [Fact]
        public async Task First_matching_handler_should_win()
        {
            var actor = Sys.ActorOf(Props.Create<OrderedHandlersActor>(), "ordered");

            actor.Tell("123456", TestActor);
            await ExpectMsgAsync("long: 123456");

            actor.Tell("abc", TestActor);
            await ExpectMsgAsync("short: abc");

            actor.Tell(42, TestActor);
            await ExpectMsgAsync("other: 42");
        }

        [Fact]
        public async Task ReceiveAsync_and_RunTask_should_reply_to_original_sender()
        {
            var store = new FakeInventoryStore();
            var receiveActor = Sys.ActorOf(Props.Create(() => new InventoryActor(store)), "inventory");
            var untypedActor = Sys.ActorOf(Props.Create(() => new UntypedInventoryActor(store)), "untyped-inventory");

            foreach (var actor in new[] { receiveActor, untypedActor })
            {
                actor.Tell(new CheckStock("sku-1"), TestActor);
                actor.Tell(new CheckStock("sku-22"), TestActor);

                // replies arrive in order because each handler finishes before the next message starts
                Assert.Equal(5, (await ExpectMsgAsync<StockLevel>(System.TimeSpan.FromSeconds(10))).Quantity);
                Assert.Equal(6, (await ExpectMsgAsync<StockLevel>(System.TimeSpan.FromSeconds(10))).Quantity);
            }
        }
    }
}
