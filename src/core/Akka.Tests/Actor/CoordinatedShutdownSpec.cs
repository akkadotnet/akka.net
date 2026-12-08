//-----------------------------------------------------------------------
// <copyright file="CoordinatedShutdownSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using Akka.Actor;
using Akka.Actor.Internal;
using Akka.TestKit;
using Akka.Util.Internal;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Akka.Configuration;
using Akka.TestKit.Extensions;
using FluentAssertions;
using Xunit;
using static Akka.Actor.CoordinatedShutdown;

namespace Akka.Tests.Actor
{
    public class CoordinatedShutdownSpec : AkkaSpec
    {
        public CoordinatedShutdownSpec(ITestOutputHelper output) : base(output)
        {
        }

        public ExtendedActorSystem ExtSys => Sys.AsInstanceOf<ExtendedActorSystem>();

        private Phase Phase(params string[] dependsOn)
        {
            return new Phase(dependsOn?.ToImmutableHashSet() ?? ImmutableHashSet<string>.Empty, TimeSpan.FromSeconds(10), true);
        }

        private static readonly Phase EmptyPhase = new(ImmutableHashSet<string>.Empty, TimeSpan.FromSeconds(10), true);

        private List<string> CheckTopologicalSort(Dictionary<string, Phase> phases)
        {
            var result = CoordinatedShutdown.TopologicalSort(phases);
            result.ZipWithIndex().ForEach(pair =>
            {
                if (!phases.ContainsKey(pair.Key))
                    return;

                var i = pair.Value;
                var p = phases[pair.Key];
                p.DependsOn.ForEach(depPhase =>
                {
                    i.Should().BeGreaterThan(result.IndexOf(depPhase),
                        $"phase [{p}] depends on [{depPhase}] but was ordered before it in topological sort result {string.Join("->", result)}");
                });
            });
            return result;
        }

        private class CustomReason : CoordinatedShutdown.Reason
        {
            public override int ExitCode => 999;
        }

        private static CoordinatedShutdown.Reason customReason = new CustomReason();


        [Fact]
        public void CoordinatedShutdown_must_sort_phases_in_topological_order()
        {
            CheckTopologicalSort(new Dictionary<string, Phase>()).Count.Should().Be(0);

            CheckTopologicalSort(new Dictionary<string, Phase>() { { "a", EmptyPhase } })
                .Should()
                .Equal(new List<string>() { "a" });

            CheckTopologicalSort(new Dictionary<string, Phase>() { { "b", Phase("a") } })
                .Should()
                .Equal(new List<string>() { "a", "b" });

            var result1 = CheckTopologicalSort(new Dictionary<string, Phase>() { { "c", Phase("a") }, { "b", Phase("a") } });
            result1.First().Should().Be("a");
            // b,c can be in any order
            result1.ToImmutableHashSet()
                .SetEquals(new HashSet<string>(new[] { "a", "b", "c" }))
                .ShouldBeTrue();

            CheckTopologicalSort(new Dictionary<string, Phase>() { { "b", Phase("a") }, { "c", Phase("b") } })
                .Should()
                .Equal(new List<string>() { "a", "b", "c" });

            CheckTopologicalSort(new Dictionary<string, Phase>() { { "b", Phase("a") }, { "c", Phase("a", "b") } })
                .Should()
                .Equal(new List<string>() { "a", "b", "c" });

            var result2 = CheckTopologicalSort(new Dictionary<string, Phase>() { { "c", Phase("a", "b") } });
            result2.Last().Should().Be("c");
            // a, b can be in any order
            result2.ToImmutableHashSet().SetEquals(new[] { "a", "b", "c" }).Should().BeTrue();

            CheckTopologicalSort(new Dictionary<string, Phase>()
            {
                {"b", Phase("a")},
                {"c", Phase("b")},
                {"d", Phase("b", "c")},
                {"e", Phase("d")}
            }).Should().Equal(new List<string>() { "a", "b", "c", "d", "e" });

            var result3 = CheckTopologicalSort(new Dictionary<string, Phase>()
            {
                {"a2", Phase("a1")},
                {"a3", Phase("a2")},
                {"b2", Phase("b1")},
                {"b3", Phase("b2")},
            });
            var a = result3.TakeWhile(x => x.First() == 'a');
            var b = result3.SkipWhile(x => x.First() == 'a');
            a.Should().Equal(new List<string>() { "a1", "a2", "a3" });
            b.Should().Equal(new List<string>() { "b1", "b2", "b3" });
        }

