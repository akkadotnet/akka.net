//-----------------------------------------------------------------------
// <copyright file="AskSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using Akka.TestKit;
using Xunit;
using Akka.Actor;
using Akka.Actor.Dsl;
using Akka.Configuration;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Util.Internal;
using FluentAssertions;
using Nito.AsyncEx;
using Akka.Dispatch.SysMsg;
using FluentAssertions.Extensions;
using static FluentAssertions.FluentActions;

namespace Akka.Tests.Actor
{
    public class AskSpec : AkkaSpec
    {
        public AskSpec()
            : base(@"akka.actor.ask-timeout = 3000ms")
        { }

        public class SomeActor : ReceiveActor
        {
            public SomeActor()
            {
                ReceiveAsync<string>(async message => 
                { 
                    switch (message)
                    {
                        case "timeout":
                            await Task.Delay(5000);
                            break;
                        case "answer":
                            Sender.Tell("answer");
                            break;
                        case "delay":
                            await Task.Delay(3000);
                            Sender.Tell("answer");
                            break;
                        case "many":
                            Sender.Tell("answer1");
                            Sender.Tell("answer2");
                            Sender.Tell("answer2");
                            break;
                        case "invalid":
                            Sender.Tell(123);
                            break;
                        case "system":
                            Sender.As<IInternalActorRef>().SendSystemMessage(new DummySystemMessage());
                            break;
                    }
                
                });
            }
        }

        public class WaitActor : ReceiveActor
        {
            public WaitActor(IActorRef replyActor, IActorRef testActor)
            {
                _replyActor = replyActor;
                _testActor = testActor;
                ReceiveAsync<string>(async message => 
                {
                    if (message.Equals("ask"))
                    {
                        await Awaiting(async () =>
                        {
                            var result = await _replyActor.Ask("foo");
                            _testActor.Tell(result);
                        }).Should().CompleteWithinAsync(2.Seconds());
                    }

                });
            }

            private readonly IActorRef _replyActor;

            private readonly IActorRef _testActor;

        }

        public class ReplyActor : UntypedActor
        {
            protected override void OnReceive(object message)
            {
                if (message.Equals("foo"))
                {
                    Sender.Tell("bar");
                }
            }
        }

        public class ReplyToActor : UntypedActor
        {
            protected override void OnReceive(object message)
            {
                var requester = message.AsInstanceOf<IActorRef>();
                requester.Tell("i_hear_ya");
            }
        }

        public sealed class DummySystemMessage : ISystemMessage
        {
        }

        public class AskingActor : ReceiveActor
        {
            public AskingActor(IActorRef target, IActorRef testActor)
            {
                ReceiveAsync<string>(async message =>
                {
                    var reply = await target.Ask<string>(message, TimeSpan.FromSeconds(3));
                    testActor.Tell(reply);
                });
            }
        }

        [Fact]
        public async Task Can_Ask_Response_actor()
        {
            var actor = Sys.ActorOf<ReplyToActor>();
            var res = await actor.Ask<string>( sender => sender, null, CancellationToken.None);
            res.ShouldBe("i_hear_ya");
        }

        [Fact]
        public async Task Can_Ask_actor()
        {
            var actor = Sys.ActorOf<SomeActor>();
            var res = await actor.Ask<string>("answer");
            res.ShouldBe("answer");
        }

        [Fact]
        public async Task Can_Ask_actor_with_timeout()
        {
            var actor = Sys.ActorOf<SomeActor>();
            var res = await actor.Ask<string>("answer", TimeSpan.FromSeconds(10));
            res.ShouldBe("answer");
        }

        [Fact]
        public async Task Can_get_timeout_when_asking_actor()
        {
            var actor = Sys.ActorOf<SomeActor>();
            await Assert.ThrowsAsync<AskTimeoutException>(async () => await actor.Ask<string>("timeout", TimeSpan.FromSeconds(3)));
        }

