//-----------------------------------------------------------------------
// <copyright file="RoutingStrategiesSamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

// Samples for docs/articles/actors/routing-strategies.md

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Routing;
using Akka.TestKit.Xunit;
using FluentAssertions;
using Xunit;

namespace DocsExamples.Actors.RoutingStrategies
{
    #region routing-worker
    public sealed record Job(string Id);

    public sealed record JobDone(string Id, string DoneBy);

    // replies to Sender, which is what the Ask-based routers need
    public sealed class JobWorker : ReceiveActor
    {
        public JobWorker()
        {
            Receive<Job>(job => Sender.Tell(new JobDone(job.Id, Self.Path.Name)));
        }
    }
    #endregion

    #region consistent-hashing-hashable
    // the message carries its own key
    public sealed record DepositFunds(string AccountId, decimal Amount) : IConsistentHashable
    {
        public object ConsistentHashKey => AccountId;
    }
    #endregion

    public interface IAccountCommand
    {
        string AccountId { get; }
    }

    public sealed record WithdrawFunds(string AccountId, decimal Amount) : IAccountCommand;

    public sealed record CloseAccount(string Reason);

    // replies with its own name so tests can see which routee handled a key
    public sealed class AccountWorker : ReceiveActor
    {
        public AccountWorker()
        {
            ReceiveAny(_ => Sender.Tell(Self.Path.Name));
        }
    }

    public class RoutingStrategiesSamples : TestKit
    {
        public RoutingStrategiesSamples(ITestOutputHelper output) : base(output: output)
        {
        }

        private async Task<List<string>> ReceiveNamesAsync(int count)
        {
            var names = new List<string>();
            for (var i = 0; i < count; i++)
                names.Add(await ExpectMsgAsync<string>());
            return names;
        }

        [Fact]
        public async Task RoundRobin_should_cycle_through_routees()
        {
            #region round-robin
            var props = Props.Create(() => new JobWorker()).WithRouter(new RoundRobinPool(5));
            #endregion

            var router = Sys.ActorOf(props);
            for (var i = 0; i < 10; i++)
                router.Tell(new Job($"job-{i}"));

            var done = new List<JobDone>();
            for (var i = 0; i < 10; i++)
                done.Add(await ExpectMsgAsync<JobDone>());

            done.GroupBy(d => d.DoneBy).Should().HaveCount(5).And.OnlyContain(g => g.Count() == 2);
        }

        [Fact]
        public async Task Random_should_route_to_a_routee()
        {
            #region random
            var props = Props.Create(() => new JobWorker()).WithRouter(new RandomPool(5));
            #endregion

            var router = Sys.ActorOf(props);
            router.Tell(new Job("job-1"));
            (await ExpectMsgAsync<JobDone>()).Id.Should().Be("job-1");
        }

        [Fact]
        public async Task Broadcast_should_reach_all_routees()
        {
            #region broadcast
            var props = Props.Create(() => new JobWorker()).WithRouter(new BroadcastPool(3));
            #endregion

            var router = Sys.ActorOf(props);
            router.Tell(new Job("everyone"));

            var done = new List<JobDone>();
            for (var i = 0; i < 3; i++)
                done.Add(await ExpectMsgAsync<JobDone>());
            done.Select(d => d.DoneBy).Distinct().Should().HaveCount(3);
        }

        [Fact]
        public async Task SmallestMailbox_should_route_to_a_routee()
        {
            #region smallest-mailbox
            var props = Props.Create(() => new JobWorker()).WithRouter(new SmallestMailboxPool(5));
            #endregion

            var router = Sys.ActorOf(props);
            router.Tell(new Job("job-1"));
            (await ExpectMsgAsync<JobDone>()).Id.Should().Be("job-1");
        }

        [Fact]
        public async Task ConsistentHashing_should_keep_a_key_on_one_routee()
        {
            #region consistent-hashing-mapping
            // the router extracts the key, so senders don't need to know about hashing
            var props = Props.Create(() => new AccountWorker())
                .WithRouter(new ConsistentHashingPool(5).WithHashMapping(msg => msg switch
                {
                    IAccountCommand cmd => cmd.AccountId,
                    _ => null // fall through to IConsistentHashable / ConsistentHashableEnvelope
                }));
            #endregion

            var router = Sys.ActorOf(props);

            for (var i = 0; i < 5; i++)
                router.Tell(new WithdrawFunds("account-42", 10m));
            for (var i = 0; i < 5; i++)
                router.Tell(new DepositFunds("account-42", 10m));

            #region consistent-hashing-envelope
            // the sender supplies the key; the routee receives only the CloseAccount message
            router.Tell(new ConsistentHashableEnvelope(new CloseAccount("customer request"), "account-42"));
            #endregion

            // all three mechanisms hash the same key, so one routee handles everything
            var names = await ReceiveNamesAsync(11);
            names.Distinct().Should().ContainSingle();
        }

        [Fact]
        public async Task ScatterGather_should_reply_with_first_answer()
        {
            #region scatter-gather
            // ask every routee, keep the first reply, fail after 2 seconds
            var props = Props.Create(() => new JobWorker())
                .WithRouter(new ScatterGatherFirstCompletedPool(5, TimeSpan.FromSeconds(2)));
            #endregion

            var router = Sys.ActorOf(props);
            var reply = await router.Ask<JobDone>(new Job("lookup"), TimeSpan.FromSeconds(3));
            reply.Id.Should().Be("lookup");
        }

        [Fact]
        public async Task TailChopping_should_reply_with_first_answer()
        {
            #region tail-chopping
            // ask one routee; if it hasn't answered in 50ms, ask another; give up after 2 seconds
            var props = Props.Create(() => new JobWorker())
                .WithRouter(new TailChoppingPool(5,
                    within: TimeSpan.FromSeconds(2),
                    interval: TimeSpan.FromMilliseconds(50)));
            #endregion

            var router = Sys.ActorOf(props);
            var reply = await router.Ask<JobDone>(new Job("lookup"), TimeSpan.FromSeconds(3));
            reply.Id.Should().Be("lookup");
        }
    }
}