        [Fact]
        public void CoordinatedShutdown_must_detect_cycles_in_phases_non_DAG()
        {
            Assert.Throws<ArgumentException>(() =>
            {
                CoordinatedShutdown.TopologicalSort(new Dictionary<string, Phase>() { { "a", Phase("a") } });
            });

            Assert.Throws<ArgumentException>(() =>
            {
                CoordinatedShutdown.TopologicalSort(new Dictionary<string, Phase>()
                {
                    { "b", Phase("a") },
                    { "a", Phase("b") },
                });
            });

            Assert.Throws<ArgumentException>(() =>
            {
                CoordinatedShutdown.TopologicalSort(new Dictionary<string, Phase>()
                {
                    { "c", Phase("a") },
                    { "c", Phase("b") },
                    { "b", Phase("c") },
                });
            });

            Assert.Throws<ArgumentException>(() =>
            {
                CoordinatedShutdown.TopologicalSort(new Dictionary<string, Phase>()
                {
                    { "d", Phase("a") },
                    { "d", Phase("c") },
                    { "c", Phase("b") },
                    { "b", Phase("d") },
                });
            });
        }

        [Fact]
        public void CoordinatedShutdown_must_predefined_phases_from_config()
        {
            CoordinatedShutdown.Get(Sys).OrderedPhases.Should().Equal(new[]
            {
                PhaseBeforeServiceUnbind,
                PhaseServiceUnbind,
                PhaseServiceRequestsDone,
                PhaseServiceStop,
                PhaseBeforeClusterShutdown,
                PhaseClusterShardingShutdownRegion,
                PhaseClusterLeave,
                PhaseClusterExiting,
                PhaseClusterExitingDone,
                PhaseClusterShutdown,
                PhaseBeforeActorSystemTerminate,
                PhaseActorSystemTerminate
            });
        }

        [Fact]
        public async Task CoordinatedShutdown_must_run_ordered_phases()
        {
            var phases = new Dictionary<string, Phase>()
            {
                { "a", EmptyPhase },
                { "b", Phase("a") },
                { "c", Phase("b", "a") }
            };

            var co = new CoordinatedShutdown(ExtSys, phases);
            co.AddTask("a", "a1", () =>
            {
                TestActor.Tell("A");
                return TaskEx.Completed;
            });

            co.AddTask("b", "b1", () =>
            {
                TestActor.Tell("B");
                return TaskEx.Completed;
            });

            co.AddTask("b", "b2", async () =>
            {
                // to verify that c is not performed before b
                await Task.Delay(TimeSpan.FromMilliseconds(100));
                TestActor.Tell("B");
                return Done.Instance;
            });

            co.AddTask("c", "c1", () =>
            {
                TestActor.Tell("C");
                return TaskEx.Completed;
            });

            await co.Run(CoordinatedShutdown.UnknownReason.Instance).AwaitWithTimeout(RemainingOrDefault);
            (await ReceiveNAsync(4, default).ToListAsync()).Should().Equal(new object[] { "A", "B", "B", "C" });
        }

        [Fact]
        public async Task CoordinatedShutdown_must_run_from_given_phase()
        {
            var phases = new Dictionary<string, Phase>()
            {
                { "a", EmptyPhase },
                { "b", Phase("a") },
                { "c", Phase("b", "a") }
            };

            var co = new CoordinatedShutdown(ExtSys, phases);
            co.AddTask("a", "a1", () =>
            {
                TestActor.Tell("A");
                return TaskEx.Completed;
            });

            co.AddTask("b", "b1", () =>
            {
                TestActor.Tell("B");
                return TaskEx.Completed;
            });

            co.AddTask("c", "c1", () =>
            {
                TestActor.Tell("C");
                return TaskEx.Completed;
            });

            await co.Run(customReason, "b").AwaitWithTimeout(RemainingOrDefault);
            (await ReceiveNAsync(2, default).ToListAsync()).Should().Equal(new object[] { "B", "C" });
            co.ShutdownReason.Should().BeEquivalentTo(customReason);
        }

