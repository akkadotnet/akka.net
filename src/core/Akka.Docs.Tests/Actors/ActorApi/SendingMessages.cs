//-----------------------------------------------------------------------
// <copyright file="SendingMessages.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

// Samples for docs/articles/actors/receive-actor-api.md

using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.TestKit.Xunit;
using DocsExamples.Actors.ActorApi.Defining;
using Xunit;

namespace DocsExamples.Actors.ActorApi.Sending
{
    public static class AskExamples
    {
        #region ask-with-timeout
        public static async Task<int?> TryGetCountAsync(IActorRef counter, string key)
        {
            try
            {
                // always pass a timeout: akka.actor.ask-timeout defaults to infinite
                var result = await counter.Ask<CountResult>(
                    new CounterQueries.GetCount(key), TimeSpan.FromSeconds(3));
                return result.Count;
            }
            catch (AskTimeoutException)
            {
                // no reply within 3 seconds: the actor is busy, stopped, or never replies to this message
                return null;
            }
        }
        #endregion
    }

    #region reply-with-failure
    public sealed record Divide(int Numerator, int Denominator);

    public sealed class CalculatorActor : ReceiveActor
    {
        public CalculatorActor()
        {
            Receive<Divide>(div =>
            {
                try
                {
                    Sender.Tell(div.Numerator / div.Denominator);
                }
                catch (DivideByZeroException ex)
                {
                    // faults the caller's Ask task with this exception instead of letting it time out
                    Sender.Tell(new Status.Failure(ex));
                }
            });
        }
    }
    #endregion

    #region pipe-to
    public interface IPriceLookup
    {
        Task<decimal> GetPriceAsync(string sku);
    }

    public sealed record GetPrice(string Sku);

    public sealed record PriceResult(string Sku, decimal Price);

    public sealed class PriceActor : ReceiveActor
    {
        public PriceActor(IPriceLookup lookup)
        {
            Receive<GetPrice>(request =>
            {
                // the handler returns immediately; the result arrives later as a message
                lookup.GetPriceAsync(request.Sku).PipeTo(
                    Sender, // evaluated now, so it's the sender of this message
                    success: price => new PriceResult(request.Sku, price),
                    failure: ex => new Status.Failure(ex));
            });
        }
    }
    #endregion

    public sealed class SilentActor : ReceiveActor
    {
        public SilentActor()
        {
            ReceiveAny(_ => { });
        }
    }

    public sealed class FixedPriceLookup : IPriceLookup
    {
        public async Task<decimal> GetPriceAsync(string sku)
        {
            await Task.Delay(10);
            return 9.99m;
        }
    }

    public class SendingMessagesSpecs : TestKit
    {
        [Fact]
        public async Task Ask_without_reply_should_throw_AskTimeoutException()
        {
            var silent = Sys.ActorOf(Props.Create<SilentActor>(), "silent");

            await Assert.ThrowsAsync<AskTimeoutException>(() =>
                silent.Ask<CountResult>(new CounterQueries.GetCount("x"), TimeSpan.FromMilliseconds(200)));
        }

        [Fact]
        public async Task TryGetCountAsync_should_return_count_or_null()
        {
            var counter = Sys.ActorOf(Props.Create<CounterActor>(), "counter");
            counter.Tell(new CounterCommands.Increment("orders", 4));

            Assert.Equal(4, await AskExamples.TryGetCountAsync(counter, "orders"));
        }

        [Fact]
        public async Task Failure_reply_should_fault_the_Ask_task()
        {
            var calculator = Sys.ActorOf(Props.Create<CalculatorActor>(), "calculator");

            Assert.Equal(5, await calculator.Ask<int>(new Divide(10, 2), TimeSpan.FromSeconds(3)));
            await Assert.ThrowsAsync<DivideByZeroException>(() =>
                calculator.Ask<int>(new Divide(1, 0), TimeSpan.FromSeconds(3)));
        }

        [Fact]
        public async Task PipeTo_should_deliver_result_to_original_sender()
        {
            var prices = Sys.ActorOf(Props.Create(() => new PriceActor(new FixedPriceLookup())), "prices");

            prices.Tell(new GetPrice("sku-1"), TestActor);

            var result = await ExpectMsgAsync<PriceResult>();
            Assert.Equal(9.99m, result.Price);
        }
    }
}