        [Fact]
        public async Task Ask_finite_timeout_should_fire_when_garbage_collected_while_pending()
        {
            var actor = Sys.ActorOf<SomeActor>();
            var pending = actor.Ask<string>("timeout", TimeSpan.FromSeconds(1));

            var deadline = DateTime.UtcNow.AddMilliseconds(300);
            while (DateTime.UtcNow < deadline)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                await Task.Delay(20);
            }

            await Assert.ThrowsAsync<AskTimeoutException>(async () => await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        }

        [Fact]
        public async Task Ask_should_put_timeout_answer_into_deadletter()
        {
            var actor = Sys.ActorOf<SomeActor>();            
            
            await EventFilter.DeadLetter<object>().ExpectOneAsync(TimeSpan.FromSeconds(5), async () => 
            {
                await Assert.ThrowsAsync<AskTimeoutException>(async () => await actor.Ask<string>("delay", TimeSpan.FromSeconds(1)));
            });
        }

        [Fact]
        public async Task Ask_should_put_too_many_answers_into_deadletter()
        {
            var actor = Sys.ActorOf<SomeActor>();

            await EventFilter.DeadLetter<object>().ExpectAsync(2, async () =>
            {
                var result = await actor.Ask<string>("many", TimeSpan.FromSeconds(1));
                result.ShouldBe("answer1");
            });
        }

