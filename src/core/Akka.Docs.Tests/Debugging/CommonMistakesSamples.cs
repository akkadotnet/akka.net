//-----------------------------------------------------------------------
// <copyright file="CommonMistakesSamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

// Samples for docs/articles/debugging/common-mistakes.md

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Event;
using Akka.TestKit.Xunit;
using Xunit;

namespace DocsExamples.Debugging.CommonMistakes
{
    #region props-and-children
    public sealed class OrderValidatorActor : ReceiveActor
    {
        public OrderValidatorActor()
        {
            ReceiveAny(_ => { });
        }
    }

    public sealed class OrderSupervisorActor : ReceiveActor
    {
        public OrderSupervisorActor()
        {
            // Props tells Akka.NET how to build the actor; Akka.NET calls the constructor.
            // Context.ActorOf makes it a child of this actor, supervised by this actor.
            var validator = Context.ActorOf(Props.Create(() => new OrderValidatorActor()), "validator");

            ReceiveAny(msg => validator.Forward(msg));
        }
    }
    #endregion

    public sealed record UserMessage(string UserId, string Text);

    public sealed record MessageHandled(string Text);

    public sealed record GetActiveSessions;

    public sealed record ActiveSessions(int Count);

    #region passivate-idle-child
    public sealed class SessionActor : ReceiveActor
    {
        // asks the parent to stop this session
        public sealed record Idle;

        public SessionActor(TimeSpan idleTimeout)
        {
            Receive<UserMessage>(msg => Sender.Tell(new MessageHandled(msg.Text)));

            // no messages for idleTimeout: ask the parent to stop us, and free this session's memory
            Receive<ReceiveTimeout>(_ =>
            {
                Context.SetReceiveTimeout(null); // ask only once
                Context.Parent.Tell(new Idle());
            });

            Context.SetReceiveTimeout(idleTimeout);
        }
    }
    #endregion

    #region watch-tracked-children
    public sealed class SessionManagerActor : ReceiveActor
    {
        private readonly Dictionary<string, IActorRef> _sessions = new();

        // messages for sessions that are stopping, and who sent them
        private readonly Dictionary<string, List<(UserMessage Message, IActorRef Sender)>> _stopping = new();

        private readonly TimeSpan _idleTimeout;

        public SessionManagerActor(TimeSpan idleTimeout)
        {
            _idleTimeout = idleTimeout;

            Receive<UserMessage>(msg =>
            {
                // escape the user ID: a '/' or a space isn't allowed in an actor name
                var name = Uri.EscapeDataString(msg.UserId);

                if (_stopping.TryGetValue(name, out var buffer))
                    buffer.Add((msg, Sender)); // hold it until the old session is gone
                else
                    GetOrCreateSession(name).Forward(msg);
            });

            Receive<SessionActor.Idle>(_ =>
            {
                var name = Sender.Path.Name;
                if (_stopping.ContainsKey(name) || !Sender.Equals(Context.Child(name)))
                    return;

                _stopping[name] = new List<(UserMessage, IActorRef)>();

                // PoisonPill queues behind the messages already in the session's mailbox
                Sender.Tell(PoisonPill.Instance);
            });

            // the child stopped: forget it, and start a fresh one if messages arrived in the meantime
            Receive<Terminated>(terminated =>
            {
                var name = terminated.ActorRef.Path.Name;
                _sessions.Remove(name);

                if (!_stopping.TryGetValue(name, out var buffer))
                    return;

                _stopping.Remove(name);
                foreach (var (message, sender) in buffer)
                    GetOrCreateSession(name).Tell(message, sender);
            });

            Receive<GetActiveSessions>(_ => Sender.Tell(new ActiveSessions(_sessions.Count)));
        }

        private IActorRef GetOrCreateSession(string name)
        {
            if (_sessions.TryGetValue(name, out var session))
                return session;

            session = Context.ActorOf(Props.Create(() => new SessionActor(_idleTimeout)), name);

            // without Watch, a stopped session stays in the dictionary forever
            Context.Watch(session);
            _sessions[name] = session;
            return session;
        }
    }
    #endregion

