//-----------------------------------------------------------------------
// <copyright file="RouteeCreationSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------


using System;
using Akka.Actor;
using Akka.Configuration;
using Akka.Routing;
using Akka.TestKit;
using Xunit;
using FluentAssertions;
using FluentAssertions.Extensions;
using System.Threading.Tasks;
using System.Linq;
using Akka.Dispatch;
using Akka.Event;
using Akka.Util;

namespace Akka.Tests.Routing
{
    public class RouteeCreationSpec : AkkaSpec
    {
        private class RouteeActor : ReceiveActor
        {
            public RouteeActor(IActorRef testActor)
            {
                Context.ActorSelection(Self.Path).Tell(new Identify(Self.Path), testActor);
            }
        }

        private class ForwardActor : ReceiveActor
        {
            private readonly IActorRef _testActor;

            public ForwardActor(IActorRef testActor)
            {
                _testActor = testActor;
                Context.Parent.Tell("one");

                Receive<string>(s => s == "one", _ =>
                {
                    _testActor.Forward("two");
                });
            }
        }

        [Fact]
        public async Task Creating_routees_must_result_in_visible_routees()
        {
            int n = 100;
            Sys.ActorOf(new RoundRobinPool(n).Props(Props.Create(() => new RouteeActor(TestActor))));

            for (int i = 1; i <= n; i++)
            {
                (await ExpectMsgAsync<ActorIdentity>()).Subject.Should().NotBeNull();
            }
        }

        [Fact]
        public async Task Creating_routees_must_allow_sending_to_context_parent()
        {
            int n = 100;
            Sys.ActorOf(new RoundRobinPool(n).Props(Props.Create(() => new ForwardActor(TestActor))));
            var gotIt = await ReceiveWhileAsync(msg =>
            {
                if (msg.Equals("two"))
                {
                    return LastSender.ToString();
                }

                return null;
            }, msgs: n).ToListAsync();

            await ExpectNoMsgAsync(100.Milliseconds());

            gotIt.Count.Should().Be(n, $"Got only {gotIt.Count} from [{string.Join(", ", gotIt)}]");
        }

        private sealed class EchoActor : ReceiveActor
        {
            public EchoActor()
            {
                ReceiveAny(m => Sender.Tell(m));
            }
        }

        // a pool whose router cannot be created, as a custom pool might
        private sealed class ThrowingRouterPool : Pool
        {
            public ThrowingRouterPool()
                : base(2, null, DefaultSupervisorStrategy, Dispatchers.DefaultDispatcherId, false)
            {
            }

            public override Router CreateRouter(ActorSystem system) => throw new InvalidOperationException("cannot create router");
            public override int GetNrOfInstances(ActorSystem system) => 2;
            public override ISurrogate ToSurrogate(ActorSystem system) => throw new NotSupportedException();
        }

        // creates its pool synchronously, as any actor does with Context.ActorOf, and says when it was restarted
        private sealed class PoolParent : ReceiveActor
        {
            private readonly IActorRef _restarted;

            public PoolParent(IActorRef restarted)
            {
                _restarted = restarted;
                Receive<string>(s => s == "go", _ => Context.ActorOf(Props.Create<EchoActor>().WithRouter(new ThrowingRouterPool()), "pool"));
                Receive<string>(s => Sender.Tell(s));
            }

            protected override void PostRestart(Exception reason)
            {
                _restarted.Tell("restarted");
            }
        }

        // creates its pool asynchronously, as a top-level actor is created, and restarts it on failure
        private sealed class RestartingParent : ReceiveActor
        {
            private readonly IActorRef _failures;

            public RestartingParent(IActorRef failures)
            {
                _failures = failures;
                Receive<string>(_ =>
                {
                    var pool = ((ActorCell)Context).AttachChildWithAsync(
                        Props.Create<EchoActor>().WithRouter(new ThrowingRouterPool()), false, true, "pool");
                    Sender.Tell(pool);
                });
            }

