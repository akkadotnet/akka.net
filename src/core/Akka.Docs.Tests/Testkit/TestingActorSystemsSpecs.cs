//-----------------------------------------------------------------------
// <copyright file="TestingActorSystemsSpecs.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Event;
using Akka.TestKit;
using Akka.TestKit.Configs;
using Akka.TestKit.Xunit;
using Xunit;

// Samples for docs/articles/actors/testing-actor-systems.md
namespace DocsExamples.Testkit.TestingActorSystems
{
    #region first-test
    public sealed class Greet
    {
        public Greet(string name) => Name = name;
        public string Name { get; }
    }

    public sealed class Greeting
    {
        public Greeting(string message) => Message = message;
        public string Message { get; }
    }

    public sealed class GreeterActor : ReceiveActor
    {
        public GreeterActor()
        {
            Receive<Greet>(greet => Sender.Tell(new Greeting($"Hello, {greet.Name}")));
        }
    }

    public class GreeterActorSpecs : TestKit
    {
        // pass xUnit's output helper down so Akka.NET logs land in the test output
        public GreeterActorSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        [Fact]
        public async Task GreeterActor_should_reply_with_a_greeting()
        {
            // arrange
            var greeter = Sys.ActorOf(Props.Create(() => new GreeterActor()), "greeter");

            // act - the TestActor is the implicit sender of Tell calls made from the test
            greeter.Tell(new Greet("Akka.NET"));

            // assert
            var greeting = await ExpectMsgAsync<Greeting>();
            Assert.Equal("Hello, Akka.NET", greeting.Message);
        }
    }
    #endregion

    #region custom-config
    public class ConfiguredSpecs : TestKit
    {
        private static readonly Config SpecConfig = ConfigurationFactory.ParseString(@"
            akka.loglevel = DEBUG
            akka.test.single-expect-default = 5s");

        public ConfiguredSpecs(ITestOutputHelper output) : base(SpecConfig, output: output)
        {
        }

        [Fact]
        public void Custom_config_should_layer_over_the_TestKit_defaults()
        {
            // the key we set
            Assert.Equal(TimeSpan.FromSeconds(5), TestKitSettings.SingleExpectDefault);

            // a key we didn't set still comes from the TestKit's reference config
            Assert.Equal(TimeSpan.FromSeconds(3), TestKitSettings.ExpectNoMessageDefault);
        }
    }
    #endregion

    #region inventory-actor
    public sealed class Reserve
    {
        public Reserve(int quantity) => Quantity = quantity;
        public int Quantity { get; }
    }

    public sealed class Reserved
    {
        public Reserved(int quantity, int remaining)
        {
            Quantity = quantity;
            Remaining = remaining;
        }

        public int Quantity { get; }
        public int Remaining { get; }
    }

    public sealed class OutOfStock
    {
        public OutOfStock(int requested, int available)
        {
            Requested = requested;
            Available = available;
        }

        public int Requested { get; }
        public int Available { get; }
    }

    public sealed class Restock
    {
        public Restock(int quantity) => Quantity = quantity;
        public int Quantity { get; }
    }

    public sealed class GetStock
    {
        public static readonly GetStock Instance = new();
        private GetStock() { }
    }

    public sealed class StockLevel
    {
        public StockLevel(int available) => Available = available;
        public int Available { get; }
    }

    public sealed class CorruptRecord
    {
        public static readonly CorruptRecord Instance = new();
        private CorruptRecord() { }
    }

    public sealed class InventoryActor : ReceiveActor
    {
        private readonly ILoggingAdapter _log = Context.GetLogger();
        private int _available;

        public InventoryActor(int initialStock)
        {
            _available = initialStock;

            Receive<Reserve>(r => r.Quantity <= 0, r =>
            {
                _log.Warning("Rejected reservation with non-positive quantity {0}", r.Quantity);
            });

            Receive<Reserve>(r =>
            {
                if (r.Quantity > _available)
                {
                    Sender.Tell(new OutOfStock(r.Quantity, _available));
                    return;
                }

                _available -= r.Quantity;
                Sender.Tell(new Reserved(r.Quantity, _available));
            });

            // fire-and-forget: no reply
            Receive<Restock>(r => _available += r.Quantity);

            Receive<GetStock>(_ => Sender.Tell(new StockLevel(_available)));

            Receive<CorruptRecord>(_ => throw new InvalidOperationException("Inventory record is corrupt"));
        }
    }
    #endregion