        [Fact]
        public async Task CoordinatedShutdown_must_only_run_once()
        {
            var phases = new Dictionary<string, Phase>()
            {
                { "a", EmptyPhase }
            };

            var co = new CoordinatedShutdown(ExtSys, phases);
            co.AddTask("a", "a1", () =>
            {
                TestActor.Tell("A");
                return TaskEx.Completed;
            });

            co.ShutdownReason.Should().BeNull();
            await co.Run(customReason).AwaitWithTimeout(RemainingOrDefault);
            co.ShutdownReason.Should().BeEquivalentTo(customReason);
            await ExpectMsgAsync("A");
            await co.Run(CoordinatedShutdown.UnknownReason.Instance).AwaitWithTimeout(RemainingOrDefault);
            TestActor.Tell("done");
            await ExpectMsgAsync("done"); // no additional A
            co.ShutdownReason.Should().BeEquivalentTo(customReason);
        }

        [Fact]
        public async Task CoordinatedShutdown_must_continue_after_timeout_or_failure()
        {
            var phases = new Dictionary<string, Phase>()
            {
                { "a", EmptyPhase },
                { "b",  new Phase(ImmutableHashSet<string>.Empty.Add("a"), TimeSpan.FromMilliseconds(100), true)},
                { "c", Phase("b", "a") }
            };

            var co = new CoordinatedShutdown(ExtSys, phases);
            co.AddTask("a", "a1", () =>
            {
                TestActor.Tell("A");
                return TaskEx.FromException<Done>(new Exception("boom"));
            });

            co.AddTask("a", "a2", () =>
            {
                Task.Delay(TimeSpan.FromMilliseconds(100)).Wait();
                TestActor.Tell("A");
                return TaskEx.Completed;
            });

            co.AddTask("b", "b1", () =>
            {
                TestActor.Tell("B");
                return new TaskCompletionSource<Done>().Task; // never completed
            });

            co.AddTask("c", "c1", () =>
            {
                TestActor.Tell("C");
                return TaskEx.Completed;
            });

            await co.Run(CoordinatedShutdown.UnknownReason.Instance).AwaitWithTimeout(RemainingOrDefault);
            await ExpectMsgAsync("A");
            await ExpectMsgAsync("A");
            await ExpectMsgAsync("B");
            await ExpectMsgAsync("C");
        }

        [Fact]
        public async Task CoordinatedShutdown_must_abort_if_recover_is_off()
        {
            var phases = new Dictionary<string, Phase>()
            {
                { "b",  new Phase(ImmutableHashSet<string>.Empty.Add("a"), TimeSpan.FromMilliseconds(100), false)},
                { "c", Phase("b", "a") }
            };

            var co = new CoordinatedShutdown(ExtSys, phases);
            co.AddTask("b", "b1", () =>
            {
                TestActor.Tell("B");
                return new TaskCompletionSource<Done>().Task; // never completed
            });

            co.AddTask("c", "c1", () =>
            {
                TestActor.Tell("C");
                return TaskEx.Completed;
            });

            var task = co.Run(CoordinatedShutdown.UnknownReason.Instance);
            await ExpectMsgAsync("B");
            await Assert.ThrowsAsync<TimeoutException>(async() => await task.AwaitWithTimeout(RemainingOrDefault));
            await ExpectNoMsgAsync(TimeSpan.FromMilliseconds(200)); // C not run
        }

        [Fact]
        public async Task CoordinatedShutdown_must_be_possible_to_add_tasks_in_later_phase_from_earlier_phase()
        {
            var phases = new Dictionary<string, Phase>()
            {
                { "a", EmptyPhase },
                {"b", Phase("a") }
            };

            var co = new CoordinatedShutdown(ExtSys, phases);
            co.AddTask("a", "a1", () =>
            {
                TestActor.Tell("A");
                co.AddTask("b", "b1", () =>
                {
                    TestActor.Tell("B");
                    return TaskEx.Completed;
                });
                return TaskEx.Completed;
            });

            await co.Run(CoordinatedShutdown.UnknownReason.Instance).AwaitWithTimeout(RemainingOrDefault);
            await ExpectMsgAsync("A");
            await ExpectMsgAsync("B");
        }

