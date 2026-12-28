//-----------------------------------------------------------------------
// <copyright file="TestLeaseSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.TestKit;
using Xunit;

namespace Akka.Coordination.Tests
{
    /// <summary>
    /// The test leases are created by <see cref="LeaseProvider"/> from inside actors, on dispatcher threads.
    /// They must not leave a <see cref="SynchronizationContext"/> behind on those threads: on .NET Framework
    /// it survives into later mailbox runs and makes awaits in other actors' async handlers resume with the
    /// wrong actor's context.
    /// </summary>
    public class TestLeaseSpec : AkkaSpec
    {
        private static readonly Config LeaseConfig = ConfigurationFactory.ParseString(@"
            shared-test-lease {
                lease-class = ""Akka.TestKit.TestLease, Akka.Tests.Shared.Internals.Xunit3""
            }
            coordination-test-lease {
                lease-class = ""Akka.Coordination.Tests.TestLease, Akka.Coordination.Tests""
            }");

        public TestLeaseSpec(ITestOutputHelper output) : base(LeaseConfig, output) { }

        private sealed class LeaseOwner : ReceiveActor
        {
            public LeaseOwner(string leaseConfigPath, IActorRef reportTo)
            {
                var before = SynchronizationContext.Current;
                LeaseProvider.Get(Context.System).GetLease("sync-context-" + leaseConfigPath, leaseConfigPath, "owner");
                var after = SynchronizationContext.Current;

                reportTo.Tell(ReferenceEquals(before, after)
                    ? "unchanged"
                    : $"changed from {before?.GetType().Name ?? "null"} to {after?.GetType().Name ?? "null"}");
            }
        }

        [Theory]
        [InlineData("shared-test-lease")]
        [InlineData("coordination-test-lease")]
        public async Task Creating_a_test_lease_inside_an_actor_must_not_change_the_threads_SynchronizationContext(string leaseConfigPath)
        {
            var probe = CreateTestProbe();
            Sys.ActorOf(Props.Create(() => new LeaseOwner(leaseConfigPath, probe.Ref)));

            await probe.ExpectMsgAsync("unchanged");
        }
    }
}