    public sealed record Heartbeat(string Source);

    #region with-timers
    public sealed class HeartbeatActor : ReceiveActor, IWithTimers
    {
        private sealed class Tick
        {
            public static readonly Tick Instance = new();
            private Tick() { }
        }

        private readonly TimeSpan _interval;

        // set by Akka.NET before the constructor runs
        public ITimerScheduler Timers { get; set; }

        public HeartbeatActor(IActorRef monitor, TimeSpan interval)
        {
            _interval = interval;
            Receive<Tick>(_ => monitor.Tell(new Heartbeat(Self.Path.Name)));
        }

        protected override void PreStart()
        {
            // canceled for you when the actor stops or restarts; starting it again under
            // the same key replaces the old timer instead of adding a second one
            Timers.StartPeriodicTimer("heartbeat", Tick.Instance, _interval);
        }
    }
    #endregion

    public sealed record Deposit(decimal Amount);

    public sealed record DepositRejected(string Reason);

    public sealed record GetBalance;

    public sealed record Balance(decimal Amount);

    #region handle-expected-failures
    public sealed class AccountActor : ReceiveActor
    {
        private decimal _balance;

        public AccountActor()
        {
            Receive<Deposit>(deposit =>
            {
                if (deposit.Amount <= 0)
                {
                    // bad input is expected: reply instead of throwing, so the balance survives
                    Sender.Tell(new DepositRejected("amount must be positive"));
                    return;
                }

                _balance += deposit.Amount;
                Sender.Tell(new Balance(_balance));
            });

            Receive<GetBalance>(_ => Sender.Tell(new Balance(_balance)));
        }
    }
    #endregion

    // the mistake, for the test below: throwing on bad input restarts the actor and loses the balance
    public sealed class ThrowingAccountActor : ReceiveActor
    {
        private decimal _balance;

        public ThrowingAccountActor()
        {
            Receive<Deposit>(deposit =>
            {
                if (deposit.Amount <= 0)
                    throw new ArgumentOutOfRangeException(nameof(deposit), "amount must be positive");

                _balance += deposit.Amount;
                Sender.Tell(new Balance(_balance));
            });

            Receive<GetBalance>(_ => Sender.Tell(new Balance(_balance)));
        }
    }

    public sealed record Notify(string UserId, string Text);

    public sealed record Delivered(string UserId);

    public interface INotificationClient
    {
        // a third-party API that calls you back when it's done
        Task SendAsync(string userId, string text, Func<Task> onDelivered);
    }

    #region capture-sender
    public sealed class NotifierActor : ReceiveActor
    {
        public NotifierActor(INotificationClient client)
        {
            ReceiveAsync<Notify>(async notify =>
            {
                // read Sender and Self now, while this message is being processed;
                // the callback can run later, on a thread with no actor context
                var sender = Sender;
                var self = Self;

                await client.SendAsync(notify.UserId, notify.Text, onDelivered: () =>
                {
                    sender.Tell(new Delivered(notify.UserId), self);
                    return Task.CompletedTask;
                });
            });
        }
    }
    #endregion

    public sealed record LoadProfile(string UserId);

    public sealed record Profile(string UserId, string DisplayName);

    public interface IProfileStore
    {
        Task<Profile> LoadAsync(string userId);
    }

    #region receive-async
    public sealed class ProfileActor : ReceiveActor
    {
        public ProfileActor(IProfileStore store)
        {
            // ReceiveAsync, not Receive: the actor finishes this message before it starts the next one
            ReceiveAsync<LoadProfile>(async load =>
            {
                var profile = await store.LoadAsync(load.UserId);

                // inside ReceiveAsync, Akka.NET restores the actor context after the await
                Sender.Tell(profile);
            });
        }
    }
    #endregion

    #region immutable-message
    public sealed record OrderPlaced(string OrderId, ImmutableList<string> Skus);

