//-----------------------------------------------------------------------
// <copyright file="FlowKillSwitchSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------


using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Streams.Dsl;
using Akka.Streams.TestKit;
using Akka.Streams.Util;
using Akka.TestKit;
using Akka.Util;
using FluentAssertions;
using Xunit;

namespace Akka.Streams.Tests.Dsl
{
    public class FlowKillSwitchSpec : AkkaSpec
    {
        private ActorMaterializer Materializer { get; }

        public FlowKillSwitchSpec(ITestOutputHelper helper) : base(helper)
        {
            Materializer = ActorMaterializer.Create(Sys);
        }

        #region unique kill switch

        [Fact]
        public async Task A_UniqueKillSwitch_must_stop_a_stream_if_requested()
        {
            var t = this.SourceProbe<int>()
                .ViaMaterialized(KillSwitches.Single<int>(), Keep.Both)
                .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                .Run(Materializer);
            var upstream = t.Item1.Item1;
            var killSwitch = t.Item1.Item2;
            var downstream = t.Item2;

            await downstream.RequestAsync(1);
            await upstream.SendNextAsync(1);
            await downstream.ExpectNextAsync(1);

            killSwitch.Shutdown();

            await upstream.ExpectCancellationAsync();
            await downstream.ExpectCompleteAsync();
        }

        [Fact]
        public async Task A_UniqueKillSwitch_must_fail_a_stream_if_requested()
        {
            var t = this.SourceProbe<int>()
                .ViaMaterialized(KillSwitches.Single<int>(), Keep.Both)
                .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                .Run(Materializer);
            var upstream = t.Item1.Item1;
            var killSwitch = t.Item1.Item2;
            var downstream = t.Item2;

            await downstream.RequestAsync(1);
            await upstream.SendNextAsync(1);
            await downstream.ExpectNextAsync(1);

            var testException = new TestException("Abort");
            killSwitch.Abort(testException);

            await upstream.ExpectCancellationAsync();
            downstream.ExpectError().Should().BeSameAs(testException);
        }

        [Fact]
        public async Task A_UniqueKillSwitch_must_work_if_used_multiple_times_in_a_flow()
        {
            var t = this.SourceProbe<int>()
                .ViaMaterialized(KillSwitches.Single<int>(), Keep.Both)
                .Recover(ex => ex is TestException ? -1 : Option<int>.None)
                .ViaMaterialized(KillSwitches.Single<int>(), Keep.Both)
                .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                .Run(Materializer);
            var upstream = t.Item1.Item1.Item1;
            var killSwitch1 = t.Item1.Item1.Item2;
            var killSwitch2 = t.Item1.Item2;
            var downstream = t.Item2;

            await downstream.RequestAsync(1);
            await upstream.SendNextAsync(1);
            await downstream.ExpectNextAsync(1);

            var testException = new TestException("Abort");
            killSwitch1.Abort(testException);
            await upstream.ExpectCancellationAsync();
            await downstream.RequestNextAsync(-1);

            killSwitch2.Shutdown();
            await downstream.ExpectCompleteAsync();
        }

