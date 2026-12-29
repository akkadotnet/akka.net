//-----------------------------------------------------------------------
// <copyright file="SubFlowMergeSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Akka.Streams.Dsl;
using Akka.TestKit;
using FluentAssertions;
using Xunit;

namespace Akka.Streams.Tests.Dsl
{
    public class SubFlowMergeSpec : AkkaSpec
    {
        private ActorMaterializer Materializer { get; }

        public SubFlowMergeSpec(ITestOutputHelper helper) : base(helper)
        {
            Materializer = ActorMaterializer.Create(Sys);
        }

        private Task<IImmutableList<T>> Run<T, TMat>(Source<T, TMat> source) =>
            source.RunWith(Sink.Seq<T>(), Materializer).WaitAsync(TimeSpan.FromSeconds(10));

        [Fact]
        public async Task MergeToSource_must_merge_the_substreams_of_a_Source()
        {
            var result = await Run(Source.From(Enumerable.Range(1, 6))
                .GroupBy(2, i => i % 2)
                .Sum((l, r) => l + r)
                .MergeToSource()
                .Select(i => $"sum {i}"));

            result.Should().BeEquivalentTo("sum 9", "sum 12");
        }

        [Fact]
        public async Task MergeToFlow_must_merge_the_substreams_of_a_Flow()
        {
            Flow<string, int, NotUsed> flow = Flow.Create<string>()
                .GroupBy(2, s => s.Length)
                .Aggregate(0, (count, _) => count + 1)
                .MergeToFlow()
                .Select(count => count * 10);

            var result = await Run(Source.From(new[] { "a", "bb", "c", "d" }).Via(flow));

            result.Should().BeEquivalentTo(new[] { 30, 10 });
        }

        [Fact]
        public async Task MergeToSource_must_keep_the_materialized_value_of_the_Source()
        {
            var (value, result) = Source.Single(1)
                .MapMaterializedValue(_ => "mat")
                .GroupBy(1, i => i)
                .MergeToSource()
                .ToMaterialized(Sink.First<int>(), Keep.Both)
                .Run(Materializer);

            value.Should().Be("mat");
            (await result.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(1);
        }

        [Fact]
        public async Task MergeToSource_must_run_substreams_one_after_another_with_a_parallelism_of_1()
        {
            var result = await Run(Source.From(Enumerable.Range(1, 9))
                .SplitAfter(i => i % 3 == 0)
                .SelectAsync(1, async i =>
                {
                    // later substreams are faster, so they would overtake if they ran concurrently
                    await Task.Delay(TimeSpan.FromMilliseconds(30 - 3 * i));
                    return i;
                })
                .MergeToSource(1));

            result.Should().Equal(Enumerable.Range(1, 9));
        }

        [Fact]
        public async Task MergeToFlow_must_run_substreams_one_after_another_with_a_parallelism_of_1()
        {
            var flow = Flow.Create<int>()
                .SplitWhen(i => i % 3 == 0)
                .MergeToFlow(1);

            (await Run(Source.From(Enumerable.Range(1, 9)).Via(flow))).Should().Equal(Enumerable.Range(1, 9));
        }

        [Fact]
        public async Task ViaSubFlow_must_allow_adding_operators_afterwards()
        {
            var result = await Run(Source.From(Enumerable.Range(1, 6))
                .GroupBy(2, i => i % 2)
                .ViaSubFlow(Flow.Create<int>().Grouped(2).Select(g => g.Sum()))
                .Select(i => i * 10)
                .MergeToSource());

            // groups are {1,3} {5} and {2,4} {6}
            result.Should().BeEquivalentTo(new[] { 40, 50, 60, 60 });
        }

        [Fact]
        public async Task ViaSubFlow_and_MergeToFlow_must_support_nested_grouping()
        {
            // <NestedGroupBy>
            // groups the elements of a substream by their remainder when divided by 3
            var inner = Flow.Create<int>()
                .GroupBy(3, i => i % 3)
                .Sum((l, r) => l + r)
                .MergeToFlow();

            var source = Source.From(Enumerable.Range(1, 12))
                .GroupBy(2, i => i % 2)
                .ViaSubFlow(inner)
                .MergeToSource();
            // </NestedGroupBy>

            // {1,7} {3,9} {5,11} and {2,8} {4,10} {6,12}
            (await Run(source)).Should().BeEquivalentTo(new[] { 8, 12, 16, 10, 14, 18 });
        }

        [Fact]
        public async Task MergeToSource_must_fail_when_a_substream_fails()
        {
            var task = Run(Source.From(Enumerable.Range(1, 4))
                .GroupBy(4, i => i)
                .Select(i => i == 3 ? throw new InvalidOperationException("boom") : i)
                .MergeToSource());

            await FluentActions.Awaiting(() => task).Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");
        }
    }
}
