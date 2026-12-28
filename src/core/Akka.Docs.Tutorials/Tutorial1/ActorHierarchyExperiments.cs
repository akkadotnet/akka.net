//-----------------------------------------------------------------------
// <copyright file="ActorHierarchyExperiments.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Akka.Actor;
using Xunit;

namespace Tutorials.Tutorial1
{
    #region print-refs
    public sealed class PrintMyActorRefActor : ReceiveActor
    {
        public PrintMyActorRefActor()
        {
            Receive<string>(msg => msg == "printit", _ =>
            {
                // Context.ActorOf creates a child of this actor
                var secondRef = Context.ActorOf(Props.Empty, "second-actor");
                Console.WriteLine($"Second: {secondRef}");
            });
        }
    }
    #endregion

    #region start-stop
    public sealed class StartStopActor1 : ReceiveActor
    {
        public StartStopActor1()
        {
            Receive<string>(msg => msg == "stop", _ => Context.Stop(Self));
        }

        protected override void PreStart()
        {
            Console.WriteLine("first started");
            Context.ActorOf(Props.Create(() => new StartStopActor2()), "second");
        }

        protected override void PostStop() => Console.WriteLine("first stopped");
    }

    public sealed class StartStopActor2 : ReceiveActor
    {
        protected override void PreStart() => Console.WriteLine("second started");

        protected override void PostStop() => Console.WriteLine("second stopped");
    }
    #endregion

    #region supervise
    public sealed class SupervisingActor : ReceiveActor
    {
        private readonly IActorRef _child;

        public SupervisingActor()
        {
            _child = Context.ActorOf(Props.Create(() => new SupervisedActor()), "supervised-actor");

            Receive<string>(msg => msg == "failChild", _ => _child.Tell("fail"));
            Receive<string>(msg => msg == "pingChild", _ => _child.Tell("ping"));
        }
    }

    public sealed class SupervisedActor : ReceiveActor
    {
        public SupervisedActor()
        {
            // runs again on every restart
            Console.WriteLine("supervised actor created");

            Receive<string>(msg => msg == "fail", _ =>
            {
                Console.WriteLine("supervised actor fails now");
                throw new Exception("I failed!");
            });
            Receive<string>(msg => msg == "ping", _ => Console.WriteLine("supervised actor got ping"));
        }

        protected override void PreStart() => Console.WriteLine("supervised actor started");

        protected override void PostStop() => Console.WriteLine("supervised actor stopped");
    }
    #endregion

    /// <summary>
    /// Scratch programs for part 1. Each one creates its own <see cref="ActorSystem"/>,
    /// which is fine for experiments but not for an application you ship.
    /// </summary>
    public static class ActorHierarchyExperiments
    {
        public static async Task PrintActorRefs()
        {
            #region print-refs2
            var system = ActorSystem.Create("testSystem");

            var firstRef = system.ActorOf(Props.Create(() => new PrintMyActorRefActor()), "first-actor");
            Console.WriteLine($"First: {firstRef}");
            firstRef.Tell("printit");

            // GracefulStop sends a PoisonPill, which waits in the mailbox behind "printit",
            // and completes once the actor has stopped
            await firstRef.GracefulStop(TimeSpan.FromSeconds(3));
            await system.Terminate();
            #endregion
        }

        public static async Task StartAndStopActors()
        {
            #region start-stop2
            var system = ActorSystem.Create("testSystem");

            var first = system.ActorOf(Props.Create(() => new StartStopActor1()), "first");

            // send "stop" and wait until "first" has stopped
            await first.GracefulStop(TimeSpan.FromSeconds(3), "stop");
            await system.Terminate();
            #endregion
        }

        public static async Task SuperviseActors()
        {
            #region supervise2
            var system = ActorSystem.Create("testSystem");

            var supervisingActor = system.ActorOf(Props.Create(() => new SupervisingActor()), "supervising-actor");
            supervisingActor.Tell("failChild");
            supervisingActor.Tell("pingChild");

            // scratch code: give the restart a moment to finish before shutting down
            await Task.Delay(TimeSpan.FromSeconds(1));
            await system.Terminate();
            #endregion
        }
    }

    public class ActorHierarchyExperimentsSpec
    {
        [Fact]
        public Task Print_actor_refs_runs() => ActorHierarchyExperiments.PrintActorRefs();

        [Fact]
        public Task Start_and_stop_actors_runs() => ActorHierarchyExperiments.StartAndStopActors();

        [Fact]
        public Task Supervise_actors_runs() => ActorHierarchyExperiments.SuperviseActors();
    }
}