    public class InventoryActorSpecs : TestKit
    {
        public InventoryActorSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        #region message-assertions
        [Fact]
        public async Task InventoryActor_should_reject_reservations_beyond_stock()
        {
            var inventory = Sys.ActorOf(Props.Create(() => new InventoryActor(5)));

            inventory.Tell(new Reserve(3));
            inventory.Tell(new Reserve(3));

            // match on the content, not just the type
            await ExpectMsgAsync<Reserved>(r => r.Remaining == 2);

            var rejected = await ExpectMsgAsync<OutOfStock>();
            Assert.Equal(2, rejected.Available);

            // nothing else should arrive - keep this window short
            await ExpectNoMsgAsync(TimeSpan.FromMilliseconds(200));
        }
        #endregion

        #region fish-for-message
        [Fact]
        public async Task FishForMessage_should_skip_messages_the_test_does_not_care_about()
        {
            var inventory = Sys.ActorOf(Props.Create(() => new InventoryActor(10)));

            for (var i = 0; i < 4; i++)
                inventory.Tell(new Reserve(1));
            inventory.Tell(GetStock.Instance);

            // discards the four Reserved replies and returns the first StockLevel
            var stock = await FishForMessageAsync<StockLevel>(_ => true);
            Assert.Equal(6, stock.Available);
        }
        #endregion

        #region within
        [Fact]
        public async Task Both_reservations_should_complete_within_one_second()
        {
            var inventory = Sys.ActorOf(Props.Create(() => new InventoryActor(5)));

            await WithinAsync(TimeSpan.FromSeconds(1), async () =>
            {
                inventory.Tell(new Reserve(1));
                inventory.Tell(new Reserve(1));

                // both expectations share the same one-second budget
                await ExpectMsgAsync<Reserved>();
                await ExpectMsgAsync<Reserved>();
            });
        }
        #endregion

        #region await-assert
        [Fact]
        public async Task Restock_should_eventually_show_up_in_the_stock_level()
        {
            var inventory = Sys.ActorOf(Props.Create(() => new InventoryActor(0)));

            // Restock is fire-and-forget, so there's no reply to ExpectMsg on
            inventory.Tell(new Restock(5));

            // retry every 100ms until the assertion passes or 3 seconds go by
            await AwaitAssertAsync(async () =>
            {
                // Ask timeouts aren't scaled by akka.test.timefactor, so dilate them yourself
                var stock = await inventory.Ask<StockLevel>(GetStock.Instance, Dilated(TimeSpan.FromSeconds(1)));
                Assert.Equal(5, stock.Available);
            }, duration: TimeSpan.FromSeconds(3));
        }
        #endregion

        #region event-filter
        [Fact]
        public async Task InventoryActor_should_log_a_warning_for_bad_quantities()
        {
            var inventory = Sys.ActorOf(Props.Create(() => new InventoryActor(5)));

            await EventFilter.Warning(contains: "non-positive quantity").ExpectOneAsync(() =>
            {
                inventory.Tell(new Reserve(0));
                return Task.CompletedTask;
            });
        }

        [Fact]
        public async Task InventoryActor_failure_should_be_logged_by_its_supervisor()
        {
            var inventory = Sys.ActorOf(Props.Create(() => new InventoryActor(5)));

            // the parent's supervisor strategy logs the exception at Error level, then restarts the actor
            await EventFilter.Exception<InvalidOperationException>().ExpectOneAsync(() =>
            {
                inventory.Tell(CorruptRecord.Instance);
                return Task.CompletedTask;
            });
        }
        #endregion

        #region probe-watch
        [Fact]
        public async Task Probe_should_see_the_actor_terminate()
        {
            var probe = CreateTestProbe();
            var inventory = Sys.ActorOf(Props.Create(() => new InventoryActor(1)));

            await probe.WatchAsync(inventory);
            inventory.Tell(PoisonPill.Instance);

            var terminated = await probe.ExpectTerminatedAsync(inventory);
            Assert.Equal(inventory, terminated.ActorRef);
        }
        #endregion
    }

