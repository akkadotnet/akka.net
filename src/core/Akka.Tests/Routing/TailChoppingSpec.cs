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
        public async Task Tail_chopping_router_must_try_one_other_routee_after_inactivity()
        {
            var scheduler = new TestScheduler(Sys.Settings.Config, Sys.Log);
            var attempts = CreateTestProbe();
            var sender = CreateTestProbe();
            var interval = 100.Milliseconds();
            var quietPeriod = 50.Milliseconds();

            TestProbe CreateRoutee()
            {
                var routee = CreateTestProbe();
                routee.SetAutoPilot(new DelegateAutoPilot((_, _) =>
                {
                    attempts.Ref.Tell(routee);
                    return AutoPilot.KeepRunning;
                }));
                return routee;
            }

            var first = CreateRoutee();
            var second = CreateRoutee();
            var router = new Router(new TailChopping(scheduler, 5.Seconds(), interval),
                Routee.FromActorRef(first.Ref), Routee.FromActorRef(second.Ref));

            router.Route("request", sender.Ref);
            scheduler.Advance(TimeSpan.Zero);
            var initial = await attempts.ExpectMsgAsync<TestProbe>();
            await initial.ExpectMsgAsync("request");
            scheduler.Advance(interval - TimeSpan.FromTicks(1));
            await attempts.ExpectNoMsgAsync(quietPeriod);

            scheduler.Advance(TimeSpan.FromTicks(1));
            var hedged = await attempts.ExpectMsgAsync<TestProbe>();
            Assert.NotSame(initial, hedged);
            await hedged.ExpectMsgAsync("request");
            hedged.Reply("ack");

            await sender.ExpectMsgAsync("ack");
            await attempts.ExpectNoMsgAsync(quietPeriod);
        }

        [Fact]
        public async Task Tail_chopping_group_router_must_use_the_fast_routees_reply()
        {
            var slow = CreateTestProbe();
            var fast = CreateTestProbe();
            var sender = CreateTestProbe();
            var router = CreateGroup(slow, fast, 5.Seconds());

            sender.Send(router, "request");
            await slow.ExpectMsgAsync("request");
            await fast.ExpectMsgAsync("request");
            fast.Reply("fast");

            await sender.ExpectMsgAsync("fast");
            slow.Reply("slow");
            await sender.ExpectNoMsgAsync(50.Milliseconds());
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
            await first.ExpectNoMsgAsync(50.Milliseconds());
            await second.ExpectNoMsgAsync(50.Milliseconds());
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
            var changed = new CompletedRoutee("changed");
            for (var i = 0; i < routees.Length; i++)
                routees[i] = changed;
            scheduler.Advance(TimeSpan.Zero);

            await probe.ExpectMsgAsync("original", 3.Seconds());
        }
    }
}
