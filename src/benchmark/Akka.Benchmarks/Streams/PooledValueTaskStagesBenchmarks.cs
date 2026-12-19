//-----------------------------------------------------------------------
// <copyright file="PooledValueTaskStagesBenchmarks.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Benchmarks.Configurations;
using Akka.Streams;
using Akka.Streams.Dsl;
using Akka.Util;
using BenchmarkDotNet.Attributes;

namespace Akka.Benchmarks.Streams;

/// <summary>
/// Runs the <see cref="ValueTask"/> stages with functions that use <see cref="PoolingAsyncValueTaskMethodBuilder{TResult}"/>,
/// so that the functions themselves allocate next to nothing and what is left is the cost of the stages.
/// Results are per element. The same work without pooling is in <see cref="AsyncStagesBenchmarks"/>.
/// </summary>
[Config(typeof(MicroBenchmarkConfig))]
public class PooledValueTaskStagesBenchmarks
{
    private const int Parallelism = 4;

    private ActorSystem _system;
    private ActorMaterializer _materializer;

    private IRunnableGraph<Task<Done>> _select;
    private IRunnableGraph<Task<Done>> _unfold;
    private IRunnableGraph<Task<Done>> _unfoldResource;

    /// <summary>
    /// How the functions passed to the stages complete.
    /// </summary>
    [Params(AsyncWorkKind.Delay0, AsyncWorkKind.YieldOneInTen, AsyncWorkKind.YieldAlways)]
    public AsyncWorkKind Work { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        AsyncWork.Kind = Work;
        _system = ActorSystem.Create("system");
        _materializer = _system.Materializer();

        _select = Source.From(Enumerable.Range(0, AsyncWork.Elements))
            .SelectValueTaskAsync(Parallelism, [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))] static async ValueTask<int> (int i) =>
            {
                if (AsyncWork.ShouldYield(i))
                    await Task.Yield();
                else
                    await Task.Delay(0);
                return i;
            })
            .ToMaterialized(Sink.Ignore<int>(), Keep.Right);

        _unfold = Source.UnfoldValueTaskAsync<int, int>(0, [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))] static async ValueTask<Option<(int, int)>> (int i) =>
            {
                if (AsyncWork.ShouldYield(i))
                    await Task.Yield();
                else
                    await Task.Delay(0);
                return i < AsyncWork.Elements ? (i + 1, i) : Option<(int, int)>.None;
            })
            .ToMaterialized(Sink.Ignore<int>(), Keep.Right);

        _unfoldResource = Source.UnfoldResourceValueTaskAsync<int, AsyncWork.Counter>(
                static () => new ValueTask<AsyncWork.Counter>(new AsyncWork.Counter()),
                [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))] static async ValueTask<Option<int>> (AsyncWork.Counter counter) =>
                {
                    var i = counter.Next++;
                    if (AsyncWork.ShouldYield(i))
                        await Task.Yield();
                    else
                        await Task.Delay(0);
                    return i < AsyncWork.Elements ? i : Option<int>.None;
                },
                static _ => ValueTask.CompletedTask)
            .ToMaterialized(Sink.Ignore<int>(), Keep.Right);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _materializer.Dispose();
        _system.Dispose();
    }

    [Benchmark(OperationsPerInvoke = AsyncWork.Elements)]
    public Task PooledSelectValueTaskAsync() => _select.Run(_materializer);

    [Benchmark(OperationsPerInvoke = AsyncWork.Elements)]
    public Task PooledUnfoldValueTaskAsync() => _unfold.Run(_materializer);

    [Benchmark(OperationsPerInvoke = AsyncWork.Elements)]
    public Task PooledUnfoldResourceValueTaskAsync() => _unfoldResource.Run(_materializer);
}