        [Fact]
        public async Task A_UniqueKillSwitch_must_ignore_completion_after_already_completed()
        {
            var t = this.SourceProbe<int>()
                .ViaMaterialized(KillSwitches.Single<int>(), Keep.Both)
                .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                .Run(Materializer);
            var upstream = t.Item1.Item1;
            var killSwitch = t.Item1.Item2;
            var downstream = t.Item2;

            await upstream.EnsureSubscriptionAsync();
            await downstream.EnsureSubscriptionAsync();

            killSwitch.Shutdown();
            await upstream.ExpectCancellationAsync();
            await downstream.ExpectCompleteAsync();

            killSwitch.Abort(new TestException("Won't happen"));
            await upstream.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));
            await downstream.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));
        }

        #endregion

        #region shared kill switch

        [Fact]
        public async Task A_SharedKillSwitch_must_not_keep_completed_streams_in_memory()
        {
            var killSwitch = KillSwitches.Shared("switch");

            async Task<WeakReference> RunStreamAsync()
            {
                var payload = new object();
                await Source.Single(1).Select(_ => payload).Via(killSwitch.Flow<object>()).RunWith(Sink.Ignore<object>(), Materializer);
                return new WeakReference(payload);
            }

            var payloads = new WeakReference[10];
            for (var i = 0; i < payloads.Length; i++)
                payloads[i] = await RunStreamAsync();

            await AwaitAssertAsync(() =>
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                payloads.Count(p => p.IsAlive).Should().Be(0);
            });
            GC.KeepAlive(killSwitch);
        }

        [Fact]
        public async Task A_SharedKillSwitch_must_stop_a_stream_if_requested()
        {
            await this.AssertAllStagesStoppedAsync(async() => {
                var killSwitch = KillSwitches.Shared("switch");

                var t = this.SourceProbe<int>()
                    .Via(killSwitch.Flow<int>())
                    .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                    .Run(Materializer);
                var upstream = t.Item1;
                var downstream = t.Item2;

                await downstream.RequestAsync(1);
                await upstream.SendNextAsync(1);
                await downstream.ExpectNextAsync(1);

                killSwitch.Shutdown();
                await upstream.ExpectCancellationAsync();
                await downstream.ExpectCompleteAsync();
            }, Materializer);
        }

        [Fact]
        public async Task A_SharedKillSwitch_must_fail_a_stream_if_requested()
        {
            await this.AssertAllStagesStoppedAsync(async() => {
                var killSwitch = KillSwitches.Shared("switch");

                var t = this.SourceProbe<int>()
                    .Via(killSwitch.Flow<int>())
                    .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                    .Run(Materializer);
                var upstream = t.Item1;
                var downstream = t.Item2;

                await downstream.RequestAsync(1);
                await upstream.SendNextAsync(1);
                await downstream.ExpectNextAsync(1);

                var testException = new TestException("Abort");
                killSwitch.Abort(testException);
                await upstream.ExpectCancellationAsync();
                downstream.ExpectError().Should().BeSameAs(testException);
            }, Materializer);
        }

        [Fact]
        public async Task A_SharedKillSwitch_must_pass_through_all_elements_unmodified()
        {
            await this.AssertAllStagesStoppedAsync(() => {
                var killSwitch = KillSwitches.Shared("switch");
                var task = Source.From(Enumerable.Range(1, 100))
                    .Via(killSwitch.Flow<int>())
                    .RunWith(Sink.Seq<int>(), Materializer);
                task.Wait(TimeSpan.FromSeconds(3)).Should().BeTrue();
                task.Result.Should().BeEquivalentTo(Enumerable.Range(1, 100));
                return Task.CompletedTask;
            }, Materializer);
        }

        [Fact]
        public async Task A_SharedKillSwitch_must_provide_a_flow_that_if_materialized_multiple_times_with_multiple_types_stops_all_streams_if_requested()
        {
            await this.AssertAllStagesStoppedAsync(async() => {
                var killSwitch = KillSwitches.Shared("switch");

                var t1 = this.SourceProbe<int>()
                    .Via(killSwitch.Flow<int>())
                    .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                    .Run(Materializer);
                var t2 = this.SourceProbe<string>()
                    .Via(killSwitch.Flow<string>())
                    .ToMaterialized(this.SinkProbe<string>(), Keep.Both)
                    .Run(Materializer);

                var upstream1 = t1.Item1;
                var downstream1 = t1.Item2;
                var upstream2 = t2.Item1;
                var downstream2 = t2.Item2;

                await downstream1.RequestAsync(1);
                await upstream1.SendNextAsync(1);
                await downstream1.ExpectNextAsync(1);

                await downstream2.RequestAsync(2);
                await upstream2.SendNext("A").SendNextAsync("B");
                downstream2.ExpectNext("A", "B");

                killSwitch.Shutdown();

                await upstream1.ExpectCancellationAsync();
                await upstream2.ExpectCancellationAsync();
                await downstream1.ExpectCompleteAsync();
                await downstream2.ExpectCompleteAsync();
            }, Materializer);
        }

        [Fact]
        public async Task A_SharedKillSwitch_must_provide_a_flow_that_if_materialized_multiple_times_with_multiple_types_fails_all_streams_if_requested()
        {
            await this.AssertAllStagesStoppedAsync(async() => {
                var killSwitch = KillSwitches.Shared("switch");

                var t1 = this.SourceProbe<int>()
                    .Via(killSwitch.Flow<int>())
                    .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                    .Run(Materializer);
                var t2 = this.SourceProbe<string>()
                    .Via(killSwitch.Flow<string>())
                    .ToMaterialized(this.SinkProbe<string>(), Keep.Both)
                    .Run(Materializer);

                var upstream1 = t1.Item1;
                var downstream1 = t1.Item2;
                var upstream2 = t2.Item1;
                var downstream2 = t2.Item2;

                await downstream1.RequestAsync(1);
                await upstream1.SendNextAsync(1);
                await downstream1.ExpectNextAsync(1);

                await downstream2.RequestAsync(2);
                await upstream2.SendNext("A").SendNextAsync("B");
                downstream2.ExpectNext("A", "B");

                var testException = new TestException("Abort");
                killSwitch.Abort(testException);
                await upstream1.ExpectCancellationAsync();
                await upstream2.ExpectCancellationAsync();

                downstream1.ExpectError().Should().BeSameAs(testException);
                downstream2.ExpectError().Should().BeSameAs(testException);
            }, Materializer);
        }

        [Fact]
        public async Task A_SharedKillSwitch_must_ignore_subsequent_aborts_and_shutdowns_after_shutdown()
        {
            await this.AssertAllStagesStoppedAsync(async() => {
                var killSwitch = KillSwitches.Shared("switch");

                var t = this.SourceProbe<int>()
                    .Via(killSwitch.Flow<int>())
                    .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                    .Run(Materializer);
                var upstream = t.Item1;
                var downstream = t.Item2;

                await downstream.RequestAsync(1);
                await upstream.SendNextAsync(1);
                await downstream.ExpectNextAsync(1);

                killSwitch.Shutdown();
                await upstream.ExpectCancellationAsync();
                await downstream.ExpectCompleteAsync();

                killSwitch.Shutdown();
                await upstream.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));
                await downstream.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));

                killSwitch.Abort(new TestException("Abort"));
                await upstream.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));
                await downstream.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));
            }, Materializer);
        }

        [Fact]
        public async Task A_SharedKillSwitch_must_ignore_subsequent_aborts_and_shutdowns_after_abort()
        {
            await this.AssertAllStagesStoppedAsync(async() => {
                var killSwitch = KillSwitches.Shared("switch");

                var t = this.SourceProbe<int>()
                    .Via(killSwitch.Flow<int>())
                    .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                    .Run(Materializer);
                var upstream = t.Item1;
                var downstream = t.Item2;

                await downstream.RequestAsync(1);
                await upstream.SendNextAsync(1);
                await downstream.ExpectNextAsync(1);

                var testException = new TestException("Abort");
                killSwitch.Abort(testException);
                await upstream.ExpectCancellationAsync();
                downstream.ExpectError().Should().BeSameAs(testException);

                killSwitch.Shutdown();
                await upstream.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));
                await downstream.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));

                killSwitch.Abort(new TestException("Abort_Late"));
                await upstream.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));
                await downstream.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));
            }, Materializer);
        }

        [Fact]
        public async Task A_SharedKillSwitch_must_complete_immediately_flows_materialized_after_switch_shutdown()
        {
            await this.AssertAllStagesStoppedAsync(async() => {
                var killSwitch = KillSwitches.Shared("switch");
                killSwitch.Shutdown();

                var t = this.SourceProbe<int>()
                    .Via(killSwitch.Flow<int>())
                    .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                    .Run(Materializer);
                var upstream = t.Item1;
                var downstream = t.Item2;

                await upstream.ExpectCancellationAsync();
                await downstream.ExpectSubscriptionAndCompleteAsync();
            }, Materializer);
        }

        [Fact]
        public async Task A_SharedKillSwitch_must_fail_immediately_flows_materialized_after_switch_failure()
        {
            await this.AssertAllStagesStoppedAsync(async() => {
                var killSwitch = KillSwitches.Shared("switch");
                var testException = new TestException("Abort");
                killSwitch.Abort(testException);

                var t = this.SourceProbe<int>()
                    .Via(killSwitch.Flow<int>())
                    .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                    .Run(Materializer);
                var upstream = t.Item1;
                var downstream = t.Item2;

                await upstream.ExpectCancellationAsync();
                downstream.ExpectSubscriptionAndError().Should().BeSameAs(testException);
            }, Materializer);
        }

        [Fact]
        public async Task A_SharedKillSwitch_should_not_cause_problems_if_switch_is_shutdown_after_flow_completed_normally()
        {
            await this.AssertAllStagesStoppedAsync(() => {
                var killSwitch = KillSwitches.Shared("switch");
                var task = Source.From(Enumerable.Range(1, 10))
                    .Via(killSwitch.Flow<int>())
                    .RunWith(Sink.Seq<int>(), Materializer);
                task.Wait(TimeSpan.FromSeconds(3)).Should().BeTrue();
                task.Result.Should().BeEquivalentTo(Enumerable.Range(1, 10));
                killSwitch.Shutdown();
                return Task.CompletedTask;
            }, Materializer);
        }

        [Fact]
        public async Task A_SharedKillSwitch_must_provide_flows_that_materialize_to_its_owner_KillSwitch()
        {
            await this.AssertAllStagesStoppedAsync(() => {
                var killSwitch = KillSwitches.Shared("switch");
                var t = Source.Maybe<int>()
                    .ViaMaterialized(killSwitch.Flow<int>(), Keep.Right)
                    .ToMaterialized(Sink.Ignore<int>(), Keep.Both)
                    .Run(Materializer);

                var killSwitch2 = t.Item1;
                var completion = t.Item2;
                killSwitch2.Should().Be(killSwitch);
                killSwitch2.Shutdown();
                completion.Wait(TimeSpan.FromSeconds(3)).Should().BeTrue();
                completion.IsFaulted.Should().BeFalse();
                return Task.CompletedTask;
            }, Materializer);
        }

        [Fact]
        public async Task A_SharedKillSwitch_must_not_affect_streams_corresponding_to_another_KillSwitch()
        {
            await this.AssertAllStagesStoppedAsync(async() => {
                var killSwitch1 = KillSwitches.Shared("switch");
                var killSwitch2 = KillSwitches.Shared("switch");

                var t1 = this.SourceProbe<int>()
                    .Via(killSwitch1.Flow<int>())
                    .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                    .Run(Materializer);
                var t2 = this.SourceProbe<int>()
                    .Via(killSwitch2.Flow<int>())
                    .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                    .Run(Materializer);

                var upstream1 = t1.Item1;
                var downstream1 = t1.Item2;
                var upstream2 = t2.Item1;
                var downstream2 = t2.Item2;

                await downstream1.RequestAsync(1);
                await upstream1.SendNextAsync(1);
                await downstream1.ExpectNextAsync(1);

                await downstream2.RequestAsync(1);
                await upstream2.SendNextAsync(2);
                await downstream2.ExpectNextAsync(2);

                killSwitch1.Shutdown();
                await upstream1.ExpectCancellationAsync();
                await downstream1.ExpectCompleteAsync();
                await upstream2.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));
                await downstream2.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));

                var testException = new TestException("Abort");
                killSwitch2.Abort(testException);
                await upstream1.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));
                await downstream1.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));
                await upstream2.ExpectCancellationAsync();
                downstream2.ExpectError().Should().BeSameAs(testException);
            }, Materializer);
        }

        [Fact]
        public async Task A_SharedKillSwitch_must_allow_using_multiple_KillSwitch_in_one_graph()
        {
            await this.AssertAllStagesStoppedAsync(async() => {
                var killSwitch1 = KillSwitches.Shared("switch");
                var killSwitch2 = KillSwitches.Shared("switch");

                var downstream = RunnableGraph.FromGraph(GraphDsl.Create(this.SinkProbe<int>(), (b, sink) =>
                {
                    var merge = b.Add(new Merge<int>(2));
                    var source1 = b.Add(Source.Maybe<int>().Via(killSwitch1.Flow<int>()));
                    var source2 = b.Add(Source.Maybe<int>().Via(killSwitch2.Flow<int>()));

                    b.From(source1).Via(merge).To(sink);
                    b.From(source2).To(merge);

                    return ClosedShape.Instance;
                })).Run(Materializer);

                await downstream.EnsureSubscriptionAsync();
                await downstream.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));

                killSwitch1.Shutdown();
                await downstream.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));

                killSwitch2.Shutdown();
                await downstream.ExpectCompleteAsync();
            }, Materializer);
        }

        [Fact]
        public async Task A_SharedKillSwitch_must_use_its_name_on_the_flows_it_hands_out()
        {
            await this.AssertAllStagesStoppedAsync(() => {
                var killSwitch = KillSwitches.Shared("MySwitchName");
                killSwitch.ToString().Should().Be("KillSwitch(MySwitchName)");
                killSwitch.Flow<int>().ToString().Should().Be("Flow(KillSwitch(MySwitchName))");
                return Task.CompletedTask;
            }, Materializer);
        }
        
        #endregion

        #region abort reason

        // Abort(reason) must fail the stream with reason itself, not with an AggregateException
        // wrapping it: https://github.com/akkadotnet/akka.net/issues/9373

        [Fact]
        public async Task A_UniqueKillSwitch_aborted_after_materialization_must_fail_with_the_abort_reason()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var ((upstream, killSwitch), last) = this.SourceProbe<int>()
                    .ViaMaterialized(KillSwitches.Single<int>(), Keep.Both)
                    .ToMaterialized(Sink.Last<int>(), Keep.Both)
                    .Run(Materializer);

                await upstream.SendNextAsync(1);

                var testException = new TestException("Abort");
                killSwitch.Abort(testException);

                await upstream.ExpectCancellationAsync();
                await AssertFailedWithAsync(last, testException);
            }, Materializer);
        }

        [Fact]
        public async Task A_UniqueKillSwitch_aborted_with_an_AggregateException_must_fail_with_that_AggregateException()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var ((upstream, killSwitch), last) = this.SourceProbe<int>()
                    .ViaMaterialized(KillSwitches.Single<int>(), Keep.Both)
                    .ToMaterialized(Sink.Last<int>(), Keep.Both)
                    .Run(Materializer);

                await upstream.SendNextAsync(1);

                // the reason is passed on as it is, not replaced by the exception inside it
                var reason = new AggregateException(new TestException("Abort"));
                killSwitch.Abort(reason);

                await upstream.ExpectCancellationAsync();
                await AssertFailedWithAsync(last, reason);
            }, Materializer);
        }

        [Fact]
        public async Task A_UniqueKillSwitch_aborted_immediately_on_materialization_must_fail_with_the_abort_reason()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var testException = new TestException("Abort");

                // the stage may or may not have started when Abort is called, so this covers whichever path wins
                var seq = Source.Maybe<int>()
                    .ViaMaterialized(KillSwitches.Single<int>(), Keep.Right)
                    .MapMaterializedValue(killSwitch =>
                    {
                        killSwitch.Abort(testException);
                        return NotUsed.Instance;
                    })
                    .RunWith(Sink.Seq<int>(), Materializer);

                await AssertFailedWithAsync(seq, testException);

                var downstream = Source.Maybe<int>()
                    .ViaMaterialized(KillSwitches.Single<int>(), Keep.Right)
                    .MapMaterializedValue(killSwitch =>
                    {
                        killSwitch.Abort(testException);
                        return NotUsed.Instance;
                    })
                    .RunWith(this.SinkProbe<int>(), Materializer);

                (await downstream.ExpectSubscriptionAndErrorAsync()).Should().BeSameAs(testException);
            }, Materializer);
        }

        [Fact]
        public async Task A_UniqueKillSwitch_abort_must_pass_the_abort_reason_to_Recover()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var ((upstream, killSwitch), downstream) = this.SourceProbe<int>()
                    .ViaMaterialized(KillSwitches.Single<int>(), Keep.Both)
                    .Recover(ex =>
                    {
                        TestActor.Tell(ex, ActorRefs.NoSender);
                        return Option<int>.Create(-1);
                    })
                    .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                    .Run(Materializer);

                await downstream.RequestAsync(2);
                await upstream.SendNextAsync(1);
                await downstream.ExpectNextAsync(1);

                var testException = new TestException("Abort");
                killSwitch.Abort(testException);

                await upstream.ExpectCancellationAsync();
                (await ExpectMsgAsync<Exception>()).Should().BeSameAs(testException);
                await downstream.ExpectNextAsync(-1);
                await downstream.ExpectCompleteAsync();
            }, Materializer);
        }

        [Fact]
        public async Task A_SharedKillSwitch_aborted_before_materialization_must_fail_with_the_abort_reason()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var killSwitch = KillSwitches.Shared("switch");
                var testException = new TestException("Abort");
                killSwitch.Abort(testException);

                var last = Source.Maybe<int>()
                    .Via(killSwitch.Flow<int>())
                    .RunWith(Sink.Last<int>(), Materializer);
                await AssertFailedWithAsync(last, testException);

                var seq = Source.Maybe<string>()
                    .Via(killSwitch.Flow<string>())
                    .RunWith(Sink.Seq<string>(), Materializer);
                await AssertFailedWithAsync(seq, testException);
            }, Materializer);
        }

        [Fact]
        public async Task A_SharedKillSwitch_aborted_after_materialization_must_fail_with_the_abort_reason()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var killSwitch = KillSwitches.Shared("switch");

                var (upstream1, last) = this.SourceProbe<int>()
                    .Via(killSwitch.Flow<int>())
                    .ToMaterialized(Sink.Last<int>(), Keep.Both)
                    .Run(Materializer);
                var (upstream2, seq) = this.SourceProbe<string>()
                    .Via(killSwitch.Flow<string>())
                    .ToMaterialized(Sink.Seq<string>(), Keep.Both)
                    .Run(Materializer);

                await upstream1.SendNextAsync(1);
                await upstream2.SendNextAsync("A");

                var testException = new TestException("Abort");
                killSwitch.Abort(testException);

                await upstream1.ExpectCancellationAsync();
                await upstream2.ExpectCancellationAsync();
                await AssertFailedWithAsync(last, testException);
                await AssertFailedWithAsync(seq, testException);
            }, Materializer);
        }

        [Fact]
        public async Task A_SharedKillSwitch_abort_must_pass_the_abort_reason_to_Recover()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var killSwitch = KillSwitches.Shared("switch");
                var testException = new TestException("Abort");
                killSwitch.Abort(testException);

                var seq = Source.Maybe<int>()
                    .Via(killSwitch.Flow<int>())
                    .Recover(ex =>
                    {
                        TestActor.Tell(ex, ActorRefs.NoSender);
                        return Option<int>.Create(-1);
                    })
                    .RunWith(Sink.Seq<int>(), Materializer);

                (await ExpectMsgAsync<Exception>()).Should().BeSameAs(testException);
                (await AwaitResultAsync(seq)).Should().BeEquivalentTo(new[] { -1 });
            }, Materializer);
        }

        [Fact]
        public async Task A_KillSwitch_must_pass_upstream_failures_through_unchanged()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var sharedKillSwitch = KillSwitches.Shared("switch");

                var ((upstream1, _), last1) = this.SourceProbe<int>()
                    .ViaMaterialized(KillSwitches.Single<int>(), Keep.Both)
                    .ToMaterialized(Sink.Last<int>(), Keep.Both)
                    .Run(Materializer);
                var (upstream2, last2) = this.SourceProbe<int>()
                    .Via(sharedKillSwitch.Flow<int>())
                    .ToMaterialized(Sink.Last<int>(), Keep.Both)
                    .Run(Materializer);

                var failure = new TestException("upstream failure");
                await upstream1.SendNextAsync(1);
                await upstream2.SendNextAsync(1);
                upstream1.SendError(failure);
                upstream2.SendError(failure);

                await AssertFailedWithAsync(last1, failure);
                await AssertFailedWithAsync(last2, failure);
            }, Materializer);
        }

        [Fact]
        public async Task A_KillSwitch_shutdown_must_complete_materialized_tasks_successfully()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                var sharedKillSwitch = KillSwitches.Shared("switch");

                var ((upstream1, uniqueKillSwitch), seq1) = this.SourceProbe<int>()
                    .ViaMaterialized(KillSwitches.Single<int>(), Keep.Both)
                    .ToMaterialized(Sink.Seq<int>(), Keep.Both)
                    .Run(Materializer);
                var (upstream2, seq2) = this.SourceProbe<int>()
                    .Via(sharedKillSwitch.Flow<int>())
                    .ToMaterialized(Sink.Seq<int>(), Keep.Both)
                    .Run(Materializer);

                await upstream1.SendNextAsync(1);
                await upstream2.SendNextAsync(2);

                uniqueKillSwitch.Shutdown();
                sharedKillSwitch.Shutdown();

                await upstream1.ExpectCancellationAsync();
                await upstream2.ExpectCancellationAsync();
                (await AwaitResultAsync(seq1)).Should().BeEquivalentTo(new[] { 1 });
                (await AwaitResultAsync(seq2)).Should().BeEquivalentTo(new[] { 2 });

                // a switch that was shut down before materialization also completes the stream
                var seq3 = Source.Maybe<int>()
                    .Via(sharedKillSwitch.Flow<int>())
                    .RunWith(Sink.Seq<int>(), Materializer);
                (await AwaitResultAsync(seq3)).Should().BeEmpty();
            }, Materializer);
        }

        private async Task<T> AwaitResultAsync<T>(Task<T> task)
        {
            var completed = await Task.WhenAny(task, Task.Delay(RemainingOrDefault));
            completed.Should().BeSameAs(task, "the materialized task should complete");
            return await task;
        }

        private async Task AssertFailedWithAsync(Task task, Exception expected)
        {
            var completed = await Task.WhenAny(task, Task.Delay(RemainingOrDefault));
            completed.Should().BeSameAs(task, "the materialized task should fail");
            task.IsFaulted.Should().BeTrue();

            // the task holds the reason itself, not AggregateException(reason)
            task.Exception!.InnerExceptions.Should().ContainSingle().Which.Should().BeSameAs(expected);

            Exception thrown = null;
            try
            {
                await task;
            }
            catch (Exception ex)
            {
                thrown = ex;
            }

            thrown.Should().BeSameAs(expected, "awaiting the materialized task should throw the abort reason");
        }

        #endregion

        #region cancellable kill switch

        [Fact]
        public async Task A_CancellationToken_flow_must_stop_a_stream_if_requested()
        {
            await this.AssertAllStagesStoppedAsync(async() => {
                var cancel = new CancellationTokenSource();

                var t = this.SourceProbe<int>()
                    .Via(cancel.Token.AsFlow<int>(cancelGracefully: true))
                    .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                    .Run(Materializer);
                var upstream = t.Item1;
                var downstream = t.Item2;

                await downstream.RequestAsync(1);
                await upstream.SendNextAsync(1);
                await downstream.ExpectNextAsync(1);

                cancel.Cancel();
                await upstream.ExpectCancellationAsync();
                await downstream.ExpectCompleteAsync();
            }, Materializer);
        }

        [Fact]
        public async Task A_CancellationToken_flow_must_fail_a_stream_if_requested()
        {
            await this.AssertAllStagesStoppedAsync(async() => {
                var cancel = new CancellationTokenSource();

                var t = this.SourceProbe<int>()
                    .Via(cancel.Token.AsFlow<int>(cancelGracefully: false))
                    .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                    .Run(Materializer);
                var upstream = t.Item1;
                var downstream = t.Item2;

                await downstream.RequestAsync(1);
                await upstream.SendNextAsync(1);
                await downstream.ExpectNextAsync(1);

                cancel.Cancel();
                await upstream.ExpectCancellationAsync();
                downstream.ExpectError().Should().BeOfType<OperationCanceledException>();
            }, Materializer);
        }

        [Fact]
        public async Task A_CancellationToken_flow_must_pass_through_all_elements_unmodified()
        {
            await this.AssertAllStagesStoppedAsync(() => {
                var cancel = new CancellationTokenSource();
                var task = Source.From(Enumerable.Range(1, 100))
                    .Via(cancel.Token.AsFlow<int>())
                    .RunWith(Sink.Seq<int>(), Materializer);
                task.Wait(TimeSpan.FromSeconds(3)).Should().BeTrue();
                task.Result.Should().BeEquivalentTo(Enumerable.Range(1, 100));
                return Task.CompletedTask;
            }, Materializer);
        }

        [Fact]
        public async Task A_CancellationToken_flow_must_provide_a_flow_that_if_materialized_multiple_times_with_multiple_types_stops_all_streams_if_requested()
        {
            await this.AssertAllStagesStoppedAsync(async() => {
                var cancel = new CancellationTokenSource();

                var t1 = this.SourceProbe<int>()
                    .Via(cancel.Token.AsFlow<int>(cancelGracefully: true))
                    .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                    .Run(Materializer);
                var t2 = this.SourceProbe<string>()
                    .Via(cancel.Token.AsFlow<string>(cancelGracefully: true))
                    .ToMaterialized(this.SinkProbe<string>(), Keep.Both)
                    .Run(Materializer);

                var upstream1 = t1.Item1;
                var downstream1 = t1.Item2;
                var upstream2 = t2.Item1;
                var downstream2 = t2.Item2;

                await downstream1.RequestAsync(1);
                await upstream1.SendNextAsync(1);
                await downstream1.ExpectNextAsync(1);

                await downstream2.RequestAsync(2);
                await upstream2.SendNext("A").SendNextAsync("B");
                downstream2.ExpectNext("A", "B");

                cancel.Cancel();

                await upstream1.ExpectCancellationAsync();
                await upstream2.ExpectCancellationAsync();
                await downstream1.ExpectCompleteAsync();
                await downstream2.ExpectCompleteAsync();
            }, Materializer);
        }

        [Fact]
        public async Task A_CancellationToken_flow_must_provide_a_flow_that_if_materialized_multiple_times_with_multiple_types_fails_all_streams_if_requested()
        {
            await this.AssertAllStagesStoppedAsync(async() => {
                var cancel = new CancellationTokenSource();

                var t1 = this.SourceProbe<int>()
                    .Via(cancel.Token.AsFlow<int>(cancelGracefully: false))
                    .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                    .Run(Materializer);
                var t2 = this.SourceProbe<string>()
                    .Via(cancel.Token.AsFlow<string>(cancelGracefully: false))
                    .ToMaterialized(this.SinkProbe<string>(), Keep.Both)
                    .Run(Materializer);

                var upstream1 = t1.Item1;
                var downstream1 = t1.Item2;
                var upstream2 = t2.Item1;
                var downstream2 = t2.Item2;

                await downstream1.RequestAsync(1);
                await upstream1.SendNextAsync(1);
                await downstream1.ExpectNextAsync(1);

                await downstream2.RequestAsync(2);
                await upstream2.SendNext("A").SendNextAsync("B");
                downstream2.ExpectNext("A", "B");

                cancel.Cancel();
                await upstream1.ExpectCancellationAsync();
                await upstream2.ExpectCancellationAsync();

                downstream1.ExpectError().Should().BeOfType<OperationCanceledException>();
                downstream2.ExpectError().Should().BeOfType<OperationCanceledException>();
            }, Materializer);
        }

        [Fact]
        public async Task A_CancellationToken_flow_must_ignore_subsequent_aborts_and_shutdowns_after_shutdown()
        {
            await this.AssertAllStagesStoppedAsync(async() => {
                var cancel = new CancellationTokenSource();

                var t = this.SourceProbe<int>()
                    .Via(cancel.Token.AsFlow<int>(cancelGracefully: true))
                    .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                    .Run(Materializer);
                var upstream = t.Item1;
                var downstream = t.Item2;

                await downstream.RequestAsync(1);
                await upstream.SendNextAsync(1);
                await downstream.ExpectNextAsync(1);

                cancel.Cancel();
                await upstream.ExpectCancellationAsync();
                await downstream.ExpectCompleteAsync();

                cancel.Cancel();
                await upstream.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));
                await downstream.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));

                cancel.Cancel();
                await upstream.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));
                await downstream.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));
            }, Materializer);
        }

        [Fact]
        public async Task A_CancellationToken_flow_must_complete_immediately_flows_materialized_after_switch_shutdown()
        {
            await this.AssertAllStagesStoppedAsync(async() => {
                var cancel = new CancellationTokenSource();
                cancel.Cancel();

                var t = this.SourceProbe<int>()
                    .Via(cancel.Token.AsFlow<int>(cancelGracefully: true))
                    .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                    .Run(Materializer);
                var upstream = t.Item1;
                var downstream = t.Item2;

                await upstream.ExpectCancellationAsync();
                await downstream.ExpectSubscriptionAndCompleteAsync();
            }, Materializer);
        }

        [Fact]
        public async Task A_CancellationToken_flow_must_fail_immediately_flows_materialized_after_switch_failure()
        {
            await this.AssertAllStagesStoppedAsync(async() => {
                var cancel = new CancellationTokenSource();
                cancel.Cancel();

                var t = this.SourceProbe<int>()
                    .Via(cancel.Token.AsFlow<int>(cancelGracefully: false))
                    .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                    .Run(Materializer);
                var upstream = t.Item1;
                var downstream = t.Item2;

                await upstream.ExpectCancellationAsync();
                downstream.ExpectSubscriptionAndError().Should().BeOfType<OperationCanceledException>();
            }, Materializer);
        }

        [Fact]
        public async Task A_CancellationToken_flow_should_not_cause_problems_if_switch_is_shutdown_after_flow_completed_normally()
        {
            await this.AssertAllStagesStoppedAsync(() => {
                var cancel = new CancellationTokenSource();
                var task = Source.From(Enumerable.Range(1, 10))
                    .Via(cancel.Token.AsFlow<int>(cancelGracefully: true))
                    .RunWith(Sink.Seq<int>(), Materializer);
                task.Wait(TimeSpan.FromSeconds(3)).Should().BeTrue();
                task.Result.Should().BeEquivalentTo(Enumerable.Range(1, 10));
                cancel.Cancel();
                return Task.CompletedTask;
            }, Materializer);
        }

        #endregion
    }
}
