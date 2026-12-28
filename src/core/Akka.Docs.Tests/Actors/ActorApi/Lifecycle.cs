//-----------------------------------------------------------------------
// <copyright file="Lifecycle.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

// Samples for docs/articles/actors/receive-actor-api.md

using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Event;
using Akka.TestKit.Xunit;
using Xunit;

namespace DocsExamples.Actors.ActorApi.Lifecycle
{
    public sealed class WorkerActor : ReceiveActor
    {
        public WorkerActor()
        {
            Receive<string>(s => s == "fail", _ => throw new InvalidOperationException("boom"));
            Receive<string>(s => Sender.Tell($"worked: {s}"));
        }
    }

    #region lifecycle-hooks
    public sealed class LifecycleActor : ReceiveActor
    {
        private readonly ILoggingAdapter _log = Context.GetLogger();

        public LifecycleActor()
        {
            // runs for every new instance: the first start and every restart
            Receive<string>(msg => _log.Info("Got {0}", msg));
        }

        protected override void PreStart()
        {
            // after the constructor, before the first message
            _log.Info("Starting");
        }

        protected override void PreRestart(Exception reason, object message)
        {
            // runs on the failed instance; the default stops all children, then calls PostStop
            base.PreRestart(reason, message);
        }

        protected override void PostRestart(Exception reason)
        {
            // runs on the new instance; the default calls PreStart
            base.PostRestart(reason);
        }

        protected override void PostStop()
        {
            // after this actor and all of its children have stopped - release resources here
            _log.Info("Stopped");
        }
    }
    #endregion

    #region keep-children-on-restart
    public sealed class KeepChildrenActor : ReceiveActor
    {
        public KeepChildrenActor()
        {
            Receive<string>(msg => Context.Child("worker").Forward(msg));
        }

        protected override void PreStart()
        {
            // with the overrides below, this runs once: when the actor is first created
            Context.ActorOf(Props.Create<WorkerActor>(), "worker");
        }

        protected override void PreRestart(Exception reason, object message)
        {
            // skip the default "stop all children", but still run the PostStop cleanup
            PostStop();
        }

        protected override void PostRestart(Exception reason)
        {
            // skip the default call to PreStart, so the worker isn't created twice
        }
    }
    #endregion

    #region deathwatch
    public sealed record WorkerStopped(ActorPath Path);

    public sealed class WatcherActor : ReceiveActor
    {
        private readonly IActorRef _worker;

        public WatcherActor(IActorRef reportTo)
        {
            _worker = Context.ActorOf(Props.Create<WorkerActor>(), "worker");
            Context.Watch(_worker);

            Receive<string>(s => s == "stop-worker", _ => Context.Stop(_worker));

            // if Terminated went unhandled, this actor would throw DeathPactException and stop too
            Receive<Terminated>(t => t.ActorRef.Equals(_worker), t =>
            {
                reportTo.Tell(new WorkerStopped(t.ActorRef.Path));
            });
        }
    }
    #endregion

    #region stopping
    public sealed class JobActor : ReceiveActor
    {
        private IActorRef _step = ActorRefs.Nobody;

        public JobActor()
        {
            // stop a child
            Receive<string>(s => s == "cancel-step", _ => Context.Stop(_step));

            // stop this actor (and, first, all of its children)
            Receive<string>(s => s == "done", _ => Context.Stop(Self));
        }

        protected override void PreStart()
        {
            _step = Context.ActorOf(Props.Create<WorkerActor>(), "step-1");
        }
    }
    #endregion

    public static class StoppingExamples
    {
        #region poison-pill-and-kill
        public static void StopWithMessages(IActorRef worker, IActorRef stuck)
        {
            // stops worker after it processes the messages already in its mailbox
            worker.Tell(PoisonPill.Instance);

            // makes stuck throw ActorKilledException; the default supervisor strategy stops it
            stuck.Tell(Kill.Instance);
        }
        #endregion

        #region graceful-stop
        public static async Task StopInOrderAsync(IActorRef producer, IActorRef consumer)
        {
            // stop the producer first, so the consumer doesn't receive work after it stops
            var producerStopped = await producer.GracefulStop(TimeSpan.FromSeconds(5));
            var consumerStopped = await consumer.GracefulStop(TimeSpan.FromSeconds(5));

            // GracefulStop returns false on timeout - it doesn't throw
            if (!producerStopped || !consumerStopped)
                throw new TimeoutException("Actors didn't stop within 5 seconds.");
        }
        #endregion
    }

    public sealed record IgnoredStop;

    public sealed class RestartingSupervisor : ReceiveActor
    {
        public RestartingSupervisor(Props childProps, IActorRef reportTo)
        {
            reportTo.Tell(Context.ActorOf(childProps, "child"));
        }

        protected override SupervisorStrategy SupervisorStrategy() =>
            new OneForOneStrategy(_ => Directive.Restart);
    }

    public class LifecycleSpecs : TestKit
    {
        [Fact]
        public async Task Watcher_should_receive_Terminated_for_stopped_worker()
        {
            var watcher = Sys.ActorOf(Props.Create(() => new WatcherActor(TestActor)), "watcher");

            watcher.Tell("stop-worker");

            var stopped = await ExpectMsgAsync<WorkerStopped>();
            Assert.Equal("worker", stopped.Path.Name);
        }

        [Fact]
        public async Task Children_should_survive_parent_restart()
        {
            Sys.ActorOf(Props.Create(() => new RestartingSupervisor(Props.Create<KeepChildrenActor>(), TestActor)), "supervisor");
            var parent = await ExpectMsgAsync<IActorRef>();

            parent.Tell("before", TestActor);
            await ExpectMsgAsync("worked: before");
            var workerBefore = LastSender;

            // the test supervisor restarts the parent; the worker keeps the same IActorRef
            parent.Tell(Kill.Instance);

            parent.Tell("after", TestActor);
            await ExpectMsgAsync("worked: after");
            Assert.Equal(workerBefore, LastSender);
        }

        [Fact]
        public async Task GracefulStop_should_return_true_when_stopped_and_false_on_timeout()
        {
            var producer = Sys.ActorOf(Props.Create<WorkerActor>(), "producer");
            var consumer = Sys.ActorOf(Props.Create<WorkerActor>(), "consumer");
            await StoppingExamples.StopInOrderAsync(producer, consumer);

            // WorkerActor ignores IgnoredStop, so it never stops
            var stubborn = Sys.ActorOf(Props.Create<WorkerActor>(), "stubborn");
            var stopped = await stubborn.GracefulStop(TimeSpan.FromMilliseconds(200), new IgnoredStop());
            Assert.False(stopped);
        }
    }
}