    public static class OrderMessages
    {
        public static OrderPlaced Placed(string orderId, List<string> skus)
        {
            // copy the caller's list: later changes to it can't reach the message
            return new OrderPlaced(orderId, skus.ToImmutableList());
        }
    }
    #endregion

    public sealed record ChargeCard(string OrderId, decimal Amount);

    #region logging-adapter
    public sealed class PaymentActor : ReceiveActor
    {
        private readonly ILoggingAdapter _log = Context.GetLogger();

        public PaymentActor()
        {
            Receive<ChargeCard>(charge =>
            {
                // goes through Akka.NET's logging pipeline: async, filtered by level,
                // tagged with this actor's path, and forwarded to the host's ILogger if configured
                _log.Info("Charging order {OrderId} for {Amount}", charge.OrderId, charge.Amount);
            });
        }
    }
    #endregion

    // test doubles

    public sealed class CallbackOnAnotherThreadClient : INotificationClient
    {
        public async Task SendAsync(string userId, string text, Func<Task> onDelivered)
        {
            // leaves the actor's context, the way many third-party libraries do
            await Task.Delay(10).ConfigureAwait(false);
            await onDelivered().ConfigureAwait(false);
        }
    }

    public sealed class SlowProfileStore : IProfileStore
    {
        public async Task<Profile> LoadAsync(string userId)
        {
            await Task.Delay(10).ConfigureAwait(false);
            return new Profile(userId, "Ada");
        }
    }

    public class CommonMistakesSpecs : TestKit
    {
        public CommonMistakesSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        [Fact]
        public async Task Context_ActorOf_should_create_a_child_of_the_calling_actor()
        {
            Sys.ActorOf(Props.Create(() => new OrderSupervisorActor()), "orders");

            // ActorOf returns before the constructor runs, so the child can take a moment to appear
            await AwaitAssertAsync(async () =>
            {
                var identity = await Sys.ActorSelection("/user/orders/validator")
                    .Ask<ActorIdentity>(new Identify(1), TimeSpan.FromSeconds(3));

                Assert.NotNull(identity.Subject);
            }, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(50));
        }

        [Fact]
        public async Task Idle_session_should_stop_and_be_removed_from_tracking()
        {
            var manager = Sys.ActorOf(Props.Create(() => new SessionManagerActor(TimeSpan.FromMilliseconds(200))));

            var user = CreateTestProbe();
            manager.Tell(new UserMessage("user-1", "hello"), user.Ref);
            manager.Tell(new GetActiveSessions(), TestActor);
            await ExpectMsgAsync(new ActiveSessions(1));

            // the session is stopped after 200ms without messages, and Watch tells the manager
            await AwaitAssertAsync(async () =>
            {
                manager.Tell(new GetActiveSessions(), TestActor);
                var sessions = await ExpectMsgAsync<ActiveSessions>();
                Assert.Equal(0, sessions.Count);
            }, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(100));

            // a new message for the same user starts a fresh session under the same name
            manager.Tell(new UserMessage("user-1", "back again"), user.Ref);
            manager.Tell(new GetActiveSessions(), TestActor);
            await ExpectMsgAsync(new ActiveSessions(1));
        }

        [Fact]
        public async Task Message_for_a_stopping_session_should_reach_a_new_one()
        {
            var manager = Sys.ActorOf(Props.Create(() => new SessionManagerActor(TimeSpan.FromSeconds(30))));
            var user = CreateTestProbe();
            manager.Tell(new UserMessage("user-1", "first"), user.Ref);
            await user.ExpectMsgAsync(new MessageHandled("first"));
            var session = user.LastSender;

            // the session asks to be stopped, and a message arrives before it has terminated
            manager.Tell(new SessionActor.Idle(), session);
            manager.Tell(new UserMessage("user-1", "second"), user.Ref);

            await user.ExpectMsgAsync(new MessageHandled("second"));
            Assert.NotEqual(session, user.LastSender);
        }

