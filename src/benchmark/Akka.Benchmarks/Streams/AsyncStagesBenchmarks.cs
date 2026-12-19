//-----------------------------------------------------------------------
// <copyright file="AsyncStagesBenchmarks.cs" company="Akka.NET Project">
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
/// How the functions passed to the benchmarked stages complete.
/// </summary>
public enum AsyncWorkKind
{
    /// <summary>
    /// Every element awaits <c>Task.Delay(0)</c>, which has already completed, so nothing is ever waited for.
    /// </summary>
    Delay0,

    /// <summary>
    /// One element in ten awaits <c>Task.Yield()</c> and the others <c>Task.Delay(0)</c>, like reads from a buffer
    /// that is now and then empty.
    /// </summary>
    YieldOneInTen,

    /// <summary>
    /// Every element awaits <c>Task.Yield()</c>, so none can take the synchronous fast path.
    /// </summary>
    YieldAlways
}

internal static class AsyncWork
{
    // large enough to make the cost of materializing the stream negligible
    public const int Elements = 10_000;

    // static, so that the functions do not capture anything; every benchmark case runs in its own process
    public static AsyncWorkKind Kind;

    public static bool ShouldYield(int i) => Kind switch
    {
        AsyncWorkKind.YieldAlways => true,
        AsyncWorkKind.YieldOneInTen => i % 10 == 0,
        _ => false
    };

    public sealed class Counter
    {
        public int Next;
    }
}

/// <summary>
/// Compares the <see cref="Task"/> stages with their <see cref="ValueTask"/> counterparts, using ordinary async
/// functions. Results are per element. See <see cref="PooledValueTaskStagesBenchmarks"/> for pooled functions.
/// </summary>
[Config(typeof(MicroBenchmarkConfig))]
public class AsyncStagesBenchmarks
{
    private const int Parallelism = 4;

    private ActorSystem _system;
    private ActorMaterializer _materializer;

    private IRunnableGraph<Task<Done>> _selectAsync;
    private IRunnableGraph<Task<Done>> _selectValueTaskAsync;
    private IRunnableGraph<Task<Done>> _unfoldAsync;
    private IRunnableGraph<Task<Done>> _unfoldValueTaskAsync;
    private IRunnableGraph<Task<Done>> _unfoldResourceAsync;
    private IRunnableGraph<Task<Done>> _unfoldResourceValueTaskAsync;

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

        _selectAsync = Source.From(Enumerable.Range(0, AsyncWork.Elements))
            .SelectAsync(Parallelism, static async i =>
            {
                if (AsyncWork.ShouldYield(i))
                    await Task.Yield();
                else
                    await Task.Delay(0);
                return i;
            })
            .ToMaterialized(Sink.Ignore<int>(), Keep.Right);

        _selectValueTaskAsync = Source.From(Enumerable.Range(0, AsyncWork.Elements))
            .SelectValueTaskAsync(Parallelism, static async i =>
            {
                if (AsyncWork.ShouldYield(i))
                    await Task.Yield();
                else
                    await Task.Delay(0);
                return i;
            })
            .ToMaterialized(Sink.Ignore<int>(), Keep.Right);

        _unfoldAsync = Source.UnfoldAsync<int, int>(0, static async i =>
            {
                if (AsyncWork.ShouldYield(i))
                    await Task.Yield();
                else
                    await Task.Delay(0);
                return i < AsyncWork.Elements ? (i + 1, i) : Option<(int, int)>.None;
            })
            .ToMaterialized(Sink.Ignore<int>(), Keep.Right);

        _unfoldValueTaskAsync = Source.UnfoldValueTaskAsync<int, int>(0, static async i =>
            {
                if (AsyncWork.ShouldYield(i))
                    await Task.Yield();
                else
                    await Task.Delay(0);
                return i < AsyncWork.Elements ? (i + 1, i) : Option<(int, int)>.None;
            })
            .ToMaterialized(Sink.Ignore<int>(), Keep.Right);

        _unfoldResourceAsync = Source.UnfoldResourceAsync<int, AsyncWork.Counter>(
                static () => Task.FromResult(new AsyncWork.Counter()),
                static async counter =>
                {
                    var i = counter.Next++;
                    if (AsyncWork.ShouldYield(i))
                        await Task.Yield();
                    else
                        await Task.Delay(0);
                    return i < AsyncWork.Elements ? i : Option<int>.None;
                },
                static _ => Task.FromResult(Done.Instance))
            .ToMaterialized(Sink.Ignore<int>(), Keep.Right);

        _unfoldResourceValueTaskAsync = Source.UnfoldResourceValueTaskAsync<int, AsyncWork.Counter>(
                static () => new ValueTask<AsyncWork.Counter>(new AsyncWork.Counter()),
                static async counter =>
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
    public Task SelectAsync() => _selectAsync.Run(_materializer);

    [Benchmark(OperationsPerInvoke = AsyncWork.Elements)]
    public Task SelectValueTaskAsync() => _selectValueTaskAsync.Run(_materializer);

    [Benchmark(OperationsPerInvoke = AsyncWork.Elements)]
    public Task UnfoldAsync() => _unfoldAsync.Run(_materializer);

    [Benchmark(OperationsPerInvoke = AsyncWork.Elements)]
    public Task UnfoldValueTaskAsync() => _unfoldValueTaskAsync.Run(_materializer);

    [Benchmark(OperationsPerInvoke = AsyncWork.Elements)]
    public Task UnfoldResourceAsync() => _unfoldResourceAsync.Run(_materializer);

    [Benchmark(OperationsPerInvoke = AsyncWork.Elements)]
    public Task UnfoldResourceValueTaskAsync() => _unfoldResourceValueTaskAsync.Run(_materializer);
}
