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

            var finishPhaseB = new TaskCompletionSource<Done>(TaskCreationOptions.RunContinuationsAsynchronously);
            co.AddTask("b", "b2", () => finishPhaseB.Task);
            co.AddTask("c", "c1", () =>
            {
                TestActor.Tell(finishPhaseB.Task.Status == TaskStatus.RanToCompletion ? "C" : "C ran early");
                return TaskEx.Completed;
            });

            var run = co.Run(UnknownReason.Instance);
            try
            {
                await ExpectMsgAsync("A");
                await ExpectMsgAsync("B");
            }
            finally
            {
                finishPhaseB.SetResult(Done.Instance);
            }

            await run.WaitAsync(RemainingOrDefault);
            await ExpectMsgAsync("C");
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
            await Assert.ThrowsAsync<TimeoutException>(async () => await task.AwaitWithTimeout(RemainingOrDefault));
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

        public static TheoryData<string, int> ExitCodeReasons => new()
        {
            { nameof(UnknownReason), 1 },
            { nameof(ActorSystemTerminateReason), 0 },
            { nameof(ClrExitReason), 0 },
            { nameof(ClusterDowningReason), 3 },
            { nameof(ClusterLeavingReason), 0 },
            { nameof(ClusterJoinUnsuccessfulReason), 4 },
            { nameof(CustomReason), 999 },
        };

        private static CoordinatedShutdown.Reason ReasonByName(string name) => name switch
        {
            nameof(UnknownReason) => UnknownReason.Instance,
            nameof(ActorSystemTerminateReason) => ActorSystemTerminateReason.Instance,
            nameof(ClrExitReason) => ClrExitReason.Instance,
            nameof(ClusterDowningReason) => ClusterDowningReason.Instance,
            nameof(ClusterLeavingReason) => ClusterLeavingReason.Instance,
            nameof(ClusterJoinUnsuccessfulReason) => ClusterJoinUnsuccessfulReason.Instance,
            nameof(CustomReason) => customReason,
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, null)
        };

        /// <summary>
        /// Creates an <see cref="ActorSystem"/> with <c>exit-clr = on</c> whose CLR exit is captured
        /// instead of actually exiting the test process.
        /// </summary>
        private (ActorSystem system, CoordinatedShutdown coord, TaskCompletionSource<int> exitCode) CreateExitClrSystem(string extraConfig = "")
        {
            var system = ActorSystem.Create(
                "exit-clr",
                ConfigurationFactory
                    .ParseString("akka.coordinated-shutdown.exit-clr = on\n" + extraConfig)
                    .WithFallback(Sys.Settings.Config));
            var coord = CoordinatedShutdown.Get(system);
            var exitCode = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            coord.ExitClr = code => exitCode.TrySetResult(code);
            return (system, coord, exitCode);
        }

        [Theory]
        [MemberData(nameof(ExitCodeReasons))]
        public async Task CoordinatedShutdown_must_exit_CLR_with_reason_exit_code_when_terminate_actor_system_is_on(string reasonName, int expectedExitCode)
        {
            var reason = ReasonByName(reasonName);
            reason.ExitCode.Should().Be(expectedExitCode);

            // default terminate-actor-system = on
            var (system, coord, exitCode) = CreateExitClrSystem();
            try
            {
                await coord.Run(reason).WaitAsync(TimeSpan.FromSeconds(10));
                system.WhenTerminated.IsCompleted.Should().BeTrue();

                (await exitCode.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(expectedExitCode);
            }
            finally
            {
                Shutdown(system);
            }
        }

        [Theory]
        [MemberData(nameof(ExitCodeReasons))]
        public async Task CoordinatedShutdown_must_exit_CLR_with_reason_exit_code_when_terminate_actor_system_is_off(string reasonName, int expectedExitCode)
        {
            var reason = ReasonByName(reasonName);

            var (system, coord, exitCode) = CreateExitClrSystem(@"
                akka.coordinated-shutdown.terminate-actor-system = off
                akka.coordinated-shutdown.run-by-actor-system-terminate = off");
            try
            {
                await coord.Run(reason).WaitAsync(TimeSpan.FromSeconds(10));

                (await exitCode.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(expectedExitCode);
            }
            finally
            {
                Shutdown(system);
            }
        }

        [Fact]
        public async Task CoordinatedShutdown_must_exit_CLR_with_code_0_when_run_by_ActorSystem_Terminate()
        {
            var (system, coord, exitCode) = CreateExitClrSystem();
            try
            {
                await system.Terminate().WaitAsync(TimeSpan.FromSeconds(10));
                coord.ShutdownReason.Should().Be(ActorSystemTerminateReason.Instance);

                (await exitCode.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(0);
            }
            finally
            {
                Shutdown(system);
            }
        }

        [Fact]
        public void CoordinatedShutdown_must_use_exit_code_0_for_CLR_exit_when_not_run()
        {
            var (system, coord, _) = CreateExitClrSystem();
            try
            {
                coord.ShutdownReason.Should().BeNull();
                coord.ClrExitCode.Should().Be(0);
            }
            finally
            {
                Shutdown(system);
            }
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
            Action act = () =>
            {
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

        private sealed class StartShutdown : ReceiveActor
        {
            public StartShutdown(bool terminate, bool stopSelf, TaskCompletionSource<Task> shutdown)
            {
                ReceiveAsync<string>(_ =>
                {
                    var system = Context.System;
                    shutdown.SetResult(terminate
                        ? system.Terminate()
                        : Get(system).Run(UnknownReason.Instance, PhaseServiceUnbind));
                    if (stopSelf)
                        Context.Stop(Self);
                    return Task.CompletedTask;
                });
            }
        }

        [Theory(DisplayName = "Should_CompleteShutdown_When_StartedFromReceiveAsync")]
        [InlineData(false, true)]
        [InlineData(false, false)]
        [InlineData(true, false)]
        public async Task Should_CompleteShutdown_When_StartedFromReceiveAsync(bool terminate, bool stopSelf)
        {
            var system = ActorSystem.Create("shutdown-from-receive-async", Sys.Settings.Config);
            var shutdown = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
            var phaseStarted = new TaskCompletionSource<Done>(TaskCreationOptions.RunContinuationsAsynchronously);
            var finishPhase = new TaskCompletionSource<Done>(TaskCreationOptions.RunContinuationsAsynchronously);
            var coordinatedShutdown = Get(system);
            coordinatedShutdown.AddTask(PhaseServiceUnbind, "wait-for-test", () =>
            {
                phaseStarted.SetResult(Done.Instance);
                return finishPhase.Task;
            });

            var caller = system.ActorOf(Props.Create(() => new StartShutdown(terminate, stopSelf, shutdown)));
            var callerStopped = caller.WatchAsync();
            try
            {
                caller.Tell("go");
                var run = await shutdown.Task.WaitAsync(RemainingOrDefault);
                await phaseStarted.Task.WaitAsync(RemainingOrDefault);
                if (stopSelf)
                    Assert.True(await callerStopped.WaitAsync(RemainingOrDefault));

                finishPhase.SetResult(Done.Instance);
                await system.WhenTerminated.WaitAsync(RemainingOrDefault);
                await run.WaitAsync(RemainingOrDefault);
                Assert.Same(run, coordinatedShutdown.Run(UnknownReason.Instance));
            }
            finally
            {
                finishPhase.TrySetResult(Done.Instance);
                if (!system.WhenTerminated.IsCompleted)
                    await ((ActorSystemImpl)system).FinalTerminate().WaitAsync(RemainingOrDefault);
            }
        }
    }
}