    #region checkout-actor
    public sealed class Checkout
    {
        public Checkout(string orderId, int quantity)
        {
            OrderId = orderId;
            Quantity = quantity;
        }

        public string OrderId { get; }
        public int Quantity { get; }
    }

    public sealed class Charge
    {
        public Charge(string orderId) => OrderId = orderId;
        public string OrderId { get; }
    }

    public sealed class PaymentAccepted
    {
        public PaymentAccepted(string orderId) => OrderId = orderId;
        public string OrderId { get; }
    }

    public sealed class OrderConfirmed
    {
        public OrderConfirmed(string orderId) => OrderId = orderId;
        public string OrderId { get; }
    }

    // reserves stock, charges the customer, then confirms the order
    public sealed class CheckoutActor : ReceiveActor
    {
        private IActorRef _customer = ActorRefs.Nobody;
        private string _orderId = string.Empty;

        public CheckoutActor(IActorRef inventory, IActorRef payments)
        {
            Receive<Checkout>(c =>
            {
                _customer = Sender;
                _orderId = c.OrderId;
                inventory.Tell(new Reserve(c.Quantity));
            });

            Receive<Reserved>(_ => payments.Tell(new Charge(_orderId)));

            Receive<PaymentAccepted>(p => _customer.Tell(new OrderConfirmed(p.OrderId)));
        }
    }
    #endregion

    public class CheckoutActorSpecs : TestKit
    {
        public CheckoutActorSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        #region probes
        [Fact]
        public async Task CheckoutActor_should_reserve_then_charge_then_confirm()
        {
            // one named probe per collaborator keeps their message streams apart
            var inventory = CreateTestProbe("inventory");
            var payments = CreateTestProbe("payments");
            var checkout = Sys.ActorOf(Props.Create(() => new CheckoutActor(inventory.Ref, payments.Ref)));

            checkout.Tell(new Checkout("order-1", 2));

            var reserve = await inventory.ExpectMsgAsync<Reserve>();
            Assert.Equal(2, reserve.Quantity);
            // answer the CheckoutActor as if we were the real inventory actor
            inventory.Reply(new Reserved(2, 8));

            var charge = await payments.ExpectMsgAsync<Charge>();
            Assert.Equal("order-1", charge.OrderId);
            payments.Reply(new PaymentAccepted("order-1"));

            // the confirmation goes back to the original sender: the TestActor
            var confirmed = await ExpectMsgAsync<OrderConfirmed>();
            Assert.Equal("order-1", confirmed.OrderId);
        }
        #endregion

        #region autopilot
        [Fact]
        public async Task AutoPilot_should_turn_probes_into_stub_collaborators()
        {
            var inventory = CreateTestProbe("inventory");
            var payments = CreateTestProbe("payments");

            // answer every request automatically, so the test only asserts on the outcome
            inventory.SetAutoPilot(new DelegateAutoPilot((sender, message) =>
            {
                if (message is Reserve r)
                    sender.Tell(new Reserved(r.Quantity, 100), inventory.Ref);
                return AutoPilot.KeepRunning;
            }));
            payments.SetAutoPilot(new DelegateAutoPilot((sender, message) =>
            {
                if (message is Charge c)
                    sender.Tell(new PaymentAccepted(c.OrderId), payments.Ref);
                return AutoPilot.KeepRunning;
            }));

            var checkout = Sys.ActorOf(Props.Create(() => new CheckoutActor(inventory.Ref, payments.Ref)));
            checkout.Tell(new Checkout("order-2", 1));

            var confirmed = await ExpectMsgAsync<OrderConfirmed>();
            Assert.Equal("order-2", confirmed.OrderId);

            // the probes still record everything they receive
            var charge = await payments.ExpectMsgAsync<Charge>();
            Assert.Equal("order-2", charge.OrderId);
        }
        #endregion
    }

    #region test-scheduler
    public sealed class HoldReservation
    {
        public static readonly HoldReservation Instance = new();
        private HoldReservation() { }
    }

    public sealed class ReservationHeld
    {
        public static readonly ReservationHeld Instance = new();
        private ReservationHeld() { }
    }

    public sealed class ReservationExpired
    {
        public static readonly ReservationExpired Instance = new();
        private ReservationExpired() { }
    }

