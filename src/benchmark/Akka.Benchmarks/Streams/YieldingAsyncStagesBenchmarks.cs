//-----------------------------------------------------------------------
// <copyright file="YieldingAsyncStagesBenchmarks.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Benchmarks.Configurations;
using Akka.Streams;
using Akka.Streams.Dsl;
using Akka.Util;
using BenchmarkDotNet.Attributes;

namespace Akka.Benchmarks.Streams;

/// <summary>
/// Compares the <see cref="Task"/> and <see cref="ValueTask"/> stages when the user function always yields,
/// so that no element can take the synchronous fast path. Results are per element.
/// </summary>
[Config(typeof(MicroBenchmarkConfig))]
public class YieldingAsyncStagesBenchmarks
{
    // large enough to make the cost of materializing the stream negligible
    private const int Elements = 10_000;
    private const int Parallelism = 4;

    private ActorSystem _system;
    private ActorMaterializer _materializer;

    private IRunnableGraph<Task<Done>> _selectAsync;
    private IRunnableGraph<Task<Done>> _selectValueTaskAsync;
    private IRunnableGraph<Task<Done>> _unfoldAsync;
    private IRunnableGraph<Task<Done>> _unfoldValueTaskAsync;

    [GlobalSetup]
    public void Setup()
    {
        _system = ActorSystem.Create("system");
        _materializer = _system.Materializer();

        _selectAsync = Source.From(Enumerable.Range(0, Elements))
            .SelectAsync(Parallelism, static async i =>
            {
                await Task.Yield();
                return i;
            })
            .ToMaterialized(Sink.Ignore<int>(), Keep.Right);

        _selectValueTaskAsync = Source.From(Enumerable.Range(0, Elements))
            .SelectValueTaskAsync(Parallelism, static async i =>
            {
                await Task.Yield();
                return i;
            })
            .ToMaterialized(Sink.Ignore<int>(), Keep.Right);

        _unfoldAsync = Source.UnfoldAsync<int, int>(0, static async i =>
            {
                await Task.Yield();
                return i < Elements ? (i + 1, i) : Option<(int, int)>.None;
            })
            .ToMaterialized(Sink.Ignore<int>(), Keep.Right);

        _unfoldValueTaskAsync = Source.UnfoldValueTaskAsync<int, int>(0, static async i =>
            {
                await Task.Yield();
                return i < Elements ? (i + 1, i) : Option<(int, int)>.None;
            })
            .ToMaterialized(Sink.Ignore<int>(), Keep.Right);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _materializer.Dispose();
        _system.Dispose();
    }

    [Benchmark(OperationsPerInvoke = Elements)]
    public Task SelectAsyncYield() => _selectAsync.Run(_materializer);

    [Benchmark(OperationsPerInvoke = Elements)]
    public Task SelectValueTaskAsyncYield() => _selectValueTaskAsync.Run(_materializer);

    [Benchmark(OperationsPerInvoke = Elements)]
    public Task UnfoldAsyncYield() => _unfoldAsync.Run(_materializer);

    [Benchmark(OperationsPerInvoke = Elements)]
    public Task UnfoldValueTaskAsyncYield() => _unfoldValueTaskAsync.Run(_materializer);
}