        [Fact]
        public async Task Ask_should_not_put_canceled_answer_into_deadletter()
        {
            var actor = Sys.ActorOf<SomeActor>();

            await EventFilter.DeadLetter<object>().ExpectAsync(0, async () =>
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1)))
                    await Assert.ThrowsAsync<TaskCanceledException>(async () => await actor.Ask<string>("delay", Timeout.InfiniteTimeSpan, cts.Token));
            });
        }

        [Fact]
        public async Task Ask_should_put_invalid_answer_into_deadletter()
        {
            var actor = Sys.ActorOf<SomeActor>();

            await EventFilter.DeadLetter<object>().ExpectOne(async () =>
            {
                await Assert.ThrowsAsync<ArgumentException>(async () => await actor.Ask<string>("invalid", TimeSpan.FromSeconds(1)));
            });
        }

        [Fact]
        public async Task Ask_should_fail_on_system_message()
        {
            var actor = Sys.ActorOf<SomeActor>();

            await Assert.ThrowsAsync<InvalidOperationException>(async () => await actor.Ask<ISystemMessage>("system", TimeSpan.FromSeconds(1)));
        }

        [Fact]
        public async Task Can_cancel_when_asking_actor()
        {
            var actor = Sys.ActorOf<SomeActor>();
            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
            {
                await Assert.ThrowsAsync<TaskCanceledException>(async () => await actor.Ask<string>("timeout", Timeout.InfiniteTimeSpan, cts.Token));
            }
        }

        [Fact]
        public async Task Ask_should_honor_config_specified_timeout()
        {
            var actor = Sys.ActorOf<SomeActor>();
            try
            {
                await actor.Ask<string>("timeout");
                Assert.Fail("the ask should have timed out with default timeout");
            }
            catch (AskTimeoutException e)
            {
                Assert.Equal("Timeout after 3.00 seconds", e.Message);
            }
        }

        [Fact]
        public void Ask_should_wait_indefinitely_by_default()
        {
            var settings = new Settings(null, ConfigurationFactory.Default());
            Assert.Equal(Timeout.InfiniteTimeSpan, settings.AskTimeout);
        }

        [Fact]
        public async Task Token_only_asks_should_ignore_the_configured_timeout()
        {
            var target = CreateTestProbe();
            using var cts = new CancellationTokenSource();
            var lateReply = target.Ref.Ask<string>("late", CancellationToken.None);
            await target.ExpectMsgAsync("late");
            var typed = target.Ref.Ask<string>("typed", cts.Token);
            var untyped = target.Ref.Ask("untyped", cts.Token);
            var combined = target.Ref.Ask<string>("both", timeout: null, cancellationToken: cts.Token);

            // Leave time for the configured deadline to pass before cancelling or replying.
            cts.CancelAfter(Sys.Settings.AskTimeout + TimeSpan.FromSeconds(1));
            var limit = TimeSpan.FromSeconds(10);
            await Assert.ThrowsAsync<AskTimeoutException>(() => combined.WaitAsync(limit));
            await Assert.ThrowsAsync<TaskCanceledException>(() => typed.WaitAsync(limit));
            await Assert.ThrowsAsync<TaskCanceledException>(() => untyped.WaitAsync(limit));

            target.Reply("answer");
            Assert.Equal("answer", await lateReply.WaitAsync(limit));
            await Are_Temp_Actors_Removed(target.Ref);
        }

        [Fact]
        public async Task Cancelled_ask_with_timeout_should_remove_temp_actor()
        {
            var actor = Sys.ActorOf<SomeActor>();
            using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
            {
                await Assert.ThrowsAsync<TaskCanceledException>(async () => await actor.Ask<string>("cancel", TimeSpan.FromSeconds(30), cts.Token));
            }

            await Are_Temp_Actors_Removed(actor);
        }

        [Fact]
        public async Task AskTimeout_with_default_timeout_should_remove_temp_actor()
        {
            var actor = Sys.ActorOf<SomeActor>();

            await Assert.ThrowsAsync<AskTimeoutException>(async () => await actor.Ask<string>("timeout"));

            await Are_Temp_Actors_Removed(actor);
        }

        [Fact]
        public async Task Answered_ask_should_remove_temp_actor()
        {
            var actor = Sys.ActorOf<SomeActor>();

            (await actor.Ask<string>("answer", TimeSpan.FromSeconds(3))).ShouldBe("answer");

            await Are_Temp_Actors_Removed(actor);
        }

        [Fact]
        public async Task Failed_ask_should_remove_temp_actor()
        {
            var actor = Sys.ActorOf(act => act.ReceiveAny((_, context) =>
            {
                context.Sender.Tell(new Status.Failure(new Exception("failed")));
            }));

            await Assert.ThrowsAsync<Exception>(async () => await actor.Ask<string>("answer", TimeSpan.FromSeconds(3)));

            await Are_Temp_Actors_Removed(actor);
        }

        [Fact]
        public async Task Ask_from_ReceiveAsync_should_complete_and_actor_should_keep_processing()
        {
            var replyActor = Sys.ActorOf<ReplyActor>();
            var asker = Sys.ActorOf(Props.Create(() => new AskingActor(replyActor, TestActor)));

            asker.Tell("foo");
            asker.Tell("foo");
            asker.Tell("foo");

            await ExpectMsgAsync("bar");
            await ExpectMsgAsync("bar");
            await ExpectMsgAsync("bar");
            await Are_Temp_Actors_Removed(replyActor);
        }

        [Fact]
        public async Task Ask_from_ReceiveAsync_should_remove_temp_actor_when_asker_stops_before_reply()
        {
            var target = CreateTestProbe();
            var asker = Sys.ActorOf(Props.Create(() => new AskingActor(target.Ref, TestActor)));
            Watch(asker);

            asker.Tell("foo");
            await target.ExpectMsgAsync("foo");
            var future = target.LastSender;

            Sys.Stop(asker);
            await ExpectTerminatedAsync(asker);
            future.Tell("bar");

            await Are_Temp_Actors_Removed(asker);
        }

        [Fact]
        public async Task Concurrent_asks_should_all_complete_and_remove_temp_actors()
        {
            const int Callers = 4;
            const int AsksPerCaller = 1000;
            var echo = Sys.ActorOf(act => act.ReceiveAny((message, context) => context.Sender.Tell(message)));

            var callers = Enumerable.Range(0, Callers).Select(c => Task.Run(() => Task.WhenAll(
                Enumerable.Range(c * AsksPerCaller, AsksPerCaller)
                    .Select(i => echo.Ask<int>(i, TimeSpan.FromSeconds(10)))
                    .ToArray())));
            var replies = (await Task.WhenAll(callers)).SelectMany(r => r).ToArray();

            replies.Should().Equal(Enumerable.Range(0, Callers * AsksPerCaller));
            await Are_Temp_Actors_Removed(echo);
        }

        [Fact]
        public async Task ShouldFailWhenAskExpectsWrongType()
        {
            var actor = Sys.ActorOf<SomeActor>();

            // expect int, but in fact string
            await Assert.ThrowsAsync<ArgumentException>(async () => await actor.Ask<int>("answer"));
        }
        
        /// <summary>
        /// Reproduction for https://github.com/akkadotnet/akka.net/issues/5204
        /// </summary>
        [Fact]
        public async Task Bugfix5204_should_allow_null_response_without_error()
        {
            var actor = Sys.ActorOf(act => act.ReceiveAny((_, context) =>
            {
                context.Sender.Tell(null);
            }));

            // expect a string, but the answer should be `null`
            var resp = await actor.Ask<string>(1);
            resp.Should().BeNullOrEmpty();
        }

        /// <summary>
        /// Reproduction for https://github.com/akkadotnet/akka.net/issues/7254
        /// </summary>
        [Fact]
        public async Task Bugfix7254_should_throw_error_when_expecting_object_type()
        {
            const string textExceptionMessage = "THIS IS TEST";

            var actor = Sys.ActorOf(act => act.ReceiveAny((_, context) =>
            {
                context.Sender.Tell(new Status.Failure(new Exception(textExceptionMessage)));
            }));

            var ex = await Assert.ThrowsAsync<Exception>(async () => await actor.Ask("answer"));
            ex.Message.ShouldBe(textExceptionMessage);

            ex = await Assert.ThrowsAsync<Exception>(async () => await actor.Ask<object>("answer"));
            ex.Message.ShouldBe(textExceptionMessage);
        }

        /// <summary>
        /// Reproduction for https://github.com/akkadotnet/akka.net/issues/7254
        /// </summary>
        [Fact]
        public async Task Bugfix7254_should_not_throw_error_when_expecting_Status_type()
        {
            const string textExceptionMessage = "THIS IS TEST";

            var actor = Sys.ActorOf(act => act.ReceiveAny((_, context) =>
            {
                context.Sender.Tell(new Status.Failure(new Exception(textExceptionMessage)));
            }));

            var failure = await actor.Ask<Status.Failure>("answer");
            failure.Cause.Message.ShouldBe(textExceptionMessage);

            var status = await actor.Ask<Status>("answer");
            Assert.IsType<Status.Failure>(status);
            ((Status.Failure)status).Cause.Message.ShouldBe(textExceptionMessage);
        }

        [Fact]
        public void AskDoesNotDeadlockWhenWaitForResultInGuiApplication()
        {
            AsyncContext.Run(() =>
            {
                var actor = Sys.ActorOf<SomeActor>();
                var res = actor.Ask<string>("answer", TimeSpan.FromSeconds(3)).Result; // blocking on purpose
                res.ShouldBe("answer");
            });
        }

        private async Task Are_Temp_Actors_Removed(IActorRef actor)
        {
            var actorCell = actor as ActorRefWithCell;
            Assert.True(actorCell != null, "Test method only valid with ActorRefWithCell actors.");
            // ReSharper disable once PossibleNullReferenceException
            var container = actorCell.Provider.TempContainer as VirtualPathContainer;

            await AwaitAssertAsync(() =>
            {
                var childCounter = 0;
                // ReSharper disable once PossibleNullReferenceException
                container.ForEachChild(_ => childCounter++);
                Assert.True(childCounter == 0, "Temp actors not all removed.");
            });

        }

        /// <summary>
        /// Tests to ensure that if we wait on the result of an Ask inside an actor's receive loop
        /// that we don't deadlock
        /// </summary>
        [Fact]
        public async Task Can_Ask_actor_inside_receive_loop()
        {
            var replyActor = Sys.ActorOf<ReplyActor>();
            var waitActor = Sys.ActorOf(Props.Create(() => new WaitActor(replyActor, TestActor)));
            waitActor.Tell("ask");
            await ExpectMsgAsync("bar");
        }
    }
}