    // releases a held reservation after 15 minutes
    public sealed class ReservationActor : ReceiveActor, IWithTimers
    {
        private static readonly TimeSpan HoldFor = TimeSpan.FromMinutes(15);
        private IActorRef _customer = ActorRefs.Nobody;

        public ITimerScheduler Timers { get; set; }

        public ReservationActor()
        {
            Receive<HoldReservation>(_ =>
            {
                _customer = Sender;
                Timers.StartSingleTimer("expire", ReservationExpired.Instance, HoldFor);
                Sender.Tell(ReservationHeld.Instance);
            });

            Receive<ReservationExpired>(expired => _customer.Tell(expired));
        }
    }

    public class ReservationActorSpecs : TestKit
    {
        // swaps the ActorSystem's scheduler for the virtual-time TestScheduler
        public ReservationActorSpecs(ITestOutputHelper output)
            : base(TestConfigs.TestSchedulerConfig, output: output)
        {
        }

        private TestScheduler Scheduler => (TestScheduler)Sys.Scheduler;

        [Fact]
        public async Task Reservation_should_expire_after_15_minutes()
        {
            var reservation = Sys.ActorOf(Props.Create(() => new ReservationActor()));
            reservation.Tell(HoldReservation.Instance);

            // wait for the ack, so we know the timer exists before we move the clock
            await ExpectMsgAsync<ReservationHeld>();

            Scheduler.Advance(TimeSpan.FromMinutes(14));
            await ExpectNoMsgAsync(TimeSpan.FromMilliseconds(200));

            Scheduler.Advance(TimeSpan.FromMinutes(1));
            await ExpectMsgAsync<ReservationExpired>();
        }
    }
    #endregion

    #region worker-actors
    public sealed class DoWork
    {
        public DoWork(int jobId) => JobId = jobId;
        public int JobId { get; }
    }

    public sealed class WorkDone
    {
        public WorkDone(int jobId) => JobId = jobId;
        public int JobId { get; }
    }

    // reports to Context.Parent, so it only works under a real parent
    public sealed class WorkerActor : ReceiveActor
    {
        public WorkerActor()
        {
            Receive<DoWork>(w => Context.Parent.Tell(new WorkDone(w.JobId)));
        }
    }

    // the same worker, with the actor it reports to passed in
    public sealed class InjectedParentWorkerActor : ReceiveActor
    {
        public InjectedParentWorkerActor(IActorRef parent)
        {
            Receive<DoWork>(w => parent.Tell(new WorkDone(w.JobId)));
        }
    }
    #endregion

    #region child-factory
    // the parent receives a factory instead of creating a hard-coded child
    public sealed class JobCoordinatorActor : ReceiveActor
    {
        public JobCoordinatorActor(Func<IUntypedActorContext, IActorRef> workerFactory)
        {
            var worker = workerFactory(Context);
            Receive<DoWork>(w => worker.Tell(w));
        }

        // production wiring: the factory spawns a real child
        public static Props ProductionProps()
        {
            Func<IUntypedActorContext, IActorRef> factory =
                ctx => ctx.ActorOf(Props.Create(() => new WorkerActor()), "worker");
            return Props.Create(() => new JobCoordinatorActor(factory));
        }
    }
    #endregion

    public class ParentChildSpecs : TestKit
    {
        public ParentChildSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        #region inject-parent
        [Fact]
        public async Task Worker_with_injected_parent_should_report_to_the_probe()
        {
            var parent = CreateTestProbe();
            var worker = Sys.ActorOf(Props.Create(() => new InjectedParentWorkerActor(parent.Ref)));

            worker.Tell(new DoWork(1));

            var done = await parent.ExpectMsgAsync<WorkDone>();
            Assert.Equal(1, done.JobId);
        }
        #endregion

        #region probe-as-parent
        [Fact]
        public async Task Probe_should_act_as_the_real_parent()
        {
            var parent = CreateTestProbe();
            // spawns the worker as a child of the probe, so Context.Parent is the probe
            var worker = await parent.ChildActorOfAsync(Props.Create(() => new WorkerActor()));

            worker.Tell(new DoWork(2));

            var done = await parent.ExpectMsgAsync<WorkDone>();
            Assert.Equal(2, done.JobId);
        }
        #endregion

