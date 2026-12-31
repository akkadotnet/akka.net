//-----------------------------------------------------------------------
// <copyright file="SinkAbruptTerminationSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using System.Threading.Tasks;
using Akka.Streams.Dsl;
using Akka.TestKit;
using FluentAssertions;
using Xunit;

namespace Akka.Streams.Tests.Dsl
{
    /// <summary>
    /// A stream that waits on something outside of it, here a task that never completes, gives its sink neither
    /// completion nor failure when the materializer is shut down. The sink's task has to end anyway.
    /// </summary>
    public class SinkAbruptTerminationSpec : AkkaSpec
    {
        public SinkAbruptTerminationSpec(ITestOutputHelper output) : base(output)
        {
        }

        public static TheoryData<string> SinkNames => new()
        {
            nameof(Sink.Ignore),
            nameof(Sink.ForEach),
            nameof(Sink.First),
            nameof(Sink.FirstOrDefault),
            nameof(Sink.Last),
            nameof(Sink.LastOrDefault)
        };

        private static Sink<int, Task> CreateSink(string name) => name switch
        {
            nameof(Sink.Ignore) => Sink.Ignore<int>().MapMaterializedValue(t => (Task)t),
            nameof(Sink.ForEach) => Sink.ForEach<int>(_ => { }).MapMaterializedValue(t => (Task)t),
            nameof(Sink.First) => Sink.First<int>().MapMaterializedValue(t => (Task)t),
            nameof(Sink.FirstOrDefault) => Sink.FirstOrDefault<int>().MapMaterializedValue(t => (Task)t),
            nameof(Sink.Last) => Sink.Last<int>().MapMaterializedValue(t => (Task)t),
            nameof(Sink.LastOrDefault) => Sink.LastOrDefault<int>().MapMaterializedValue(t => (Task)t),
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, null)
        };

        /// <summary>
        /// Shuts the materializer down while the stream's only element is still being processed.
        /// </summary>
        private async Task<TMat> RunAndShutdownAsync<TMat>(Func<Source<int, NotUsed>, IRunnableGraph<TMat>> createGraph)
        {
            // Without settings this would be the system's shared materializer
            var materializer = ActorMaterializer.Create(Sys, ActorMaterializerSettings.Create(Sys));
            var channel = Channel.CreateUnbounded<int>();
            var started = new TaskCompletionSource<Done>(TaskCreationOptions.RunContinuationsAsynchronously);
            var never = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

            var source = Source.ChannelReader(channel.Reader)
                .SelectAsync(1, _ =>
                {
                    started.TrySetResult(Done.Instance);
                    return never.Task;
                })
                .MapMaterializedValue(_ => NotUsed.Instance);

            var materialized = createGraph(source).Run(materializer);

            channel.Writer.TryWrite(1).Should().BeTrue();
            await started.Task.WaitAsync(RemainingOrDefault, TestContext.Current.CancellationToken);
            materializer.Shutdown();

            return materialized;
        }

        [Theory(DisplayName = "Should_fail_the_materialized_task_When_the_materializer_is_shut_down")]
        [MemberData(nameof(SinkNames))]
        public async Task Should_fail_the_materialized_task_When_the_materializer_is_shut_down(string sinkName)
        {
            var completion = await RunAndShutdownAsync(source => source.ToMaterialized(CreateSink(sinkName), Keep.Right));

            Func<Task> awaitCompletion = () => completion.WaitAsync(RemainingOrDefault, TestContext.Current.CancellationToken);
            await awaitCompletion.Should().ThrowAsync<AbruptStageTerminationException>();
        }

        [Theory(DisplayName = "Should_not_raise_UnobservedTaskException_When_the_materialized_task_is_discarded")]
        [MemberData(nameof(SinkNames))]
        public async Task Should_not_raise_UnobservedTaskException_When_the_materialized_task_is_discarded(string sinkName)
        {
            await UnobservedTaskExceptionAssertions.ShouldNotRaiseAsync(
                () => RunWithDiscardedTaskAsync(sinkName),
                ex => ex.InnerExceptions.OfType<AbruptStageTerminationException>().Any(),
                $"a discarded Sink.{sinkName} task must not surface the shutdown as an unobserved exception");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private async Task RunWithDiscardedTaskAsync(string sinkName)
        {
            // Keeps the termination watcher's task, to know when the stream has stopped, and drops the sink's
            var terminated = await RunAndShutdownAsync(source => source
                .WatchTermination(Keep.Right)
                .ToMaterialized(CreateSink(sinkName), Keep.Left));

            Func<Task> awaitTermination = () => terminated.WaitAsync(RemainingOrDefault, TestContext.Current.CancellationToken);
            await awaitTermination.Should().ThrowAsync<AbruptStageTerminationException>();
        }
    }
}
