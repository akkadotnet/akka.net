//-----------------------------------------------------------------------
// <copyright file="FlowWatchTerminationSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Akka.Streams.Dsl;
using Akka.Streams.TestKit;
using Akka.TestKit;
using FluentAssertions;
using Xunit;

namespace Akka.Streams.Tests.Dsl
{
    public class FlowWatchTerminationSpec : AkkaSpec
    {
        private ActorMaterializer Materializer { get; }

        public FlowWatchTerminationSpec(ITestOutputHelper helper) : base(helper)
        {
            var settings = ActorMaterializerSettings.Create(Sys);
            Materializer = ActorMaterializer.Create(Sys, settings);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private async Task RunIssue8209ReproAsync(string boomMessage)
        {
            var killSwitch = KillSwitches.Shared("issue-8209");
            var watchTask = Source.Repeat(1)
                .Via(killSwitch.Flow<int>())
                .WatchTermination((_, done) => done)
                .ToMaterialized(Sink.ForEach<int>(_ => { }), Keep.Left)
                .Run(Materializer);

            killSwitch.Abort(new InvalidOperationException(boomMessage));

            var completedTask = await Task.WhenAny(watchTask, Task.Delay(TimeSpan.FromSeconds(3)));
            completedTask.Should().BeSameAs(watchTask, "the watched termination task should complete promptly after abort");

            watchTask.IsFaulted.Should().BeTrue();
            watchTask.Exception.Should().NotBeNull();
            watchTask.Exception!.InnerExceptions.Should().ContainSingle()
                .Which.Should().BeOfType<InvalidOperationException>()
                .Which.Message.Should().Be(boomMessage);
        }

        [Fact]
        public async Task A_WatchTermination_must_complete_the_future_when_stream_is_completed()
        {
            await this.AssertAllStagesStoppedAsync(async() => {
                var t =                                                                             
                Source.From(Enumerable.Range(1, 4))                                                                                 
                .WatchTermination(Keep.Right)                                                                                 
                .ToMaterialized(this.SinkProbe<int>(), Keep.Both)                                                                                 
                .Run(Materializer);
                var future = t.Item1;
                var p = t.Item2;

                p.Request(4).ExpectNext(1, 2, 3, 4);
                future.Wait(TimeSpan.FromSeconds(3)).Should().BeTrue();
                await p.ExpectCompleteAsync();
            }, Materializer);
        }

        [Fact]
        public async Task A_WatchTermination_must_complete_the_future_when_stream_is_cancelled_from_downstream()
        {
            await this.AssertAllStagesStoppedAsync(() => {
                var t =                                                                            
                Source.From(Enumerable.Range(1, 4))                                                                                 
                .WatchTermination(Keep.Right)                                                                                 
                .ToMaterialized(this.SinkProbe<int>(), Keep.Both)                                                                                 
                .Run(Materializer);
                var future = t.Item1;
                var p = t.Item2;

                p.Request(3).ExpectNext(1, 2, 3);
                p.Cancel();
                future.Wait(TimeSpan.FromSeconds(3)).Should().BeTrue();
                return Task.CompletedTask;
            }, Materializer);
        }

        [Fact]
        public async Task A_WatchTermination_must_fail_the_future_when_stream_is_failed()
        {
            await this.AssertAllStagesStoppedAsync(() => {
                var ex = new Exception("Stream failed.");
                var t = this.SourceProbe<int>().WatchTermination(Keep.Both).To(Sink.Ignore<int>()).Run(Materializer);
                var p = t.Item1;
                var future = t.Item2;
                p.SendNext(1);
                p.SendError(ex);
                future.Invoking(f => f.Wait()).Should().Throw<Exception>().WithMessage("Stream failed.");
                return Task.CompletedTask;
            }, Materializer);
        }

        [Fact]
        public async Task A_WatchTermination_must_complete_the_future_for_an_empty_stream()
        {
            await this.AssertAllStagesStoppedAsync(() => {
                var t =                                                                             
                Source.Empty<int>()                                                                                 
                .WatchTermination(Keep.Right)                                                                                 
                .ToMaterialized(this.SinkProbe<int>(), Keep.Both)                                                                                 
                .Run(Materializer);
                var future = t.Item1;
                var p = t.Item2;
                p.Request(1);
                future.Wait(TimeSpan.FromSeconds(3)).Should().BeTrue();
                return Task.CompletedTask;
            }, Materializer);
        }

        [Fact(Skip = "We need a way to combine multiple sources with different materializer types")]
        public async Task A_WatchTermination_must_complete_the_future_for_graph()
        {
            await this.AssertAllStagesStoppedAsync(() => {
                //var first = this.SourceProbe<int>().WatchTermination(Keep.Both);
                //var second = Source.From(Enumerable.Range(2, 4)).MapMaterializedValue(new Func<NotUsed, (TestPublisher.Probe<int>, Task)>(_ => null));

                //var t = Source.FromGraph(
                //    GraphDsl.Create<SourceShape<int>, (TestPublisher.Probe<int>, Task)>(b =>
                //    {
                //        var c = b.Add(new Merge<int, int>(2));
                //        b.From(first).To(c.In(0));
                //        b.From(second).To(c.In(1));

                //        return new SourceShape<int>(c.Out);
                //    }))
                //    .ToMaterialized(this.SinkProbe<int>(), Keep.Both)
                //    .Run(Materializer);

                //var sourceProbe = t.Item1.Item1;
                //var future = t.Item1.Item2;
                //var sinkProbe = t.Item2;

                //sinkProbe.Request(5);
                //sourceProbe.SendNext(1);
                //sinkProbe.ExpectNext(1);
                //ExpectNoMsg(TimeSpan.FromMilliseconds(300));

                //sourceProbe.SendComplete();
                //sinkProbe.ExpectNextN(new[] {2, 3, 4, 5}).ExpectComplete();
                return Task.CompletedTask;
            }, Materializer);
        }

        [Fact]
        public void A_WatchTermination_must_fail_task_when_abruptly_terminated()
        {
            var materializer = ActorMaterializer.Create(Sys);

            var t = this.SourceProbe<int>().WatchTermination(Keep.Both).To(Sink.Ignore<int>()).Run(materializer);
            var task = t.Item2;

            materializer.Shutdown();

            Action a = () => task.Wait(TimeSpan.FromSeconds(3));
            a.Should().Throw<AbruptTerminationException>();
        }

        [Fact]
        public async Task A_WatchTermination_with_discarded_Sink_ForEach_must_not_trigger_UnobservedTaskException()
        {
            await this.AssertAllStagesStoppedAsync(async () =>
            {
                const string boomMessage = "issue-8209-boom";
                var unobserved = new TaskCompletionSource<AggregateException>(TaskCreationOptions.RunContinuationsAsynchronously);

                EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, args) =>
                {
                    try
                    {
                        if (args.Exception.Flatten().InnerExceptions
                            .OfType<InvalidOperationException>()
                            .Any(ex => ex.Message == boomMessage))
                        {
                            unobserved.TrySetResult(args.Exception);
                        }
                    }
                    finally
                    {
                        args.SetObserved();
                    }
                };

                TaskScheduler.UnobservedTaskException += handler;
                try
                {
                    await RunIssue8209ReproAsync(boomMessage);

                    for (var i = 0; i < 20 && !unobserved.Task.IsCompleted; i++)
                    {
                        GC.Collect();
                        GC.WaitForPendingFinalizers();
                        GC.Collect();
                        await Task.Delay(100);
                    }

                    unobserved.Task.IsCompleted.Should().BeFalse(
                        "observing WatchTermination should not leave Sink.ForEach's discarded completion task unobserved");
                }
                finally
                {
                    TaskScheduler.UnobservedTaskException -= handler;
                }
            }, Materializer);
        }
    }
}
