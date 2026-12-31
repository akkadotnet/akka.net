//-----------------------------------------------------------------------
// <copyright file="WithContextOperationsSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Akka.Event;
using Akka.Streams.Dsl;
using Akka.Streams.Supervision;
using Akka.TestKit;
using FluentAssertions;
using Xunit;

namespace Akka.Streams.Tests.Dsl
{
    /// <summary>
    /// Operators that must behave the same on <see cref="SourceWithContext{TOut,TCtx,TMat}"/> and
    /// <see cref="FlowWithContext{TIn,TCtxIn,TOut,TCtxOut,TMat}"/>. Every element n starts with the context "cn".
    /// </summary>
    public class WithContextOperationsSpec : AkkaSpec
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        private ActorMaterializer Materializer { get; }

        public WithContextOperationsSpec(ITestOutputHelper helper) : base("akka.loglevel = DEBUG", helper)
        {
            Materializer = ActorMaterializer.Create(Sys);
        }

        private static SourceWithContext<int, string, NotUsed> Numbers(int count) =>
            Source.From(Enumerable.Range(1, count)).AsSourceWithContext(i => $"c{i}");

        private static FlowWithContext<int, string, int, string, NotUsed> NumberFlow => FlowWithContext.Create<int, string>();

        private static (int, string)[] Pairs(params int[] numbers) => numbers.Select(i => (i, $"c{i}")).ToArray();

        private Task<IImmutableList<(T, TCtx)>> Run<T, TCtx>(SourceWithContext<T, TCtx, NotUsed> source) =>
            source.RunWith(Sink.Seq<(T, TCtx)>(), Materializer).WaitAsync(Timeout);

        private static int FailOn(int element, int n) => element == n ? throw new ArgumentException("boom") : element;

        [Fact]
        public async Task SelectError_must_transform_the_failure_and_leave_elements_unchanged()
        {
            Exception Selector(Exception e) => new InvalidOperationException("mapped", e);

            (await Run(Numbers(3).SelectError(Selector))).Should().Equal(Pairs(1, 2, 3));
            (await Run(Numbers(3).Via(NumberFlow.SelectError(Selector)))).Should().Equal(Pairs(1, 2, 3));

            var source = Numbers(3).Select(i => FailOn(i, 2)).SelectError(Selector);
            var flow = Numbers(3).Via(NumberFlow.Select(i => FailOn(i, 2)).SelectError(Selector));

            foreach (var failing in new[] { source, flow })
            {
                var received = new List<(int, string)>();
                var task = failing.RunWith(Sink.ForEach<(int, string)>(received.Add), Materializer);

                (await FluentActions.Awaiting(() => task.WaitAsync(Timeout)).Should().ThrowAsync<InvalidOperationException>())
                    .WithMessage("mapped").WithInnerException<ArgumentException>();
                received.Should().Equal(Pairs(1));
            }
        }

        [Fact]
        public async Task Throttle_must_limit_the_rate_and_keep_each_context()
        {
            var per = TimeSpan.FromMilliseconds(100);

            foreach (var source in new[]
                     {
                         Numbers(4).Throttle(1, per, 1, ThrottleMode.Shaping),
                         Numbers(4).Via(NumberFlow.Throttle(1, per, 1, ThrottleMode.Shaping))
                     })
            {
                var watch = Stopwatch.StartNew();
                (await Run(source)).Should().Equal(Pairs(1, 2, 3, 4));
                // 4 elements with a burst of 1 need 3 intervals; leave room for timer resolution
                watch.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(200));
            }
        }

        [Fact]
        public async Task Throttle_must_calculate_the_cost_from_the_element()
        {
            // only element 3 costs more than the burst allows
            int Cost(int element) => element == 3 ? 100 : 0;
            var per = TimeSpan.FromSeconds(1);

            foreach (var source in new[]
                     {
                         Numbers(4).Throttle(1, per, 1, Cost, ThrottleMode.Enforcing),
                         Numbers(4).Via(NumberFlow.Throttle(1, per, 1, Cost, ThrottleMode.Enforcing))
                     })
            {
                var received = new List<(int, string)>();
                var task = source.RunWith(Sink.ForEach<(int, string)>(received.Add), Materializer);

                await FluentActions.Awaiting(() => task.WaitAsync(Timeout)).Should().ThrowAsync<OverflowException>();
                received.Should().Equal(Pairs(1, 2));
            }
        }

        [Fact]
        public async Task Log_must_log_the_element_without_its_context()
        {
            var probe = SubscribeToLog();

            (await Run(Numbers(1).Log("source"))).Should().Equal(Pairs(1));
            await ExpectLog(probe, LogLevel.DebugLevel, "[source] Element: 1");

            (await Run(Numbers(1).Via(NumberFlow.Log("flow")))).Should().Equal(Pairs(1));
            await ExpectLog(probe, LogLevel.DebugLevel, "[flow] Element: 1");
        }

        [Fact]
        public async Task Log_must_use_the_given_extractor_and_level()
        {
            var probe = SubscribeToLog();

            await Run(Numbers(1).Log("source", i => $"extracted {i}", logLevel: LogLevel.InfoLevel));
            await ExpectLog(probe, LogLevel.InfoLevel, "[source] Element: extracted 1");

            await Run(Numbers(1).Via(NumberFlow.Log("flow", i => $"extracted {i}", logLevel: LogLevel.InfoLevel)));
            await ExpectLog(probe, LogLevel.InfoLevel, "[flow] Element: extracted 1");
        }

        [Fact]
        public async Task Log_must_drop_the_element_together_with_its_context_when_the_extractor_fails_and_is_resumed()
        {
            var resume = ActorAttributes.CreateSupervisionStrategy(Deciders.ResumingDecider);
            object Extract(int i) => FailOn(i, 2);

            var source = Numbers(4).Log("source", Extract).AsSource().WithAttributes(resume);
            var flow = Numbers(4).AsSource().Via(NumberFlow.Log("flow", Extract).AsFlow().WithAttributes(resume));

            foreach (var resumed in new[] { source, flow })
                (await resumed.RunWith(Sink.Seq<(int, string)>(), Materializer).WaitAsync(Timeout)).Should().Equal(Pairs(1, 3, 4));
        }

        [Fact]
        public async Task FlowWithContext_operators_must_be_usable_after_the_context_type_changed()
        {
            var flow = NumberFlow
                .Grouped(2)
                .SelectError(e => e)
                .Throttle(100, TimeSpan.FromSeconds(1), 100, ThrottleMode.Shaping)
                .Throttle(100, TimeSpan.FromSeconds(1), 100, group => group.Count, ThrottleMode.Shaping)
                .Log("grouped", group => group.Count);

            var result = await Run(Numbers(3).Via(flow));

            result.Select(x => (string.Join(",", x.Item1), string.Join(",", x.Item2)))
                .Should().Equal(("1,2", "c1,c2"), ("3", "c3"));
        }

        private TestProbe SubscribeToLog()
        {
            var probe = CreateTestProbe();
            Sys.EventStream.Subscribe(probe.Ref, typeof(LogEvent));
            return probe;
        }

        private static async Task ExpectLog(TestProbe probe, LogLevel level, string message)
        {
            var prefix = message.Substring(0, message.IndexOf("Element", StringComparison.Ordinal) + "Element".Length);
            var logged = (LogEvent)await probe.FishForMessageAsync(m => m is LogEvent e && e.Message.ToString()!.StartsWith(prefix));
            logged.Message.ToString().Should().Be(message);
            logged.LogLevel().Should().Be(level);
        }
    }
}