            protected override SupervisorStrategy SupervisorStrategy()
                => new OneForOneStrategy(e =>
                {
                    _failures.Tell(e);
                    return Directive.Restart;
                });
        }

        private static Props FailingPool(int which) => which switch
        {
            1 => Props.Create<EchoActor>().WithMailbox("no-such-mailbox").WithRouter(new RoundRobinPool(2)),
            2 => Props.Create<EchoActor>().WithRouter(
                new RoundRobinPool(2, null, SupervisorStrategy.DefaultStrategy, Dispatchers.DefaultDispatcherId, usePoolDispatcher: true)),
            _ => Props.Create<EchoActor>().WithRouter(new ThrowingRouterPool()),
        };

        [Theory(DisplayName = "Should_FailOnlyTheRouter_When_TopLevelPoolCannotCreateRoutees")]
        [InlineData(1)] // routee props name an unknown mailbox
        [InlineData(2)] // usePoolDispatcher without a pool-dispatcher section
        [InlineData(3)] // creating the routing logic throws, so the router has none
        public async Task Should_FailOnlyTheRouter_When_TopLevelPoolCannotCreateRoutees(int which)
        {
            var echo = Sys.ActorOf(Props.Create<EchoActor>(), $"echo{which}");
            var deadLetters = CreateTestProbe();
            Sys.EventStream.Subscribe(deadLetters.Ref, typeof(DeadLetter));

            await EventFilter.Exception<ActorInitializationException>().ExpectOneAsync(async () =>
            {
                var router = Sys.ActorOf(FailingPool(which), $"pool{which}");
                router.Tell("hello");
                Watch(router);
                await ExpectTerminatedAsync(router);
            });

            // a message sent to the failed router is not routed anywhere
            await deadLetters.FishForMessageAsync<DeadLetter>(d => d.Message is "hello");
            (await echo.Ask<string>("ping", RemainingOrDefault)).Should().Be("ping");
        }

        [Fact(DisplayName = "Should_FailOnlyTheParent_When_NestedPoolCannotCreateRoutees")]
        public async Task Should_FailOnlyTheParent_When_NestedPoolCannotCreateRoutees()
        {
            var restarted = CreateTestProbe();
            var parent = Sys.ActorOf(Props.Create(() => new PoolParent(restarted.Ref)), "pool-parent");

            await EventFilter.Exception<ConfigurationException>().ExpectOneAsync(() => { parent.Tell("go"); return Task.CompletedTask; });

            // the parent failed and was restarted by the guardian, as before
            await restarted.ExpectMsgAsync("restarted");
            (await parent.Ask<string>("ping", RemainingOrDefault)).Should().Be("ping");
        }

        [Fact(DisplayName = "Should_RestartTheRouterOnce_When_ItsSupervisorRestartsAFailedStart")]
        public async Task Should_RestartTheRouterOnce_When_ItsSupervisorRestartsAFailedStart()
        {
            var failures = CreateTestProbe();
            var deadLetters = CreateTestProbe();
            Sys.EventStream.Subscribe(deadLetters.Ref, typeof(DeadLetter));
            var parent = Sys.ActorOf(Props.Create(() => new RestartingParent(failures.Ref)), "restarting-parent");

            var router = await parent.Ask<IActorRef>("go", RemainingOrDefault);
            Watch(router);

            (await failures.ExpectMsgAsync<ActorInitializationException>()).Should().NotBeNull();

            // the restarted router has no routees, and it is not restarted again
            router.Tell("hello");
            await deadLetters.FishForMessageAsync<DeadLetter>(d => d.Message is "hello");
            await failures.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(250));
            await ExpectNoMsgAsync(TimeSpan.FromMilliseconds(50)); // not terminated either
            (await Sys.ActorOf(Props.Create<EchoActor>()).Ask<string>("ping", RemainingOrDefault)).Should().Be("ping");
        }
    }
}