        [Fact]
        public void CoordinatedShutdown_must_be_possible_to_parse_phases_from_config()
        {
            CoordinatedShutdown.PhasesFromConfig(ConfigurationFactory.ParseString(@"
            default-phase-timeout = 10s
            phases {
              a = {}
              b {
                depends-on = [a]
                timeout = 15s
              }
              c {
                depends-on = [a, b]
                recover = off
              }
            }")).Should()
                .Equal(new Dictionary<string, Phase>()
                {
                    { "a", new Phase(ImmutableHashSet<string>.Empty, TimeSpan.FromSeconds(10), true)},
                    { "b", new Phase(ImmutableHashSet<string>.Empty.Add("a"), TimeSpan.FromSeconds(15), true)},
                    { "c", new Phase(ImmutableHashSet<string>.Empty.Add("a").Add("b"), TimeSpan.FromSeconds(10), false)},
                });
        }

        [Fact]
        public async Task CoordinatedShutdown_must_terminate_ActorSystem()
        {
            (await CoordinatedShutdown.Get(Sys).Run(customReason)
                .AwaitWithTimeout(TimeSpan.FromSeconds(10))).Should().BeTrue();

            Sys.WhenTerminated.IsCompleted.Should().BeTrue();
            CoordinatedShutdown.Get(Sys).ShutdownReason.Should().BeEquivalentTo(customReason);
        }

        [Fact]
        public async Task CoordinatedShutdown_must_be_run_by_ActorSystem_Terminate()
        {
            await Sys.Terminate();
            Sys.WhenTerminated.IsCompleted.Should().BeTrue();
            CoordinatedShutdown.Get(Sys).ShutdownReason.Should().BeEquivalentTo(CoordinatedShutdown.ActorSystemTerminateReason.Instance);
        }

        [Fact]
        public async Task CoordinatedShutdown_must_not_be_run_by_ActorSystem_Terminate_when_run_by_actor_system_terminate_is_off()
        {
            var sys = ActorSystem.Create(
                "name", 
                ConfigurationFactory
                    .ParseString(@"
                        akka.coordinated-shutdown.terminate-actor-system = on
                        akka.coordinated-shutdown.run-by-actor-system-terminate = off")
                    .WithFallback(Sys.Settings.Config));
            var actor = CoordinatedShutdown.Get(sys);

            try
            {
                await sys.Terminate();
                sys.WhenTerminated.IsCompleted.Should().BeTrue();
                actor.ShutdownReason.Should().BeNull();
            }
            finally
            {
                Shutdown(sys);
            }
        }

        [Fact]
        public void CoordinatedShutdown_must_not_allow_terminate_actor_system_set_to_off_and_run_by_actor_system_terminate_set_to_on()
        {
            Action act = () => {
                ActorSystem sys = null;
                try
                {
                    sys = ActorSystem.Create(
                        "name",
                            ConfigurationFactory
                            .ParseString(@"
                                akka.coordinated-shutdown.terminate-actor-system = off
                                akka.coordinated-shutdown.run-by-actor-system-terminate = on")
                            .WithFallback(Sys.Settings.Config));
                    var actor = CoordinatedShutdown.Get(sys);
                }
                finally
                {
                    if (sys != null)
                        Shutdown(sys);
                }
            };

            act.Invoking(a => a()).Should().Throw<ConfigurationException>();
        }

        /// <summary>
        /// Starts CoordinatedShutdown from inside a ReceiveAsync handler, i.e. while TaskScheduler.Current is
        /// the actor's own task scheduler, and optionally stops itself straight after.
        /// </summary>
        private sealed class RunShutdownFromReceiveAsync : ReceiveActor
        {
            public RunShutdownFromReceiveAsync(bool stopSelf, TaskCompletionSource<Task<Done>> runTask)
            {
                ReceiveAsync<string>(_ =>
                {
                    runTask.TrySetResult(CoordinatedShutdown.Get(Context.System).Run(UnknownReason.Instance));
                    if (stopSelf)
                        Context.Stop(Self);
                    return Task.CompletedTask;
                });
            }
        }

        private sealed class TerminateFromReceiveAsync : ReceiveActor
        {
            public TerminateFromReceiveAsync(TaskCompletionSource<Task> terminateTask)
            {
                ReceiveAsync<string>(_ =>
                {
                    terminateTask.TrySetResult(Context.System.Terminate());
                    return Task.CompletedTask;
                });
            }
        }

        private ActorSystem CreateSystemWithShortPhaseTimeouts(string name)
        {
            return ActorSystem.Create(name, ConfigurationFactory.ParseString(@"
                akka.coordinated-shutdown.default-phase-timeout = 2s
                akka.coordinated-shutdown.phases.actor-system-terminate.timeout = 2s")
                .WithFallback(Sys.Settings.Config));
        }

        private static async Task ForceTerminate(ActorSystem sys)
        {
            if (sys.WhenTerminated.IsCompleted)
                return;
            // don't await Terminate(): it returns the CoordinatedShutdown run task under test
            _ = ((ActorSystemImpl)sys).FinalTerminate();
            await Task.WhenAny(sys.WhenTerminated, Task.Delay(TimeSpan.FromSeconds(5)));
        }

        [Fact(DisplayName = "Should_TerminateTheSystem_When_RunIsCalledFromReceiveAsyncOfAnActorThatThenStops")]
        public async Task Should_TerminateTheSystem_When_RunIsCalledFromReceiveAsyncOfAnActorThatThenStops()
        {
            var sys = CreateSystemWithShortPhaseTimeouts("cs-receive-async-stop");
            try
            {
                // a phase task that completes asynchronously, so the phase transition is a real continuation
                CoordinatedShutdown.Get(sys).AddTask(PhaseServiceUnbind, "async-task", async () =>
                {
                    await Task.Delay(200).ConfigureAwait(false);
                    return Done.Instance;
                });

                var runTask = new TaskCompletionSource<Task<Done>>(TaskCreationOptions.RunContinuationsAsynchronously);
                sys.ActorOf(Props.Create(() => new RunShutdownFromReceiveAsync(true, runTask))).Tell("go");
                var run = await runTask.Task.WaitAsync(TimeSpan.FromSeconds(5));

                await sys.WhenTerminated.WaitAsync(TimeSpan.FromSeconds(15));
                await run.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                await ForceTerminate(sys);
            }
        }

        [Fact(DisplayName = "Should_CompleteTheRunTask_When_RunIsCalledFromReceiveAsync")]
        public async Task Should_CompleteTheRunTask_When_RunIsCalledFromReceiveAsync()
        {
            var sys = CreateSystemWithShortPhaseTimeouts("cs-receive-async");
            try
            {
                var runTask = new TaskCompletionSource<Task<Done>>(TaskCreationOptions.RunContinuationsAsynchronously);
                sys.ActorOf(Props.Create(() => new RunShutdownFromReceiveAsync(false, runTask))).Tell("go");
                var run = await runTask.Task.WaitAsync(TimeSpan.FromSeconds(5));

                await sys.WhenTerminated.WaitAsync(TimeSpan.FromSeconds(10));
                // the very task that Terminate() and every other Run caller is handed
                var result = await run.WaitAsync(TimeSpan.FromSeconds(10));
                result.Should().Be(Done.Instance);
                CoordinatedShutdown.Get(sys).Run(ClrExitReason.Instance).Should().BeSameAs(run);
            }
            finally
            {
                await ForceTerminate(sys);
            }
        }

        [Fact(DisplayName = "Should_CompleteTheTerminateTask_When_TerminateIsCalledFromReceiveAsync")]
        public async Task Should_CompleteTheTerminateTask_When_TerminateIsCalledFromReceiveAsync()
        {
            var sys = CreateSystemWithShortPhaseTimeouts("cs-terminate-receive-async");
            try
            {
                var terminateTask = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
                sys.ActorOf(Props.Create(() => new TerminateFromReceiveAsync(terminateTask))).Tell("go");
                var terminate = await terminateTask.Task.WaitAsync(TimeSpan.FromSeconds(5));

                // what ActorSystem.Dispose() blocks on
                await terminate.WaitAsync(TimeSpan.FromSeconds(15));
                sys.WhenTerminated.IsCompleted.Should().BeTrue();
            }
            finally
            {
                await ForceTerminate(sys);
            }
        }
    }
}
