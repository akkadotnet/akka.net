//-----------------------------------------------------------------------
// <copyright file="SubFlowOperationsSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Event;
using Akka.Streams.Dsl;
using Akka.TestKit;
using Akka.TestKit.TestActors;
using FluentAssertions;
using Xunit;

namespace Akka.Streams.Tests.Dsl
{
    public class SubFlowOperationsSpec : AkkaSpec
    {
        private static readonly TimeSpan LongInterval = TimeSpan.FromMinutes(1);

        private ActorMaterializer Materializer { get; }

        public SubFlowOperationsSpec(ITestOutputHelper helper) : base("akka.loglevel = DEBUG", helper)
        {
            Materializer = ActorMaterializer.Create(Sys);
        }

        private Task<IImmutableList<T>> RunMerged<T>(SubFlow<T, NotUsed, IRunnableGraph<NotUsed>> subFlow) =>
            ((Source<T, NotUsed>)subFlow.MergeSubstreams())
                .RunWith(Sink.Seq<T>(), Materializer)
                .WaitAsync(TimeSpan.FromSeconds(10));

        [Fact]
        public async Task SubFlow_GroupedWeightedWithin_must_group_each_substream_by_weight()
        {
            var result = await RunMerged(Source.From(Enumerable.Range(1, 12))
                .GroupBy(2, i => i % 2)
                .GroupedWeightedWithin(3, LongInterval, _ => 1L)
                .Select(group => string.Join(",", group)));

            result.Should().BeEquivalentTo("1,3,5", "7,9,11", "2,4,6", "8,10,12");
        }

        [Fact]
        public async Task Flow_GroupedWeightedWithin_must_group_by_weight_without_limiting_the_number_of_elements()
        {
            var flow = Flow.Create<int>()
                .GroupedWeightedWithin(3, LongInterval, i => i == 0 ? 0L : 1L)
                .Select(group => string.Join(",", group));

            var result = await Source.From(new[] { 0, 0, 0, 0, 0, 1, 1, 1, 1 })
                .Via(flow)
                .RunWith(Sink.Seq<string>(), Materializer)
                .WaitAsync(TimeSpan.FromSeconds(10));

            result.Should().Equal("0,0,0,0,0,1,1,1", "1");
        }

        [Fact]
        public async Task SubFlow_Log_must_use_the_given_log_level()
        {
            var probe = CreateTestProbe();
            Sys.EventStream.Subscribe(probe.Ref, typeof(LogEvent));

            await RunMerged(Source.Single(1)
                .GroupBy(1, i => i)
                .Log("sub-log", i => i * 10, null, LogLevel.WarningLevel));

            var element = (LogEvent)await probe.FishForMessageAsync(m => m is LogEvent e && e.Message.ToString()!.StartsWith("[sub-log]"));
            element.LogLevel().Should().Be(LogLevel.WarningLevel);
            element.Message.ToString().Should().Be("[sub-log] Element: 10");
        }

        [Fact]
        public async Task SubFlow_Watch_must_pass_elements_through()
        {
            var actor = Sys.ActorOf(BlackHoleActor.Props);

            var result = await RunMerged(Source.From(Enumerable.Range(1, 4)).GroupBy(2, i => i % 2).Watch(actor));

            result.Should().BeEquivalentTo(new[] { 1, 2, 3, 4 });
        }

        [Fact]
        public async Task SubFlow_Watch_must_fail_the_stream_when_the_actor_terminates()
        {
            var actor = Sys.ActorOf(BlackHoleActor.Props);
            var task = RunMerged(Source.Single(1)
                .Concat(Source.Never<int>())
                .GroupBy(1, i => i)
                .Watch(actor)
                .Select(i =>
                {
                    TestActor.Tell(i);
                    return i;
                }));

            await ExpectMsgAsync(1);
            Sys.Stop(actor);

            await FluentActions.Awaiting(() => task).Should().ThrowAsync<WatchedActorTerminatedException>();
        }

        [Fact]
        public async Task SubFlow_RepeatPrevious_must_repeat_the_last_element_of_each_substream()
        {
            var source = (Source<int, NotUsed>)Source.From(new[] { 1, 2 })
                .Concat(Source.Never<int>())
                .GroupBy(2, i => i)
                .RepeatPrevious()
                .Take(3)
                .MergeSubstreams();

            // the outer stream never completes, so stop once both substreams have
            var result = await source.Take(6)
                .RunWith(Sink.Seq<int>(), Materializer)
                .WaitAsync(TimeSpan.FromSeconds(10));

            result.Should().BeEquivalentTo(new[] { 1, 1, 1, 2, 2, 2 });
        }

        [Fact]
        public async Task SubFlow_RepeatPrevious_must_call_the_callback_when_the_element_changes()
        {
            var changes = new ConcurrentQueue<(int Previous, int Next)>();

            await RunMerged(Source.From(new[] { 1, 2, 3 })
                .GroupBy(1, _ => 0)
                .RepeatPrevious((previous, next) => changes.Enqueue((previous, next))));

            changes.Should().Equal((1, 2), (2, 3));
        }
    }
}
