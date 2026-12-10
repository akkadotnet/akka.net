//-----------------------------------------------------------------------
// <copyright file="TailChoppingSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Routing;
using Akka.TestKit;
using FluentAssertions.Extensions;
using Xunit;

namespace Akka.Tests.Routing
{
    public class TailChoppingSpec : AkkaSpec
    {
        public TailChoppingSpec(ITestOutputHelper output) : base(output)
        {
        }

        [Fact]
        public async Task Tail_chopping_group_router_must_deliver_a_broadcast_message_using_tell()
        {
            var first = CreateTestProbe();
            var second = CreateTestProbe();
            var router = CreateGroup(first, second, 1.Seconds());

            router.Tell(new Broadcast(1));

            await first.ExpectMsgAsync(1);
            await second.ExpectMsgAsync(1);
        }

        [Fact]
        public async Task Tail_chopping_group_router_must_try_another_routee_before_the_first_replies()
        {
            var first = CreateTestProbe();
            var second = CreateTestProbe();
            var sender = CreateTestProbe();
            var router = CreateGroup(first, second, 5.Seconds());

            sender.Send(router, "request");
            await first.ExpectMsgAsync("request");
            await second.ExpectMsgAsync("request");
            second.Reply("ack");

            await sender.ExpectMsgAsync("ack");
        }

        [Fact]
        public async Task Tail_chopping_group_router_must_throw_exception_if_no_result_will_arrive_within_the_given_time()
        {
            var first = CreateTestProbe();
            var second = CreateTestProbe();
            var sender = CreateTestProbe();
            var router = CreateGroup(first, second, 300.Milliseconds());

            sender.Send(router, "request");
            await first.ExpectMsgAsync("request");
            await second.ExpectMsgAsync("request");

            var failure = await sender.ExpectMsgAsync<Status.Failure>();
            Assert.IsType<AskTimeoutException>(failure.Cause);
        }

        private IActorRef CreateGroup(TestProbe first, TestProbe second, TimeSpan within) =>
            Sys.ActorOf(new TailChoppingGroup(
                new[] { first.Ref.Path.ToString(), second.Ref.Path.ToString() }, within, 50.Milliseconds()).Props());

        private sealed class CompletedRoutee(string reply) : Routee
        {
            public override Task<object> Ask(object message, TimeSpan? timeout) => Task.FromResult<object>(reply);
        }

        [Fact(DisplayName = "Should_UseTheSendSnapshot_When_RouterRouteesChangeBeforeTheFirstAttempt")]
        public async Task Should_UseTheSendSnapshot_When_RouterRouteesChangeBeforeTheFirstAttempt()
        {
            var scheduler = new TestScheduler(Sys.Settings.Config, Sys.Log);
            var probe = CreateTestProbe();
            var original = new CompletedRoutee("original");
            var routees = new Routee[] { original, original };
            var router = new Router(new TailChopping(scheduler, 5.Seconds(), 1.Seconds()), routees);

            router.Route("request", probe.Ref);
            // Change the shared array after selection but before the scheduled attempt reads it.
            Array.Fill(routees, new CompletedRoutee("changed"));
            scheduler.Advance(TimeSpan.Zero);

            await probe.ExpectMsgAsync("original", 3.Seconds());
        }
    }
}
