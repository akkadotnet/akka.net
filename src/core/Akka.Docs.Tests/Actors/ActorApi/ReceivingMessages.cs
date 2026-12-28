//-----------------------------------------------------------------------
// <copyright file="ReceivingMessages.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

// Samples for docs/articles/actors/receive-actor-api.md

using System;
using System.Threading;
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

    // Holds every lookup until Release() so the test controls when the awaits finish.
    public sealed class GatedInventoryStore : IInventoryStore
    {
        private readonly TaskCompletionSource<int> _release =
            new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public void Release() => _release.TrySetResult(0);

        public async Task<int> GetStockAsync(string sku)
        {
            Interlocked.Increment(ref _calls);
            await _release.Task;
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

        [Theory]
        [InlineData(typeof(InventoryActor))]
        [InlineData(typeof(UntypedInventoryActor))]
        public async Task Async_handler_replies_to_original_sender_one_message_at_a_time(Type actorType)
        {
            var store = new GatedInventoryStore();
            var actor = Sys.ActorOf(Props.Create(actorType, store));
            var first = CreateTestProbe();
            var second = CreateTestProbe();

            actor.Tell(new CheckStock("sku-1"), first.Ref);
            actor.Tell(new CheckStock("sku-22"), second.Ref);

            // the first handler is suspended at its await, so the second message hasn't started
            await AwaitConditionAsync(() => Task.FromResult(store.Calls == 1), TimeSpan.FromSeconds(10));
            await first.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));
            Assert.Equal(1, store.Calls);

            store.Release();

            // each reply goes to the sender of its own message, in order
            Assert.Equal(5, (await first.ExpectMsgAsync<StockLevel>(TimeSpan.FromSeconds(10))).Quantity);
            Assert.Equal(6, (await second.ExpectMsgAsync<StockLevel>(TimeSpan.FromSeconds(10))).Quantity);
            await first.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));
            Assert.Equal(2, store.Calls);
        }
    }
}