        #region child-factory-test
        [Fact]
        public async Task Coordinator_should_hand_work_to_its_worker()
        {
            var worker = CreateTestProbe("worker");
            Func<IUntypedActorContext, IActorRef> factory = _ => worker.Ref;
            var coordinator = Sys.ActorOf(Props.Create(() => new JobCoordinatorActor(factory)));

            coordinator.Tell(new DoWork(3));

            var work = await worker.ExpectMsgAsync<DoWork>();
            Assert.Equal(3, work.JobId);
        }
        #endregion

        [Fact]
        public async Task Coordinator_production_props_should_spawn_a_real_worker()
        {
            Sys.ActorOf(JobCoordinatorActor.ProductionProps(), "coordinator");

            // the coordinator spawns its worker as a real child once its constructor has run
            await AwaitAssertAsync(async () =>
            {
                var worker = await Sys.ActorSelection("/user/coordinator/worker")
                    .ResolveOne(Dilated(TimeSpan.FromSeconds(1)));
                Assert.Equal("worker", worker.Path.Name);
            });
        }
    }

    #region test-actor-ref
    public sealed class Increment
    {
        public static readonly Increment Instance = new();
        private Increment() { }
    }

    public sealed class Explode
    {
        public static readonly Explode Instance = new();
        private Explode() { }
    }

    public sealed class CounterActor : ReceiveActor
    {
        public int Count { get; private set; }

        public CounterActor()
        {
            Receive<Increment>(_ => Count++);
            Receive<Explode>(_ => throw new InvalidOperationException("boom"));
        }
    }

    public class CounterActorSpecs : TestKit
    {
        public CounterActorSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        [Fact]
        public void TestActorRef_should_process_messages_synchronously()
        {
            var counter = ActorOfAsTestActorRef<CounterActor>(Props.Create(() => new CounterActor()));

            // runs on the CallingThreadDispatcher: the message is processed before Tell returns
            counter.Tell(Increment.Instance);
            counter.Tell(Increment.Instance);

            Assert.Equal(2, counter.UnderlyingActor.Count);
        }

        [Fact]
        public void TestActorRef_Receive_should_throw_into_the_test()
        {
            var counter = ActorOfAsTestActorRef<CounterActor>(Props.Create(() => new CounterActor()));

            // Receive skips the mailbox and supervision, so the exception surfaces here
            var ex = Assert.Throws<InvalidOperationException>(() => counter.Receive(Explode.Instance));
            Assert.Equal("boom", ex.Message);
        }
    }
    #endregion

    #region test-fsm-ref
    public enum TurnstileState
    {
        Locked,
        Unlocked
    }

    public sealed class Coin
    {
        public static readonly Coin Instance = new();
        private Coin() { }
    }

    public sealed class Push
    {
        public static readonly Push Instance = new();
        private Push() { }
    }

    // state data is the number of coins collected
    public sealed class TurnstileActor : FSM<TurnstileState, int>
    {
        public TurnstileActor()
        {
            StartWith(TurnstileState.Locked, 0);

            When(TurnstileState.Locked, e =>
                e.FsmEvent is Coin ? GoTo(TurnstileState.Unlocked).Using(e.StateData + 1) : null);

            When(TurnstileState.Unlocked, e =>
                e.FsmEvent is Push ? GoTo(TurnstileState.Locked) : null);

            Initialize();
        }
    }

    public class TurnstileActorSpecs : TestKit
    {
        public TurnstileActorSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        [Fact]
        public void TestFSMRef_should_expose_state_name_and_data()
        {
            var turnstile = ActorOfAsTestFSMRef<TurnstileActor, TurnstileState, int>(
                Props.Create(() => new TurnstileActor()));

            Assert.Equal(TurnstileState.Locked, turnstile.StateName);

            turnstile.Tell(Coin.Instance);
            Assert.Equal(TurnstileState.Unlocked, turnstile.StateName);
            Assert.Equal(1, turnstile.StateData);

            // jump straight to a state without replaying the messages that lead there
            turnstile.SetState(TurnstileState.Locked, 10);
            turnstile.Tell(Coin.Instance);
            Assert.Equal(11, turnstile.StateData);
        }
    }
    #endregion
}