        [Fact]
        public async Task Session_names_should_be_escaped_user_ids()
        {
            var manager = Sys.ActorOf(Props.Create(() => new SessionManagerActor(TimeSpan.FromSeconds(30))));

            var user = CreateTestProbe();
            manager.Tell(new UserMessage("team/alice smith", "hello"), user.Ref);
            manager.Tell(new UserMessage("team/alice smith", "hello again"), user.Ref);
            manager.Tell(new GetActiveSessions(), TestActor);

            // without escaping, ActorOf would throw InvalidActorNameException and restart the manager
            await ExpectMsgAsync(new ActiveSessions(1));
        }

        [Fact]
        public async Task Timers_should_stop_when_the_actor_stops()
        {
            var monitor = CreateTestProbe();
            var heartbeat = Sys.ActorOf(Props.Create(() =>
                new HeartbeatActor(monitor.Ref, TimeSpan.FromMilliseconds(100))), "heartbeat");

            await monitor.ExpectMsgAsync(new Heartbeat("heartbeat"));

            Watch(heartbeat);
            Sys.Stop(heartbeat);
            await ExpectTerminatedAsync(heartbeat);

            // drop any tick that was sent before the actor stopped
            while (monitor.HasMessages)
                await monitor.ReceiveOneAsync(TimeSpan.FromSeconds(1));

            await monitor.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(300));
        }

        [Fact]
        public async Task Restart_should_reset_actor_state()
        {
            var account = Sys.ActorOf(Props.Create(() => new ThrowingAccountActor()));

            account.Tell(new Deposit(50m), TestActor);
            await ExpectMsgAsync(new Balance(50m));

            // throws, so the supervisor restarts the actor with a fresh instance
            await EventFilter.Exception<ArgumentOutOfRangeException>().ExpectOneAsync(() =>
            {
                account.Tell(new Deposit(-1m), TestActor);
                return Task.CompletedTask;
            });

            account.Tell(new GetBalance(), TestActor);
            await ExpectMsgAsync(new Balance(0m));
        }

        [Fact]
        public async Task Handled_failure_should_keep_actor_state()
        {
            var account = Sys.ActorOf(Props.Create(() => new AccountActor()));

            account.Tell(new Deposit(50m), TestActor);
            await ExpectMsgAsync(new Balance(50m));

            account.Tell(new Deposit(-1m), TestActor);
            await ExpectMsgAsync<DepositRejected>();

            account.Tell(new GetBalance(), TestActor);
            await ExpectMsgAsync(new Balance(50m));
        }

        [Fact]
        public async Task Captured_sender_should_receive_reply_from_callback()
        {
            var notifier = Sys.ActorOf(Props.Create(() => new NotifierActor(new CallbackOnAnotherThreadClient())));

            notifier.Tell(new Notify("user-1", "your order shipped"), TestActor);

            await ExpectMsgAsync(new Delivered("user-1"));
        }

        [Fact]
        public async Task ReceiveAsync_should_keep_Sender_after_await()
        {
            var profiles = Sys.ActorOf(Props.Create(() => new ProfileActor(new SlowProfileStore())));

            profiles.Tell(new LoadProfile("user-1"), TestActor);

            await ExpectMsgAsync(new Profile("user-1", "Ada"));
        }

        [Fact]
        public void Message_should_not_change_when_the_source_list_changes()
        {
            var skus = new List<string> { "sku-1" };
            var placed = OrderMessages.Placed("order-1", skus);

            skus.Add("sku-2");

            Assert.Single(placed.Skus);
        }

        [Fact]
        public async Task Logging_adapter_should_render_template_values()
        {
            var payments = Sys.ActorOf(Props.Create(() => new PaymentActor()));

            await EventFilter.Info(contains: "Charging order order-1 for 42").ExpectOneAsync(() =>
            {
                payments.Tell(new ChargeCard("order-1", 42m));
                return Task.CompletedTask;
            });
        }
    }
}
